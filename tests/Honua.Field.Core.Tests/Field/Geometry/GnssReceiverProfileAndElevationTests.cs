// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Field.Core.Storage;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Tests.Field.Geometry;

public sealed class GnssReceiverProfileAndElevationTests
{
    private static string Nmea(string body)
    {
        byte cs = 0;
        foreach (var c in body)
        {
            cs ^= (byte)c;
        }

        return $"${body}*{cs:X2}";
    }

    // ---- Receiver profiles -------------------------------------------------

    [Fact]
    public void Built_in_registry_contains_all_four_receiver_profiles_with_capabilities()
    {
        Assert.Equal(4, GnssReceiverProfiles.All.Count);
        Assert.Contains(GnssReceiverProfiles.All, p => p.Id == "emlid-reach" && p.DisplayName == "Emlid Reach");
        Assert.Contains(GnssReceiverProfiles.All, p => p.Id == "bad-elf" && p.DisplayName == "Bad Elf");
        Assert.Contains(GnssReceiverProfiles.All, p => p.Id == "leica" && p.DisplayName == "Leica");
        Assert.Contains(GnssReceiverProfiles.All, p => p.Id == "generic-nmea" && p.DisplayName == "Generic NMEA");

        foreach (var profile in GnssReceiverProfiles.All)
        {
            Assert.True(profile.DefaultBaudRate >= 4800);
            Assert.Contains(profile.DefaultBaudRate, profile.SupportedBaudRates);
            Assert.True(profile.SupportsTransport(GnssTransportCapabilities.BluetoothSpp));
            Assert.True(profile.SupportsTransport(GnssTransportCapabilities.AndroidUsbSerial));
            Assert.False(profile.SupportsTransport(GnssTransportCapabilities.None));
            Assert.False(string.IsNullOrWhiteSpace(profile.Notes));
        }

        Assert.True(GnssReceiverProfiles.EmlidReach.SupportsRtk);
        Assert.Equal(GnssCorrectionMode.NtripRtk, GnssReceiverProfiles.EmlidReach.RecommendedCorrectionMode);
        Assert.True(GnssReceiverProfiles.BadElf.SupportsRtk);
        Assert.True(GnssReceiverProfiles.Leica.SupportsRtk);
        Assert.False(GnssReceiverProfiles.GenericNmea.SupportsRtk);
        Assert.Equal(GnssCorrectionMode.SbasDgps, GnssReceiverProfiles.GenericNmea.RecommendedCorrectionMode);
    }

    [Theory]
    [InlineData("emlid-reach", "Emlid Reach")]
    [InlineData(" BAD-ELF ", "Bad Elf")]
    [InlineData("Leica", "Leica")]
    [InlineData("generic-nmea", "Generic NMEA")]
    public void TryGetById_resolves_profiles_case_insensitively(string id, string expectedName)
    {
        Assert.True(GnssReceiverProfiles.TryGetById(id, out var profile));
        Assert.NotNull(profile);
        Assert.Equal(expectedName, profile.DisplayName);
        Assert.Equal(profile, GnssReceiverProfiles.GetByIdOrDefault(id));
    }

    [Fact]
    public void Unknown_or_blank_profile_id_falls_back_to_generic_nmea()
    {
        Assert.False(GnssReceiverProfiles.TryGetById(null, out _));
        Assert.False(GnssReceiverProfiles.TryGetById("   ", out _));
        Assert.False(GnssReceiverProfiles.TryGetById("nonexistent", out _));
        Assert.Equal(GnssReceiverProfiles.GenericNmea, GnssReceiverProfiles.GetByIdOrDefault("unknown"));
        Assert.Equal(4, GnssReceiverProfiles.ForTransport(GnssTransportCapabilities.AndroidUsbSerial).Count);
        Assert.Empty(GnssReceiverProfiles.ForTransport(GnssTransportCapabilities.None));
    }

    [Theory]
    [InlineData("Reach RS3 (00:11:22)", "emlid-reach")]
    [InlineData("Emlid Reach M2", "emlid-reach")]
    [InlineData("Bad Elf Flex Mini", "bad-elf")]
    [InlineData("Leica Zeno FLX100", "leica")]
    [InlineData("GG04 plus", "leica")]
    [InlineData("u-blox ZED-F9P", "generic-nmea")]
    [InlineData(null, "generic-nmea")]
    public void MatchDeviceName_infers_expected_profile(string? name, string expectedId)
    {
        Assert.Equal(expectedId, GnssReceiverProfiles.MatchDeviceName(name).Id);
    }

    // ---- Fix classification ------------------------------------------------

