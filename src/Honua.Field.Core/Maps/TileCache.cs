// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Honua.Field.Core.Field.Geometry;
using Honua.Sdk.Field.Records;
using Honua.Sdk.Geometry;

namespace Honua.Field.Core.Maps;

/// <summary>
/// A pure, device-free on-disk cache for XYZ slippy-map raster tiles, so a
/// viewed or pre-downloaded area keeps working fully offline. Tiles are stored under a cache root as
/// <c>{root}/{z}/{x}/{y}.png</c>, giving a deterministic key per
/// <c>(z, x, y)</c>. All filesystem-key and tile-enumeration logic lives here
/// (built on <see cref="WebMercator"/>) so it can be unit-tested without a
/// device or a map control; the app layer only wires fetch/decode on top.
/// </summary>
public sealed class TileCache
{
    /// <summary>The file extension used for cached tile images.</summary>
    public const string TileExtension = ".png";

    private readonly string _root;

    /// <summary>Creates a cache rooted at <paramref name="cacheRoot"/>.</summary>
    /// <param name="cacheRoot">
    /// The directory under which tiles are stored. Typically the app data
    /// directory's <c>tiles</c> folder; passed in by the app so Core stays free
    /// of platform (MAUI) types.
    /// </param>
    /// <exception cref="ArgumentException">If the root is null or whitespace.</exception>
    public TileCache(string cacheRoot)
    {
        if (string.IsNullOrWhiteSpace(cacheRoot))
        {
            throw new ArgumentException("Cache root must be a non-empty path.", nameof(cacheRoot));
        }

        _root = cacheRoot;
    }

    /// <summary>The cache root directory.</summary>
    public string Root => _root;

    /// <summary>
    /// The deterministic on-disk path for a tile, whether or not it exists.
    /// </summary>
    /// <param name="zoom">Tile zoom level.</param>
    /// <param name="x">Tile column.</param>
    /// <param name="y">Tile row.</param>
    /// <returns>The absolute-style path <c>{root}/{z}/{x}/{y}.png</c>.</returns>
    public string PathFor(int zoom, int x, int y) =>
        Path.Combine(
            _root,
            zoom.ToString(CultureInfo.InvariantCulture),
            x.ToString(CultureInfo.InvariantCulture),
            y.ToString(CultureInfo.InvariantCulture) + TileExtension);

    /// <summary>Whether a tile is present on disk.</summary>
    /// <param name="zoom">Tile zoom level.</param>
    /// <param name="x">Tile column.</param>
    /// <param name="y">Tile row.</param>
    /// <returns><see langword="true"/> if the tile file exists.</returns>
    public bool Contains(int zoom, int x, int y) => File.Exists(PathFor(zoom, x, y));

    /// <summary>
    /// Returns the cached tile path if it exists, otherwise <see langword="false"/>.
    /// </summary>
    /// <param name="zoom">Tile zoom level.</param>
    /// <param name="x">Tile column.</param>
    /// <param name="y">Tile row.</param>
    /// <param name="path">The cached path when present.</param>
    /// <returns><see langword="true"/> if the tile is cached.</returns>
    public bool TryGetPath(int zoom, int x, int y, out string path)
    {
        path = PathFor(zoom, x, y);
        return File.Exists(path);
    }

    /// <summary>Writes a tile's encoded bytes to disk, creating directories as needed.</summary>
    /// <param name="zoom">Tile zoom level.</param>
    /// <param name="x">Tile column.</param>
    /// <param name="y">Tile row.</param>
    /// <param name="bytes">The encoded (PNG) tile image bytes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task SaveAsync(int zoom, int x, int y, byte[] bytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);

        var path = PathFor(zoom, x, y);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Write to a temp file then move, so a crash mid-write never leaves a
        // truncated tile that would later decode to garbage offline.
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    /// <summary>
    /// Enumerates the <c>(z, x, y)</c> tiles covering a viewport centred on
    /// <paramref name="center"/> at <paramref name="zoom"/>, matching the tile
    /// grid that <see cref="WebMercator"/> draws. Out-of-range tiles (above the
    /// poles / off the world edge) are clamped out.
    /// </summary>
    /// <param name="center">The geographic point at the viewport centre.</param>
    /// <param name="zoom">Integer tile zoom level.</param>
    /// <param name="widthPx">Viewport width in pixels.</param>
    /// <param name="heightPx">Viewport height in pixels.</param>
    /// <returns>The distinct tiles the viewport touches.</returns>
    public static IReadOnlyList<TileCoordinate> TilesNeededForViewport(
        FieldGeoPoint center, int zoom, double widthPx, double heightPx)
    {
        ArgumentNullException.ThrowIfNull(center);
        if (zoom is < 0 or > 30)
        {
            throw new ArgumentOutOfRangeException(nameof(zoom), zoom, "Zoom must be between 0 and 30.");
        }

        if (!double.IsFinite(widthPx) || widthPx < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(widthPx), widthPx, "Viewport width must be finite and non-negative.");
        }

