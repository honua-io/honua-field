// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Data;
using Honua.Mobile.Offline.MapAreas;
using Microsoft.Data.Sqlite;

namespace Honua.Field.Core.Maps;

/// <summary>
/// Reads app-owned SQLite tiles, imports valid legacy files on demand, and enforces
/// bounded disk-size and entry limits using persistent LRU/oldest-first eviction.
/// </summary>
public sealed class BasemapTileCache : IDisposable
{
    /// <summary>Default maximum total tile payload size retained in the SQLite cache (256 MiB).</summary>
    public const long DefaultMaxBytes = 256L * 1024 * 1024;

    /// <summary>Default maximum number of tiles retained in the SQLite cache.</summary>
    public const int DefaultMaxEntries = 20_000;

    /// <summary>Default maximum allowed byte size for a single downloaded raster tile response (2 MiB).</summary>
    public const int DefaultMaxTileResponseBytes = 2 * 1024 * 1024;

    private const int BackgroundFlushThreshold = 512;

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly string _sourceId;
    private readonly long _maxBytes;
    private readonly int _maxEntries;
    private readonly TileCache _legacy;
    private readonly SemaphoreSlim _openGate = new(1, 1);
    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private readonly ConcurrentDictionary<TileCoordinate, PendingTouch> _pendingTouches = new();
    private SqliteConnection? _maintenanceConnection;
    private volatile SqliteXyzTileStore? _store;
    private volatile bool _usageSchemaInitialized;
    private long _pendingAccessOrder;
    private int _backgroundFlushScheduled;
    private int _disposed;

