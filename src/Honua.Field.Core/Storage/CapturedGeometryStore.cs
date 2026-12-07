// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Sdk.Field.Records;
using Microsoft.Data.Sqlite;

namespace Honua.Field.Core.Storage;

/// <summary>The most recently saved capture for one deployment, layer, form and account.</summary>
public sealed record CapturedGeometry(
    CapturedGeometryType Type,
    FieldGeoPoint[] Vertices,
    FieldGeoPoint Center,
    int Zoom,
    GnssCaptureMetadata? GnssMetadata = null);

public sealed record CaptureScope(string Deployment, string Service, int Layer, string Form, string Principal);

public sealed class CapturedGeometryStore : SqliteStoreBase
{
    public CapturedGeometryStore(string databasePath, string encryptionKey) : base(databasePath, encryptionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptionKey);
    }

    protected override string StoreDescription => "captured geometry database";

    protected override async Task CreateSchemaAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS field_captured_geometry (scope TEXT PRIMARY KEY, capture TEXT NOT NULL)";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task SaveAsync(CaptureScope scope, CapturedGeometry capture, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO field_captured_geometry (scope, capture) VALUES ($scope, $capture)
            ON CONFLICT(scope) DO UPDATE SET capture = excluded.capture
            """;
        command.Parameters.AddWithValue("$scope", JsonSerializer.Serialize(scope, CaptureJson.Default.CaptureScope));
        command.Parameters.AddWithValue("$capture", JsonSerializer.Serialize(capture, CaptureJson.Default.CapturedGeometry));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<CapturedGeometry?> ReadAsync(CaptureScope scope, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT capture FROM field_captured_geometry WHERE scope = $scope";
        command.Parameters.AddWithValue("$scope", JsonSerializer.Serialize(scope, CaptureJson.Default.CaptureScope));
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is string json
            ? JsonSerializer.Deserialize(json, CaptureJson.Default.CapturedGeometry) : null;
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CapturedGeometry))]
[JsonSerializable(typeof(CaptureScope))]
[JsonSerializable(typeof(GnssCaptureMetadata))]
internal sealed partial class CaptureJson : JsonSerializerContext;
