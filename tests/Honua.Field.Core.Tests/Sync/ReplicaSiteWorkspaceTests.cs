// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Records;
using Honua.Field.Core.Sync;
using Xunit;

namespace Honua.Field.Core.Tests.Sync;

public sealed class ReplicaSiteWorkspaceTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"field-replica-{Guid.NewGuid():N}.db");
    private readonly string _encryptionKey = Guid.NewGuid().ToString("N");
    private static readonly OrdinaryReplayScope Worker = new(new("https://first.example", "sites", 3), "operator-a");
    private readonly Transport _server = new();
    private ReplicaSiteWorkspace Open(OrdinaryReplayScope? scope = null, Func<bool>? matches = null)
        => new(_path, _encryptionKey, scope ?? Worker, matches ?? (() => true), _server);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_preserves_offline_edit_and_durable_receipt(bool held)
    {
        var edit = await Open().OpenSiteAsync(17);
        Assert.Equal("Alpha", edit.SiteName);
        Assert.Equal(6, edit.Generation);
        var saved = await Open().SaveAsync(edit, "Local change");
        Assert.Equal(saved, await Open().OpenSiteAsync(17));
        _server.ConflictId = held ? Guid.NewGuid().ToString() : null;
        var result = await Open().UploadAsync(saved);
        Assert.Equal(held ? ReplicaSiteState.Held : ReplicaSiteState.Applied, result.State);
        Assert.Equal(_server.ConflictId, result.ConflictId);
        Assert.Equal(result, await Open().OpenSiteAsync(17));
        Assert.Equal(1, _server.Created);
        Assert.Equal(1, _server.Downloaded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().SaveAsync(result, "Discard receipt"));
        if (held)
        {
            var stillHeld = await Open().RefreshSiteAsync(result);
            Assert.Equal(result, stillHeld);
            Assert.Equal(1, _server.Downloaded);
            Assert.Equal(1, _server.ConflictReceiptChecks);
        }
        else
        {
            _server.Generation = 9;
            var fresh = await Open().RefreshSiteAsync(result);
            Assert.Equal(9, fresh.Generation);
            Assert.Equal(ReplicaSiteState.Ready, fresh.State);
            Assert.Null(fresh.UploadId);
            Assert.Equal(result.ReplicaId, fresh.ReplicaId);
        }
    }

    [Fact]
    public async Task Removed_site_resumes_offline_and_recovers_from_its_acknowledged_generation()
    {
        var ready = await Open().OpenSiteAsync(17);
        var applied = await Open().UploadAsync(await Open().SaveAsync(ready, "Updated"));
        _server.Generation = 9;
        _server.SiteName = null;
        var removed = await Open().RefreshSiteAsync(applied);
        Assert.Equal(ReplicaSiteState.Removed, removed.State);
        Assert.Equal(9, removed.Generation);
        Assert.Null(removed.SiteName);
        Assert.Equal(removed, await Open().OpenSiteAsync(17));
        Assert.Equal(2, _server.Downloaded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().SaveAsync(removed, "Stale"));

        _server.BeforeDownload = _ => throw new HttpRequestException("Offline");
        await Assert.ThrowsAsync<HttpRequestException>(() => Open().RefreshSiteAsync(removed));
        Assert.Equal(removed, await Open().OpenSiteAsync(17));
        _server.BeforeDownload = null;

        _server.Generation = 11;
        _server.SiteName = "Restored";
        var restored = await Open().RefreshSiteAsync(removed);
        Assert.Equal(ReplicaSiteState.Ready, restored.State);
        Assert.Equal(removed.ReplicaId, restored.ReplicaId);
        Assert.Equal("Restored", restored.SiteName);
        Assert.Equal(11, restored.Generation);
        Assert.Equal(1, _server.Created);
    }

    [Fact]
    public async Task Expired_session_during_refresh_retains_the_acknowledged_receipt()
    {
        var ready = await Open().OpenSiteAsync(17);
        var applied = await Open().UploadAsync(await Open().SaveAsync(ready, "Saved"));
        bool signedIn = true;
        _server.BeforeDownload = _ => { signedIn = false; return Task.CompletedTask; };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(matches: () => signedIn).RefreshSiteAsync(applied));
        Assert.Equal(applied, await Open().OpenSiteAsync(17));
    }

    [Theory]
    [InlineData(23)]
    [InlineData(25)]
    [InlineData(-1)]
    public async Task Ambiguous_upload_outside_safe_retry_window_is_preserved_for_operator(int hours)
    {
        var saved = await Open().SaveAsync(await Open().OpenSiteAsync(19), "Keep this name");
        _server.ThrowAfterDispatch = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Open().UploadAsync(saved));
        var frozen = await Open().OpenSiteAsync(19);
        Assert.Equal(_server.ServerDate, frozen.FirstSubmissionUtc);
        _server.ServerDate = _server.ServerDate.AddHours(hours);
        _server.ThrowAfterDispatch = false;
        var review = await Open().UploadAsync(frozen);
        Assert.Equal(frozen with { State = ReplicaSiteState.ReceiptExpired }, review);
        Assert.Equal(review, await Open().OpenSiteAsync(19));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().UploadAsync(review));
        Assert.Single(_server.Uploads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changed_baseline_blocks_submission_and_only_freezes_an_ambiguous_edit(bool previouslySent)
    {
        var saved = await Open().SaveAsync(await Open().OpenSiteAsync(19), "Keep this name");
        if (previouslySent)
        {
            _server.ThrowAfterDispatch = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => Open().UploadAsync(saved));
        }
        _server.BaselineChanged = true;
        var current = await Open().OpenSiteAsync(19);
        var review = await Open().UploadAsync(current);
        Assert.Equal(previouslySent ? ReplicaSiteState.BaselineChanged : ReplicaSiteState.StaleDraft, review.State);
        Assert.Equal(saved.UploadId, review.UploadId);
        Assert.Equal(saved.SiteName, review.SiteName);
        Assert.Equal(review, await Open().OpenSiteAsync(19));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().RefreshSiteAsync(review));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().UploadAsync(review));
        if (previouslySent)
        {
            Assert.Single(_server.Uploads);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open().SaveAsync(review, "Other name"));
        }
        else
        {
            var revised = await Open().SaveAsync(review, "Revised draft");
            Assert.Equal(review with { SiteName = "Revised draft" }, revised);
            Assert.Equal(revised, await Open().OpenSiteAsync(19));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open().UploadAsync(revised));
            Assert.Empty(_server.Uploads);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Locally_blocked_dispatch_restores_prior_edit_after_reopen(bool previouslySent)
    {
        var saved = await Open().SaveAsync(await Open().OpenSiteAsync(19), "Keep this name");
        if (previouslySent)
        {
            _server.ThrowAfterDispatch = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => Open().UploadAsync(saved));
        }
        var before = await Open().OpenSiteAsync(19);
        _server.BlockAfterCheckpoint = true;
        await Assert.ThrowsAsync<ReplicaSiteNotDispatchedException>(() => Open().UploadAsync(before));
        Assert.Equal(before, await Open().OpenSiteAsync(19));
        Assert.Equal(previouslySent ? 1 : 0, _server.Uploads.Count);
        if (!previouslySent)
            Assert.Equal("Revised", (await Open().SaveAsync(before, "Revised")).SiteName);
    }

    [Fact]
    public async Task Failed_metadata_lookup_leaves_an_offline_edit_editable_across_restarts()
    {
        var saved = await Open().SaveAsync(await Open().OpenSiteAsync(19), "Offline edit");
        _server.FailMetadata = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Open().UploadAsync(saved));
        Assert.Equal(saved, await Open().OpenSiteAsync(19));
        Assert.Empty(_server.Uploads);

        _server.ServerDate = _server.ServerDate.AddDays(2);
        _server.FailMetadata = false;
        var revised = await Open().SaveAsync(saved, "Revised edit");
        var result = await Open().UploadAsync(revised);
        Assert.Equal(ReplicaSiteState.Applied, result.State);
        Assert.NotEqual(saved.UploadId, result.UploadId);
        Assert.Equal(_server.ServerDate, result.FirstSubmissionUtc);
        Assert.True(result.UsesServerClock);
    }

    [Fact]
    public async Task Lost_response_retries_frozen_upload_and_stale_pages_cannot_replace_it()
    {
        var ready = await Open().OpenSiteAsync(19);
        var saved = await Open().SaveAsync(ready, "Original edit");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().SaveAsync(ready, "Stale page"));
        _server.ThrowAfterDispatch = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Open().UploadAsync(saved));
        var pending = await Open().OpenSiteAsync(19);
        Assert.Equal(ReplicaSiteState.Uploading, pending.State);
        Assert.Equal(saved.UploadId, pending.UploadId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().SaveAsync(pending, "Other edit"));
        _server.ThrowAfterDispatch = false;
        _server.ServerDate = _server.ServerDate.AddHours(22);
        await Open().UploadAsync(pending);
        Assert.Equal(new[] { saved, pending }, _server.Uploads);
    }

    [Fact]
    public async Task Identical_object_ids_are_isolated_by_account_layer_and_deployment()
    {
        var original = await Open().SaveAsync(await Open().OpenSiteAsync(1), "Original local name");
        foreach (var scope in new[]
        {
            Worker with { Principal = "operator-b" },
            Worker with { Target = Worker.Target with { BaseUrl = "https://second.example" } },
            Worker with { Target = Worker.Target with { ServiceId = "other" } },
            Worker with { Target = Worker.Target with { LayerId = 4 } },
        })
        {
            Assert.Equal(ReplicaSiteState.Ready, (await Open(scope).OpenSiteAsync(1)).State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open(scope).UploadAsync(original));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open(matches: () => false).OpenSiteAsync(1));
        Assert.Equal(original, await Open().OpenSiteAsync(1));
        Assert.Empty(_server.Uploads);
    }

    [Fact]
    public async Task Rejected_retry_preserves_original_payload_for_reconciliation()
    {
        var saved = await Open().SaveAsync(await Open().OpenSiteAsync(10), "Unconfirmed edit");
        _server.ThrowAfterDispatch = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => Open().UploadAsync(saved));
        var frozen = await Open().OpenSiteAsync(10);
        _server.ThrowAfterDispatch = false;
        _server.RejectOversize = true;
        var unconfirmed = await Open().UploadAsync(frozen);
        Assert.Equal(frozen with { State = ReplicaSiteState.ReceiptUnconfirmed }, unconfirmed);
        Assert.Equal(unconfirmed, await Open().OpenSiteAsync(10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().SaveAsync(unconfirmed, "Replacement"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().UploadAsync(unconfirmed));
        Assert.Equal(new[] { saved, frozen }, _server.Uploads);
    }

    [Fact]
    public async Task Definite_rejection_allows_worker_to_save_shorter_payload_after_reopening()
    {
        var saved = await Open().SaveAsync(await Open().OpenSiteAsync(10), "Too long");
        _server.RejectOversize = true;
        await Assert.ThrowsAsync<ReplicaSiteRejectedException>(() => Open().UploadAsync(saved));
        var restored = await Open().OpenSiteAsync(10);
        Assert.Equal(saved, restored);
        var corrected = await Open().SaveAsync(restored, "OK");
        Assert.NotEqual(saved.UploadId, corrected.UploadId);
        _server.RejectOversize = false;
        Assert.Equal(ReplicaSiteState.Applied, (await Open().UploadAsync(corrected)).State);
    }

    [Fact]
    public async Task Pending_registration_only_blocks_other_opens_of_the_same_site()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.BeforeDownload = id => { if (id != 1) return Task.CompletedTask; entered.TrySetResult(); return release.Task; };
        var first = Open().OpenSiteAsync(1);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var duplicate = Open().OpenSiteAsync(1);
        try
        {
            Assert.Equal(2, (await Open().OpenSiteAsync(2).WaitAsync(TimeSpan.FromSeconds(5))).ObjectId);
        }
        finally { release.SetResult(); }
        Assert.Equal(await first, await duplicate);
        Assert.Equal(2, _server.Created);
    }

    [Fact]
    public async Task Held_conflict_auto_reopens_after_operator_resolution_with_authoritative_state()
    {
        var initial = await Open().OpenSiteAsync(17);
        var saved = await Open().SaveAsync(initial, "Worker held name");
        _server.ConflictId = "conflict-17";
        var held = await Open().UploadAsync(saved);
        Assert.Equal(ReplicaSiteState.Held, held.State);
        Assert.Equal("conflict-17", held.ConflictId);

        _server.ConflictReceiptFactory = edit => new(edit.ConflictId!, edit.ReplicaId, edit.ObjectId, ReplicaSiteConflictStatus.Deferred);
        Assert.Equal(held, await Open().RefreshSiteAsync(held));
        Assert.Equal(1, _server.Downloaded);

        _server.ConflictReceiptFactory = edit => new(edit.ConflictId!, edit.ReplicaId, edit.ObjectId, ReplicaSiteConflictStatus.Resolved, ResolvedServerGeneration: 10);
        _server.Generation = 10;
        _server.SiteName = "Operator merged name";

        var reopened = await Open().RefreshSiteAsync(held);
        Assert.Equal(ReplicaSiteState.Ready, reopened.State);
        Assert.Equal("Operator merged name", reopened.SiteName);
        Assert.Equal(10, reopened.Generation);
        Assert.Null(reopened.ConflictId);
        Assert.Null(reopened.UploadId);
        Assert.Null(reopened.FirstSubmissionUtc);
        Assert.False(reopened.UsesServerClock);
        Assert.Equal(reopened, await Open().OpenSiteAsync(17));

        var nextEdit = await Open().SaveAsync(reopened, "Follow-up worker edit");
        _server.ConflictId = null;
        var applied = await Open().UploadAsync(nextEdit);
        Assert.Equal(ReplicaSiteState.Applied, applied.State);
    }

    [Fact]
    public async Task Held_conflict_stays_intact_on_transient_failure_or_mismatched_receipt_or_stale_generation()
    {
        var saved = await Open().SaveAsync(await Open().OpenSiteAsync(17), "Held local");
        _server.ConflictId = "conflict-17";
        var held = await Open().UploadAsync(saved);

        _server.ConflictReceiptFactory = _ => throw new HttpRequestException("Offline");
        await Assert.ThrowsAsync<HttpRequestException>(() => Open().RefreshSiteAsync(held));
        Assert.Equal(held, await Open().OpenSiteAsync(17));

        _server.ConflictReceiptFactory = edit => new("wrong-conflict-id", edit.ReplicaId, edit.ObjectId, ReplicaSiteConflictStatus.Resolved);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().RefreshSiteAsync(held));
        Assert.Equal(held, await Open().OpenSiteAsync(17));

        _server.ConflictReceiptFactory = edit => new(edit.ConflictId!, edit.ReplicaId, edit.ObjectId, ReplicaSiteConflictStatus.Resolved, ResolvedServerGeneration: 15);
        _server.Generation = 12;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().RefreshSiteAsync(held));
        Assert.Equal(held, await Open().OpenSiteAsync(17));
    }

    [Fact]
    public async Task ReconcileHeldConflictsAsync_reopens_resolved_sites_and_preserves_pending_and_failed_sites()
    {
        var site1 = await CreateHeldAsync(101, "conflict-101");
        var site2 = await CreateHeldAsync(102, "conflict-102");
        var site3 = await CreateHeldAsync(103, "conflict-103");

        _server.Generation = 14;
        _server.SiteName = "Authoritative 101";
        _server.ConflictReceiptFactory = edit => edit.ObjectId switch
        {
            101 => new(edit.ConflictId!, edit.ReplicaId, edit.ObjectId, ReplicaSiteConflictStatus.Resolved, ResolvedServerGeneration: 14),
            102 => new(edit.ConflictId!, edit.ReplicaId, edit.ObjectId, ReplicaSiteConflictStatus.Pending),
            _ => throw new HttpRequestException("Transient network drop"),
        };

        var summary = await Open().ReconcileHeldConflictsAsync();
        Assert.Equal(new ReplicaConflictReconciliationResult(3, 1, 1, 1), summary);
        Assert.True(await Open().HasHeldConflictsAsync());

        var updated1 = await Open().OpenSiteAsync(101);
        Assert.Equal(ReplicaSiteState.Ready, updated1.State);
        Assert.Equal("Authoritative 101", updated1.SiteName);
        Assert.Null(updated1.ConflictId);

        Assert.Equal(site2, await Open().OpenSiteAsync(102));
        Assert.Equal(site3, await Open().OpenSiteAsync(103));
    }

    private async Task<ReplicaSiteEdit> CreateHeldAsync(long objectId, string conflictId)
    {
        var initial = await Open().OpenSiteAsync(objectId);
        var saved = await Open().SaveAsync(initial, $"Held {objectId}");
        _server.ConflictId = conflictId;
        return await Open().UploadAsync(saved);
    }

    private sealed class Transport : IReplicaSiteTransport
    {
        public string? SiteName { get; set; } = "Alpha";
        public long Generation { get; set; } = 6;
        public int Created { get; private set; }
        public int Downloaded { get; private set; }
        public int ConflictReceiptChecks { get; private set; }
        public List<ReplicaSiteEdit> Uploads { get; } = new();
        public string? ConflictId { get; set; }
        public bool ThrowAfterDispatch { get; set; }
        public bool RejectOversize { get; set; }
        public DateTimeOffset ServerDate { get; set; } = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        public bool BlockAfterCheckpoint { get; set; }
        public bool FailMetadata { get; set; }
        public bool BaselineChanged { get; set; }
        public Func<long, Task>? BeforeDownload { get; set; }
        public Func<ReplicaSiteEdit, ReplicaSiteConflictReceipt>? ConflictReceiptFactory { get; set; }
        public async Task<ReplicaSiteSnapshot> DownloadSiteAsync(long objectId, ReplicaSiteEdit? edit, CancellationToken ct)
        {
            if (BeforeDownload is not null)
                await BeforeDownload(objectId);
            if (edit is null)
                Created++;
            Downloaded++;
            return new(edit?.ReplicaId ?? Guid.NewGuid().ToString(), Generation, SiteName, "FID");
        }
        public async Task<string?> UploadSiteAsync(ReplicaSiteEdit edit, Func<DateTimeOffset, CancellationToken, Task> beforePost, CancellationToken ct)
        {
            if (FailMetadata)
                throw new HttpRequestException("Offline");
            if (BaselineChanged)
                throw new ReplicaSiteBaselineChangedException(new InvalidOperationException());
            await beforePost(ServerDate, ct);
            if (BlockAfterCheckpoint)
                throw new ReplicaSiteNotDispatchedException("Signed out before dispatch.");
            Uploads.Add(edit);
            if (RejectOversize)
                throw new ReplicaSiteRejectedException("Too long.");
            if (ThrowAfterDispatch)
                throw new HttpRequestException("Receipt lost");
            return ConflictId;
        }
        public Task<ReplicaSiteConflictReceipt> GetConflictReceiptAsync(ReplicaSiteEdit edit, CancellationToken ct)
        {
            ConflictReceiptChecks++;
            var receipt = ConflictReceiptFactory?.Invoke(edit)
                ?? new ReplicaSiteConflictReceipt(edit.ConflictId!, edit.ReplicaId, edit.ObjectId, ReplicaSiteConflictStatus.Pending);
            return Task.FromResult(receipt);
        }
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            File.Delete(file);
    }
}
