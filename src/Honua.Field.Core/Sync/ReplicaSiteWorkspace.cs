// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Honua.Field.Core.Sync;

/// <summary>The durable state of a worker's single-site replica update.</summary>
public enum ReplicaSiteState { Downloading, Ready, Saved, Uploading, Applied, Held, Removed, ReceiptExpired, BaselineChanged, ReceiptUnconfirmed, StaleDraft }

/// <summary>A device copy of one site with its acknowledged generation and upload receipt.</summary>
public sealed record ReplicaSiteEdit(
    long ObjectId, string ReplicaId, long Generation, ReplicaSiteState State,
    string? SiteName = null, string? UploadId = null, string? ConflictId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObjectIdField = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? FirstSubmissionUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UsesServerClock = false);

/// <summary>The selected site's attributes and acknowledged generation from the same replica response.</summary>
public sealed record ReplicaSiteSnapshot(string ReplicaId, long Generation, string? SiteName, string ObjectIdField);

/// <summary>Resolution status reported by the server for a worker's held conflict receipt.</summary>
public enum ReplicaSiteConflictStatus { Pending, Resolved, Deferred }

/// <summary>Owner-scoped server receipt confirming whether a held conflict has been resolved.</summary>
public sealed record ReplicaSiteConflictReceipt(
    string ConflictId,
    string ReplicaId,
    long ObjectId,
    ReplicaSiteConflictStatus Status,
    long? ResolvedServerGeneration = null);

/// <summary>Summary of checking stored held-conflict sites during sync reconciliation.</summary>
public sealed record ReplicaConflictReconciliationResult(int CheckedCount, int ReopenedCount, int StillHeldCount, int FailedCount);

/// <summary>The server definitively rejected this payload before applying it.</summary>
public sealed class ReplicaSiteRejectedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The native handler blocked a checkpointed request before handing it to the transport.</summary>
public sealed class ReplicaSiteNotDispatchedException(string message) : InvalidOperationException(message);

/// <summary>The registered replica has moved beyond the edit's original baseline.</summary>
public sealed class ReplicaSiteBaselineChangedException(Exception inner) : Exception("The registered replica generation changed.", inner);

/// <summary>Authenticated, ordinary-worker operations for a replica on one service and layer.</summary>
public interface IReplicaSiteTransport
{
    Task<ReplicaSiteSnapshot> DownloadSiteAsync(long objectId, ReplicaSiteEdit? previous, CancellationToken ct);
    Task<string?> UploadSiteAsync(ReplicaSiteEdit edit, Func<DateTimeOffset, CancellationToken, Task> beforePost, CancellationToken ct);
    Task<ReplicaSiteConflictReceipt> GetConflictReceiptAsync(ReplicaSiteEdit edit, CancellationToken ct);
}

