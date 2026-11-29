// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Mobile.Offline.MapAreas;
using Microsoft.Data.Sqlite;

namespace Honua.Field.Core.Maps;

/// <summary>Reads app-owned SQLite tiles and imports valid legacy files on demand.</summary>
public sealed class BasemapTileCache
{
    private readonly string _databasePath;
    private readonly string _sourceId;
    private readonly TileCache _legacy;
    private readonly SemaphoreSlim _openGate = new(1);
    private volatile SqliteXyzTileStore? _store;

    /// <summary>Creates a cache for a tile source under the app-private tile directory.</summary>
    public BasemapTileCache(string root, string template)
    {
        _databasePath = Path.Combine(root, "basemap.sqlite");
        _sourceId = OsmTileUrl.SourceId(template);
        _legacy = new TileCache(OsmTileUrl.CacheDirectory(root, template));
    }

    /// <summary>
    /// Checks encoded bytes with the caller's image decoder. A valid legacy file
    /// remains usable offline even if opening or writing the new database fails.
    /// </summary>
    public async Task<bool> TryReadAsync(
        TileCoordinate tile, Func<byte[], bool> accept, CancellationToken cancellationToken = default)
    {
        try
        {
            var store = await GetStoreAsync(cancellationToken).ConfigureAwait(false);
            var bytes = await store.ReadAsync(_sourceId, tile.Zoom, tile.X, tile.Y, cancellationToken).ConfigureAwait(false);
            if (bytes is not null && accept(bytes))
            {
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

        await TryWriteAsync(tile, legacy, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Commits an already validated image and reports whether it was persisted.</summary>
    public async Task<bool> TryWriteAsync(
        TileCoordinate tile, byte[] bytes, CancellationToken cancellationToken = default)
    {
        try
        {
            var store = await GetStoreAsync(cancellationToken).ConfigureAwait(false);
            await store.WriteAsync(_sourceId, tile.Zoom, tile.X, tile.Y, bytes, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return false;
        }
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
            return _store ??= await SqliteXyzTileStore.OpenAsync(_databasePath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _openGate.Release();
        }
    }

    private static bool IsStorageFailure(Exception ex) =>
        ex is SqliteException or IOException or UnauthorizedAccessException;
}