    [Theory]
    [InlineData(NmeaFixQuality.RtkFixed, GnssFixClassification.RtkFixed, "RTK Fixed")]
    [InlineData(NmeaFixQuality.RtkFloat, GnssFixClassification.RtkFloat, "RTK Float")]
    [InlineData(NmeaFixQuality.Differential, GnssFixClassification.Dgps, "DGPS")]
    [InlineData(NmeaFixQuality.Autonomous, GnssFixClassification.Gps, "GPS")]
    [InlineData(NmeaFixQuality.PpsFix, GnssFixClassification.Gps, "GPS")]
    [InlineData(NmeaFixQuality.None, GnssFixClassification.Invalid, "Invalid")]
    [InlineData(NmeaFixQuality.Estimated, GnssFixClassification.Invalid, "Invalid")]
    [InlineData(NmeaFixQuality.Manual, GnssFixClassification.Invalid, "Invalid")]
    [InlineData(NmeaFixQuality.Simulation, GnssFixClassification.Invalid, "Invalid")]
    public void Fix_classifier_maps_all_nmea_qualities_and_labels(
        NmeaFixQuality quality,
        GnssFixClassification expected,
        string expectedLabel)
    {
        Assert.Equal(expected, GnssFixClassifier.Classify(quality));
        Assert.Equal(expectedLabel, GnssFixClassifier.DisplayLabel(expected));

        var withCoords = new NmeaFix { Quality = quality, Latitude = 48.1, Longitude = 11.5 };
        Assert.Equal(expected, withCoords.Classification);
        Assert.Equal(expectedLabel, GnssFixClassifier.DisplayLabel(withCoords));
    }

    [Fact]
    public void Fix_classifier_treats_fix_without_coordinates_as_invalid()
    {
        var noCoords = new NmeaFix { Quality = NmeaFixQuality.RtkFixed };
        Assert.Equal(GnssFixClassification.Invalid, GnssFixClassifier.Classify(noCoords));
        Assert.Equal("Invalid", GnssFixClassifier.DisplayLabel(noCoords));
    }

    // ---- NMEA GGA geoid separation & differential metadata -----------------

    [Fact]
    public void Nmea_assembler_extracts_gga_geoid_separation_diff_age_and_station_id()
    {
        var asm = new NmeaFixAssembler();
        asm.Process(Nmea("GNGGA,140730.00,4807.0380,N,01131.0000,E,4,14,0.6,545.4,M,46.9,M,1.2,0042"));

        var fix = asm.Current;
        Assert.Equal(545.4, fix.AltitudeMeters!.Value, 3);
        Assert.Equal(46.9, fix.GeoidSeparationMeters!.Value, 3);
        Assert.Equal(592.3, fix.EllipsoidalAltitudeMeters!.Value, 3);
        Assert.Equal(1.2, fix.DifferentialAgeSeconds!.Value, 3);
        Assert.Equal("0042", fix.ReferenceStationId);

        asm.Reset();
        Assert.Null(asm.Current.GeoidSeparationMeters);
        Assert.Null(asm.Current.EllipsoidalAltitudeMeters);
        Assert.Null(asm.Current.DifferentialAgeSeconds);
        Assert.Null(asm.Current.ReferenceStationId);
    }

    [Fact]
    public void Nmea_assembler_ignores_non_meter_geoid_units()
    {
        var asm = new NmeaFixAssembler();
        asm.Process(Nmea("GNGGA,140730.00,4807.0380,N,01131.0000,E,4,14,0.6,545.4,M,153.9,F,1.2,0042"));

        Assert.Null(asm.Current.GeoidSeparationMeters);
        Assert.Null(asm.Current.EllipsoidalAltitudeMeters);
    }

    // ---- Antenna-height & geoid offset elevation math ----------------------

    [Theory]
    [InlineData(100.0, 20.0, 2.0, 78.0)]
    [InlineData(592.3, 46.9, 1.8, 543.6)]
    [InlineData(12.5, -31.4, 2.0, 41.9)]
    [InlineData(0.0, 0.0, 0.0, 0.0)]
    public void ComputeOrthometric_applies_exact_ellipsoidal_geoid_antenna_formula(
        double ellipsoidal,
        double geoid,
        double antennaHeight,
        double expectedOrthometric)
    {
        var result = GnssElevationCalculator.ComputeOrthometric(ellipsoidal, geoid, antennaHeight, "NAVD88");

        Assert.Equal(expectedOrthometric, result.OrthometricElevationMeters, 6);
        Assert.Equal(ellipsoidal, result.EllipsoidalElevationMeters, 6);
        Assert.Equal(geoid, result.GeoidUndulationMeters, 6);
        Assert.Equal(antennaHeight, result.AntennaHeightMeters, 6);
        Assert.Equal("NAVD88", result.VerticalDatum);
        Assert.False(result.UsedGgaGeoidSeparation);
    }

