// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Maps;
using Honua.Field.Core.Tests.Imaging;
using SkiaSharp;

namespace Honua.Field.Core.Tests.Maps;

public sealed class RasterTileValidatorTests
{
    [Theory]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public void AcceptsCompleteEncodedTilesAndRejectsDamagedCopies(SKEncodedImageFormat format)
    {
        var valid = SyntheticImage.TwoTone(256, 256, format);
        var validator = new RasterTileValidator();

        Assert.True(validator.Accept(valid));
        Assert.True(validator.Accept(valid.ToArray()));
        Assert.False(validator.Accept(valid[..(valid.Length / 2)]));
        Assert.False(validator.Accept([0, 1, 2, 3]));
        Assert.False(validator.Accept([]));
    }

    [Fact]
    public void RejectsOversizedSourceEvenWhenAPreviewWouldFit()
    {
        var tile = SyntheticImage.TwoTone(2049, 8, SKEncodedImageFormat.Jpeg);
        Assert.False(new RasterTileValidator().Accept(tile));
    }

    [Theory]
    [InlineData("progressive.jpg")]
    [InlineData("partial-frame.webp")]
    public async Task DamagedCachedTilesFallBackToValidLegacyFiles(string fixture)
    {
        var valid = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "RasterTiles", fixture));
        var damaged = valid.ToArray();
        if (fixture.EndsWith(".jpg", StringComparison.Ordinal))
        {
            // Remove the final scan (earlier progressive scans remain decodable).
            Array.Resize(ref damaged, damaged.AsSpan().LastIndexOf(new byte[] { 0xff, 0xda }));
        }
        else
        {
            // Keep the WebP container and the small frame's header intact while
            // corrupting its compressed pixels. A 1x1 preview rounds this frame away.
            var payload = damaged.AsSpan().IndexOf("VP8L"u8) + 8;
            damaged.AsSpan(payload + 5, 10).Fill(0xff);
        }

        var root = Directory.CreateTempSubdirectory("field-damaged-raster-");
        try
        {
            var validator = new RasterTileValidator();
            Assert.True(validator.Accept(valid));
            Assert.False(validator.Accept(damaged));
            var cache = new BasemapTileCache(root.FullName, OsmTileUrl.Template);
            var tile = new TileCoordinate(2, 1, 1);
            var legacy = new TileCache(root.FullName);
            await legacy.SaveAsync(tile.Zoom, tile.X, tile.Y, valid);
            Assert.True(await cache.TryWriteAsync(tile, damaged));
            Assert.True(await cache.TryReadAsync(tile, validator.Accept));
            File.Delete(legacy.PathFor(tile.Zoom, tile.X, tile.Y));
            Assert.True(await cache.TryReadAsync(tile, bytes => bytes.SequenceEqual(valid)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
