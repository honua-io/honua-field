// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Maps;

namespace Honua.Field.App.Maps;

/// <summary>Reads, verifies and downloads raster tiles backed by the Field app's persistent offline cache.</summary>
public sealed class FieldBasemapTiles : IDisposable
{
    /// <summary>Per-tile network deadline so a slow fetch releases its concurrency slot quickly.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Maximum allowed byte size for a single downloaded raster tile response.</summary>
    public const int MaxTileResponseBytes = BasemapTileCache.DefaultMaxTileResponseBytes;

    private readonly HttpClient _http;
    private readonly HttpClient _offlineHttp;
    private readonly BasemapTileCache _disk;
#if HONUA_FIELD_MAPVIEW
    private readonly Func<byte[], bool> _acceptRaster = new RasterTileValidator().Accept;
#else
    private readonly Func<byte[], bool> _acceptRaster = CompatibilityRasterTiles.CanDecode;
#endif
    private readonly string _template;
    private readonly SemaphoreSlim _gate = new(6); // be polite to the tile server
    private int _disposed;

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
        ReadVisibleTileAsync(tile, _acceptRaster, ct);

    internal async Task<byte[]?> ReadVisibleTileAsync(TileCoordinate tile, Func<byte[], bool> accept, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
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

        var acquired = false;
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            if (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }

            var bytes = await DownloadAsync(_http, tile.Zoom, tile.X, tile.Y, ct).ConfigureAwait(false);
            if (bytes is null || !accept(bytes))
            {
                return null;
            }

            await _disk.TryWriteAsync(tile, bytes, ct).ConfigureAwait(false);
            return bytes;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }
        finally
        {
            if (acquired)
            {
                ReleaseGateSafe();
            }
        }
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

        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await BasemapTileCache.ReadBoundedResponseAsync(response.Content, MaxTileResponseBytes, cts.Token).ConfigureAwait(false);
    }

    /// <summary>Verifies cached tiles and fetches missing tiles from an offline-capable source.</summary>
    public Task<OfflineAreaDownload> PrefetchAreaAsync(
        OfflineAreaPlan plan,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var protectedTiles = new HashSet<TileCoordinate>(plan.Tiles);
        return OfflineAreaDownload.RunAsync(
            plan,
            (tile, ct) => EnsureCachedAsync(tile, protectedTiles, ct),
            progress,
            cancellationToken);
    }

    /// <summary>Whether the active tile source allows explicit downloads.</summary>
    public bool SupportsOfflineDownloads { get; }

    private async ValueTask<bool> EnsureCachedAsync(
        TileCoordinate tile,
        IReadOnlySet<TileCoordinate> protectedTiles,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await _disk.TryReadAsync(tile, _acceptRaster, protectedTiles, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            if (!SupportsOfflineDownloads)
            {
                return false;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            var acquired = false;
            try
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                var bytes = await DownloadAsync(_offlineHttp, tile.Zoom, tile.X, tile.Y, cancellationToken).ConfigureAwait(false);
                return bytes is not null && _acceptRaster(bytes)
                    && await _disk.TryWriteAsync(tile, bytes, protectedTiles, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (acquired)
                {
                    ReleaseGateSafe();
                }
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A failed tile remains missing. Other tiles can still be cached.
            return false;
        }
    }

    private void ReleaseGateSafe()
    {
        try
        {
            _gate.Release();
        }
        catch (ObjectDisposedException)
        {
            // Disposed concurrently during shutdown.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _gate.Dispose();
        _disk.Dispose();
    }
}