    [Fact]
    public void CalculateFromFix_uses_gga_geoid_separation_when_present_and_allows_override()
    {
        var asm = new NmeaFixAssembler();
        asm.Process(Nmea("GNGGA,140730.00,4807.0380,N,01131.0000,E,4,14,0.6,545.4,M,46.9,M,1.0,0000"));
        var fix = asm.Current;

        var withGga = GnssElevationCalculator.CalculateFromFix(
            fix,
            new GnssVerticalConfiguration { AntennaHeightMeters = 2.0 });

        Assert.NotNull(withGga);
        Assert.True(withGga.UsedGgaGeoidSeparation);
        Assert.Equal(592.3, withGga.EllipsoidalElevationMeters, 3);
        Assert.Equal(46.9, withGga.GeoidUndulationMeters, 3);
        Assert.Equal(543.4, withGga.OrthometricElevationMeters, 3);

        // Local geoid model override (e.g. GEOID18 N = 47.2m) replaces receiver's 46.9m N.
        var withOverride = GnssElevationCalculator.CalculateFromFix(
            fix,
            new GnssVerticalConfiguration
            {
                AntennaHeightMeters = 2.0,
                GeoidUndulationOverrideMeters = 47.2,
                VerticalDatum = "NAVD88 (GEOID18)",
            });

        Assert.NotNull(withOverride);
        Assert.False(withOverride.UsedGgaGeoidSeparation);
        Assert.Equal(592.3, withOverride.EllipsoidalElevationMeters, 3);
        Assert.Equal(47.2, withOverride.GeoidUndulationMeters, 3);
        Assert.Equal(543.1, withOverride.OrthometricElevationMeters, 3);
        Assert.Equal("NAVD88 (GEOID18)", withOverride.VerticalDatum);
    }

