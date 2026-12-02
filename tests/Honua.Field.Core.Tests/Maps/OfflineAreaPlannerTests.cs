// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Maps;
using Honua.Sdk.Field.Records;
using Honua.Sdk.Geometry;

namespace Honua.Field.Core.Tests.Maps;

public class OfflineAreaPlannerTests
{
    [Fact]
    public void Plan_count_matches_TilesForArea()
    {
        var bbox = new GeographicBoundingBox(minLongitude: -157.95, minLatitude: 21.20, maxLongitude: -157.65, maxLatitude: 21.40);
        var plan = OfflineAreaPlanner.Plan(bbox, 12, 15);

        Assert.Equal(TileCache.TilesForArea(bbox, 12, 15).Count, plan.Count);
        Assert.Equal(plan.Tiles.Count, plan.Count);
    }

    [Fact]
    public void Plan_flags_areas_over_the_cap()
    {
        var bbox = new GeographicBoundingBox(minLongitude: -157.95, minLatitude: 21.20, maxLongitude: -157.65, maxLatitude: 21.40);

        var plan = OfflineAreaPlanner.Plan(bbox, 12, 18, maxTiles: 10);

        Assert.True(plan.Count > 10);
        Assert.True(plan.ExceedsCap);
        Assert.Equal(10, plan.MaxTiles);
    }

    [Fact]
    public void Plan_within_cap_does_not_flag()
    {
        var bbox = new GeographicBoundingBox(minLongitude: -157.82, minLatitude: 21.30, maxLongitude: -157.80, maxLatitude: 21.32);

        var plan = OfflineAreaPlanner.Plan(bbox, 12, 13, maxTiles: OfflineAreaPlanner.DefaultMaxTiles);

        Assert.False(plan.ExceedsCap);
        Assert.True(plan.Count >= 1);
    }

    [Fact]
    public void Plan_rejects_non_positive_cap()
    {
        var bbox = new GeographicBoundingBox(0.0, 0.0, 1.0, 1.0);
        Assert.Throws<ArgumentOutOfRangeException>(() => OfflineAreaPlanner.Plan(bbox, 1, 2, maxTiles: 0));
    }

    [Fact]
    public void BoundingBox_from_corners_normalises_order()
    {
        var a = new FieldGeoPoint(21.40, -157.65);
        var b = new FieldGeoPoint(21.20, -157.95);

        var box = GeographicBoundingBoxExtensions.FromCorners(a, b);

        Assert.Equal(21.20, box.MinLatitude);
        Assert.Equal(-157.95, box.MinLongitude);
        Assert.Equal(21.40, box.MaxLatitude);
        Assert.Equal(-157.65, box.MaxLongitude);
    }

    [Fact]
    public void BoundingBox_GetCenter_computes_midpoint_and_handles_antimeridian()
    {
        var honolulu = new GeographicBoundingBox(-158.0, 21.2, -157.6, 21.4);
        var center = honolulu.GetCenter();
        Assert.Equal(21.3, center.Latitude, precision: 6);
        Assert.Equal(-157.8, center.Longitude, precision: 6);

        var crossing = new GeographicBoundingBox(170.0, -10.0, -170.0, 10.0);
        var crossingCenter = crossing.GetCenter();
        Assert.Equal(0.0, crossingCenter.Latitude, precision: 6);
        Assert.Equal(180.0, Math.Abs(crossingCenter.Longitude), precision: 6);
    }

    [Fact]
    public void BoundingBox_rejects_inverted_edges()
    {
        Assert.Throws<ArgumentException>(() => new GeographicBoundingBox(0.0, 10.0, 1.0, 5.0));
    }
}
