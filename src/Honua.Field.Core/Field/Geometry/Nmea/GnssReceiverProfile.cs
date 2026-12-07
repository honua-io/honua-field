// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

namespace Honua.Field.Core.Field.Geometry.Nmea;

/// <summary>
/// Physical transport mechanisms supported by an external GNSS receiver profile.
/// </summary>
[Flags]
public enum GnssTransportCapabilities
{
    /// <summary>No external transport configured.</summary>
    None = 0,

    /// <summary>Bluetooth Classic Serial Port Profile (SPP / RFCOMM).</summary>
    BluetoothSpp = 1 << 0,

    /// <summary>Android USB On-The-Go serial stream (CDC-ACM, FTDI, CP210x, CH34x).</summary>
    AndroidUsbSerial = 1 << 1,

    /// <summary>Both Bluetooth SPP and Android USB-serial transports.</summary>
    BluetoothAndUsbSerial = BluetoothSpp | AndroidUsbSerial,
}

/// <summary>
/// Recommended differential / RTK correction source for a GNSS receiver profile.
/// </summary>
public enum GnssCorrectionMode
{
    /// <summary>Standalone GNSS solution with no external corrections.</summary>
    Autonomous = 0,

    /// <summary>Satellite-based augmentation or differential GNSS (SBAS / WAAS / EGNOS / DGPS).</summary>
    SbasDgps = 1,

    /// <summary>Network RTK corrections delivered over NTRIP (RTCM3).</summary>
    NtripRtk = 2,

    /// <summary>Local base/rover RTK corrections delivered over radio/LoRa.</summary>
    BaseRoverRtk = 3,
}

/// <summary>
/// High-level RTK / fix-quality classification surfaced to field crews and capture provenance.
/// </summary>
public enum GnssFixClassification
{
    /// <summary>No usable positional fix or non-positioning mode (invalid / estimated / manual / simulation).</summary>
    Invalid = 0,

    /// <summary>Standalone autonomous GNSS fix (GGA quality 1 or PPS).</summary>
    Gps = 1,

    /// <summary>Differential / SBAS GNSS fix (GGA quality 2).</summary>
    Dgps = 2,

    /// <summary>RTK float solution, decimetre-class accuracy (GGA quality 5).</summary>
    RtkFloat = 3,

    /// <summary>RTK fixed-integer solution, centimetre-class accuracy (GGA quality 4).</summary>
    RtkFixed = 4,
}

/// <summary>
/// Maps NMEA GGA fix qualities and assembled fixes to operator-facing RTK status classifications.
/// </summary>
public static class GnssFixClassifier
{
    /// <summary>Classifies an NMEA GGA quality indicator.</summary>
    /// <param name="quality">Raw NMEA GGA quality value.</param>
    /// <returns>The classified fix status.</returns>
    public static GnssFixClassification Classify(NmeaFixQuality quality) => quality switch
    {
        NmeaFixQuality.RtkFixed => GnssFixClassification.RtkFixed,
        NmeaFixQuality.RtkFloat => GnssFixClassification.RtkFloat,
        NmeaFixQuality.Differential => GnssFixClassification.Dgps,
        NmeaFixQuality.Autonomous or NmeaFixQuality.PpsFix => GnssFixClassification.Gps,
        _ => GnssFixClassification.Invalid,
    };

    /// <summary>
    /// Classifies an assembled <see cref="NmeaFix"/>, returning <see cref="GnssFixClassification.Invalid"/>
    /// whenever the fix lacks a usable coordinate.
    /// </summary>
    /// <param name="fix">Assembled fix.</param>
    /// <returns>The classified fix status.</returns>
    public static GnssFixClassification Classify(NmeaFix fix)
    {
        ArgumentNullException.ThrowIfNull(fix);
        return fix.HasPosition ? Classify(fix.Quality) : GnssFixClassification.Invalid;
    }

    /// <summary>Returns the canonical display label for a fix classification.</summary>
    /// <param name="classification">Fix classification.</param>
    /// <returns>Operator-facing label (<c>RTK Fixed</c>, <c>RTK Float</c>, <c>DGPS</c>, <c>GPS</c>, or <c>Invalid</c>).</returns>
    public static string DisplayLabel(GnssFixClassification classification) => classification switch
    {
        GnssFixClassification.RtkFixed => "RTK Fixed",
        GnssFixClassification.RtkFloat => "RTK Float",
        GnssFixClassification.Dgps => "DGPS",
        GnssFixClassification.Gps => "GPS",
        _ => "Invalid",
    };

