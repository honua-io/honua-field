// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using Honua.Field.Core.Maps;
using Microsoft.Maui.Graphics.Platform;
using IImage = Microsoft.Maui.Graphics.IImage;

namespace Honua.Field.App.Maps;

/// <summary>Maintains the bounded decoded-image cache used by the Mobile alpha.2 raster painter.</summary>
public sealed class CompatibilityRasterTiles(FieldBasemapTiles tiles) : IDisposable
{
    /// <summary>
    /// Upper bound on decoded tiles held in memory. Each decoded tile is a full RGBA
    /// bitmap (~256 KB for a 256px tile), so this caps the memory layer at roughly a
    /// few tens of MB; the least-recently-used tile is evicted and disposed past it.
    /// The on-disk <see cref="BasemapTileCache"/> is the backing store, so an
    /// evicted tile is simply re-decoded from disk on the next view.
    /// </summary>
    private const int MaxCachedTiles = 256;

    private readonly LruImageCache _cache = new(MaxCachedTiles);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new();
    private volatile bool _disposed;

    /// <summary>Raised on the thread pool when a requested tile finishes loading.</summary>
    public event EventHandler? TileLoaded;

    /// <summary>
    /// Returns the decoded tile if available, otherwise <see langword="null"/>
    /// and schedules a background load that raises <see cref="TileLoaded"/>. A
    /// disk-cached tile is decoded and returned without any network access, so
    /// the map works offline for any area previously viewed or prefetched.
    /// </summary>
    /// <param name="zoom">Tile zoom level.</param>
    /// <param name="x">Tile column.</param>
    /// <param name="y">Tile row.</param>
    /// <returns>The cached image, or null while loading.</returns>
    public IImage? Get(int zoom, int x, int y)
    {
        var key = OsmTileUrl.CacheKey(zoom, x, y);
        if (_cache.TryGet(key, out var image))
        {
            return image;
        }

        if (!_disposed && _inFlight.TryAdd(key, 0))
        {
            // Draw calls Get on the UI thread. Disk access and bitmap decoding
            // must run off that thread even when the tile is already on disk.
            _ = Task.Run(() => LoadAsync(key, zoom, x, y));
        }

        return null;
    }

    private async Task LoadAsync(string key, int zoom, int x, int y)
    {
        try
        {
            if (await tiles.ReadVisibleTileAsync(new(zoom, x, y), bytes => TryDecodeInto(key, bytes), CancellationToken.None)
                .ConfigureAwait(false) is not null)
            {
                TileLoaded?.Invoke(this, EventArgs.Empty);
            }
        }
        catch
        {
            // Transient tile failures are non-fatal — the map just shows the
            // placeholder grid for that cell and retries on the next pan.
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private bool TryDecodeInto(string key, byte[] bytes) =>
        Decode(bytes) is { } image && _cache.TrySet(key, image);

    internal static bool CanDecode(byte[] bytes)
    {
        using var image = Decode(bytes);
        return image is not null;
    }

    private static IImage? Decode(byte[] bytes)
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

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _cache.Dispose();
    }

    /// <summary>
    /// A small thread-safe LRU cache of decoded tile images bounded by a tile count.
    /// Reads and writes take a short lock; an entry pushed past the capacity (or a
    /// value replaced for an existing key) is disposed so decoded bitmaps don't leak.
    /// </summary>
    private sealed class LruImageCache : IDisposable
    {
        private readonly int _capacity;
        private readonly object _sync = new();
        private readonly Dictionary<string, LinkedListNode<Entry>> _map;
        private readonly LinkedList<Entry> _lru = new();
        private bool _disposed;

        public LruImageCache(int capacity)
        {
            _capacity = Math.Max(1, capacity);
            _map = new Dictionary<string, LinkedListNode<Entry>>(_capacity);
        }

        public bool TryGet(string key, out IImage image)
        {
            lock (_sync)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    // Touch: move to the most-recently-used end.
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    image = node.Value.Image;
                    return true;
                }
            }

            image = null!;
            return false;
        }

        public bool TrySet(string key, IImage image)
        {
            IImage? toDispose = null;
            lock (_sync)
            {
                if (_disposed)
                {
                    image.Dispose();
                    return false;
                }

                if (_map.TryGetValue(key, out var existing))
                {
                    if (!ReferenceEquals(existing.Value.Image, image))
                    {
                        toDispose = existing.Value.Image;
                    }

                    existing.Value = new Entry(key, image);
                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                }
                else
                {
                    var node = new LinkedListNode<Entry>(new Entry(key, image));
                    _lru.AddFirst(node);
                    _map[key] = node;

                    if (_map.Count > _capacity)
                    {
                        var lru = _lru.Last!;
                        _lru.RemoveLast();
                        _map.Remove(lru.Value.Key);
                        toDispose = lru.Value.Image;
                    }
                }
            }

            // Dispose the evicted/replaced bitmap outside the lock.
            toDispose?.Dispose();
            return true;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                foreach (var entry in _lru)
                {
                    entry.Image.Dispose();
                }

                _lru.Clear();
                _map.Clear();
            }
        }

        private struct Entry(string key, IImage image)
        {
            public string Key { get; } = key;

            public IImage Image { get; } = image;
        }
    }
}
