// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Honua.Field.Core.Sync;

public sealed partial class SqliteSelectiveSyncStore
{
    /// <summary>Loads the authenticated layer choice; a previously unconfigured layer downloads in full.</summary>
    public async Task<ScopedLayerDownload> OpenDownloadAsync(OrdinaryReplayScope scope, CancellationToken ct = default)
    {
        var key = scope.StorageKey();
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        using var tx = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO field_download_state (scope, revision) VALUES ($scope, $revision);
            """;
        cmd.Parameters.AddWithValue("$scope", key);
        cmd.Parameters.AddWithValue("$revision", Guid.NewGuid().ToString("N"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        // Legacy layer-only plans have no verified owner. Older per-account preferences stored
        // a cursor without feature rows, so this offline cache must start at page zero.
        cmd.CommandText = $"""
            SELECT s.revision, s.next_offset, s.pulled_count, s.completed, p.config_json
            FROM field_download_state s LEFT JOIN {TableName} p ON p.layer_key = s.scope
            WHERE s.scope = $scope;
            """;
        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        var selection = reader.IsDBNull(4) ? new LayerSyncScope { LayerKey = key } : FromDto(key, reader.GetString(4));
        var result = new ScopedLayerDownload(this, selection, reader.GetString(0),
            new InboxPullCursor(reader.GetInt32(1), reader.GetInt64(2), reader.GetBoolean(3)));
        reader.Close();
        tx.Commit();
        return result;
    }

    internal async Task<string> WriteDownloadAsync(LayerSyncScope selection, string expectedRevision, IReadOnlyList<PulledRecord> rows,
        InboxPullCursor cursor, bool replace, bool saveSelection, CancellationToken ct)
    {
        var revision = Guid.NewGuid().ToString("N");
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        using var tx = connection.BeginTransaction();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$scope", selection.LayerKey);
        cmd.CommandText = """
            UPDATE field_download_state SET revision = $revision, next_offset = $offset, pulled_count = $count, completed = $completed
            WHERE scope = $scope AND revision = $expected;
            """;
        cmd.Parameters.AddWithValue("$expected", expectedRevision);
        cmd.Parameters.AddWithValue("$revision", revision);
        cmd.Parameters.AddWithValue("$offset", cursor.NextOffset);
        cmd.Parameters.AddWithValue("$count", cursor.PulledCount);
        cmd.Parameters.AddWithValue("$completed", cursor.Completed);
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("The download changed. Reopen the layer to use its current scope.");

        if (saveSelection)
        {
            cmd.CommandText = $"""
                INSERT INTO {TableName} (layer_key, config_json) VALUES ($scope, $config)
                ON CONFLICT(layer_key) DO UPDATE SET config_json = excluded.config_json;
                """;
            cmd.Parameters.AddWithValue("$config", JsonSerializer.Serialize(ToDto(selection), SelectiveSyncJsonContext.Default.LayerSyncScopeDto));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        if (replace)
        {
            cmd.CommandText = "DELETE FROM field_download_features WHERE scope = $scope;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        cmd.CommandText = """
            INSERT OR REPLACE INTO field_download_features (scope, object_id, attributes, latitude, longitude, geometry_wkb)
            VALUES ($scope, $id, $attributes, $lat, $lon, $wkb);
            """;
        var id = cmd.Parameters.Add("$id", SqliteType.Integer);
        var attributes = cmd.Parameters.Add("$attributes", SqliteType.Text);
        var latitude = cmd.Parameters.Add("$lat", SqliteType.Real);
        var longitude = cmd.Parameters.Add("$lon", SqliteType.Real);
        var wkb = cmd.Parameters.Add("$wkb", SqliteType.Blob);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            id.Value = row.ObjectId;
            attributes.Value = JsonSerializer.Serialize(row.Record.Values, SqliteRecordStore.ValuesJsonOptions);
            latitude.Value = (object?)row.Record.Location?.Latitude ?? DBNull.Value;
            longitude.Value = (object?)row.Record.Location?.Longitude ?? DBNull.Value;
            wkb.Value = (object?)row.Wgs84Geometry?.AsBinary() ?? DBNull.Value;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        return revision;
    }

    internal async Task<IReadOnlyList<DownloadedFeature>> ReadFeaturesAsync(string key, long? afterId, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT object_id, attributes, latitude, longitude, geometry_wkb FROM field_download_features
            WHERE scope = $scope AND ($after IS NULL OR object_id > $after) ORDER BY object_id LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$scope", key);
        cmd.Parameters.AddWithValue("$after", (object?)afterId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var result = new List<DownloadedFeature>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            result.Add(new(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDouble(2),
                reader.IsDBNull(3) ? null : reader.GetDouble(3), reader.IsDBNull(4) ? null : (byte[])reader[4]));
        return result;
    }
}
