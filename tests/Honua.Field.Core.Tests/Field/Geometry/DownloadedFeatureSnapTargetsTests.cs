// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Sdk.Field.Records;
using Microsoft.Data.Sqlite;
using NetTopologySuite.IO;

namespace Honua.Field.Core.Tests.Field.Geometry;

public class DownloadedFeatureSnapTargetsTests
{
    [Fact]
    public void Keeps_multipart_lines_and_polygon_rings_independent()
    {
        var geometry = new WKTReader().Read("""
            GEOMETRYCOLLECTION (
              POINT (10 20),
              MULTILINESTRING ((11 20, 12 20), (13 20, 14 20)),
              POLYGON ((10 10, 20 10, 20 20, 10 20, 10 10),
                       (12 12, 13 12, 13 13, 12 12)))
            """);

        var paths = DownloadedFeatureSnapTargets.FromGeometry(geometry).ToArray();

        Assert.Equal(5, paths.Length);
        Assert.Equal(new FieldGeoPoint(20, 10), Assert.Single(paths[0].Vertices));
        Assert.Equal(new FieldGeoPoint(20, 12), paths[1].Vertices[^1]);
        Assert.Equal(new FieldGeoPoint(20, 13), paths[2].Vertices[0]);
        Assert.True(paths[3].Closed);
        Assert.Equal(4, paths[3].Vertices.Count);
        Assert.True(paths[4].Closed);
        Assert.Equal(3, paths[4].Vertices.Count);
        Assert.Empty(DownloadedFeatureSnapTargets.FromGeometry(new WKTReader().Read("POINT (181 20)")));
    }

    [Fact]
    public async Task Reopens_the_complete_snapshot_only_for_the_matching_scope()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var target = new GeoServicesTarget("https://example.test/deployment/", "survey", 123);
            var scope = new OrdinaryReplayScope(target, "account:one", "https://native.example.test");
            var point = new FieldGeoPoint(20, 10);
            var path = Path.Combine(directory.FullName, "records.db");
            const string encryptionKey = "installed-device-key";
            var cache = new DownloadedSnapCache(path, encryptionKey);
            await cache.SaveAsync(scope, [new SnapTarget([point])], CancellationToken.None);

            var reopened = new DownloadedSnapCache(path, encryptionKey);
            var read = await reopened.ReadAsync(scope);
            await Assert.ThrowsAsync<SqliteException>(() => new DownloadedSnapCache(path, "wrong-key").ReadAsync(scope));
            Assert.Throws<ArgumentException>(() => new DownloadedSnapCache(path, ""));
            Assert.Equal(point, Assert.Single(Assert.Single(read).Vertices));

            foreach (var other in new[]
            {
                scope with { Principal = "account:two" },
                scope with { Target = target with { LayerId = 124 } },
                scope with { Target = target with { ServiceId = "other" } },
                scope with { Target = target with { BaseUrl = "https://example.test/other" } },
                scope with { NativeBaseUrl = "https://other.example.test" },
            })
            {
                Assert.Empty(await reopened.ReadAsync(other));
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                cache.SaveAsync(scope, [], new CancellationToken(canceled: true)));
            Assert.Equal(point, Assert.Single(Assert.Single(await reopened.ReadAsync(scope)).Vertices));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
