// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Honua.Field.App.Capture;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Sdk.Field.Records;

namespace Honua.Field.App.Services;

public sealed class OrdinaryRecordReplay(
    AppSettings settings,
    IAuthSessionStore sessions,
    RecordBook book,
    Func<OrdinaryReplayRequest, GeoServicesFeatureSync> syncFactory,
    Func<Task<SqliteSelectiveSyncStore>> downloadStore)
{
    private const string BlockedMessage = "Reconnect to the original layer and sign in with the original account.";
    private static readonly FeatureSyncResult Blocked = FeatureSyncResult.Fail(BlockedMessage) with { ReplayBlocked = true };

    private string? NativeBaseUrl => settings.GrpcDevelopmentBaseAddress?.AbsoluteUri;

    public bool CanReplay(FieldRecordEntry entry) =>
        entry.OrdinaryReplayScope is { } scope
        && scope.Matches(settings.GetRelatedTarget(entry.Record.FormId) ?? settings.Target,
            AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions), NativeBaseUrl)
        && entry.OrdinaryPhotos.All(photo => scope.MatchesTarget(photo.Target));

    public OrdinaryReplayScope? CapturePullScope() => OrdinaryReplayScope.Capture(settings.Target, sessions, NativeBaseUrl);

    public OrdinaryReplayScope? CaptureReplicaScope()
    {
        var target = settings.Target;
        return AuthHeaderHandler.CaptureReplicaPrincipal(sessions.Current, target.BaseUrl, DateTimeOffset.UtcNow) is { } principal
            ? new OrdinaryReplayScope(target, principal) : null;
    }

    public bool MatchesReplicaScope(OrdinaryReplayScope scope) =>
        CaptureReplicaScope() is { } current && scope.Matches(current.Target, current.Principal);

    public bool MatchesPullScope(OrdinaryReplayScope scope) =>
        scope.Matches(settings.Target, AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions), NativeBaseUrl);

    public async Task<FeatureSyncResult> UploadAsync(FieldRecordEntry entry, CancellationToken ct)
    {
        if (entry.OrdinaryReplayScope is not { } scope || !CanReplay(entry))
        {
            return Blocked;
        }

        if (entry.IsOrdinaryAdd)
        {
            return (await UploadBatchAsync([entry], ct))[0];
        }

        if (entry.RemoteId is null && entry.Record.Status == RecordStatus.Deleted)
        {
            return FeatureSyncResult.Ok(null);
        }

        if (!long.TryParse(entry.RemoteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var objectId)
            || objectId <= 0)
        {
            return FeatureSyncResult.Fail("This feature has an invalid server object ID. Check the server layer before retrying.");
        }

        var request = new OrdinaryReplayRequest(scope.Principal, scope.NativeOrigin, () => CanReplay(entry));
        using var sync = syncFactory(request);
        try
        {
            var result = entry.Record.Status == RecordStatus.Deleted
                ? await sync.DeleteAsync(objectId, scope.Target, ct)
                : await sync.UpdateAsync(objectId, entry.Record, scope.Target, cancellationToken: ct);
            return request.WasBlocked ? Blocked : result;
        }
        catch (Exception) when (request.WasBlocked && !ct.IsCancellationRequested)
        {
            return Blocked;
        }
    }

    public async Task<IReadOnlyList<FeatureSyncResult>> UploadBatchAsync(
        IReadOnlyList<FieldRecordEntry> entries, CancellationToken ct)
    {
        var results = new FeatureSyncResult[entries.Count];
        var groups = entries.Select((entry, index) => (Entry: entry, Index: index))
            .GroupBy(item => item.Entry.OrdinaryReplayScope);
        foreach (var group in groups)
        {
            var eligible = group.Where(item => CanReplay(item.Entry)).ToArray();
            foreach (var item in group)
            {
                results[item.Index] = Blocked;
            }

            if (group.Key is not { } scope || eligible.Length == 0)
            {
                continue;
            }

            var uploaded = await UploadAddsAsync(scope, eligible.Select(item => item.Entry).ToArray(), ct);
            for (var index = 0; index < eligible.Length && index < uploaded.Count; index++)
            {
                results[eligible[index].Index] = uploaded[index];
            }
        }

        return results;
    }

    public async Task QueuePointObservationAsync(
        OrdinaryReplayScope scope, DownloadedFeature selected, string condition, double latitude, double longitude,
        CancellationToken ct)
    {
        var download = await OpenDownloadAsync(scope, ct);
        var rows = await download.ReadFeaturesAsync(selected.ObjectId - 1, 1, ct);
        EnsurePullScope(scope);
        ct.ThrowIfCancellationRequested();
        if (rows.FirstOrDefault() is not { } current || current.ObjectId != selected.ObjectId ||
            current.Attributes != selected.Attributes || current.Latitude != selected.Latitude ||
            current.Longitude != selected.Longitude)
        {
            throw new InvalidOperationException("The downloaded feature changed. Reopen it before saving.");
        }

        await book.QueuePointObservationAsync(scope, selected.ObjectId, condition, latitude, longitude);
    }

    private async Task<IReadOnlyList<FeatureSyncResult>> UploadAddsAsync(
        OrdinaryReplayScope scope, IReadOnlyList<FieldRecordEntry> entries, CancellationToken ct)
    {
        var rollbacks = new List<Func<Task>>();
        var checkpointFailed = false;
        var request = new OrdinaryReplayRequest(scope.Principal, scope.NativeOrigin, () => entries.All(CanReplay), async () =>
        {
            if (rollbacks.Count == entries.Count)
            {
                return;
            }

            try
            {
                foreach (var entry in entries)
                {
                    rollbacks.Add(await entry.CheckpointOrdinaryAddAsync(book.SaveAsync));
                }
            }
            catch
            {
                checkpointFailed = true;
                throw;
            }
        });

        try
        {
            using var sync = syncFactory(request);
            IReadOnlyList<FeatureSyncResult> results = entries.Count == 1
                ? [await sync.SubmitAsync(entries[0].Record, scope.Target, ct)]
                : await sync.SubmitBatchAsync(entries.Select(entry => entry.Record).ToArray(), scope.Target, ct);
            return request.WasBlocked || checkpointFailed
                ? entries.Select(_ => Blocked).ToArray()
                : results;
        }
        catch (Exception) when ((request.WasBlocked || checkpointFailed) && !ct.IsCancellationRequested)
        {
            return entries.Select(_ => Blocked).ToArray();
        }
        finally
        {
            if ((request.WasBlocked || checkpointFailed) && !request.WasFeatureEditDispatched)
            {
                await Task.WhenAll(rollbacks.Select(rollback => rollback()));
            }
        }
    }

    public async Task<bool> ReplayPhotosAsync(FieldRecordEntry entry, CancellationToken cancellationToken = default)
    {
        if (entry.OrdinaryReplayScope is not { } scope || !CanReplay(entry))
        {
            return false;
        }

        var request = new OrdinaryReplayRequest(scope.Principal, scope.NativeOrigin, () => CanReplay(entry));
        using var sync = syncFactory(request);
        return await OrdinaryPhotoReplay.ReplayAsync(entry, sync, scope.Target,
            CaptureFiles.MediaDirectory, book.SaveAsync, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ScopedLayerDownload> OpenDownloadAsync(OrdinaryReplayScope scope, CancellationToken ct = default)
    {
        EnsurePullScope(scope);
        var download = await (await downloadStore()).OpenDownloadAsync(scope, ct);
        EnsurePullScope(scope);
        return download;
    }

    private void EnsurePullScope(OrdinaryReplayScope scope)
    {
        if (!MatchesPullScope(scope))
            throw new InvalidOperationException(BlockedMessage);
    }

    public async Task<FeatureQueryResult> PullAsync(OrdinaryReplayScope scope, CancellationToken ct)
    {
        try
        {
            var download = await OpenDownloadAsync(scope, ct);
            var request = new OrdinaryReplayRequest(scope.Principal, scope.NativeOrigin, () => MatchesPullScope(scope));
            using var sync = syncFactory(request);
            var result = await download.PullAsync((offset, token) =>
                FetchDownloadPageAsync(sync, scope, download.Selection, offset, 1000, token), ct);
            EnsurePullScope(scope);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return FeatureQueryResult.Fail(ex.Message);
        }
    }

    public async Task<InboxPage> PullInboxPageAsync(OrdinaryReplayScope scope, ScopedLayerDownload download,
        int offset, int pageSize, CancellationToken ct)
    {
        EnsurePullScope(scope);
        if (!download.MatchesScope(scope))
            throw new InvalidOperationException(BlockedMessage);
        var request = new OrdinaryReplayRequest(scope.Principal, scope.NativeOrigin, () => MatchesPullScope(scope));
        using var sync = syncFactory(request);
        return await download.FetchPageAsync(offset, (start, token) =>
            FetchDownloadPageAsync(sync, scope, download.Selection, start, pageSize, token), ct);
    }

    private async Task<InboxPage> FetchDownloadPageAsync(GeoServicesFeatureSync sync, OrdinaryReplayScope scope,
        LayerSyncScope selection, int offset, int pageSize, CancellationToken ct)
    {
        EnsurePullScope(scope);
        var page = await sync.QueryDownloadPageAsync(scope.Target, offset, pageSize, selection, ct);
        EnsurePullScope(scope);
        return page;
    }

    public async Task<InboxPage> PullPageAsync(OrdinaryReplayScope scope, int offset, int pageSize, CancellationToken ct)
    {
        var request = new OrdinaryReplayRequest(scope.Principal, scope.NativeOrigin, () => MatchesPullScope(scope));
        using var sync = syncFactory(request);
        var page = await sync.QueryPageAsync(scope.Target, offset, pageSize, "1=1", ct);
        return MatchesPullScope(scope) ? page : throw new InvalidOperationException(BlockedMessage);
    }
}
