// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Honua.Field.Core.Automation.Http;
using Honua.Field.Core.Field;
using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Field.Core.Maps;
using Honua.Field.Core.Sync;
using Honua.Field.Core.Vision;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;
using Honua.Sdk.Geometry;

namespace Honua.Field.Core.Tests.Sync;

public class DeepAuditSyncGeoOfflineTests
{
    private static FormDefinition SampleForm() => new()
    {
        FormId = "f",
        Name = "f",
        Sections =
        [
            new FormSection
            {
                SectionId = "s",
                Label = "s",
                Fields =
                [
                    new FormField { FieldId = "notes", Label = "Notes", Type = FormFieldType.Text },
                    new FormField { FieldId = "tags", Label = "Tags", Type = FormFieldType.MultipleChoice },
                ],
            },
        ],
    };

    private static FieldRecord RecordWith(string id, params (string Key, object? Value)[] values)
    {
        var r = new FieldRecord { RecordId = id, FormId = "f", Status = RecordStatus.Submitted };
        foreach (var (key, value) in values)
        {
            r.Values[key] = value;
        }

        return r;
    }

    [Fact]
    public void RecordConflictDetector_treats_blank_JsonElement_string_as_missing()
    {
        var blankJson = JsonDocument.Parse("\"   \"").RootElement.Clone();
        var local = RecordWith("r1", ("notes", blankJson));
        var server = RecordWith("r1"); // missing

        Assert.False(RecordConflictDetector.Detect(SampleForm(), local, server).HasConflicts);

        var merged = CrdtRecordMerge.ToRecord(
            "r1",
            "f",
            new Dictionary<string, CrdtFieldVersion>
            {
                ["notes"] = new(blankJson, DateTimeOffset.UtcNow, "dev-1"),
            });
        Assert.False(merged.Values.ContainsKey("notes"));
    }

    [Fact]
    public void RecordConflictDetector_matches_JsonElement_array_with_clr_collection()
    {
        var jsonTags = JsonDocument.Parse("[\"a\",\"b\"]").RootElement.Clone();
        var local = RecordWith("r1", ("tags", jsonTags));
        var server = RecordWith("r1", ("tags", new[] { "a", "b" }));

        Assert.False(RecordConflictDetector.Detect(SampleForm(), local, server).HasConflicts);
    }

    [Fact]
    public void SyncAttributeFilter_ordered_comparisons_reject_null_and_NaN()
    {
        var missing = RecordWith("r1");
        var nullDepth = RecordWith("r2", ("depth", null));
        var nanDepth = RecordWith("r3", ("depth", double.NaN));
        var validDepth = RecordWith("r4", ("depth", 5.0));

        foreach (var op in new[] { "<", "<=", ">", ">=" })
        {
            var filter = SyncAttributeFilter.Parse($"depth {op} 10");
            Assert.False(filter.Matches(missing), $"missing should not match depth {op} 10");
            Assert.False(filter.Matches(nullDepth), $"null should not match depth {op} 10");
            Assert.False(filter.Matches(nanDepth), $"NaN should not match depth {op} 10");
        }

        Assert.True(SyncAttributeFilter.Parse("depth < 10").Matches(validDepth));
    }

