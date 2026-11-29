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

        var cache = new BasemapTileCache(_root.FullName, AlternateTemplate);
        Assert.True(await cache.TryReadAsync(new TileCoordinate(2, 1, 2), IsImage));
        Assert.False(await cache.TryReadAsync(new TileCoordinate(2, 2, 1), IsImage));
        Assert.False(await cache.TryWriteAsync(new TileCoordinate(2, 3, 3), DownloadedImage));
    }

    private static bool IsImage(byte[] bytes) =>
        bytes.SequenceEqual(LegacyImage) || bytes.SequenceEqual(DownloadedImage);

    public void Dispose() => _root.Delete(recursive: true);
}
