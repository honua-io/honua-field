// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

namespace Honua.Field.Core.Field.Geometry.Nmea;

/// <summary>
/// Vertical reduction parameters applied to a GNSS receiver altitude reading:
/// antenna pole/rod height above the ground mark, optional manual geoid undulation
/// override, and vertical datum label for capture provenance.
/// </summary>
public sealed record GnssVerticalConfiguration
{
    /// <summary>Default vertical datum label when none is explicitly configured.</summary>
    public const string DefaultVerticalDatum = "EGM96 / MSL";

    /// <summary>Maximum allowed antenna pole or mast height in metres.</summary>
    public const double MaxAntennaHeightMeters = 50.0;

    /// <summary>Minimum plausible Earth geoid undulation in metres.</summary>
    public const double MinGeoidUndulationMeters = -150.0;

    /// <summary>Maximum plausible Earth geoid undulation in metres.</summary>
    public const double MaxGeoidUndulationMeters = 150.0;

    /// <summary>Minimum plausible ellipsoidal elevation in metres (below Dead Sea with margin).</summary>
    public const double MinEllipsoidalElevationMeters = -1000.0;

    /// <summary>Maximum plausible ellipsoidal elevation in metres (above Mount Everest with airborne margin).</summary>
    public const double MaxEllipsoidalElevationMeters = 15000.0;

    /// <summary>Default configuration: zero antenna height, use NMEA GGA geoid separation when present.</summary>
    public static GnssVerticalConfiguration Default { get; } = new();

    /// <summary>Vertical height from the ground point to the GNSS antenna phase center, in metres (&gt;= 0).</summary>
    public double AntennaHeightMeters { get; init; }

    /// <summary>
    /// Optional manual geoid undulation <c>N</c> (height of geoid above WGS84 ellipsoid, in metres).
    /// When <see langword="null"/>, the receiver's NMEA GGA geoid separation field is used when present.
    /// </summary>
    public double? GeoidUndulationOverrideMeters { get; init; }

    /// <summary>Vertical datum label stamped onto captured elevation provenance.</summary>
    public string VerticalDatum { get; init; } = DefaultVerticalDatum;

    /// <summary>
    /// Validates all configured parameters, rejecting negative or absurd antenna heights,
    /// non-finite values, out-of-range geoid undulations, or blank datum labels.
    /// </summary>
    /// <returns>This configuration, with <see cref="VerticalDatum"/> trimmed.</returns>
    public GnssVerticalConfiguration Validate()
    {
        GnssElevationCalculator.ValidateAntennaHeight(AntennaHeightMeters);
        if (GeoidUndulationOverrideMeters is { } geoid)
        {
            GnssElevationCalculator.ValidateGeoidUndulation(geoid);
        }

        if (string.IsNullOrWhiteSpace(VerticalDatum))
        {
            throw new ArgumentException("Vertical datum cannot be blank.", nameof(VerticalDatum));
        }

        var trimmedDatum = VerticalDatum.Trim();
        return ReferenceEquals(trimmedDatum, VerticalDatum) ? this : this with { VerticalDatum = trimmedDatum };
    }
}

/// <summary>
/// Result of reducing a GNSS elevation observation to ground orthometric elevation using
/// <c>orthometricElevation = ellipsoidalElevation - geoidUndulation - antennaHeight</c>.
/// </summary>
public sealed record CorrectedElevationResult
{
    /// <summary>Reduced ground orthometric elevation in metres.</summary>
    public required double OrthometricElevationMeters { get; init; }

    /// <summary>Antenna ellipsoidal elevation above WGS84 ellipsoid in metres.</summary>
    public required double EllipsoidalElevationMeters { get; init; }

    /// <summary>Geoid undulation (<c>N</c>, geoid height above WGS84 ellipsoid) applied, in metres.</summary>
    public required double GeoidUndulationMeters { get; init; }

    /// <summary>Antenna height above the ground mark subtracted from the solution, in metres.</summary>
    public required double AntennaHeightMeters { get; init; }

    /// <summary>Vertical datum label describing the orthometric elevation.</summary>
    public required string VerticalDatum { get; init; }

    /// <summary>Whether the geoid undulation came from the NMEA GGA sentence rather than a manual override or zero default.</summary>
    public required bool UsedGgaGeoidSeparation { get; init; }
}