    [Fact]
    public void CalculateFromFix_handles_missing_gga_geoid_and_missing_altitude()
    {
        var fixWithoutGeoid = new NmeaFix
        {
            Quality = NmeaFixQuality.RtkFixed,
            Latitude = 21.3,
            Longitude = -157.8,
            AltitudeMeters = 100.0,
        };

        var reduced = GnssElevationCalculator.CalculateFromFix(
            fixWithoutGeoid,
            new GnssVerticalConfiguration { AntennaHeightMeters = 1.5, GeoidUndulationOverrideMeters = 15.0 });

        Assert.NotNull(reduced);
        Assert.Equal(83.5, reduced.OrthometricElevationMeters, 6);
        Assert.False(reduced.UsedGgaGeoidSeparation);

        var noAltitude = new NmeaFix { Quality = NmeaFixQuality.RtkFixed, Latitude = 21.3, Longitude = -157.8 };
        Assert.Null(GnssElevationCalculator.CalculateFromFix(noAltitude));
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(50.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Rejects_negative_or_absurd_antenna_heights(double badAntennaHeight)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GnssElevationCalculator.ComputeOrthometric(100.0, 0.0, badAntennaHeight));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new GnssVerticalConfiguration { AntennaHeightMeters = badAntennaHeight }.Validate());
    }

    [Theory]
    [InlineData(-150.1)]
    [InlineData(150.1)]
    [InlineData(double.NaN)]
    public void Rejects_absurd_geoid_undulation_values(double badGeoid)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GnssElevationCalculator.ComputeOrthometric(100.0, badGeoid, 2.0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new GnssVerticalConfiguration { GeoidUndulationOverrideMeters = badGeoid }.Validate());
    }

    [Theory]
    [InlineData(-1000.1)]
    [InlineData(15000.1)]
    [InlineData(double.NegativeInfinity)]
    public void Rejects_absurd_ellipsoidal_elevations(double badElevation)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GnssElevationCalculator.ComputeOrthometric(badElevation, 0.0, 2.0));
    }

    [Fact]
    public void Rejects_blank_vertical_datum()
    {
        Assert.Throws<ArgumentException>(() =>
            GnssElevationCalculator.ComputeOrthometric(100.0, 0.0, 2.0, "   "));
        Assert.Throws<ArgumentException>(() =>
            new GnssVerticalConfiguration { VerticalDatum = "" }.Validate());
    }

    [Theory]
    [InlineData("-9999.0", "46.9")]
    [InlineData("99999.0", "46.9")]
    [InlineData("545.4", "500.0")]
    [InlineData("545.4", "-500.0")]
    public void Out_of_range_receiver_altitude_or_geoid_degrades_safely_without_throwing(
        string altitude,
        string geoid)
    {
        var asm = new NmeaFixAssembler();
        asm.Process(Nmea($"GNGGA,140730.00,4807.0380,N,01131.0000,E,4,14,0.6,{altitude},M,{geoid},M,1.0,0000"));
        var fix = asm.Current;

        Assert.False(GnssElevationCalculator.TryCalculateFromFix(fix, GnssVerticalConfiguration.Default, out var reduced));
        Assert.Null(reduced);

        var metadata = GnssCaptureMetadata.FromFix(
            fix,
            GnssReceiverProfiles.EmlidReach,
            new GnssVerticalConfiguration { AntennaHeightMeters = 2.0 });

        Assert.Null(metadata.OrthometricElevationMeters);
        Assert.Null(metadata.EllipsoidalElevationMeters);
        Assert.Null(metadata.GeoidUndulationMeters);
        Assert.False(metadata.UsedGgaGeoidSeparation);
        Assert.Equal(GnssFixClassification.RtkFixed, metadata.FixClassification);

        // User vertical configuration validation remains strict.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GnssElevationCalculator.TryCalculateFromFix(
                fix,
                new GnssVerticalConfiguration { AntennaHeightMeters = -1.0 },
                out _));
    }

    // ---- Provenance metadata stamping & storage round-trip -----------------

    [Fact]
    public async Task Capture_metadata_stamps_onto_record_session_and_captured_geometry_store()
    {
        var asm = new NmeaFixAssembler();
        asm.Process(Nmea("GNRMC,140730.00,A,4807.0380,N,01131.0000,E,0.0,0.0,011226,,,R"));
        asm.Process(Nmea("GNGGA,140730.00,4807.0380,N,01131.0000,E,4,16,0.5,545.4,M,46.9,M,1.0,0007"));
        asm.Process(Nmea("GNGST,140730.00,0.005,0.012,0.011,45.0,0.010,0.010,0.018"));

        var metadata = GnssCaptureMetadata.FromFix(
            asm.Current,
            GnssReceiverProfiles.EmlidReach,
            new GnssVerticalConfiguration { AntennaHeightMeters = 2.0, VerticalDatum = "EGM2008" },
            GnssTransportCapabilities.AndroidUsbSerial,
            "Reach RS3");

        Assert.Equal("emlid-reach", metadata.ReceiverProfileId);
        Assert.Equal("Emlid Reach", metadata.ReceiverProfileName);
        Assert.Equal("Reach RS3", metadata.ReceiverDeviceName);
        Assert.Equal(GnssTransportCapabilities.AndroidUsbSerial, metadata.Transport);
        Assert.Equal(GnssFixClassification.RtkFixed, metadata.FixClassification);
        Assert.Equal(543.4, metadata.OrthometricElevationMeters!.Value, 3);
        Assert.Equal(592.3, metadata.EllipsoidalElevationMeters!.Value, 3);
        Assert.Equal(46.9, metadata.GeoidUndulationMeters!.Value, 3);
        Assert.Equal(2.0, metadata.AntennaHeightMeters, 3);
        Assert.Equal("EGM2008", metadata.VerticalDatum);
        Assert.Equal("0007", metadata.ReferenceStationId);

        var session = new GeometryCaptureSession(CapturedGeometryType.Point);
        session.SetGnssMetadata(metadata);
        session.AddVertex(asm.Current.ToFieldGeoPoint());

        var record = new FieldRecord { RecordId = "rec-1", FormId = "survey-point" };
        session.ApplyTo(record, "geom");

        var roundTripped = GnssCaptureMetadata.TryReadFrom(record);
        Assert.Equal(metadata, roundTripped);

        // Corrupt JSON in record returns null cleanly instead of throwing.
        record.Values[GnssCaptureMetadata.RecordValuesKey] = "{not-json";
        Assert.Null(GnssCaptureMetadata.TryReadFrom(record));

        // Round-trip through encrypted CapturedGeometryStore.
        var dbPath = Path.Combine(Path.GetTempPath(), $"gnss-geom-{Guid.NewGuid():N}.db");
        try
        {
            var store = new CapturedGeometryStore(dbPath, "test-secret-key");
            var scope = new CaptureScope("https://example.test", "svc", 0, "survey-point", "crew-1");
            var capture = new CapturedGeometry(
                CapturedGeometryType.Point,
                [asm.Current.ToFieldGeoPoint()],
                asm.Current.ToFieldGeoPoint(),
                18,
                metadata);

            await store.SaveAsync(scope, capture);
            var loaded = await store.ReadAsync(scope);

            Assert.NotNull(loaded);
            Assert.Equal(metadata, loaded.GnssMetadata);
        }
        finally
        {
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }
}
