// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Records;
using NetTopologySuite.Geometries;

namespace Honua.Field.Core.Sync;

/// <summary>An offline feature from the remote layer, independent of drafts and queued edits.</summary>
public sealed record DownloadedFeature(long ObjectId, string Attributes, double? Latitude, double? Longitude, byte[]? GeometryWkb);

/// <summary>One account and layer's selection, server snapshot and resumable cursor.</summary>
public sealed class ScopedLayerDownload : IInboxPullProgressStore
{
    private readonly SqliteSelectiveSyncStore _store;
    private string _revision;
    private InboxPullCursor _cursor;
    private (LayerSyncScope Selection, string Revision, int Offset, InboxPage Page)? _pending;

    internal ScopedLayerDownload(SqliteSelectiveSyncStore store, LayerSyncScope selection, string revision, InboxPullCursor cursor)
    {
        _store = store;
        Selection = selection;
        _revision = revision;
        _cursor = cursor;
    }

    public LayerSyncScope Selection { get; private set; }

    public bool MatchesScope(OrdinaryReplayScope scope) => scope.StorageKey() == Selection.LayerKey;

    public async Task SaveSelectionAsync(bool enabled, SyncAreaBounds? area, CancellationToken ct = default)
    {
        if (area is not null && !(area.MinLatitude >= -90 && area.MaxLatitude <= 90
            && area.MinLongitude >= -180 && area.MaxLongitude <= 180 && area.MinLatitude <= area.MaxLatitude
            && area.MinLongitude <= area.MaxLongitude))
            throw new ArgumentException("Enter an ordered WGS84 area within the latitude and longitude limits.");

        var next = Selection with { Enabled = enabled, Areas = area is null ? [] : [area] };
        if (next.Enabled == Selection.Enabled && next.Areas.SequenceEqual(Selection.Areas))
            return;
        _revision = await _store.WriteDownloadAsync(next, _revision, [], InboxPullCursor.Start, replace: true, saveSelection: true, ct);
        Selection = next;
        _cursor = InboxPullCursor.Start;
        _pending = null;
    }

    public Task<IReadOnlyList<DownloadedFeature>> ReadFeaturesAsync(long? afterObjectId = null, int limit = 50, CancellationToken ct = default) =>
        _store.ReadFeaturesAsync(Selection.LayerKey, afterObjectId, limit, ct);

    public async Task<FeatureQueryResult> PullAsync(Func<int, CancellationToken, Task<InboxPage>> fetch, CancellationToken ct)
    {
        var selection = Selection;
        var revision = _revision;
        var offset = 0;
        var byObjectId = new Dictionary<long, PulledRecord>();
        for (var index = 0; index < 10_000; index++)
        {
            var page = await FetchAsync(selection, offset, fetch, ct);
            foreach (var feature in page.Records)
                byObjectId[feature.ObjectId] = feature;
            if (!page.HasMore)
            {
                var features = byObjectId.Values.ToArray();
                _revision = await _store.WriteDownloadAsync(selection, revision, features, InboxPullCursor.Start, true, false, ct);
                _cursor = InboxPullCursor.Start;
                return new FeatureQueryResult(true, features, null);
            }
            offset = page.NextOffset;
        }
        return FeatureQueryResult.Fail("The server did not stop paging after 10000 pages.");
    }

    public async Task<InboxPage> FetchPageAsync(int offset, Func<int, CancellationToken, Task<InboxPage>> fetch, CancellationToken ct)
    {
        var selection = Selection;
        var revision = _revision;
        var page = await FetchAsync(selection, offset, fetch, ct);
        _pending = (selection, revision, offset, page);
        return page;
    }

    private static async Task<InboxPage> FetchAsync(LayerSyncScope selection, int offset, Func<int, CancellationToken, Task<InboxPage>> fetch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!selection.Enabled)
            return new InboxPage([], false, offset);
        var page = await fetch(offset, ct);
        if (page.HasMore && page.NextOffset <= offset)
            throw new InvalidOperationException("The server did not advance the download cursor.");
        // Test the precise areas too. The server envelope can cover gaps between areas.
        var otherRules = new SelectiveSyncFilter(new SelectiveSyncPlan([selection with { Areas = [] }]), selection.LayerKey);
        var records = page.Records.Where(row => otherRules.IncludesPulled(row) && InArea(row, selection))
            .DistinctBy(row => row.ObjectId).ToArray();
        return page with { Records = records };
    }

    private static bool InArea(PulledRecord row, LayerSyncScope selection) => selection.Areas.Count == 0 || selection.Areas.Any(area =>
        row.Wgs84Geometry is { } geometry
            ? geometry.Intersects(geometry.Factory.ToGeometry(new Envelope(area.MinLongitude, area.MaxLongitude, area.MinLatitude, area.MaxLatitude)))
            : row.Record.Location is { } point && area.Contains(point));

    public Task<InboxPullCursor> LoadCursorAsync(CancellationToken ct = default) => Task.FromResult(_cursor);

    public async Task SaveProgressAsync(InboxPullCursor cursor, IReadOnlyList<PullClassification> page, CancellationToken ct = default)
    {
        if (_pending is not { } pending || (pending.Page.HasMore ? pending.Page.NextOffset : pending.Offset) != cursor.NextOffset)
            throw new InvalidOperationException("Fetch the download page before saving progress.");
        _revision = await _store.WriteDownloadAsync(pending.Selection, pending.Revision, pending.Page.Records, cursor, pending.Offset == 0, false, ct);
        _cursor = cursor;
        _pending = null;
    }
}
