// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Field.Geometry.Nmea;

/// <summary>
/// High-accuracy GNSS provenance metadata stamped onto captured locations, geometries,
/// and records: receiver profile, transport, RTK fix quality/classification, accuracy
/// metrics, vertical datum, antenna height, geoid undulation, and corrected orthometric
/// elevation.
/// </summary>
public sealed record GnssCaptureMetadata
{
    /// <summary>Default key in <see cref="FieldRecord.Values"/> used to store serialized GNSS provenance.</summary>
    public const string RecordValuesKey = "_gnssProvenance";

    /// <summary>Built-in receiver profile identifier (e.g. <c>emlid-reach</c>).</summary>
    public required string ReceiverProfileId { get; init; }

    /// <summary>Human-readable receiver profile name (e.g. <c>Emlid Reach</c>).</summary>
    public required string ReceiverProfileName { get; init; }

    /// <summary>Connected hardware device label or product name, when available.</summary>
    public string? ReceiverDeviceName { get; init; }

    /// <summary>Physical transport over which the fix was received.</summary>
    public GnssTransportCapabilities Transport { get; init; }

    /// <summary>Raw NMEA GGA fix quality.</summary>
    public required NmeaFixQuality FixQuality { get; init; }

    /// <summary>Classified RTK / fix quality status.</summary>
    public required GnssFixClassification FixClassification { get; init; }

    /// <summary>Estimated horizontal accuracy (1σ) in metres, when reported.</summary>
    public double? HorizontalAccuracyMeters { get; init; }

    /// <summary>Whether horizontal accuracy came from a GST sentence.</summary>
    public bool HasGstHorizontalAccuracy { get; init; }

    /// <summary>Estimated vertical accuracy (1σ) in metres, when reported.</summary>
    public double? VerticalAccuracyMeters { get; init; }

    /// <summary>Horizontal dilution of precision, when reported.</summary>
    public double? Hdop { get; init; }

    /// <summary>Satellites used in the fix solution, when reported.</summary>
    public int? SatellitesUsed { get; init; }

    /// <summary>Differential correction age in seconds (GGA field 13), when reported.</summary>
    public double? DifferentialAgeSeconds { get; init; }

    /// <summary>Differential base station identifier (GGA field 14), when reported.</summary>
    public string? ReferenceStationId { get; init; }

    /// <summary>Antenna height above ground subtracted from the observation, in metres.</summary>
    public double AntennaHeightMeters { get; init; }

    /// <summary>Geoid undulation applied during elevation reduction, in metres.</summary>
    public double? GeoidUndulationMeters { get; init; }

    /// <summary>Antenna ellipsoidal elevation above WGS84 ellipsoid, in metres.</summary>
    public double? EllipsoidalElevationMeters { get; init; }

    /// <summary>Corrected ground orthometric elevation, in metres.</summary>
    public double? OrthometricElevationMeters { get; init; }

    /// <summary>Whether the geoid undulation came from NMEA GGA rather than a manual override.</summary>
    public bool UsedGgaGeoidSeparation { get; init; }

    /// <summary>Vertical datum label for the corrected elevation.</summary>
    public string VerticalDatum { get; init; } = GnssVerticalConfiguration.DefaultVerticalDatum;

    /// <summary>UTC timestamp of the GNSS fix, when available.</summary>
    public DateTimeOffset? FixTimestampUtc { get; init; }

