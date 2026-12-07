// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Field.Presentation.Geometry;
#if ANDROID
using Honua.Field.App.Platforms.Android;
#endif

namespace Honua.Field.App.Views;

public partial class GeometryCapturePage
{
    private readonly GnssReceiverViewModel _receiverVm = new(
#if ANDROID
        [new AndroidUsbSerialGnssReceiver(), new BluetoothGnssReceiverTransport()]
#endif
    );

    private void InitializeReceiverControls()
    {
        foreach (var profile in _receiverVm.AvailableProfiles)
        {
            ReceiverProfilePicker.Items.Add(profile.DisplayName);
        }

        ReceiverProfilePicker.SelectedIndex = 0;
    }

    private void OnToggleReceiverSettings(object? sender, EventArgs e)
    {
        ReceiverSettingsPanel.IsVisible = !ReceiverSettingsPanel.IsVisible;
        UpdateReceiverReadout();
    }

    private void OnReceiverProfileChanged(object? sender, EventArgs e)
    {
        if (ReceiverProfilePicker.SelectedIndex is >= 0 and var index
            && index < _receiverVm.AvailableProfiles.Count)
        {
            _receiverVm.SelectedProfile = _receiverVm.AvailableProfiles[index];
            UpdateReceiverReadout();
        }
    }

    private void OnReceiverVerticalChanged(object? sender, TextChangedEventArgs e)
    {
        _receiverVm.AntennaHeightInput = AntennaHeightEntry.Text ?? string.Empty;
        _receiverVm.GeoidUndulationInput = GeoidOffsetEntry.Text ?? string.Empty;
        UpdateReceiverReadout();
    }