    /// <summary>Returns the canonical display label for an assembled <see cref="NmeaFix"/>.</summary>
    /// <param name="fix">Assembled fix.</param>
    /// <returns>Operator-facing classification label.</returns>
    public static string DisplayLabel(NmeaFix fix) => DisplayLabel(Classify(fix));
}

/// <summary>
/// Declarative capability profile for an external GNSS receiver family: supported
/// transports, default serial baud rate, recommended correction mode, accuracy defaults,
/// and device-name matching hints.
/// </summary>
public sealed record GnssReceiverProfile
{
    /// <summary>Stable profile identifier (for settings, storage, and capture provenance).</summary>
    public required string Id { get; init; }

    /// <summary>Human-readable receiver profile name shown in UI selectors.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Receiver manufacturer name.</summary>
    public required string Manufacturer { get; init; }

    /// <summary>Physical transports supported by this receiver family.</summary>
    public required GnssTransportCapabilities SupportedTransports { get; init; }

    /// <summary>Default serial baud rate for USB-serial / serial-over-BT connections.</summary>
    public required int DefaultBaudRate { get; init; }

    /// <summary>Supported serial baud rates for this receiver family.</summary>
    public IReadOnlyList<int> SupportedBaudRates { get; init; } = [];

    /// <summary>Recommended differential or RTK correction mode for field operation.</summary>
    public required GnssCorrectionMode RecommendedCorrectionMode { get; init; }

    /// <summary>Whether this profile supports centimetre-grade RTK fixed solutions.</summary>
    public bool SupportsRtk { get; init; }

    /// <summary>Whether GST error-statistics sentences are expected for high-accuracy gating.</summary>
    public bool RequiresGstForRtk { get; init; }

    /// <summary>Recommended horizontal accuracy threshold (metres) when capturing vertices.</summary>
    public double DefaultMaxHorizontalAccuracyMeters { get; init; } = 0.10;

    /// <summary>Case-insensitive substrings used to suggest this profile from a Bluetooth or USB device name.</summary>
    public IReadOnlyList<string> DeviceNameHints { get; init; } = [];

    /// <summary>Brief operator guidance for configuring NMEA output on this receiver.</summary>
    public string Notes { get; init; } = string.Empty;

    /// <summary>Returns whether this profile supports every flag in <paramref name="transport"/>.</summary>
    /// <param name="transport">Transport flag(s) to check.</param>
    /// <returns><see langword="true"/> when supported.</returns>
    public bool SupportsTransport(GnssTransportCapabilities transport)
        => transport != GnssTransportCapabilities.None && (SupportedTransports & transport) == transport;
}

/// <summary>
/// First-class registry of built-in external GNSS receiver profiles (<c>Emlid Reach</c>,
/// <c>Bad Elf</c>, <c>Leica</c>, and <c>Generic NMEA</c>).
/// </summary>
public static class GnssReceiverProfiles
{
    /// <summary>Emlid Reach (RS2 / RS2+ / RS3 / M2) multi-band RTK receivers over Bluetooth SPP or USB CDC-ACM.</summary>
    public static GnssReceiverProfile EmlidReach { get; } = new()
    {
        Id = "emlid-reach",
        DisplayName = "Emlid Reach",
        Manufacturer = "Emlid",
        SupportedTransports = GnssTransportCapabilities.BluetoothAndUsbSerial,
        DefaultBaudRate = 115200,
        SupportedBaudRates = [38400, 57600, 115200, 230400],
        RecommendedCorrectionMode = GnssCorrectionMode.NtripRtk,
        SupportsRtk = true,
        RequiresGstForRtk = true,
        DefaultMaxHorizontalAccuracyMeters = 0.10,
        DeviceNameHints = ["emlid", "reach"],
        Notes = "Enable GGA, RMC, and GST NMEA output at 1–5 Hz in Emlid Flow over Bluetooth or USB serial.",
    };

    /// <summary>Bad Elf (Flex / Flex Mini / GNSS Surveyor / Pro+) receivers over Bluetooth SPP or USB-serial.</summary>
    public static GnssReceiverProfile BadElf { get; } = new()
    {
        Id = "bad-elf",
        DisplayName = "Bad Elf",
        Manufacturer = "Bad Elf",
        SupportedTransports = GnssTransportCapabilities.BluetoothAndUsbSerial,
        DefaultBaudRate = 115200,
        SupportedBaudRates = [9600, 38400, 57600, 115200],
        RecommendedCorrectionMode = GnssCorrectionMode.NtripRtk,
        SupportsRtk = true,
        RequiresGstForRtk = true,
        DefaultMaxHorizontalAccuracyMeters = 0.10,
        DeviceNameHints = ["bad elf", "badelf"],
        Notes = "Enable NMEA GGA, RMC, and GST output in the Bad Elf Flex app; supports SBAS and NTRIP RTK.",
    };