    [Fact]
    public void FieldValues_AreEqual_matches_same_signed_infinities()
    {
        Assert.True(FieldValues.AreEqual(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(FieldValues.AreEqual(double.NegativeInfinity, double.NegativeInfinity));
        Assert.False(FieldValues.AreEqual(double.PositiveInfinity, double.NegativeInfinity));
        Assert.False(FieldValues.AreEqual(double.NaN, double.NaN));
    }

    [Fact]
    public void OfflineAreaPlanner_detects_cap_exceeded_without_allocating_billions_of_tiles()
    {
        var world = new GeographicBoundingBox(-179.9, -85.0, 179.9, 85.0);
        var plan = OfflineAreaPlanner.Plan(world, 0, 10, maxTiles: 100);

        Assert.True(plan.ExceedsCap);
        Assert.True(plan.Count > 100);
        Assert.True(plan.Count <= 101);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(31)]
    [InlineData(32)]
    public void TileCache_rejects_out_of_range_zoom_levels(int zoom)
    {
        var center = new FieldGeoPoint(0, 0);
        // Tiny bbox avoids looping over trillions of tiles if unguarded zoom=31 wraps max to int.MaxValue.
        var bbox = new GeographicBoundingBox(0, 0, 1e-9, 1e-9);

        Assert.Throws<ArgumentOutOfRangeException>(() => TileCache.TilesNeededForViewport(center, zoom, 800, 600));
        Assert.Throws<ArgumentOutOfRangeException>(() => TileCache.TilesForArea(bbox, zoom, zoom));
    }

    [Fact]
    public void HttpOutboxRetryPolicy_DelayForAttempt_does_not_overflow_or_wrap()
    {
        var policy = new HttpOutboxRetryPolicy(
            MaxAttempts: 50,
            BaseDelay: TimeSpan.FromHours(10),
            MaxDelay: TimeSpan.FromDays(7));

        // 3.6e11 * 2^27 overflows signed 64-bit arithmetic in the unguarded shift*multiply formula.
        Assert.Equal(TimeSpan.FromDays(7), policy.DelayForAttempt(28));
        Assert.Equal(TimeSpan.FromDays(7), policy.DelayForAttempt(31));
        Assert.Equal(TimeSpan.FromDays(7), policy.DelayForAttempt(100));
        Assert.Equal(TimeSpan.FromHours(10), policy.DelayForAttempt(0));
        Assert.Equal(TimeSpan.FromHours(10), policy.DelayForAttempt(-5));
    }

    [Fact]
    public void GpsAverager_rejects_non_finite_coordinates_and_invalid_accuracy()
    {
        var averager = new GpsAverager();

        Assert.Throws<ArgumentOutOfRangeException>(() => averager.Add(new FieldGeoPoint(double.NaN, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => averager.Add(new FieldGeoPoint(0, double.PositiveInfinity)));
        Assert.Throws<ArgumentOutOfRangeException>(() => averager.Add(new FieldGeoPoint(0, 0, double.NaN)));
        Assert.Throws<ArgumentOutOfRangeException>(() => averager.Add(new FieldGeoPoint(0, 0, -1.0)));
        Assert.Equal(0, averager.SampleCount);
    }

    [Fact]
    public void Geofence_and_GeoSnapping_reject_infinite_or_NaN_radii_and_tolerances()
    {
        var center = new FieldGeoPoint(0, 0);

        Assert.Throws<ArgumentOutOfRangeException>(() => new Geofence(center, double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Geofence(center, double.NegativeInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => GeoSnapping.Snap(center, [center], double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => GeoSnapping.Snap(center, [center], double.PositiveInfinity));
    }

    [Fact]
    public void GroundProjection_and_GeoSnapping_reject_polar_or_non_finite_coordinates()
    {
        var pole = new FieldGeoPoint(90.0, 0.0);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GroundProjection.ToGeographic(pole, new GroundOffset(10.0, 0.0)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GroundProjection.ToGeographic(new FieldGeoPoint(0, 0), new GroundOffset(double.NaN, 0.0)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GeoSnapping.Snap(pole, [new FieldGeoPoint(89.9999, 0), new FieldGeoPoint(89.9999, 1)], 20.0));
    }

    [Fact]
    public void NmeaParser_rejects_trailing_garbage_and_non_ascii_characters()
    {
        const string valid = "$GPGGA,123519,4807.038,N,01131.000,E,1,08,0.9,545.4,M,46.9,M,,*47";
        Assert.False(NmeaParser.ValidateChecksum(valid + "EXTRA"));

        // '\u0147' truncates to 0x47 ('G'), colliding with ASCII 'G' if not rejected.
        var nonAscii = "$G\u0150GGA,123519,4807.038,N,01131.000,E,1,08,0.9,545.4,M,46.9,M,,*47";
        Assert.False(NmeaParser.ValidateChecksum(nonAscii));

        // Leading whitespace in checksum and whitespace/sign/exponent in time/lat/lon must be rejected.
        Assert.False(NmeaParser.ValidateChecksum("$A* 4"));
        Assert.Null(NmeaParser.ParseTime("1235 9"));
        Assert.Null(NmeaParser.ParseTime("12351e1"));
        Assert.Null(NmeaParser.ParseTime("1235+9"));
        Assert.Null(NmeaParser.ParseTime("123519."));
        Assert.Null(NmeaParser.ParseLatitude(" 4807.038", "N"));
        Assert.Null(NmeaParser.ParseLatitude("+4807.038", "N"));
        Assert.Null(NmeaParser.ParseLatitude("4.807038e3", "N"));
        Assert.Null(NmeaParser.ParseLongitude("01131.000 ", "E"));
        Assert.Null(NmeaParser.ParseLongitude("1.131e4", "E"));
    }

    [Fact]
    public void GeoSnapping_rejects_non_finite_and_null_candidate_vertices()
    {
        var origin = new FieldGeoPoint(0.0, 0.0);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GeoSnapping.Snap(origin, [new FieldGeoPoint(double.NaN, 0.0)], 5.0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GeoSnapping.Snap(origin, [new FieldGeoPoint(0.0, double.PositiveInfinity)], 5.0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GeoSnapping.Snap(origin, [new FieldGeoPoint(1e308, 0.0)], 5.0));
        Assert.Throws<ArgumentException>(() =>
            GeoSnapping.Snap(origin, new FieldGeoPoint[] { null! }, 5.0));
    }

    [Fact]
    public void GroundProjection_handles_huge_finite_bearing_without_NaN()
    {
        var pose = new CapturePose(new FieldGeoPoint(21.31, -157.81), BearingDegrees: 1e308, HorizontalFovDegrees: 60.0);

        var offset = GroundProjection.OffsetFor(pose, normalizedX: 0.5, groundRangeMeters: 100.0);
        var projected = GroundProjection.ProjectToGround(pose, normalizedX: 0.5, groundRangeMeters: 100.0);

        Assert.True(double.IsFinite(offset.EastMeters));
        Assert.True(double.IsFinite(offset.NorthMeters));
        Assert.Equal(100.0, offset.RangeMeters, 6);
        Assert.True(double.IsFinite(projected.Latitude));
        Assert.True(double.IsFinite(projected.Longitude));
    }
}
