// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Maps;
using Microsoft.Maui.Graphics.Platform;
using IImage = Microsoft.Maui.Graphics.IImage;

namespace Honua.Field.App.Maps;

/// <summary>Reads, verifies and downloads raster tiles backed by the Field app's persistent offline cache.</summary>
public sealed class FieldBasemapTiles : IDisposable
{
    /// <summary>Per-tile network deadline so a slow fetch releases its concurrency slot quickly.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private readonly HttpClient _http;
    private readonly HttpClient _offlineHttp;
    private readonly BasemapTileCache _disk;
    private readonly string _template;
    private readonly SemaphoreSlim _gate = new(6); // be polite to the tile server
    private volatile bool _disposed;

    /// <summary>
    /// Creates a loader with a descriptive User-Agent (required by the OSM tile
    /// policy), backed by an on-disk cache rooted at <paramref name="cacheRoot"/>.
    /// </summary>
    /// <param name="cacheRoot">
    /// The directory under which tiles are persisted, e.g.
    /// <c>Path.Combine(FileSystem.AppDataDirectory, "tiles")</c>.
    /// </param>
    /// <param name="http">
    /// The HTTP client for tile requests, from <c>IHttpClientFactory</c> (the
    /// caller owns its lifetime, so this type does not dispose it).
    /// </param>
    /// <param name="offlineHttp">The download client, configured to reject redirects.</param>
    /// <param name="template">The XYZ URL template.</param>
    /// <param name="allowOfflinePrefetch">Whether the configured provider permits offline prefetch.</param>
    public FieldBasemapTiles(string cacheRoot, HttpClient http, HttpClient offlineHttp, string template, bool allowOfflinePrefetch)
    {
        _template = template;
        SupportsOfflineDownloads = OsmTileUrl.AllowsOfflinePrefetch(template, allowOfflinePrefetch);
        _disk = new BasemapTileCache(cacheRoot, template);
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _offlineHttp = offlineHttp ?? throw new ArgumentNullException(nameof(offlineHttp));
    }

    internal Task<byte[]?> ReadVisibleTileAsync(TileCoordinate tile, CancellationToken ct) =>
        ReadVisibleTileAsync(tile, IsValidImage, ct);

    internal async Task<byte[]?> ReadVisibleTileAsync(TileCoordinate tile, Func<byte[], bool> accept, CancellationToken ct)
    {
        if (_disposed)
        {
            return null;
        }

        byte[]? cached = null;
        bool AcceptCached(byte[] bytes)
        {
            if (!accept(bytes))
            {
                return false;
            }

            cached = bytes;
            return true;
        }

        if (await _disk.TryReadAsync(tile, AcceptCached, ct).ConfigureAwait(false))
        {
            return cached;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var bytes = await DownloadAsync(_http, tile.Zoom, tile.X, tile.Y, ct).ConfigureAwait(false);
            if (bytes is null || !accept(bytes))
            {
                return null;
            }

            await _disk.TryWriteAsync(tile, bytes, ct).ConfigureAwait(false);
            return bytes;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsValidImage(byte[] bytes)
    {
        using var image = Decode(bytes);
        return image is not null;
    }

    internal static IImage? Decode(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var image = PlatformImage.FromStream(stream);
            if (image is { Width: > 0, Height: > 0 })
            {
                return image;
            }

            image?.Dispose();
        }
        catch (Exception)
        {
            // Invalid or truncated bytes must be replaced.
        }

        return null;
    }

    private async Task<byte[]?> DownloadAsync(HttpClient http, int zoom, int x, int y, CancellationToken cancellationToken = default)
    {
        var url = OsmTileUrl.For(_template, zoom, x, y);

        // Bound each fetch independently of the HttpClient default so a stalled tile
        // releases the concurrency gate promptly instead of holding it for ~100s and
        // starving the rest of the map. Linked to the caller's token so a real cancel
        // (e.g. an aborted prefetch) still propagates.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(RequestTimeout);

        using var response = await http.GetAsync(url, cts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
    }

    /// <summary>Verifies cached tiles and fetches missing tiles from an offline-capable source.</summary>
    public Task<OfflineAreaDownload> PrefetchAreaAsync(
        OfflineAreaPlan plan,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default) =>
        OfflineAreaDownload.RunAsync(plan, EnsureCachedAsync, progress, cancellationToken);

    /// <summary>Whether the active tile source allows explicit downloads.</summary>
    public bool SupportsOfflineDownloads { get; }

    private async ValueTask<bool> EnsureCachedAsync(TileCoordinate tile, CancellationToken cancellationToken)
    {
        try
        {
            if (await _disk.TryReadAsync(tile, IsValidImage, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            if (!SupportsOfflineDownloads)
            {
                return false;
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var bytes = await DownloadAsync(_offlineHttp, tile.Zoom, tile.X, tile.Y, cancellationToken).ConfigureAwait(false);
                return bytes is not null && IsValidImage(bytes)
                    && await _disk.TryWriteAsync(tile, bytes, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A failed tile remains missing. Other tiles can still be cached.
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _disposed = true;
}
