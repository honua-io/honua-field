// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Maps;

namespace Honua.Field.Core.Tests.Maps;

public sealed class BasemapTileCacheTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("field-basemap-");
    private static readonly byte[] LegacyImage = [1, 2, 3];
    private static readonly byte[] DownloadedImage = [4, 5, 6];
    private const string AlternateTemplate = "https://tiles.example.net/{0}/{1}/{2}.png";

    [Fact]
    public async Task UpgradeRetainsCoverageAndPromotesLegacyTilesAcrossReopen()
    {
        var legacy = new TileCache(_root.FullName);
        var migratedTile = new TileCoordinate(2, 2, 1);
        var downloadedTile = new TileCoordinate(2, 1, 1);
        var absentTile = new TileCoordinate(2, 1, 2);
        await legacy.SaveAsync(migratedTile.Zoom, migratedTile.X, migratedTile.Y, LegacyImage);
        var plan = new OfflineAreaPlan([migratedTile, downloadedTile, absentTile], maxTiles: 3);
        var before = await OfflineAreaDownload.RunAsync(plan, (tile, cancellationToken) =>
            ValueTask.FromResult(legacy.TryGetPath(tile.Zoom, tile.X, tile.Y, out _)));

        var cache = new BasemapTileCache(_root.FullName, OsmTileUrl.Template);
        var upgraded = await OfflineAreaDownload.RunAsync(plan,
            async (tile, ct) => await cache.TryReadAsync(tile, IsImage, ct));
        Assert.Equal(1, before.Cached);
        Assert.Equal(before, upgraded);
        Assert.True(await cache.TryWriteAsync(downloadedTile, DownloadedImage));
        Assert.False(await cache.TryReadAsync(absentTile, IsImage));
        Assert.Equal(LegacyImage, await File.ReadAllBytesAsync(
            legacy.PathFor(migratedTile.Zoom, migratedTile.X, migratedTile.Y)));

        // Removing the legacy fixture now distinguishes a persistent import from fallback.
        File.Delete(legacy.PathFor(migratedTile.Zoom, migratedTile.X, migratedTile.Y));
        var reopened = new BasemapTileCache(_root.FullName, OsmTileUrl.Template);
        Assert.True(await reopened.TryReadAsync(migratedTile, bytes => bytes.SequenceEqual(LegacyImage)));
        Assert.True(await reopened.TryReadAsync(downloadedTile, bytes => bytes.SequenceEqual(DownloadedImage)));
        Assert.False(await reopened.TryReadAsync(absentTile, IsImage));

        var alternate = new BasemapTileCache(_root.FullName, AlternateTemplate);
        Assert.False(await alternate.TryReadAsync(migratedTile, IsImage));
        Assert.False(await alternate.TryReadAsync(downloadedTile, IsImage));
    }

    [Fact]
    public async Task LegacyCoverageRemainsReadableWhenTheDatabaseCannotOpen()
    {
        Directory.CreateDirectory(Path.Combine(_root.FullName, "basemap.sqlite"));
        var legacy = new TileCache(OsmTileUrl.CacheDirectory(_root.FullName, AlternateTemplate));
        await legacy.SaveAsync(2, 1, 2, LegacyImage);
        await legacy.SaveAsync(2, 2, 1, [9]);

        using var cache = new BasemapTileCache(_root.FullName, AlternateTemplate);
        Assert.True(await cache.TryReadAsync(new TileCoordinate(2, 1, 2), IsImage));
        Assert.False(await cache.TryReadAsync(new TileCoordinate(2, 2, 1), IsImage));
        Assert.False(await cache.TryWriteAsync(new TileCoordinate(2, 3, 3), DownloadedImage));
    }

    [Fact]
    public async Task Enforces_max_entries_with_lru_promotion_on_read()
    {
        var t1 = new TileCoordinate(4, 1, 1);
        var t2 = new TileCoordinate(4, 1, 2);
        var t3 = new TileCoordinate(4, 1, 3);

        using var cache = new BasemapTileCache(_root.FullName, OsmTileUrl.Template, maxBytes: 1024, maxEntries: 2);
        Assert.True(await cache.TryWriteAsync(t1, DownloadedImage));
        Assert.True(await cache.TryWriteAsync(t2, DownloadedImage));

        // Reading t1 promotes it ahead of t2 in LRU order.
        Assert.True(await cache.TryReadAsync(t1, IsImage));

        // Writing t3 must evict t2 (least recently used), retaining t1 and t3.
        Assert.True(await cache.TryWriteAsync(t3, DownloadedImage));

        Assert.True(await cache.TryReadAsync(t1, IsImage));
        Assert.False(await cache.TryReadAsync(t2, IsImage));
        Assert.True(await cache.TryReadAsync(t3, IsImage));

        // Eviction persists across reopen.
        using var reopened = new BasemapTileCache(_root.FullName, OsmTileUrl.Template, maxBytes: 1024, maxEntries: 2);
        Assert.True(await reopened.TryReadAsync(t1, IsImage));
        Assert.False(await reopened.TryReadAsync(t2, IsImage));
        Assert.True(await reopened.TryReadAsync(t3, IsImage));
    }

    [Fact]
    public async Task Read_lru_promotion_persists_across_dispose_and_reopen_before_subsequent_eviction()
    {
        var t1 = new TileCoordinate(4, 2, 1);
        var t2 = new TileCoordinate(4, 2, 2);
        var t3 = new TileCoordinate(4, 2, 3);

        using (var cache = new BasemapTileCache(_root.FullName, OsmTileUrl.Template, maxBytes: 1024, maxEntries: 2))
        {
            Assert.True(await cache.TryWriteAsync(t1, DownloadedImage));
            Assert.True(await cache.TryWriteAsync(t2, DownloadedImage));

            // Read t1 without any subsequent write; Dispose must flush the deferred LRU touch.
            Assert.True(await cache.TryReadAsync(t1, IsImage));
        }

        using var reopened = new BasemapTileCache(_root.FullName, OsmTileUrl.Template, maxBytes: 1024, maxEntries: 2);
        // Writing t3 on the reopened cache must evict t2 (not t1).
        Assert.True(await reopened.TryWriteAsync(t3, DownloadedImage));

        Assert.True(await reopened.TryReadAsync(t1, IsImage));
        Assert.False(await reopened.TryReadAsync(t2, IsImage));
        Assert.True(await reopened.TryReadAsync(t3, IsImage));
    }

    [Fact]
    public async Task Concurrent_reads_do_not_fail_and_preserve_lru_ordering()
    {
        var tiles = Enumerable.Range(0, 12).Select(x => new TileCoordinate(7, x, 1)).ToArray();
        using var cache = new BasemapTileCache(_root.FullName, OsmTileUrl.Template, maxBytes: 4096, maxEntries: 12);
        foreach (var tile in tiles)
        {
            Assert.True(await cache.TryWriteAsync(tile, DownloadedImage));
        }

        // Hammer concurrent reads on tiles[0..10], leaving tiles[11] untouched, then read tiles[0] last.
        var readTasks = tiles.Take(11)
            .SelectMany(tile => Enumerable.Range(0, 4).Select(_ => cache.TryReadAsync(tile, IsImage)))
            .ToArray();
        var results = await Task.WhenAll(readTasks);
        Assert.All(results, Assert.True);

        // Touch tiles[11] and then re-touch tiles[1..11] so tiles[0] is strictly least recently used.
        Assert.True(await cache.TryReadAsync(tiles[0], IsImage));
        for (var i = 1; i < tiles.Length; i++)
        {
            Assert.True(await cache.TryReadAsync(tiles[i], IsImage));
        }

        var extra = new TileCoordinate(7, 99, 1);
        Assert.True(await cache.TryWriteAsync(extra, DownloadedImage));

        Assert.False(await cache.TryReadAsync(tiles[0], IsImage));
        for (var i = 1; i < tiles.Length; i++)
        {
            Assert.True(await cache.TryReadAsync(tiles[i], IsImage));
        }

        Assert.True(await cache.TryReadAsync(extra, IsImage));
    }

    [Fact]
    public async Task Enforces_max_bytes_and_rejects_oversized_or_empty_tiles()
    {
        var tileA = new TileCoordinate(5, 0, 0);
        var tileB = new TileCoordinate(5, 0, 1);
        var tileC = new TileCoordinate(5, 0, 2);
        var payload40 = new byte[40];
        var payload60 = new byte[60];
        Array.Fill(payload40, (byte)7);
        Array.Fill(payload60, (byte)8);

        using var cache = new BasemapTileCache(_root.FullName, OsmTileUrl.Template, maxBytes: 100, maxEntries: 10);

        Assert.False(await cache.TryWriteAsync(tileA, []));
        Assert.False(await cache.TryWriteAsync(tileA, new byte[101]));

        Assert.True(await cache.TryWriteAsync(tileA, payload40));
        Assert.True(await cache.TryWriteAsync(tileB, payload40));
        // 40 + 40 + 60 = 140 > 100 -> must evict tileA (leaving 40 + 60 = 100).
        Assert.True(await cache.TryWriteAsync(tileC, payload60));

        Assert.False(await cache.TryReadAsync(tileA, _ => true));
        Assert.True(await cache.TryReadAsync(tileB, bytes => bytes.SequenceEqual(payload40)));
        Assert.True(await cache.TryReadAsync(tileC, bytes => bytes.SequenceEqual(payload60)));
    }

    [Fact]
    public async Task Protected_offline_area_evicts_unrelated_tiles_and_reports_incomplete_when_plan_exceeds_budget()
    {
        var unrelated = new TileCoordinate(6, 0, 0);
        var planTile1 = new TileCoordinate(6, 1, 0);
        var planTile2 = new TileCoordinate(6, 1, 1);
        var planTile3 = new TileCoordinate(6, 1, 2);
        var payload40 = new byte[40];
        Array.Fill(payload40, (byte)5);

        // Budget holds 2 tiles (80 bytes).
        using var cache = new BasemapTileCache(_root.FullName, OsmTileUrl.Template, maxBytes: 80, maxEntries: 10);
        Assert.True(await cache.TryWriteAsync(unrelated, payload40));

        var plan = new OfflineAreaPlan([planTile1, planTile2, planTile3], maxTiles: 10);
        var protectedTiles = new HashSet<TileCoordinate>(plan.Tiles);

        var download = await OfflineAreaDownload.RunAsync(
            plan,
            async (tile, ct) => await cache.TryWriteAsync(tile, payload40, protectedTiles, ct));

        // Unrelated tile is evicted to make room, but the 3rd tile cannot evict earlier tiles of the
        // same plan — so the download accurately reports incomplete (IsReady == false) rather than
        // claiming ready while missing tiles.
        Assert.False(download.IsReady);
        Assert.Equal(2, download.Cached);
        Assert.False(await cache.TryReadAsync(unrelated, _ => true));

        var remainingInPlan = 0;
        foreach (var tile in plan.Tiles)
        {
            if (await cache.TryReadAsync(tile, bytes => bytes.SequenceEqual(payload40)))
            {
                remainingInPlan++;
            }
        }

        Assert.Equal(2, remainingInPlan);
    }

    [Fact]
    public async Task ReadBoundedResponseAsync_caps_content_length_and_streaming_responses()
    {
        using var withinLimit = new ByteArrayContent(new byte[64]);
        var ok = await BasemapTileCache.ReadBoundedResponseAsync(withinLimit, maxBytes: 64);
        Assert.NotNull(ok);
        Assert.Equal(64, ok!.Length);

        using var tooLongHeader = new ByteArrayContent(new byte[65]);
        Assert.Null(await BasemapTileCache.ReadBoundedResponseAsync(tooLongHeader, maxBytes: 64));

        using var chunkedOverLimit = new StreamContent(new UnboundedLengthStream(new byte[128]));
        Assert.Null(await BasemapTileCache.ReadBoundedResponseAsync(chunkedOverLimit, maxBytes: 64));
    }

    private sealed class UnboundedLengthStream(byte[] data) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = data.Length - _offset;
            if (remaining <= 0)
            {
                return 0;
            }

            var take = Math.Min(count, Math.Min(remaining, 16));
            Array.Copy(data, _offset, buffer, offset, take);
            _offset += take;
            return take;
        }
    }

    private static bool IsImage(byte[] bytes) =>
        bytes.SequenceEqual(LegacyImage) || bytes.SequenceEqual(DownloadedImage);

    public void Dispose() => _root.Delete(recursive: true);
}