    /// <summary>Creates a bounded cache for a tile source under the app-private tile directory.</summary>
    /// <param name="root">App-private tile cache root directory.</param>
    /// <param name="template">XYZ tile URL template identifying the source.</param>
    /// <param name="maxBytes">Maximum total encoded tile bytes kept in SQLite before oldest tiles are evicted.</param>
    /// <param name="maxEntries">Maximum number of cached tiles kept in SQLite before oldest tiles are evicted.</param>
    public BasemapTileCache(
        string root,
        string template,
        long maxBytes = DefaultMaxBytes,
        int maxEntries = DefaultMaxEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        _databasePath = Path.Combine(root, "basemap.sqlite");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Pooling = false,
        }.ToString();
        _sourceId = OsmTileUrl.SourceId(template);
        _maxBytes = maxBytes;
        _maxEntries = maxEntries;
        _legacy = new TileCache(OsmTileUrl.CacheDirectory(root, template));
    }

    /// <summary>Maximum total tile payload size retained in SQLite.</summary>
    public long MaxBytes => _maxBytes;

    /// <summary>Maximum tile count retained in SQLite.</summary>
    public int MaxEntries => _maxEntries;

    /// <summary>
    /// Reads an HTTP tile response body while enforcing <paramref name="maxBytes"/> before
    /// buffering unbounded payloads in memory. Returns <see langword="null"/> if the response
    /// exceeds <paramref name="maxBytes"/>.
    /// </summary>
    public static async Task<byte[]?> ReadBoundedResponseAsync(
        HttpContent content,
        int maxBytes = DefaultMaxTileResponseBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        if (content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var initialCapacity = content.Headers.ContentLength is > 0 and <= int.MaxValue
            ? (int)Math.Min(content.Headers.ContentLength.Value, maxBytes)
            : 16 * 1024;
        using var buffer = new MemoryStream(initialCapacity);
        var chunk = new byte[Math.Min(64 * 1024, maxBytes + 1)];
        long total = 0;

        while (true)
        {
            var remainingAllowed = maxBytes - total;
            var toRead = (int)Math.Min(chunk.Length, remainingAllowed + 1);
            var read = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Checks encoded bytes with the caller's image decoder. A valid legacy file
    /// remains usable offline even if opening or writing the new database fails.
    /// </summary>
    public Task<bool> TryReadAsync(
        TileCoordinate tile, Func<byte[], bool> accept, CancellationToken cancellationToken = default) =>
        TryReadAsync(tile, accept, protectedTiles: null, cancellationToken);

    /// <summary>
    /// Checks encoded bytes with the caller's image decoder while protecting
    /// <paramref name="protectedTiles"/> if a valid legacy file is promoted into SQLite.
    /// </summary>
    public async Task<bool> TryReadAsync(
        TileCoordinate tile,
        Func<byte[], bool> accept,
        IReadOnlySet<TileCoordinate>? protectedTiles,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        try
        {
            var store = await GetStoreAsync(cancellationToken).ConfigureAwait(false);
            var bytes = await store.ReadAsync(_sourceId, tile.Zoom, tile.X, tile.Y, cancellationToken).ConfigureAwait(false);
            if (bytes is not null && accept(bytes))
            {
                RecordPendingTouch(tile, bytes.Length);
                return true;
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // Fall back to a legacy tile when SQLite is temporarily unavailable.
        }

        if (!_legacy.TryGetPath(tile.Zoom, tile.X, tile.Y, out var path))
        {
            return false;
        }

        byte[] legacy;
        try
        {
            legacy = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return false;
        }

        if (!accept(legacy))
        {
            return false;
        }

        await TryWriteAsync(tile, legacy, protectedTiles, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Commits an already validated image, enforces configured byte and entry bounds via
    /// LRU eviction, and reports whether it was persisted.
    /// </summary>
    public Task<bool> TryWriteAsync(
        TileCoordinate tile, byte[] bytes, CancellationToken cancellationToken = default) =>
        TryWriteAsync(tile, bytes, protectedTiles: null, cancellationToken);

    /// <summary>
    /// Commits an already validated image while protecting <paramref name="protectedTiles"/>
    /// (for example, tiles belonging to an active offline-area download) from eviction.
    /// Returns <see langword="false"/> without writing or evicting protected tiles if the
    /// tile cannot fit within the configured cache budget alongside the protected set.
    /// </summary>
    public async Task<bool> TryWriteAsync(
        TileCoordinate tile,
        byte[] bytes,
        IReadOnlySet<TileCoordinate>? protectedTiles,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (Volatile.Read(ref _disposed) != 0 || bytes.Length == 0 || bytes.Length > _maxBytes)
        {
            return false;
        }

        var acquired = false;
        try
        {
            var store = await GetStoreAsync(cancellationToken).ConfigureAwait(false);
            await _maintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (protectedTiles is { Count: > 0 }
                && !await CanFitWithProtectedTilesLockedAsync(tile, bytes.Length, protectedTiles, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            await store.WriteAsync(_sourceId, tile.Zoom, tile.X, tile.Y, bytes, cancellationToken).ConfigureAwait(false);
            await RecordWriteAndEvictLockedAsync(tile, bytes.Length, protectedTiles, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (IsStorageFailure(ex) || (ex is ObjectDisposedException && Volatile.Read(ref _disposed) != 0))
        {
            return false;
        }
        finally
        {
            if (acquired)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    ResetMaintenanceConnectionLocked();
                }

                try
                {
                    _maintenanceGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently during shutdown.
                }
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var acquired = false;
        try
        {
            acquired = _maintenanceGate.Wait(TimeSpan.FromSeconds(2));
            if (acquired)
            {
                FlushPendingTouchesOnDisposeLocked();
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex) || ex is ObjectDisposedException)
        {
            // Best-effort LRU flush on shutdown; never fail disposal.
        }
        finally
        {
            if (acquired)
            {
                ResetMaintenanceConnectionLocked();
                _maintenanceGate.Release();
            }
        }

        _store?.Dispose();

        _openGate.Dispose();
        _maintenanceGate.Dispose();
    }

    private async Task<SqliteXyzTileStore> GetStoreAsync(CancellationToken cancellationToken)
    {
        if (_store is { } store)
        {
            return store;
        }

        await _openGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var opened = _store ??= await SqliteXyzTileStore.OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);
            if (!_usageSchemaInitialized)
            {
                await EnsureUsageSchemaAsync(cancellationToken).ConfigureAwait(false);
                _usageSchemaInitialized = true;
            }

            return opened;
        }
        finally
        {
            _openGate.Release();
        }
    }

    private async Task EnsureUsageSchemaAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA busy_timeout=30000;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS basemap_tile_usage (
                source_id TEXT NOT NULL,
                zoom INTEGER NOT NULL,
                x INTEGER NOT NULL,
                y INTEGER NOT NULL,
                size_bytes INTEGER NOT NULL,
                last_access_seq INTEGER NOT NULL,
                PRIMARY KEY (source_id, zoom, x, y)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS idx_basemap_tile_usage_lru
                ON basemap_tile_usage (last_access_seq);
            INSERT OR IGNORE INTO basemap_tile_usage (source_id, zoom, x, y, size_bytes, last_access_seq)
            SELECT source_id, zoom, x, y, length(data), 0
            FROM xyz_tiles;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private void RecordPendingTouch(TileCoordinate tile, int sizeBytes)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var order = Interlocked.Increment(ref _pendingAccessOrder);
        var incoming = new PendingTouch(sizeBytes, order);
        _pendingTouches.AddOrUpdate(
            tile,
            static (_, next) => next,
            static (_, existing, next) => next.AccessOrder >= existing.AccessOrder ? next : existing,
            incoming);

        if (_pendingTouches.Count >= BackgroundFlushThreshold
            && Interlocked.CompareExchange(ref _backgroundFlushScheduled, 1, 0) == 0)
        {
            _ = Task.Run(FlushPendingTouchesBackgroundAsync);
        }
    }

    private async Task FlushPendingTouchesBackgroundAsync()
    {
        var acquired = false;
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || !_usageSchemaInitialized || _pendingTouches.IsEmpty)
            {
                return;
            }

            await _maintenanceGate.WaitAsync().ConfigureAwait(false);
            acquired = true;
            if (Volatile.Read(ref _disposed) != 0 || !_usageSchemaInitialized || _pendingTouches.IsEmpty)
            {
                return;
            }

            var snapshot = SnapshotPendingTouches();
            if (snapshot.Count == 0)
            {
                return;
            }

            var connection = await GetMaintenanceConnectionAsync(CancellationToken.None).ConfigureAwait(false);
            await using var transaction = connection.BeginTransaction(deferred: false);
            var nextSequence = await ReadMaxSequenceAsync(connection, transaction, CancellationToken.None).ConfigureAwait(false);
            await UpsertUsageBatchAsync(connection, transaction, snapshot, skipTile: null, nextSequence, CancellationToken.None).ConfigureAwait(false);
            await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            RemoveCommittedTouches(snapshot);
        }
        catch (Exception ex) when (IsStorageFailure(ex) || ex is ObjectDisposedException)
        {
            if (acquired)
            {
                ResetMaintenanceConnectionLocked();
            }
        }
        finally
        {
            if (acquired)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    ResetMaintenanceConnectionLocked();
                }

                try
                {
                    _maintenanceGate.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently during shutdown.
                }
            }

            Volatile.Write(ref _backgroundFlushScheduled, 0);
        }
    }

    private void FlushPendingTouchesOnDisposeLocked()
    {
        if (_store is null || !_usageSchemaInitialized || _pendingTouches.IsEmpty)
        {
            return;
        }

        var snapshot = SnapshotPendingTouches();
        if (snapshot.Count == 0)
        {
            return;
        }

        var connection = GetMaintenanceConnectionSync();
        using var transaction = connection.BeginTransaction(deferred: false);
        long nextSequence;
        using (var maxCommand = connection.CreateCommand())
        {
            maxCommand.Transaction = transaction;
            maxCommand.CommandText = "SELECT COALESCE(MAX(last_access_seq), 0) FROM basemap_tile_usage;";
            nextSequence = Convert.ToInt64(maxCommand.ExecuteScalar());
        }

        using (var command = CreateUpsertUsageCommand(connection, transaction, out var zoomParam, out var xParam, out var yParam, out var sizeParam, out var seqParam))
        {
            for (var i = 0; i < snapshot.Count; i++)
            {
                var (tile, touch) = snapshot[i];
                zoomParam.Value = tile.Zoom;
                xParam.Value = tile.X;
                yParam.Value = tile.Y;
                sizeParam.Value = touch.SizeBytes;
                seqParam.Value = ++nextSequence;
                command.ExecuteNonQuery();
            }
        }

        transaction.Commit();
        RemoveCommittedTouches(snapshot);
    }

    private async Task<SqliteConnection> GetMaintenanceConnectionAsync(CancellationToken cancellationToken)
    {
        if (_maintenanceConnection is { State: ConnectionState.Open } existing)
        {
            return existing;
        }

        ResetMaintenanceConnectionLocked();
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL;";
            await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _maintenanceConnection = connection;
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private SqliteConnection GetMaintenanceConnectionSync()
    {
        if (_maintenanceConnection is { State: ConnectionState.Open } existing)
        {
            return existing;
        }

        ResetMaintenanceConnectionLocked();
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA busy_timeout=30000; PRAGMA synchronous=NORMAL;";
            pragma.ExecuteNonQuery();
            _maintenanceConnection = connection;
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void ResetMaintenanceConnectionLocked()
    {
        var connection = _maintenanceConnection;
        _maintenanceConnection = null;
        connection?.Dispose();
    }

    private List<(TileCoordinate Tile, PendingTouch Touch)> SnapshotPendingTouches()
    {
        var snapshot = new List<(TileCoordinate Tile, PendingTouch Touch)>();
        foreach (var entry in _pendingTouches)
        {
            snapshot.Add((entry.Key, entry.Value));
        }

        if (snapshot.Count > 1)
        {
            snapshot.Sort(static (left, right) => left.Touch.AccessOrder.CompareTo(right.Touch.AccessOrder));
        }

        return snapshot;
    }

    private void RemoveCommittedTouches(List<(TileCoordinate Tile, PendingTouch Touch)> committed)
    {
        for (var i = 0; i < committed.Count; i++)
        {
            var (tile, touch) = committed[i];
            _pendingTouches.TryRemove(new KeyValuePair<TileCoordinate, PendingTouch>(tile, touch));
        }
    }

    private async Task<bool> CanFitWithProtectedTilesLockedAsync(
        TileCoordinate tile,
        int sizeBytes,
        IReadOnlySet<TileCoordinate> protectedTiles,
        CancellationToken cancellationToken)
    {
        try
        {
            var connection = await GetMaintenanceConnectionAsync(cancellationToken).ConfigureAwait(false);

            long protectedCount = 1;
            long protectedBytes = sizeBytes;

            await using var select = connection.CreateCommand();
            select.CommandText = "SELECT zoom, x, y, size_bytes FROM basemap_tile_usage WHERE source_id = $source;";
            select.Parameters.AddWithValue("$source", _sourceId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var existing = new TileCoordinate(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
                if (existing == tile || !protectedTiles.Contains(existing))
                {
                    continue;
                }

                protectedCount++;
                protectedBytes += reader.GetInt64(3);
                if (protectedCount > _maxEntries || protectedBytes > _maxBytes)
                {
                    return false;
                }
            }

            return protectedCount <= _maxEntries && protectedBytes <= _maxBytes;
        }
        catch (SqliteException)
        {
            ResetMaintenanceConnectionLocked();
            throw;
        }
    }

    private async Task RecordWriteAndEvictLockedAsync(
        TileCoordinate tile,
        int sizeBytes,
        IReadOnlySet<TileCoordinate>? protectedTiles,
        CancellationToken cancellationToken)
    {
        try
        {
            var connection = await GetMaintenanceConnectionAsync(cancellationToken).ConfigureAwait(false);
            var pendingTouches = SnapshotPendingTouches();

            await using var transaction = connection.BeginTransaction(deferred: false);
            var nextSequence = await ReadMaxSequenceAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (pendingTouches.Count > 0)
            {
                nextSequence = await UpsertUsageBatchAsync(
                    connection, transaction, pendingTouches, skipTile: tile, nextSequence, cancellationToken).ConfigureAwait(false);
            }

            await UpsertSingleUsageAsync(connection, transaction, tile, sizeBytes, ++nextSequence, cancellationToken).ConfigureAwait(false);

            long totalCount;
            long totalBytes;
            await using (var totals = connection.CreateCommand())
            {
                totals.Transaction = transaction;
                totals.CommandText = "SELECT COUNT(*), COALESCE(SUM(size_bytes), 0) FROM basemap_tile_usage;";
                await using var reader = await totals.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                totalCount = reader.GetInt64(0);
                totalBytes = reader.GetInt64(1);
            }

            if (totalCount > _maxEntries || totalBytes > _maxBytes)
            {
                var victims = new List<(string SourceId, int Zoom, int X, int Y)>();
                await using (var select = connection.CreateCommand())
                {
                    select.Transaction = transaction;
                    select.CommandText = """
                        SELECT source_id, zoom, x, y, size_bytes
                        FROM basemap_tile_usage
                        WHERE NOT (source_id = $source AND zoom = $zoom AND x = $x AND y = $y)
                        ORDER BY last_access_seq ASC, source_id ASC, zoom ASC, x ASC, y ASC;
                        """;
                    select.Parameters.AddWithValue("$source", _sourceId);
                    select.Parameters.AddWithValue("$zoom", tile.Zoom);
                    select.Parameters.AddWithValue("$x", tile.X);
                    select.Parameters.AddWithValue("$y", tile.Y);

                    await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while ((totalCount > _maxEntries || totalBytes > _maxBytes)
                        && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        var candidateSource = reader.GetString(0);
                        var candidateZoom = reader.GetInt32(1);
                        var candidateX = reader.GetInt32(2);
                        var candidateY = reader.GetInt32(3);
                        if (protectedTiles is { Count: > 0 }
                            && StringComparer.Ordinal.Equals(candidateSource, _sourceId)
                            && protectedTiles.Contains(new TileCoordinate(candidateZoom, candidateX, candidateY)))
                        {
                            continue;
                        }

                        victims.Add((candidateSource, candidateZoom, candidateX, candidateY));
                        totalCount--;
                        totalBytes -= reader.GetInt64(4);
                    }
                }

                if (victims.Count > 0)
                {
                    await using var deleteTile = connection.CreateCommand();
                    deleteTile.Transaction = transaction;
                    deleteTile.CommandText = "DELETE FROM xyz_tiles WHERE source_id = $source AND zoom = $zoom AND x = $x AND y = $y;";
                    var tileSource = deleteTile.Parameters.Add("$source", SqliteType.Text);
                    var tileZoom = deleteTile.Parameters.Add("$zoom", SqliteType.Integer);
                    var tileX = deleteTile.Parameters.Add("$x", SqliteType.Integer);
                    var tileY = deleteTile.Parameters.Add("$y", SqliteType.Integer);

                    await using var deleteUsage = connection.CreateCommand();
                    deleteUsage.Transaction = transaction;
                    deleteUsage.CommandText = "DELETE FROM basemap_tile_usage WHERE source_id = $source AND zoom = $zoom AND x = $x AND y = $y;";
                    var usageSource = deleteUsage.Parameters.Add("$source", SqliteType.Text);
                    var usageZoom = deleteUsage.Parameters.Add("$zoom", SqliteType.Integer);
                    var usageX = deleteUsage.Parameters.Add("$x", SqliteType.Integer);
                    var usageY = deleteUsage.Parameters.Add("$y", SqliteType.Integer);

                    foreach (var victim in victims)
                    {
                        tileSource.Value = victim.SourceId;
                        tileZoom.Value = victim.Zoom;
                        tileX.Value = victim.X;
                        tileY.Value = victim.Y;
                        await deleteTile.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                        usageSource.Value = victim.SourceId;
                        usageZoom.Value = victim.Zoom;
                        usageX.Value = victim.X;
                        usageY.Value = victim.Y;
                        await deleteUsage.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (pendingTouches.Count > 0)
            {
                RemoveCommittedTouches(pendingTouches);
            }
        }
        catch (SqliteException)
        {
            ResetMaintenanceConnectionLocked();
            throw;
        }
    }

    private static async Task<long> ReadMaxSequenceAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(last_access_seq), 0) FROM basemap_tile_usage;";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private async Task<long> UpsertUsageBatchAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        List<(TileCoordinate Tile, PendingTouch Touch)> touches,
        TileCoordinate? skipTile,
        long nextSequence,
        CancellationToken cancellationToken)
    {
        await using var command = CreateUpsertUsageCommand(
            connection, transaction, out var zoomParam, out var xParam, out var yParam, out var sizeParam, out var seqParam);
        for (var i = 0; i < touches.Count; i++)
        {
            var (tile, touch) = touches[i];
            if (skipTile is { } skipped && tile == skipped)
            {
                continue;
            }

            zoomParam.Value = tile.Zoom;
            xParam.Value = tile.X;
            yParam.Value = tile.Y;
            sizeParam.Value = touch.SizeBytes;
            seqParam.Value = ++nextSequence;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return nextSequence;
    }

    private async Task UpsertSingleUsageAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        TileCoordinate tile,
        int sizeBytes,
        long sequence,
        CancellationToken cancellationToken)
    {
        await using var command = CreateUpsertUsageCommand(
            connection, transaction, out var zoomParam, out var xParam, out var yParam, out var sizeParam, out var seqParam);
        zoomParam.Value = tile.Zoom;
        xParam.Value = tile.X;
        yParam.Value = tile.Y;
        sizeParam.Value = sizeBytes;
        seqParam.Value = sequence;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private SqliteCommand CreateUpsertUsageCommand(
        SqliteConnection connection,
        SqliteTransaction transaction,
        out SqliteParameter zoomParam,
        out SqliteParameter xParam,
        out SqliteParameter yParam,
        out SqliteParameter sizeParam,
        out SqliteParameter seqParam)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO basemap_tile_usage (source_id, zoom, x, y, size_bytes, last_access_seq)
            VALUES ($source, $zoom, $x, $y, $size, $seq)
            ON CONFLICT (source_id, zoom, x, y) DO UPDATE SET
                size_bytes = excluded.size_bytes,
                last_access_seq = excluded.last_access_seq;
            """;
        command.Parameters.AddWithValue("$source", _sourceId);
        zoomParam = command.Parameters.Add("$zoom", SqliteType.Integer);
        xParam = command.Parameters.Add("$x", SqliteType.Integer);
        yParam = command.Parameters.Add("$y", SqliteType.Integer);
        sizeParam = command.Parameters.Add("$size", SqliteType.Integer);
        seqParam = command.Parameters.Add("$seq", SqliteType.Integer);
        return command;
    }

    private static bool IsStorageFailure(Exception ex) =>
        ex is SqliteException or IOException or UnauthorizedAccessException;

    private readonly record struct PendingTouch(int SizeBytes, long AccessOrder);
}