        if (!double.IsFinite(heightPx) || heightPx < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(heightPx), heightPx, "Viewport height must be finite and non-negative.");
        }

        const int tile = WebMercator.TileSize;
        var max = (1 << zoom) - 1;

        var (cx, cy) = WebMercator.ToWorldPixel(center, zoom);
        var originX = cx - widthPx / 2.0;
        var originY = cy - heightPx / 2.0;

        var firstCol = (int)Math.Floor(originX / tile);
        var firstRow = (int)Math.Floor(originY / tile);
        var lastCol = (int)Math.Floor((originX + widthPx) / tile);
        var lastRow = (int)Math.Floor((originY + heightPx) / tile);

        var tiles = new List<TileCoordinate>();
        for (var ty = firstRow; ty <= lastRow; ty++)
        {
            if (ty < 0 || ty > max)
            {
                continue;
            }

            for (var tx = firstCol; tx <= lastCol; tx++)
            {
                if (tx < 0 || tx > max)
                {
                    continue;
                }

                tiles.Add(new TileCoordinate(zoom, tx, ty));
            }
        }

        return tiles;
    }

    /// <summary>
    /// Enumerates the <c>(z, x, y)</c> tiles covering a geographic bounding box
    /// across an inclusive zoom range, for prefetching an offline area.
    /// </summary>
    /// <param name="bbox">The geographic area to cover.</param>
    /// <param name="minZoom">The lowest (coarsest) zoom, inclusive.</param>
    /// <param name="maxZoom">The highest (most detailed) zoom, inclusive.</param>
    /// <returns>Every tile the area touches across the zoom range.</returns>
    public static IReadOnlyList<TileCoordinate> TilesForArea(GeographicBoundingBox bbox, int minZoom, int maxZoom)
        => TilesForArea(bbox, minZoom, maxZoom, limit: int.MaxValue);

    internal static IReadOnlyList<TileCoordinate> TilesForArea(
        GeographicBoundingBox bbox, int minZoom, int maxZoom, int limit)
    {
        ArgumentNullException.ThrowIfNull(bbox);
        if (minZoom is < 0 or > 30)
        {
            throw new ArgumentOutOfRangeException(nameof(minZoom), minZoom, "Zoom must be between 0 and 30.");
        }

        if (maxZoom < minZoom || maxZoom > 30)
        {
            throw new ArgumentOutOfRangeException(nameof(maxZoom), maxZoom, "maxZoom must be between minZoom and 30.");
        }

        var tiles = new List<TileCoordinate>();
        for (var z = minZoom; z <= maxZoom; z++)
        {
            var max = (1 << z) - 1;

            // ToTile already clamps to the valid tile grid; north/west give the
            // min indices, south/east the max (y grows southward in XYZ).
            var (westX, minY) = WebMercator.ToTile(new FieldGeoPoint(bbox.MaxLatitude, bbox.MinLongitude), z);
            var (eastX, maxY) = WebMercator.ToTile(new FieldGeoPoint(bbox.MinLatitude, bbox.MaxLongitude), z);

            if (minY > maxY)
            {
                (minY, maxY) = (maxY, minY);
            }

            var startY = Math.Max(0, minY);
            var endY = Math.Min(max, maxY);

            if (bbox.CrossesAntimeridian && westX > eastX)
            {
                if (!AddRange(tiles, z, Math.Max(0, westX), max, startY, endY, limit)
                    || !AddRange(tiles, z, 0, Math.Min(max, eastX), startY, endY, limit))
                {
                    return tiles;
                }

                continue;
            }

            if (bbox.CrossesAntimeridian)
            {
                // At very low zoom (e.g., z=0), both edges fall into the same tile range.
                westX = 0;
                eastX = max;
            }
            else if (westX > eastX)
            {
                (westX, eastX) = (eastX, westX);
            }

            if (!AddRange(tiles, z, Math.Max(0, westX), Math.Min(max, eastX), startY, endY, limit))
            {
                return tiles;
            }
        }

        return tiles;
    }

    private static bool AddRange(
        List<TileCoordinate> tiles, int zoom, int startX, int endX, int startY, int endY, int limit)
    {
        for (var x = startX; x <= endX; x++)
        {
            for (var y = startY; y <= endY; y++)
            {
                if (tiles.Count >= limit)
                {
                    return false;
                }

                tiles.Add(new TileCoordinate(zoom, x, y));
            }
        }

        return true;
    }
}
