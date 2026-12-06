// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Enterprise;

namespace Honua.Field.Core.Sync;

/// <summary>
/// Owns a reusable <see cref="GeoServicesFeatureSync"/> instance alongside the
/// <see cref="HttpClient"/>s created for it so both the cached gRPC channel and
/// HTTP client wrappers are disposed together when a scope is evicted or closed.
/// </summary>
public sealed class ScopedFeatureSyncChannel : IDisposable
{
    private readonly IDisposable[] _ownedResources;
    private int _disposed;

    /// <summary>Creates a channel bundle that owns <paramref name="sync"/> and any additional disposable resources.</summary>
    public ScopedFeatureSyncChannel(GeoServicesFeatureSync sync, params IDisposable?[] ownedResources)
    {
        Sync = sync ?? throw new ArgumentNullException(nameof(sync));
        _ownedResources = ownedResources.Where(r => r is not null).Cast<IDisposable>().ToArray();
    }

    /// <summary>The reusable feature sync instance.</summary>
    public GeoServicesFeatureSync Sync { get; }

    /// <summary>Whether this channel bundle has been disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Sync.Dispose();
        foreach (var resource in _ownedResources)
        {
            resource.Dispose();
        }
    }
}

/// <summary>
/// Caches and reuses <see cref="GeoServicesFeatureSync"/> (and its underlying
/// <see cref="Grpc.Net.Client.GrpcChannel"/> and <see cref="HttpClient"/>) keyed by
/// effective credential principal and native endpoint origin. Each operation borrows a
/// reference-counted <see cref="Lease"/> that binds its per-operation
/// <see cref="OrdinaryReplayRequest"/> into the current async flow via
/// <see cref="OrdinaryReplayRequest.EnterAmbient"/> so guards and checkpoints remain
/// isolated while TCP/TLS/HTTP2 connections are reused across calls.
/// </summary>
public sealed class ScopedFeatureSyncPool : IDisposable
{
    /// <summary>Default maximum number of concurrent (principal, origin) scopes retained in cache.</summary>
    public const int DefaultMaxCachedScopes = 4;

    private readonly IAuthSessionStore _sessions;
    private readonly Func<ScopedFeatureSyncChannel> _channelFactory;
    private readonly int _maxCachedScopes;
    private readonly object _gate = new();
    private readonly Dictionary<ScopeKey, PooledEntry> _entries = [];
    private long _usageCounter;
    private bool _disposed;

    /// <summary>Creates a pool bound to the active session store.</summary>
    public ScopedFeatureSyncPool(
        IAuthSessionStore sessions,
        Func<ScopedFeatureSyncChannel> channelFactory,
        int maxCachedScopes = DefaultMaxCachedScopes)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _channelFactory = channelFactory ?? throw new ArgumentNullException(nameof(channelFactory));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCachedScopes);
        _maxCachedScopes = maxCachedScopes;
        _sessions.Changed += OnSessionChanged;
    }

    /// <summary>Number of currently cached (principal, origin) channel bundles.</summary>
    public int CachedScopeCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Borrows a cached <see cref="GeoServicesFeatureSync"/> for <paramref name="request"/>'s
    /// principal and origin and enters its ambient replay scope until the returned lease is disposed.
    /// </summary>
    public Lease Acquire(OrdinaryReplayRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var key = new ScopeKey(request.Principal, NormalizeOrigin(request.NativeOrigin));
        PooledEntry? evicted = null;
        PooledEntry entry;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_entries.TryGetValue(key, out var existing) && existing.TryAddRef())
            {
                existing.LastUsedOrder = ++_usageCounter;
                entry = existing;
            }
            else
            {
                if (_entries.Count >= _maxCachedScopes)
                {
                    evicted = EvictOldestLocked();
                }

                var channel = _channelFactory()
                    ?? throw new InvalidOperationException("Feature sync channel factory returned null.");
                entry = new PooledEntry(channel, ++_usageCounter);
                _entries[key] = entry;
            }
        }

        evicted?.Release();

        try
        {
            var ambientScope = OrdinaryReplayRequest.EnterAmbient(request);
            return new Lease(entry, ambientScope);
        }
        catch
        {
            entry.Release();
            throw;
        }
    }

    /// <summary>Evicts and disposes all cached channels (in-flight leases dispose when they finish).</summary>
    public void InvalidateAll()
    {
        List<PooledEntry> removed;
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return;
            }

            removed = [.. _entries.Values];
            _entries.Clear();
        }

        foreach (var entry in removed)
        {
            entry.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        List<PooledEntry> removed;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            removed = [.. _entries.Values];
            _entries.Clear();
        }

        _sessions.Changed -= OnSessionChanged;
        foreach (var entry in removed)
        {
            entry.Release();
        }
    }

    private void OnSessionChanged(object? sender, EventArgs args)
    {
        var activePrincipal = AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(_sessions);
        List<PooledEntry>? removed = null;

        lock (_gate)
        {
            if (_disposed || _entries.Count == 0)
            {
                return;
            }

            foreach (var pair in _entries.ToArray())
            {
                if (activePrincipal is null || !StringComparer.Ordinal.Equals(pair.Key.Principal, activePrincipal))
                {
                    _entries.Remove(pair.Key);
                    removed ??= [];
                    removed.Add(pair.Value);
                }
            }
        }

        if (removed is not null)
        {
            foreach (var entry in removed)
            {
                entry.Release();
            }
        }
    }

    private PooledEntry? EvictOldestLocked()
    {
        ScopeKey? oldestKey = null;
        PooledEntry? oldestEntry = null;
        foreach (var pair in _entries)
        {
            if (oldestEntry is null || pair.Value.LastUsedOrder < oldestEntry.LastUsedOrder)
            {
                oldestKey = pair.Key;
                oldestEntry = pair.Value;
            }
        }

        if (oldestKey is not null)
        {
            _entries.Remove(oldestKey.Value);
        }

        return oldestEntry;
    }

    private static string NormalizeOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            ? uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()
            : origin.Trim().ToLowerInvariant();

    private readonly record struct ScopeKey(string Principal, string NormalizedOrigin);

    internal sealed class PooledEntry(ScopedFeatureSyncChannel channel, long initialOrder)
    {
        // Starts with 2 refs: 1 held by the pool dictionary, 1 held by the initial Lease.
        private int _refCount = 2;

        public ScopedFeatureSyncChannel Channel { get; } = channel;
        public long LastUsedOrder { get; set; } = initialOrder;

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
                Channel.Dispose();
            }
        }
    }

    /// <summary>An active operation lease on a pooled <see cref="GeoServicesFeatureSync"/>.</summary>
    public sealed class Lease : IDisposable
    {
        private readonly PooledEntry _entry;
        private readonly IDisposable _ambientScope;
        private int _disposed;

        internal Lease(PooledEntry entry, IDisposable ambientScope)
        {
            _entry = entry;
            _ambientScope = ambientScope;
        }

        /// <summary>The reused feature sync instance for this operation.</summary>
        public GeoServicesFeatureSync Sync => _entry.Channel.Sync;

        /// <inheritdoc />
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _ambientScope.Dispose();
            }
            finally
            {
                _entry.Release();
            }
        }
    }
}