    /// <summary>
    /// Builds capture provenance metadata from an assembled <see cref="NmeaFix"/>,
    /// selected <see cref="GnssReceiverProfile"/>, and optional vertical reduction configuration.
    /// </summary>
    /// <param name="fix">Captured GNSS fix.</param>
    /// <param name="profile">Selected receiver profile.</param>
    /// <param name="verticalConfiguration">Optional antenna-height / geoid configuration.</param>
    /// <param name="transport">Transport that delivered the fix.</param>
    /// <param name="deviceName">Optional device label.</param>
    /// <returns>Complete capture provenance metadata.</returns>
    public static GnssCaptureMetadata FromFix(
        NmeaFix fix,
        GnssReceiverProfile profile,
        GnssVerticalConfiguration? verticalConfiguration = null,
        GnssTransportCapabilities transport = GnssTransportCapabilities.None,
        string? deviceName = null)
    {
        ArgumentNullException.ThrowIfNull(fix);
        ArgumentNullException.ThrowIfNull(profile);

        var config = (verticalConfiguration ?? GnssVerticalConfiguration.Default).Validate();
        var elevation = GnssElevationCalculator.CalculateFromFix(fix, config);

        return new GnssCaptureMetadata
        {
            ReceiverProfileId = profile.Id,
            ReceiverProfileName = profile.DisplayName,
            ReceiverDeviceName = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName.Trim(),
            Transport = transport,
            FixQuality = fix.Quality,
            FixClassification = GnssFixClassifier.Classify(fix),
            HorizontalAccuracyMeters = fix.HorizontalAccuracyMeters,
            HasGstHorizontalAccuracy = fix.HasGstHorizontalAccuracy,
            VerticalAccuracyMeters = fix.VerticalAccuracyMeters,
            Hdop = fix.Hdop,
            SatellitesUsed = fix.SatellitesUsed,
            DifferentialAgeSeconds = fix.DifferentialAgeSeconds,
            ReferenceStationId = fix.ReferenceStationId,
            AntennaHeightMeters = config.AntennaHeightMeters,
            GeoidUndulationMeters = elevation?.GeoidUndulationMeters ?? config.GeoidUndulationOverrideMeters ?? fix.GeoidSeparationMeters,
            EllipsoidalElevationMeters = elevation?.EllipsoidalElevationMeters ?? fix.EllipsoidalAltitudeMeters,
            OrthometricElevationMeters = elevation?.OrthometricElevationMeters,
            UsedGgaGeoidSeparation = elevation?.UsedGgaGeoidSeparation ?? false,
            VerticalDatum = elevation?.VerticalDatum ?? config.VerticalDatum,
            FixTimestampUtc = fix.Timestamp,
        };
    }

    /// <summary>Serializes this provenance metadata to compact JSON.</summary>
    /// <returns>JSON payload.</returns>
    public string ToJson() => JsonSerializer.Serialize(this, GnssCaptureMetadataJson.Default.GnssCaptureMetadata);

    /// <summary>Deserializes provenance metadata from JSON produced by <see cref="ToJson"/>.</summary>
    /// <param name="json">JSON string.</param>
    /// <returns>The deserialized metadata.</returns>
    public static GnssCaptureMetadata FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(json, GnssCaptureMetadataJson.Default.GnssCaptureMetadata)
            ?? throw new JsonException("GnssCaptureMetadata JSON deserialized to null.");
    }

    /// <summary>
    /// Stamps this GNSS provenance metadata onto a <see cref="FieldRecord"/> under
    /// <paramref name="metadataKey"/> (default <see cref="RecordValuesKey"/>).
    /// </summary>
    /// <param name="record">Target field record.</param>
    /// <param name="metadataKey">Optional key override in <see cref="FieldRecord.Values"/>.</param>
    public void StampOnto(FieldRecord record, string? metadataKey = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        var key = string.IsNullOrWhiteSpace(metadataKey) ? RecordValuesKey : metadataKey.Trim();
        record.Values[key] = ToJson();
    }

    /// <summary>Reads stamped GNSS provenance metadata from a <see cref="FieldRecord"/>, if present.</summary>
    /// <param name="record">Field record to inspect.</param>
    /// <param name="metadataKey">Optional key override in <see cref="FieldRecord.Values"/>.</param>
    /// <returns>The deserialized metadata, or <see langword="null"/> when absent or invalid.</returns>
    public static GnssCaptureMetadata? TryReadFrom(FieldRecord record, string? metadataKey = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        var key = string.IsNullOrWhiteSpace(metadataKey) ? RecordValuesKey : metadataKey.Trim();
        if (!record.Values.TryGetValue(key, out var raw) || raw is null)
        {
            return null;
        }

        if (raw is GnssCaptureMetadata existing)
        {
            return existing;
        }

        if (raw is string json && !string.IsNullOrWhiteSpace(json))
        {
            try
            {
                return FromJson(json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GnssCaptureMetadata))]
internal sealed partial class GnssCaptureMetadataJson : JsonSerializerContext;