/// <summary>Stores the replica, edit and retry identity in the encrypted Field database.</summary>
public sealed class ReplicaSiteWorkspace(
    string databasePath, string? encryptionKey, OrdinaryReplayScope scope,
    Func<bool> matchesScope, IReplicaSiteTransport transport) : SqliteStoreBase(databasePath, encryptionKey)
{
    // Server upload acknowledgments expire after 24 hours. Leave an hour for transit and clock drift.
    private static readonly TimeSpan RetryLifetime = TimeSpan.FromHours(23);
    private sealed class RetryExpiredException : Exception;

    // Keep two pages from registering the same site or dispatching its frozen upload concurrently.
    private sealed class SiteLock
    {
        public int Users;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }
    private static readonly Dictionary<(string, string, long), SiteLock> SiteLocks = [];
    private readonly string _registrationPath = Path.GetFullPath(databasePath);
    protected override string StoreDescription => "replica edit database";

    protected override async Task CreateSchemaAsync(SqliteConnection connection, CancellationToken ct)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS field_replica_site_edits (
                scope TEXT NOT NULL, object_id INTEGER NOT NULL, edit TEXT NOT NULL,
                PRIMARY KEY (scope, object_id));
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Resumes an existing local copy offline, or downloads the identified site.</summary>
    public Task<ReplicaSiteEdit> OpenSiteAsync(long objectId, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(objectId);
        EnsureScope();
        return WithSiteLockAsync(objectId, () => DownloadAsync(objectId, null, ct), ct);
    }

    private async Task<ReplicaSiteEdit> WithSiteLockAsync(long objectId, Func<Task<ReplicaSiteEdit>> operation, CancellationToken ct)
    {
        var key = (_registrationPath, scope.StorageKey(), objectId);
        SiteLock siteLock;
        lock (SiteLocks)
        {
            if (!SiteLocks.TryGetValue(key, out siteLock!))
                SiteLocks.Add(key, siteLock = new SiteLock());
            siteLock.Users++;
        }
        try
        {
            await siteLock.Gate.WaitAsync(ct).ConfigureAwait(false);
            try { return await operation().ConfigureAwait(false); }
            finally { siteLock.Gate.Release(); }
        }
        finally
        {
            lock (SiteLocks)
            {
                if (--siteLock.Users == 0)
                {
                    SiteLocks.Remove(key);
                    siteLock.Gate.Dispose();
                }
            }
        }
    }

    private async Task<ReplicaSiteEdit> DownloadAsync(long objectId, ReplicaSiteEdit? refresh, CancellationToken ct)
    {
        var edit = await ReadAsync(objectId, ct).ConfigureAwait(false);
        EnsureScope();
        if (refresh is not null && refresh != edit)
            throw new InvalidOperationException("Reopen the current site before refreshing.");
        if (refresh is not null || edit is null or { State: ReplicaSiteState.Downloading })
        {
            var snapshot = await transport.DownloadSiteAsync(objectId, edit, ct).ConfigureAwait(false);
            if (refresh is not null)
                EnsureScope();
            edit = await WriteAsync(edit, new(objectId, snapshot.ReplicaId, snapshot.Generation,
                snapshot.SiteName is null ? ReplicaSiteState.Removed : ReplicaSiteState.Ready,
                snapshot.SiteName, ObjectIdField: snapshot.ObjectIdField),
                CancellationToken.None).ConfigureAwait(false);
        }
        EnsureScope();
        return edit;
    }

    /// <summary>Saves a new payload and retry identity before the worker leaves the page.</summary>
    public async Task<ReplicaSiteEdit> SaveAsync(ReplicaSiteEdit edit, string siteName, CancellationToken ct = default)
    {
        EnsureScope();
        ArgumentException.ThrowIfNullOrWhiteSpace(siteName);
        if (edit.State == ReplicaSiteState.StaleDraft)
            return await WriteAsync(edit, edit with { SiteName = siteName }, ct).ConfigureAwait(false);
        if (edit.State is not (ReplicaSiteState.Ready or ReplicaSiteState.Saved))
            throw new InvalidOperationException("This upload has already started.");
        return await WriteAsync(edit, edit with
        {
            State = ReplicaSiteState.Saved, SiteName = siteName, UploadId = Guid.NewGuid().ToString("D"),
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Records an applied or held receipt, reusing the frozen payload after an uncertain response.</summary>
    public Task<ReplicaSiteEdit> UploadAsync(ReplicaSiteEdit edit, CancellationToken ct = default)
        => WithSiteLockAsync(edit.ObjectId, () => UploadFrozenAsync(edit, ct), ct);

    private async Task<ReplicaSiteEdit> UploadFrozenAsync(ReplicaSiteEdit edit, CancellationToken ct)
    {
        EnsureScope();
        var original = edit;
        if (edit.State is not (ReplicaSiteState.Saved or ReplicaSiteState.Uploading)
            || await ReadAsync(edit.ObjectId, ct).ConfigureAwait(false) != edit)
            throw new InvalidOperationException("Reopen the current saved edit before uploading.");
        var checkpointed = false;
        async Task BeforePost(DateTimeOffset serverDate, CancellationToken cancellation)
        {
            EnsureScope();
            if (edit.State == ReplicaSiteState.Saved)
                edit = await WriteAsync(edit, edit with
                {
                    State = ReplicaSiteState.Uploading, FirstSubmissionUtc = serverDate, UsesServerClock = true,
                }, cancellation).ConfigureAwait(false);
            else if (!edit.UsesServerClock || edit.FirstSubmissionUtc is not { } first
                || serverDate < first || serverDate - first >= RetryLifetime)
            {
                edit = await WriteAsync(edit, edit with { State = ReplicaSiteState.ReceiptExpired }, cancellation).ConfigureAwait(false);
                throw new RetryExpiredException();
            }
            checkpointed = true;
        }

        string? conflictId;
        try
        {
            conflictId = await transport.UploadSiteAsync(edit, BeforePost, ct).ConfigureAwait(false);
            if (!checkpointed)
                throw new InvalidOperationException("The worker upload did not checkpoint the edit before dispatch.");
        }
        catch (RetryExpiredException)
        {
            EnsureScope();
            return edit;
        }
        catch (ReplicaSiteBaselineChangedException)
        {
            var state = original.State == ReplicaSiteState.Saved && !checkpointed
                ? ReplicaSiteState.StaleDraft : ReplicaSiteState.BaselineChanged;
            var review = await WriteAsync(edit, edit with { State = state }, CancellationToken.None).ConfigureAwait(false);
            EnsureScope();
            return review;
        }
        catch (Exception ex) when (checkpointed && original.State == ReplicaSiteState.Saved
            && ex is ReplicaSiteRejectedException or ReplicaSiteNotDispatchedException)
        {
            await WriteAsync(edit, original, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (ReplicaSiteRejectedException) when (checkpointed)
        {
            // Rejection of a replay cannot establish whether the earlier request applied.
            var review = await WriteAsync(edit, edit with { State = ReplicaSiteState.ReceiptUnconfirmed }, CancellationToken.None).ConfigureAwait(false);
            EnsureScope();
            return review;
        }
        var result = await WriteAsync(edit, edit with
        {
            State = conflictId is null ? ReplicaSiteState.Applied : ReplicaSiteState.Held, ConflictId = conflictId,
        }, CancellationToken.None).ConfigureAwait(false);
        EnsureScope();
        return result;
    }

    /// <summary>Downloads subsequent server changes for an applied or removed site, or checks and reopens a resolved held conflict.</summary>
    public Task<ReplicaSiteEdit> RefreshSiteAsync(ReplicaSiteEdit edit, CancellationToken ct = default)
    {
        EnsureScope();
        if (edit.State == ReplicaSiteState.Held)
            return WithSiteLockAsync(edit.ObjectId, () => ReconcileHeldSiteAsync(edit.ObjectId, edit, ct), ct);
        if (edit.State is not (ReplicaSiteState.Applied or ReplicaSiteState.Removed))
            throw new InvalidOperationException("Reopen the current applied, removed, or held site before refreshing.");
        return WithSiteLockAsync(edit.ObjectId, () => DownloadAsync(edit.ObjectId, edit, ct), ct);
    }

    /// <summary>Returns whether any held-conflict sites are stored in the current scope.</summary>
    public async Task<bool> HasHeldConflictsAsync(CancellationToken ct = default)
    {
        EnsureScope();
        var heldSites = await ReadHeldAsync(ct).ConfigureAwait(false);
        return heldSites.Count > 0;
    }

    /// <summary>Checks every held-conflict site in the current scope and reopens those whose exact conflict ID was resolved.</summary>
    public async Task<ReplicaConflictReconciliationResult> ReconcileHeldConflictsAsync(CancellationToken ct = default)
    {
        EnsureScope();
        var heldSites = await ReadHeldAsync(ct).ConfigureAwait(false);
        int reopened = 0, stillHeld = 0, failed = 0;
        foreach (var held in heldSites)
        {
            ct.ThrowIfCancellationRequested();
            EnsureScope();
            try
            {
                var updated = await RefreshSiteAsync(held, ct).ConfigureAwait(false);
                if (updated.State == ReplicaSiteState.Held)
                    stillHeld++;
                else
                    reopened++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidOperationException) when (!matchesScope())
            {
                throw;
            }
            catch (Exception)
            {
                failed++;
            }
        }
        return new(heldSites.Count, reopened, stillHeld, failed);
    }

    private async Task<ReplicaSiteEdit> ReconcileHeldSiteAsync(long objectId, ReplicaSiteEdit expected, CancellationToken ct)
    {
        var current = await ReadAsync(objectId, ct).ConfigureAwait(false);
        EnsureScope();
        if (current != expected || string.IsNullOrWhiteSpace(current.ConflictId))
            throw new InvalidOperationException("Reopen the current held site before checking its conflict receipt.");

        var receipt = await transport.GetConflictReceiptAsync(current, ct).ConfigureAwait(false);
        EnsureScope();
        if (!string.Equals(receipt.ConflictId, current.ConflictId, StringComparison.Ordinal) ||
            !string.Equals(receipt.ReplicaId, current.ReplicaId, StringComparison.Ordinal) ||
            receipt.ObjectId != current.ObjectId)
        {
            throw new InvalidOperationException("The server conflict receipt did not match this device's held conflict.");
        }

        if (receipt.Status != ReplicaSiteConflictStatus.Resolved)
            return current;

        var snapshot = await transport.DownloadSiteAsync(objectId, current, ct).ConfigureAwait(false);
        EnsureScope();
        if (receipt.ResolvedServerGeneration is { } resolvedGen && snapshot.Generation < resolvedGen)
            throw new InvalidOperationException("The downloaded replica generation does not yet include the resolved conflict.");

        return await WriteAsync(current, new(objectId, snapshot.ReplicaId, snapshot.Generation,
            snapshot.SiteName is null ? ReplicaSiteState.Removed : ReplicaSiteState.Ready,
            snapshot.SiteName, ObjectIdField: snapshot.ObjectIdField),
            CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<List<ReplicaSiteEdit>> ReadHeldAsync(CancellationToken ct)
    {
        var results = new List<ReplicaSiteEdit>();
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT edit FROM field_replica_site_edits WHERE scope = $scope ORDER BY object_id;";
        cmd.Parameters.AddWithValue("$scope", scope.StorageKey());
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var item = JsonSerializer.Deserialize(reader.GetString(0), ReplicaSiteJson.Default.ReplicaSiteEdit);
            if (item is { State: ReplicaSiteState.Held, ConflictId.Length: > 0 })
                results.Add(item);
        }
        return results;
    }

    private void EnsureScope()
    {
        if (!matchesScope())
            throw new InvalidOperationException("Reconnect to the original layer and sign in with the original account.");
    }

    private async Task<ReplicaSiteEdit?> ReadAsync(long objectId, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT edit FROM field_replica_site_edits WHERE scope = $scope AND object_id = $id;";
        cmd.Parameters.AddWithValue("$scope", scope.StorageKey());
        cmd.Parameters.AddWithValue("$id", objectId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string json
            ? JsonSerializer.Deserialize(json, ReplicaSiteJson.Default.ReplicaSiteEdit) : null;
    }

    private async Task<ReplicaSiteEdit> WriteAsync(ReplicaSiteEdit? previous, ReplicaSiteEdit next, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = previous is null
            ? "INSERT OR IGNORE INTO field_replica_site_edits (scope, object_id, edit) VALUES ($scope, $id, $next);"
            : "UPDATE field_replica_site_edits SET edit = $next WHERE scope = $scope AND object_id = $id AND edit = $previous;";
        cmd.Parameters.AddWithValue("$scope", scope.StorageKey());
        cmd.Parameters.AddWithValue("$id", next.ObjectId);
        cmd.Parameters.AddWithValue("$next", JsonSerializer.Serialize(next, ReplicaSiteJson.Default.ReplicaSiteEdit));
        if (previous is not null)
            cmd.Parameters.AddWithValue("$previous", JsonSerializer.Serialize(previous, ReplicaSiteJson.Default.ReplicaSiteEdit));
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("The saved replica edit changed. Reopen the site to continue.");
        return next;
    }
}

[JsonSerializable(typeof(ReplicaSiteEdit))]
[JsonSerializable(typeof(string))]
internal sealed partial class ReplicaSiteJson : JsonSerializerContext;
