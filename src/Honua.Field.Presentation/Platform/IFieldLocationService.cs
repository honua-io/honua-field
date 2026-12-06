// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

namespace Honua.Field.Presentation.Platform;

/// <summary>Requested location accuracy for a platform location read or stream.</summary>
public enum FieldLocationAccuracy
{
    /// <summary>Balanced speed and accuracy (e.g. media geotagging).</summary>
    Medium,

    /// <summary>High accuracy for explicit location field capture.</summary>
    High,

    /// <summary>Highest available device accuracy (e.g. GPS vertex averaging).</summary>
    Best,
}

/// <summary>Status of foreground location permission on the device.</summary>
public enum FieldLocationPermissionStatus
{
    /// <summary>Foreground location access has been granted.</summary>
    Granted,

    /// <summary>Foreground location access has not been granted.</summary>
    Denied,

    /// <summary>Location permission could not be queried or is unavailable on this platform.</summary>
    Unavailable,
}

/// <summary>Categorized failure for a single-shot location capture request.</summary>
public enum FieldLocationFailureKind
{
    /// <summary>No failure occurred.</summary>
    None,

    /// <summary>No location fix was returned.</summary>
    Unavailable,

    /// <summary>Location permission was denied.</summary>
    PermissionDenied,

    /// <summary>Device location services are disabled.</summary>
    LocationDisabled,

    /// <summary>Location capture is not supported on this device.</summary>
    NotSupported,

    /// <summary>Location capture was cancelled by the caller.</summary>
    Cancelled,
}

/// <summary>A single platform-neutral geographic reading.</summary>
/// <param name="Latitude">Latitude in decimal degrees.</param>
/// <param name="Longitude">Longitude in decimal degrees.</param>
/// <param name="AccuracyMeters">Optional horizontal accuracy in metres.</param>
/// <param name="AltitudeMeters">Optional altitude in metres.</param>
/// <param name="Timestamp">Timestamp when the reading was produced.</param>
public sealed record FieldLocationReading(
    double Latitude,
    double Longitude,
    double? AccuracyMeters,
    double? AltitudeMeters,
    DateTimeOffset Timestamp);

/// <summary>Outcome of a single-shot device location lookup.</summary>
/// <param name="Reading">Captured reading when successful; otherwise <see langword="null"/>.</param>
/// <param name="FailureKind">Failure category when <paramref name="Reading"/> is <see langword="null"/>.</param>
public sealed record FieldLocationCaptureResult(
    FieldLocationReading? Reading,
    FieldLocationFailureKind FailureKind = FieldLocationFailureKind.None)
{
    /// <summary>Whether a valid location reading was returned.</summary>
    public bool Succeeded => Reading is not null && FailureKind == FieldLocationFailureKind.None;

    /// <summary>Creates a successful result.</summary>
    public static FieldLocationCaptureResult Ok(FieldLocationReading reading) => new(reading, FieldLocationFailureKind.None);

    /// <summary>Creates a failed result.</summary>
    public static FieldLocationCaptureResult Fail(FieldLocationFailureKind failureKind) => new(null, failureKind);
}

/// <summary>
/// Platform abstraction for device location permissions, one-shot fixes, cached fixes,
/// and foreground GPS streaming so form and geometry workflows are unit-testable
/// without MAUI platform bindings.
/// </summary>
public interface IFieldLocationService
{
    /// <summary>Checks whether foreground location permission is currently granted without prompting.</summary>
    Task<FieldLocationPermissionStatus> CheckPermissionAsync(CancellationToken cancellationToken = default);

    /// <summary>Requests foreground location permission from the user.</summary>
    Task<FieldLocationPermissionStatus> RequestPermissionAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the device's last known cached location, or <see langword="null"/> if unavailable.</summary>
    Task<FieldLocationReading?> GetLastKnownLocationAsync(CancellationToken cancellationToken = default);

    /// <summary>Requests a current location fix with the given accuracy and timeout.</summary>
    Task<FieldLocationCaptureResult> GetCurrentLocationAsync(
        FieldLocationAccuracy accuracy,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts streaming foreground location updates into <paramref name="onReading"/> until
    /// <see cref="StopListening"/> is called.
    /// </summary>
    /// <returns>
    /// A result indicating whether listening started (<see cref="FieldLocationFailureKind.None"/>)
    /// or failed due to permission/disabled/unsupported platform errors.
    /// </returns>
    Task<FieldLocationFailureKind> StartListeningAsync(
        FieldLocationAccuracy accuracy,
        TimeSpan minimumInterval,
        Action<FieldLocationReading> onReading,
        Action onFailed,
        CancellationToken cancellationToken = default);

    /// <summary>Stops any active foreground location listener.</summary>
    void StopListening();
}
