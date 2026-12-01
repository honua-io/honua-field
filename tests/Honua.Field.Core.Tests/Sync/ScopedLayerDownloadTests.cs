// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Field.Core.Tests.TestData;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;
using NetTopologySuite.Geometries;

namespace Honua.Field.Core.Tests.Sync;

public sealed class ScopedLayerDownloadTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    private readonly OrdinaryReplayScope _alice = new(new GeoServicesTarget("https://one.test", "survey", 4), "account:alice");
    private static readonly SyncAreaBounds Area = new(10, 20, 11, 21);
    private SqliteSelectiveSyncStore Store() => new(_path);
    public void Dispose() => File.Delete(_path);

    private static PulledRecord Feature(long id, double? lat = null, double? lon = null)
    {
        var record = new FieldRecord
        {
            RecordId = id.ToString(), FormId = "sites",
            Location = lat.HasValue && lon.HasValue ? new FieldGeoPoint(lat.Value, lon.Value) : null,
        };
        record.Values["name"] = $"Site {id}";
        return new PulledRecord(id, record);
    }

    private static Task<InboxPage> Final(params PulledRecord[] rows) => Task.FromResult(new InboxPage(rows, false, 0));

    [Fact]
    public async Task Fresh_install_downloads_everything_and_scoped_refresh_keeps_boundary_and_crossing_geometry()
    {
        var download = await Store().OpenDownloadAsync(_alice);
        var rows = new[] { Feature(1, 10, 20), Feature(2, 11, 21), Feature(3, 12, 21), Feature(4),
            Feature(5) with { Wgs84Geometry = new LineString([new(19, 10.5), new(22, 10.5)]) } };
        Assert.Equal(5, (await download.PullAsync((_, _) => Final(rows), default)).Records.Count);

        var outbox = new SqliteRecordStore(_path);
        var pending = new FieldRecordEntry(FieldRecords.Create("3", status: RecordStatus.Submitted));
        pending.MarkPending();
        await outbox.SaveAsync(pending);

        await download.SaveSelectionAsync(true, Area);
        Assert.Empty(await download.ReadFeaturesAsync());
        download = await Store().OpenDownloadAsync(_alice);
        Assert.Equal(Area, Assert.Single(download.Selection.Areas));
        await download.PullAsync((_, _) => Final(rows), default);

        var offline = await (await Store().OpenDownloadAsync(_alice)).ReadFeaturesAsync();
        Assert.Equal(new long[] { 1, 2, 5 }, offline.Select(row => row.ObjectId));
        Assert.Contains("Site 1", offline[0].Attributes);
        Assert.Equal(20, offline[0].Longitude);
        Assert.NotEmpty(offline[2].GeometryWkb!);
        Assert.Equal(5, Assert.Single(await download.ReadFeaturesAsync(2, 1)).ObjectId);
        Assert.Equal(RecordSyncState.Pending, Assert.Single(await outbox.LoadAllAsync()).SyncState);
    }

    [Fact]
    public async Task Disabled_is_persistent_and_distinct_from_unconfigured_account_deployment_service_or_layer()
    {
        var download = await Store().OpenDownloadAsync(_alice);
        await download.SaveSelectionAsync(false, null);
        var disabled = await Store().OpenDownloadAsync(_alice);
        Assert.False(disabled.Selection.Enabled);
        Assert.Empty((await disabled.PullAsync((_, _) => throw new Exception("Disabled full pull hit server"), default)).Records);
        Assert.Empty((await disabled.FetchPageAsync(0, (_, _) => throw new Exception("Disabled paged pull hit server"), default)).Records);

        foreach (var scope in new[] {
            _alice with { Principal = "account:bob" },
            _alice with { Target = _alice.Target with { BaseUrl = "https://two.test" } },
            _alice with { NativeBaseUrl = "https://native.test" },
            _alice with { Target = _alice.Target with { ServiceId = "other" } },
            _alice with { Target = _alice.Target with { LayerId = 5 } },
        })
        {
            var other = await Store().OpenDownloadAsync(scope);
            Assert.True(other.Selection.Enabled);
            Assert.True(other.MatchesScope(scope));
            Assert.False(other.MatchesScope(_alice));
            Assert.Empty(await other.ReadFeaturesAsync());
            await other.PullAsync((_, _) => Final(Feature(77)), default);
            Assert.Equal(77, Assert.Single(await other.ReadFeaturesAsync()).ObjectId);
        }
        Assert.Empty(await disabled.ReadFeaturesAsync());
    }

    [Fact]
    public async Task Paged_pull_checkpoints_empty_filtered_page_and_matching_rows_then_resumes_after_restart()
    {
        var download = await Store().OpenDownloadAsync(_alice);
        await download.SaveSelectionAsync(true, Area);
        var form = new FormDefinition { FormId = "sites", Name = "Sites" };
        var local = new Dictionary<long, FieldRecord>();
        var first = await new PagedInboxPull(download).PullAllAsync(form, local,
            (offset, ct) => download.FetchPageAsync(offset, (start, _) => start switch
            {
                0 => Task.FromResult(new InboxPage([Feature(30, 12, 22)], true, 1)),
                1 => Task.FromResult(new InboxPage([Feature(31, 10, 20)], true, 2)),
                _ => throw new IOException("lost connection"),
            }, ct));
        Assert.True(first.Faulted);
        Assert.Equal(new InboxPullCursor(2, 1, false), first.Cursor);

        var reopened = await Store().OpenDownloadAsync(_alice);
        Assert.Equal(31, Assert.Single(await reopened.ReadFeaturesAsync()).ObjectId);
        var resumed = await new PagedInboxPull(reopened).ResumeAsync(form, local, (offset, ct) =>
            reopened.FetchPageAsync(offset, (start, _) =>
            {
                Assert.Equal(2, start);
                return Final(Feature(32, 11, 21), Feature(33, 11, 22));
            }, ct));
        Assert.True(resumed.IsComplete);
        Assert.Equal(2, resumed.Cursor.PulledCount);
        Assert.Equal(new long[] { 31, 32 }, (await reopened.ReadFeaturesAsync()).Select(row => row.ObjectId));
    }

    [Fact]
    public async Task Both_pulls_display_and_cache_the_first_eligible_row_for_a_repeated_page_id()
    {
        var download = await Store().OpenDownloadAsync(_alice);
        Task<InboxPage> Fetch(int offset, CancellationToken ct) => Final(Feature(7, 10, 20), Feature(7, 11, 21));
        var full = await download.PullAsync(Fetch, default);
        Assert.Equal(10, Assert.Single(full.Records).Record.Location!.Latitude);
        Assert.Equal(10, Assert.Single(await download.ReadFeaturesAsync()).Latitude);

        var form = new FormDefinition { FormId = "sites", Name = "Sites" };
        var paged = await new PagedInboxPull(download).PullAllAsync(form, new Dictionary<long, FieldRecord>(),
            (offset, ct) => download.FetchPageAsync(offset, Fetch, ct));
        Assert.Equal(1, paged.Cursor.PulledCount);
        Assert.Equal(10, Assert.Single(paged.NewRecords).Server.Location!.Latitude);
        Assert.Equal(10, Assert.Single(await (await Store().OpenDownloadAsync(_alice)).ReadFeaturesAsync()).Latitude);
    }

    [Fact]
    public async Task Failed_and_stale_refreshes_cannot_replace_the_saved_snapshot()
    {
        var current = await Store().OpenDownloadAsync(_alice);
        await current.PullAsync((_, _) => Final(Feature(1)), default);
        await Assert.ThrowsAsync<IOException>(() => current.PullAsync((offset, _) => offset == 0
            ? Task.FromResult(new InboxPage([Feature(2)], true, 1)) : throw new IOException(), default));
        Assert.Equal(1, Assert.Single(await current.ReadFeaturesAsync()).ObjectId);

        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => current.PullAsync((_, _) =>
        {
            cancellation.Cancel();
            return Final(Feature(2));
        }, cancellation.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            current.SaveSelectionAsync(true, Area with { MinLatitude = double.NaN }));
        Assert.Equal(1, Assert.Single(await current.ReadFeaturesAsync()).ObjectId);

        var stale = await Store().OpenDownloadAsync(_alice);
        await Assert.ThrowsAsync<InvalidOperationException>(() => current.PullAsync(async (_, _) =>
        {
            await current.SaveSelectionAsync(true, Area);
            return await Final(Feature(7, 10, 20));
        }, default));
        await stale.FetchPageAsync(0, (_, _) => Final(Feature(8)), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stale.SaveProgressAsync(new InboxPullCursor(0, 1, true), []));
        Assert.Empty(await current.ReadFeaturesAsync());
        Assert.Equal(InboxPullCursor.Start, await (await Store().OpenDownloadAsync(_alice)).LoadCursorAsync());
    }
}
