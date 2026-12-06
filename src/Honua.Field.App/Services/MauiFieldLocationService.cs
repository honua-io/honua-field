// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Presentation.Platform;

namespace Honua.Field.App.Services;

/// <summary>
/// Thin MAUI implementation of <see cref="IFieldLocationService"/> delegating to
/// <see cref="Geolocation.Default"/> and <see cref="Permissions"/>.
/// </summary>
public sealed class MauiFieldLocationService : IFieldLocationService
{
    private EventHandler<GeolocationLocationChangedEventArgs>? _locationChangedHandler;
    private EventHandler<GeolocationListeningFailedEventArgs>? _listeningFailedHandler;
    private bool _listening;

    /// <inheritdoc />
    public async Task<FieldLocationPermissionStatus> CheckPermissionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var status = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();
            return status == PermissionStatus.Granted
                ? FieldLocationPermissionStatus.Granted
                : FieldLocationPermissionStatus.Denied;
        }
        catch (FeatureNotSupportedException)
        {
            return FieldLocationPermissionStatus.Unavailable;
        }
    }

    /// <inheritdoc />
    public async Task<FieldLocationPermissionStatus> RequestPermissionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var status = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
            return status == PermissionStatus.Granted
                ? FieldLocationPermissionStatus.Granted
                : FieldLocationPermissionStatus.Denied;
        }
        catch (FeatureNotSupportedException)
        {
            return FieldLocationPermissionStatus.Unavailable;
        }
    }

    /// <inheritdoc />
    public async Task<FieldLocationReading?> GetLastKnownLocationAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var location = await Geolocation.Default.GetLastKnownLocationAsync();
            return location is null ? null : ToReading(location);
        }
        catch (PermissionException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<FieldLocationCaptureResult> GetCurrentLocationAsync(
        FieldLocationAccuracy accuracy,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var location = await Geolocation.Default.GetLocationAsync(
                new GeolocationRequest(ToMauiAccuracy(accuracy), timeout),
                cancellationToken);
            return location is null
                ? FieldLocationCaptureResult.Fail(FieldLocationFailureKind.Unavailable)
                : FieldLocationCaptureResult.Ok(ToReading(location));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return FieldLocationCaptureResult.Fail(FieldLocationFailureKind.Cancelled);
        }
        catch (PermissionException)
        {
            return FieldLocationCaptureResult.Fail(FieldLocationFailureKind.PermissionDenied);
        }
        catch (FeatureNotEnabledException)
        {
            return FieldLocationCaptureResult.Fail(FieldLocationFailureKind.LocationDisabled);
        }
        catch (FeatureNotSupportedException)
        {
            return FieldLocationCaptureResult.Fail(FieldLocationFailureKind.NotSupported);
        }
    }

    /// <inheritdoc />
    public async Task<FieldLocationFailureKind> StartListeningAsync(
        FieldLocationAccuracy accuracy,
        TimeSpan minimumInterval,
        Action<FieldLocationReading> onReading,
        Action onFailed,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onReading);
        ArgumentNullException.ThrowIfNull(onFailed);
        cancellationToken.ThrowIfCancellationRequested();

        StopListening();
        var geolocation = Geolocation.Default;
        _locationChangedHandler = (_, args) => onReading(ToReading(args.Location));
        _listeningFailedHandler = (_, _) => onFailed();
        geolocation.LocationChanged += _locationChangedHandler;
        geolocation.ListeningFailed += _listeningFailedHandler;

        try
        {
            var started = await geolocation.StartListeningForegroundAsync(
                new GeolocationListeningRequest(ToMauiAccuracy(accuracy), minimumInterval));
            if (!started)
            {
                StopListening();
                return FieldLocationFailureKind.Unavailable;
            }

            _listening = true;
            return FieldLocationFailureKind.None;
        }
        catch (PermissionException)
        {
            StopListening();
            return FieldLocationFailureKind.PermissionDenied;
        }
        catch (FeatureNotEnabledException)
        {
            StopListening();
            return FieldLocationFailureKind.LocationDisabled;
        }
        catch (FeatureNotSupportedException)
        {
            StopListening();
            return FieldLocationFailureKind.NotSupported;
        }
        catch
        {
            StopListening();
            throw;
        }
    }

    /// <inheritdoc />
    public void StopListening()
    {
        var geolocation = Geolocation.Default;
        if (_locationChangedHandler is not null)
        {
            geolocation.LocationChanged -= _locationChangedHandler;
            _locationChangedHandler = null;
        }

        if (_listeningFailedHandler is not null)
        {
            geolocation.ListeningFailed -= _listeningFailedHandler;
            _listeningFailedHandler = null;
        }

        if (_listening)
        {
            _listening = false;
            geolocation.StopListeningForeground();
        }
    }

    private static FieldLocationReading ToReading(Location location) =>
        new(location.Latitude, location.Longitude, location.Accuracy, location.Altitude, location.Timestamp);

    private static GeolocationAccuracy ToMauiAccuracy(FieldLocationAccuracy accuracy) => accuracy switch
    {
        FieldLocationAccuracy.Best => GeolocationAccuracy.Best,
        FieldLocationAccuracy.High => GeolocationAccuracy.High,
        _ => GeolocationAccuracy.Medium,
    };
}