    /// <summary>Leica Geosystems (Zeno FLX100 / GG04 plus / GS18) receivers over Bluetooth SPP or USB-serial.</summary>
    public static GnssReceiverProfile Leica { get; } = new()
    {
        Id = "leica",
        DisplayName = "Leica",
        Manufacturer = "Leica Geosystems",
        SupportedTransports = GnssTransportCapabilities.BluetoothAndUsbSerial,
        DefaultBaudRate = 115200,
        SupportedBaudRates = [19200, 38400, 57600, 115200],
        RecommendedCorrectionMode = GnssCorrectionMode.NtripRtk,
        SupportsRtk = true,
        RequiresGstForRtk = true,
        DefaultMaxHorizontalAccuracyMeters = 0.10,
        DeviceNameHints = ["leica", "zeno", "flx100", "gg04", "gs18"],
        Notes = "Configure Zeno Connect NMEA stream with GGA, RMC, and GST sentences enabled.",
    };

    /// <summary>Generic NMEA 0183 receiver profile for arbitrary Bluetooth SPP or USB-serial GNSS hardware.</summary>
    public static GnssReceiverProfile GenericNmea { get; } = new()
    {
        Id = "generic-nmea",
        DisplayName = "Generic NMEA",
        Manufacturer = "Generic",
        SupportedTransports = GnssTransportCapabilities.BluetoothAndUsbSerial,
        DefaultBaudRate = 9600,
        SupportedBaudRates = [4800, 9600, 19200, 38400, 57600, 115200],
        RecommendedCorrectionMode = GnssCorrectionMode.SbasDgps,
        SupportsRtk = false,
        RequiresGstForRtk = false,
        DefaultMaxHorizontalAccuracyMeters = 2.0,
        DeviceNameHints = [],
        Notes = "Standard NMEA 0183 receiver emitting GGA (and optionally RMC/GST) over Bluetooth SPP or USB serial.",
    };

    /// <summary>All built-in GNSS receiver profiles in presentation order.</summary>
    public static IReadOnlyList<GnssReceiverProfile> All { get; } =
    [
        EmlidReach,
        BadElf,
        Leica,
        GenericNmea,
    ];

    /// <summary>Looks up a built-in profile by its identifier (case-insensitive).</summary>
    /// <param name="id">Profile identifier.</param>
    /// <param name="profile">Matched profile, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if a profile matched.</returns>
    public static bool TryGetById(string? id, out GnssReceiverProfile? profile)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var trimmed = id.Trim();
            foreach (var candidate in All)
            {
                if (string.Equals(candidate.Id, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    profile = candidate;
                    return true;
                }
            }
        }

        profile = null;
        return false;
    }

    /// <summary>Returns the built-in profile matching <paramref name="id"/>, or <see cref="GenericNmea"/> when unknown.</summary>
    /// <param name="id">Profile identifier.</param>
    /// <returns>The matching profile or <see cref="GenericNmea"/>.</returns>
    public static GnssReceiverProfile GetByIdOrDefault(string? id)
        => TryGetById(id, out var profile) && profile is not null ? profile : GenericNmea;

    /// <summary>Returns all built-in profiles supporting the requested transport capability.</summary>
    /// <param name="transport">Transport flag(s) required.</param>
    /// <returns>Matching receiver profiles.</returns>
    public static IReadOnlyList<GnssReceiverProfile> ForTransport(GnssTransportCapabilities transport)
        => All.Where(profile => profile.SupportsTransport(transport)).ToArray();

    /// <summary>
    /// Infers the most likely built-in profile from a Bluetooth or USB device name,
    /// falling back to <see cref="GenericNmea"/> when no known receiver matches.
    /// </summary>
    /// <param name="deviceName">Advertised device or product name.</param>
    /// <returns>The best matching receiver profile.</returns>
    public static GnssReceiverProfile MatchDeviceName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return GenericNmea;
        }

        foreach (var profile in All)
        {
            foreach (var hint in profile.DeviceNameHints)
            {
                if (deviceName.Contains(hint, StringComparison.OrdinalIgnoreCase))
                {
                    return profile;
                }
            }
        }

        return GenericNmea;
    }
}