    private void UpdateReceiverReadout()
    {
        if (!_receiverVm.HasValidVerticalConfiguration)
        {
            ReceiverReadoutLabel.Text = _receiverVm.VerticalConfigError;
            ReceiverReadoutLabel.IsVisible = true;
            return;
        }

        if (_receiverVm.LatestFix is not null)
        {
            ReceiverReadoutLabel.Text = $"{_receiverVm.SelectedProfile.DisplayName} · {_receiverVm.FixSummary}";
            ReceiverReadoutLabel.IsVisible = true;
            return;
        }

        ReceiverReadoutLabel.Text =
            $"{_receiverVm.SelectedProfile.DisplayName} ({_receiverVm.RecommendedCorrectionModeLabel}, {_receiverVm.BaudRate} baud)";
        ReceiverReadoutLabel.IsVisible = ReceiverSettingsPanel.IsVisible;
    }

#if ANDROID
    private async void OnReceiverCapture(object? sender, EventArgs e)
    {
        if (_gpsCapture is not null)
        {
            StopGpsCapture();
            return;
        }

        if (_reopening || !VerifyDraftScope())
        {
            return;
        }

        if (!_receiverVm.HasValidVerticalConfiguration)
        {
            ShowGpsStatus(_receiverVm.VerticalConfigError);
            return;
        }

        ResetGesture();
        using var capture = new CancellationTokenSource();
        _gpsCapture = capture;
        var vm = _vm;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(capture.Token);
        GpsButton.IsEnabled = false;
        ReceiverButton.Text = "Cancel receiver";
        ShowGpsStatus(null);
        try
        {
            var usbTransport = new AndroidUsbSerialGnssReceiver();
            var usbEndpoints = await usbTransport.DiscoverAsync(capture.Token);

            var endpoints = new List<GnssReceiverEndpoint>(usbEndpoints);
            string? bluetoothUnavailableMessage = null;

            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                var permission = await Permissions.RequestAsync<PairedReceiverPermission>();
                capture.Token.ThrowIfCancellationRequested();
                if (permission != PermissionStatus.Granted)
                {
                    if (endpoints.Count == 0)
                    {
                        ShowGpsStatus("Nearby devices permission is required. Enable it in Settings or use Add GPS vertex.");
                        return;
                    }
                }
                else
                {
                    TryAddBluetoothEndpoints(endpoints, out bluetoothUnavailableMessage);
                }
            }
            else
            {
                TryAddBluetoothEndpoints(endpoints, out bluetoothUnavailableMessage);
            }

            if (endpoints.Count == 0)
            {
                ShowGpsStatus(bluetoothUnavailableMessage
                    ?? "Pair a Bluetooth serial GNSS receiver in Android Settings or use Add GPS vertex.");
                return;
            }

            var chosenLabel = await DisplayActionSheetAsync("Choose GNSS receiver", "Cancel", null,
                endpoints.Select(endpoint => endpoint.DisplayName).ToArray());
            capture.Token.ThrowIfCancellationRequested();
            if (endpoints.FirstOrDefault(endpoint => endpoint.DisplayName == chosenLabel) is not { } selectedEndpoint)
            {
                return;
            }

            var profile = _receiverVm.SelectedProfile;
            var accuracyLimit = profile.SupportsRtk
                ? ReceiverVertexCapture.MaximumAccuracyMeters
                : profile.DefaultMaxHorizontalAccuracyMeters;
            var target = profile.SupportsRtk
                ? $"Fixed RTK, {accuracyLimit:F2} m or better"
                : $"{accuracyLimit:F2} m or better";

            ShowGpsStatus($"Connecting to {selectedEndpoint.DisplayName}. Waiting for {target}.");
            timeout.CancelAfter(TimeSpan.FromSeconds(25));

            IGnssReceiverTransport transport = selectedEndpoint.Transport == GnssTransportCapabilities.AndroidUsbSerial
                ? usbTransport
                : new BluetoothGnssReceiverTransport();

            var verticalConfig = _receiverVm.TryBuildVerticalConfiguration() ?? GnssVerticalConfiguration.Default;
            await using var session = await transport.OpenAsync(selectedEndpoint, timeout.Token);
            var fix = await ReceiverVertexCapture.ReadAsync(
                session,
                profile,
                TimeProvider.System,
                update => MainThread.BeginInvokeOnMainThread(() =>
                {
                    if (_gpsCapture == capture && !timeout.IsCancellationRequested)
                    {
                        _receiverVm.UpdateLiveFix(update, selectedEndpoint.Transport, selectedEndpoint.DisplayName);
                        UpdateReceiverReadout();
                        ShowGpsStatus($"{DescribeFix(update)}. Waiting for {target}.");
                    }
                }),
                timeout.Token,
                maxAccuracyMeters: accuracyLimit);

            timeout.Token.ThrowIfCancellationRequested();
            if (ReferenceEquals(vm, _vm) && VerifyDraftScope())
            {
                _receiverVm.UpdateLiveFix(fix, selectedEndpoint.Transport, selectedEndpoint.DisplayName);
                var metadata = GnssCaptureMetadata.FromFix(
                    fix,
                    profile,
                    verticalConfig,
                    selectedEndpoint.Transport,
                    selectedEndpoint.DisplayName);
                vm.SetGnssMetadata(metadata);
                vm.AddAveragedVertex([fix.ToFieldGeoPoint()]);
                _map.Center = vm.Vertices[^1];
                ApplyMapCamera();
                Canvas.Invalidate();
                UpdateStatus();
                UpdateReceiverReadout();
                ShowGpsStatus($"Receiver vertex added. {DescribeFix(fix)}.");
            }
        }
        catch (Exception ex) when (ex is IOException or Java.IO.IOException or Java.Lang.SecurityException
            or PermissionException or InvalidOperationException or OperationCanceledException)
        {
            if (!capture.IsCancellationRequested)
            {
                ShowGpsStatus(timeout.IsCancellationRequested
                    ? "No qualifying receiver fix within 25 seconds. Check the RTK solution and device clock, then retry."
                    : ex is InvalidOperationException ? ex.Message
                    : "Receiver unavailable. Check Bluetooth/USB permission, pairing and serial output, or use Add GPS vertex.");
            }
        }
        catch (Exception)
        {
            if (!capture.IsCancellationRequested)
            {
                ShowGpsStatus("Receiver unavailable. Check Bluetooth/USB permission, pairing and serial output, or use Add GPS vertex.");
            }
        }
        finally
        {
            _gpsCapture = null;
            ReceiverButton.Text = "Add receiver vertex";
            ReceiverButton.IsEnabled = GpsButton.IsEnabled = true;
        }
    }

    private static void TryAddBluetoothEndpoints(List<GnssReceiverEndpoint> endpoints, out string? unavailableMessage)
    {
        unavailableMessage = null;
        try
        {
            foreach (var paired in PairedGnssReceiver.List())
            {
                endpoints.Add(PairedGnssReceiver.ToEndpoint(paired));
            }
        }
        catch (InvalidOperationException ex)
        {
            unavailableMessage = ex.Message;
        }
    }

    private static string DescribeFix(NmeaFix fix)
    {
        string quality = GnssFixClassifier.DisplayLabel(fix);
        string accuracy = fix.HorizontalAccuracyMeters is { } meters ? $"{meters:F2} m estimated" : "accuracy unavailable";
        return $"{quality}, {accuracy}, HDOP {fix.Hdop?.ToString("0.##") ?? "unavailable"}";
    }
#else
    private void OnReceiverCapture(object? sender, EventArgs e) { }
#endif
}
