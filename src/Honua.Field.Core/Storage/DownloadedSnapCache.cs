// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Records;
using Microsoft.Data.Sqlite;

namespace Honua.Field.Core.Storage;

/// <summary>Encrypted offline snapshot of snap paths for a single deployment, layer and account.</summary>
public sealed class DownloadedSnapCache(string databasePath, string encryptionKey)
    : SqliteStoreBase(databasePath, RequireEncryptionKey(encryptionKey))
{
    protected override string StoreDescription => "downloaded snap database";

    protected override async Task CreateSchemaAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS field_downloaded_snapshots (
                scope TEXT PRIMARY KEY,
                paths TEXT NOT NULL
            );
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Returns the last complete snapshot saved for this scope.</summary>
    public async Task<SnapTarget[]> ReadAsync(OrdinaryReplayScope scope, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT paths FROM field_downloaded_snapshots WHERE scope = $scope;";
        command.Parameters.AddWithValue("$scope", scope.StorageKey());
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string paths
            ? JsonSerializer.Deserialize(paths, DownloadedSnapJson.Default.SnapTargetArray) ?? []
            : [];
    }

    /// <summary>Atomically replaces the scope's snapshot after all paths have been downloaded.</summary>
    public async Task SaveAsync(OrdinaryReplayScope scope, SnapTarget[] targets, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO field_downloaded_snapshots (scope, paths) VALUES ($scope, $paths)
            ON CONFLICT(scope) DO UPDATE SET paths = excluded.paths;
            """;
        command.Parameters.AddWithValue("$scope", scope.StorageKey());
        command.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(targets, DownloadedSnapJson.Default.SnapTargetArray));
        cancellationToken.ThrowIfCancellationRequested();
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string RequireEncryptionKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return key;
    }
}

[JsonSerializable(typeof(SnapTarget[]))]
internal sealed partial class DownloadedSnapJson : JsonSerializerContext;