/// <summary>
/// Pure elevation calculator implementing antenna-height and geoid-offset reductions:
/// <c>orthometricElevation = ellipsoidalElevation - geoidUndulation - antennaHeight</c>.
/// </summary>
public static class GnssElevationCalculator
{
    /// <summary>
    /// Computes ground orthometric elevation from an ellipsoidal elevation, geoid undulation,
    /// and antenna height using <c>orthometricElevation = ellipsoidalElevation - geoidUndulation - antennaHeight</c>.
    /// </summary>
    /// <param name="ellipsoidalElevationMeters">Ellipsoidal height at the antenna phase center (metres).</param>
    /// <param name="geoidUndulationMeters">Geoid separation <c>N</c> (height of geoid above ellipsoid, metres).</param>
    /// <param name="antennaHeightMeters">Antenna pole/rod height above the ground mark (metres, &gt;= 0).</param>
    /// <param name="verticalDatum">Vertical datum label for provenance.</param>
    /// <param name="usedGgaGeoidSeparation">Whether <paramref name="geoidUndulationMeters"/> originated from NMEA GGA.</param>
    /// <returns>The validated elevation reduction result.</returns>
    public static CorrectedElevationResult ComputeOrthometric(
        double ellipsoidalElevationMeters,
        double geoidUndulationMeters,
        double antennaHeightMeters,
        string verticalDatum = GnssVerticalConfiguration.DefaultVerticalDatum,
        bool usedGgaGeoidSeparation = false)
    {
        ValidateEllipsoidalElevation(ellipsoidalElevationMeters);
        ValidateGeoidUndulation(geoidUndulationMeters);
        ValidateAntennaHeight(antennaHeightMeters);

        if (string.IsNullOrWhiteSpace(verticalDatum))
        {
            throw new ArgumentException("Vertical datum cannot be blank.", nameof(verticalDatum));
        }

        var orthometric = ellipsoidalElevationMeters - geoidUndulationMeters - antennaHeightMeters;
        return new CorrectedElevationResult
        {
            OrthometricElevationMeters = orthometric,
            EllipsoidalElevationMeters = ellipsoidalElevationMeters,
            GeoidUndulationMeters = geoidUndulationMeters,
            AntennaHeightMeters = antennaHeightMeters,
            VerticalDatum = verticalDatum.Trim(),
            UsedGgaGeoidSeparation = usedGgaGeoidSeparation,
        };
    }

    /// <summary>
    /// Calculates the antenna-height and geoid-offset corrected ground elevation from an
    /// assembled <see cref="NmeaFix"/>. When the NMEA GGA sentence supplies geoid separation
    /// (<see cref="NmeaFix.GeoidSeparationMeters"/>), the antenna ellipsoidal elevation is
    /// reconstructed as <c>AltitudeMeters + GeoidSeparationMeters</c> and reduced using either
    /// <see cref="GnssVerticalConfiguration.GeoidUndulationOverrideMeters"/> or the GGA geoid separation.
    /// </summary>
    /// <param name="fix">Assembled NMEA fix.</param>
    /// <param name="configuration">Optional vertical reduction settings; defaults to <see cref="GnssVerticalConfiguration.Default"/>.</param>
    /// <returns>The corrected elevation result, or <see langword="null"/> when the fix has no altitude.</returns>
    public static CorrectedElevationResult? CalculateFromFix(
        NmeaFix fix,
        GnssVerticalConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(fix);
        var config = (configuration ?? GnssVerticalConfiguration.Default).Validate();

        if (fix.AltitudeMeters is not { } reportedAltitude)
        {
            return null;
        }

        if (fix.GeoidSeparationMeters is { } ggaGeoid)
        {
            ValidateGeoidUndulation(ggaGeoid);
            var ellipsoidal = reportedAltitude + ggaGeoid;
            var usedGga = config.GeoidUndulationOverrideMeters is null;
            var geoid = config.GeoidUndulationOverrideMeters ?? ggaGeoid;
            return ComputeOrthometric(
                ellipsoidal,
                geoid,
                config.AntennaHeightMeters,
                config.VerticalDatum,
                usedGga);
        }

        // GGA omitted geoid separation: apply the configured override (or 0 when absent) directly.
        var appliedGeoid = config.GeoidUndulationOverrideMeters ?? 0.0;
        return ComputeOrthometric(
            reportedAltitude,
            appliedGeoid,
            config.AntennaHeightMeters,
            config.VerticalDatum,
            usedGgaGeoidSeparation: false);
    }

