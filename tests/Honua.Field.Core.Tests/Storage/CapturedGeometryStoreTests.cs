// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Honua.Field.Core.Tests.Storage;

public sealed class CapturedGeometryStoreTests
{
    [Fact]
    public async Task Reopen_restores_the_last_polygon_and_camera_only_for_the_saving_context()
    {
        var path = Path.Combine(Path.GetTempPath(), $"capture-{Guid.NewGuid():n}.db");
        const string key = "capture-test-key";
        var scope = new CaptureScope("https://field.example", "inspection", 1, "form-v1", "principal-a");
        var polygon = new CapturedGeometry(CapturedGeometryType.Polygon,
            [new(21.3, -157.8), new(21.32, -157.81), new(21.31, -157.83)], new(21.31, -157.81), 12);
        try
        {
            var store = new CapturedGeometryStore(path, key);
            await store.SaveAsync(scope, polygon with { Zoom = 11 });
            await store.SaveAsync(scope, polygon);
            var reopened = new CapturedGeometryStore(path, key);
            var result = Assert.IsType<CapturedGeometry>(await reopened.ReadAsync(scope));
            Assert.Equal(polygon.Type, result.Type);
            Assert.Equal(polygon.Vertices, result.Vertices);
            Assert.Equal(polygon.Center, result.Center);
            Assert.Equal(polygon.Zoom, result.Zoom);
            Assert.Null(await reopened.ReadAsync(scope with { Principal = "principal-b" }));
            Assert.Null(await reopened.ReadAsync(scope with { Form = "form-v2" }));
            Assert.Null(await reopened.ReadAsync(scope with { Layer = 2 }));
            Assert.Null(await reopened.ReadAsync(scope with { Service = "other" }));
            Assert.Null(await reopened.ReadAsync(scope with { Deployment = "https://other.example" }));
            await Assert.ThrowsAsync<SqliteException>(() => new CapturedGeometryStore(path, "wrong").ReadAsync(scope));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                File.Delete(path + suffix);
            }
        }
    }
}
