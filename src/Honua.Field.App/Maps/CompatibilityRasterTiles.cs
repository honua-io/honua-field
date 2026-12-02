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

        ScheduleLoadIfNeeded(key, zoom, x, y);
        return null;
    }

    /// <summary>
    /// Acquires a ref-counted lease on the decoded tile so concurrent LRU eviction
    /// or memory trimming cannot dispose the native bitmap while the UI thread is
    /// drawing it.
    /// </summary>
    internal TileLease? Acquire(int zoom, int x, int y)
    {
        var key = OsmTileUrl.CacheKey(zoom, x, y);
        if (_cache.TryAcquire(key, out var lease))
        {
            return lease;
        }

        ScheduleLoadIfNeeded(key, zoom, x, y);
        return null;
    }

    /// <summary>Evicts all cached decoded bitmaps to relieve memory pressure.</summary>
    public void Clear() => _cache.Trim(0);

    /// <summary>
    /// Evicts least-recently-used decoded bitmaps until at most <paramref name="maxEntries"/>
    /// remain in memory. In-use bitmaps currently leased by a draw pass are disposed once
    /// their draw completes.
    /// </summary>
    /// <param name="maxEntries">Maximum number of decoded tiles to retain in memory.</param>
    public void Trim(int maxEntries) => _cache.Trim(Math.Max(0, maxEntries));

    private void ScheduleLoadIfNeeded(string key, int zoom, int x, int y)
    {
        if (!_disposed && _inFlight.TryAdd(key, 0))
        {
            // Draw calls Get/Acquire on the UI thread. Disk access and bitmap decoding
            // must run off that thread even when the tile is already on disk.
            _ = Task.Run(() => LoadAsync(key, zoom, x, y));
        }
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

    internal sealed class TileLease : IDisposable
    {
        private CacheEntry? _entry;

        internal TileLease(CacheEntry entry) => _entry = entry;

        public IImage Image => _entry?.Image ?? throw new ObjectDisposedException(nameof(TileLease));

        public void Dispose()
        {
            var entry = Interlocked.Exchange(ref _entry, null);
            entry?.Release();
        }
    }

    internal sealed class CacheEntry(string key, IImage image, Action<IImage> retire)
    {
        private int _refCount = 1; // 1 for cache ownership

        public string Key { get; } = key;

        public IImage Image { get; } = image;

        public bool TryAddRef()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                retire(Image);
            }
        }
    }

    /// <summary>
    /// A small thread-safe LRU cache of decoded tile images bounded by a tile count.
    /// Entries are ref-counted and evicted bitmaps are retired on the UI thread so a
    /// background decode can never dispose a native bitmap mid-draw.
    /// </summary>
    private sealed class LruImageCache : IDisposable
    {
        private readonly int _capacity;
        private readonly object _sync = new();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map;
        private readonly LinkedList<CacheEntry> _lru = new();
        private readonly ConcurrentQueue<IImage> _retired = new();
        private int _drainScheduled;
        private bool _disposed;

        public LruImageCache(int capacity)
        {
            _capacity = Math.Max(1, capacity);
            _map = new Dictionary<string, LinkedListNode<CacheEntry>>(_capacity);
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

        public bool TryAcquire(string key, out TileLease lease)
        {
            lock (_sync)
            {
                if (_map.TryGetValue(key, out var node) && node.Value.TryAddRef())
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    lease = new TileLease(node.Value);
                    return true;
                }
            }

            lease = null!;
            return false;
        }

        public bool TrySet(string key, IImage image)
        {
            CacheEntry? toRelease = null;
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
                        toRelease = existing.Value;
                        existing.Value = new CacheEntry(key, image, RetireImage);
                    }

                    _lru.Remove(existing);
                    _lru.AddFirst(existing);
                }
                else
                {
                    var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, image, RetireImage));
                    _lru.AddFirst(node);
                    _map[key] = node;

                    if (_map.Count > _capacity)
                    {
                        var lru = _lru.Last!;
                        _lru.RemoveLast();
                        _map.Remove(lru.Value.Key);
                        toRelease = lru.Value;
                    }
                }
            }

            // Release cache ownership outside the lock; actual native disposal only
            // happens once any active draw lease finishes and on the UI thread.
            toRelease?.Release();
            return true;
        }

        public void Trim(int maxEntries)
        {
            List<CacheEntry>? evicted = null;
            lock (_sync)
            {
                while (_map.Count > maxEntries && _lru.Last is { } lru)
                {
                    _lru.RemoveLast();
                    _map.Remove(lru.Value.Key);
                    evicted ??= [];
                    evicted.Add(lru.Value);
                }
            }

            if (evicted is not null)
            {
                foreach (var entry in evicted)
                {
                    entry.Release();
                }
            }
        }

        public void Dispose()
        {
            List<CacheEntry> evicted;
            lock (_sync)
            {
                _disposed = true;
                evicted = [.. _lru];
                _lru.Clear();
                _map.Clear();
            }

            foreach (var entry in evicted)
            {
                entry.Release();
            }

            DrainRetired();
        }

        private void RetireImage(IImage image)
        {
            if (MainThread.IsMainThread)
            {
                image.Dispose();
                return;
            }

            _retired.Enqueue(image);
            if (Interlocked.Exchange(ref _drainScheduled, 1) == 0)
            {
                try
                {
                    MainThread.BeginInvokeOnMainThread(DrainRetired);
                }
                catch (Exception)
                {
                    DrainRetired();
                }
            }
        }

        private void DrainRetired()
        {
            Volatile.Write(ref _drainScheduled, 0);
            while (_retired.TryDequeue(out var image))
            {
                image.Dispose();
            }
        }
    }
}