    /// <summary>
    /// Non-throwing variant of <see cref="CalculateFromFix"/> for live receiver telemetry:
    /// still validates user-supplied <paramref name="configuration"/> strictly, but degrades
    /// safely to <see langword="false"/> (<paramref name="result"/> = <see langword="null"/>)
    /// when an untrusted or pre-lock receiver emits an out-of-range altitude or geoid separation.
    /// </summary>
    /// <param name="fix">Assembled NMEA fix.</param>
    /// <param name="configuration">Optional vertical reduction settings; defaults to <see cref="GnssVerticalConfiguration.Default"/>.</param>
    /// <param name="result">Reduced ground elevation when receiver telemetry is within physical bounds; otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when a valid corrected elevation was computed.</returns>
    public static bool TryCalculateFromFix(
        NmeaFix fix,
        GnssVerticalConfiguration? configuration,
        out CorrectedElevationResult? result)
    {
        ArgumentNullException.ThrowIfNull(fix);
        var config = (configuration ?? GnssVerticalConfiguration.Default).Validate();

        if (fix.AltitudeMeters is not { } reportedAltitude || !double.IsFinite(reportedAltitude))
        {
            result = null;
            return false;
        }

        double ellipsoidal;
        double geoid;
        bool usedGga;

        if (fix.GeoidSeparationMeters is { } ggaGeoid)
        {
            if (!IsValidGeoidUndulation(ggaGeoid))
            {
                result = null;
                return false;
            }

            ellipsoidal = reportedAltitude + ggaGeoid;
            usedGga = config.GeoidUndulationOverrideMeters is null;
            geoid = config.GeoidUndulationOverrideMeters ?? ggaGeoid;
        }
        else
        {
            ellipsoidal = reportedAltitude;
            geoid = config.GeoidUndulationOverrideMeters ?? 0.0;
            usedGga = false;
        }

        if (!IsValidEllipsoidalElevation(ellipsoidal))
        {
            result = null;
            return false;
        }

        result = ComputeOrthometric(
            ellipsoidal,
            geoid,
            config.AntennaHeightMeters,
            config.VerticalDatum,
            usedGga);
        return true;
    }

    internal static bool IsValidGeoidUndulation(double geoidUndulationMeters)
        => double.IsFinite(geoidUndulationMeters)
            && geoidUndulationMeters >= GnssVerticalConfiguration.MinGeoidUndulationMeters
            && geoidUndulationMeters <= GnssVerticalConfiguration.MaxGeoidUndulationMeters;

    internal static bool IsValidEllipsoidalElevation(double ellipsoidalElevationMeters)
        => double.IsFinite(ellipsoidalElevationMeters)
            && ellipsoidalElevationMeters >= GnssVerticalConfiguration.MinEllipsoidalElevationMeters
            && ellipsoidalElevationMeters <= GnssVerticalConfiguration.MaxEllipsoidalElevationMeters;

    internal static void ValidateAntennaHeight(double antennaHeightMeters)
    {
        if (!double.IsFinite(antennaHeightMeters)
            || antennaHeightMeters < 0
            || antennaHeightMeters > GnssVerticalConfiguration.MaxAntennaHeightMeters)
        {
            throw new ArgumentOutOfRangeException(
                nameof(antennaHeightMeters),
                antennaHeightMeters,
                $"Antenna height must be between 0 and {GnssVerticalConfiguration.MaxAntennaHeightMeters} metres.");
        }
    }

    internal static void ValidateGeoidUndulation(double geoidUndulationMeters)
    {
        if (!double.IsFinite(geoidUndulationMeters)
            || geoidUndulationMeters < GnssVerticalConfiguration.MinGeoidUndulationMeters
            || geoidUndulationMeters > GnssVerticalConfiguration.MaxGeoidUndulationMeters)
        {
            throw new ArgumentOutOfRangeException(
                nameof(geoidUndulationMeters),
                geoidUndulationMeters,
                $"Geoid undulation must be between {GnssVerticalConfiguration.MinGeoidUndulationMeters} and {GnssVerticalConfiguration.MaxGeoidUndulationMeters} metres.");
        }
    }

    internal static void ValidateEllipsoidalElevation(double ellipsoidalElevationMeters)
    {
        if (!double.IsFinite(ellipsoidalElevationMeters)
            || ellipsoidalElevationMeters < GnssVerticalConfiguration.MinEllipsoidalElevationMeters
            || ellipsoidalElevationMeters > GnssVerticalConfiguration.MaxEllipsoidalElevationMeters)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ellipsoidalElevationMeters),
                ellipsoidalElevationMeters,
                $"Ellipsoidal elevation must be between {GnssVerticalConfiguration.MinEllipsoidalElevationMeters} and {GnssVerticalConfiguration.MaxEllipsoidalElevationMeters} metres.");
        }
    }
}
