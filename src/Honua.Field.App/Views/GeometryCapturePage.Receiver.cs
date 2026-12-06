// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if ANDROID
using Honua.Field.App.Platforms.Android;
using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Field.Presentation.Geometry;
#endif

namespace Honua.Field.App.Views;

public partial class GeometryCapturePage
{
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
            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                var permission = await Permissions.RequestAsync<PairedReceiverPermission>();
                capture.Token.ThrowIfCancellationRequested();
                if (permission != PermissionStatus.Granted)
                {
                    ShowGpsStatus("Nearby devices permission is required. Enable it in Settings or use Add GPS vertex.");
                    return;
                }
            }
            var receivers = PairedGnssReceiver.List();
            if (receivers.Length == 0)
            {
                ShowGpsStatus("Pair a Bluetooth serial GNSS receiver in Android Settings or use Add GPS vertex.");
                return;
            }

            var chosen = await DisplayActionSheetAsync("Choose paired GNSS receiver", "Cancel", null,
                receivers.Select(receiver => receiver.Label).ToArray());
            capture.Token.ThrowIfCancellationRequested();
            if (receivers.FirstOrDefault(receiver => receiver.Label == chosen) is not { } receiver)
            {
                return;
            }

            string target = $"Fixed RTK, {ReceiverVertexCapture.MaximumAccuracyMeters:F2} m or better";
            ShowGpsStatus($"Connecting to {receiver.Label}. Waiting for {target}.");
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            var fix = await receiver.ReadAsync(update => MainThread.BeginInvokeOnMainThread(() =>
            {
                if (_gpsCapture == capture && !timeout.IsCancellationRequested)
                {
                    ShowGpsStatus($"{DescribeFix(update)}. Waiting for {target}.");
                }
            }), timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (ReferenceEquals(vm, _vm) && VerifyDraftScope())
            {
                vm.AddAveragedVertex([fix.ToFieldGeoPoint()]);
                _map.Center = vm.Vertices[^1];
                ApplyMapCamera();
                Canvas.Invalidate();
                UpdateStatus();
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
                    : "Receiver unavailable. Check Bluetooth permission, pairing and serial output, or use Add GPS vertex.");
            }
        }
        catch (Exception)
        {
            if (!capture.IsCancellationRequested)
            {
                ShowGpsStatus("Receiver unavailable. Check Bluetooth permission, pairing and serial output, or use Add GPS vertex.");
            }
        }
        finally
        {
            _gpsCapture = null;
            ReceiverButton.Text = "Add receiver vertex";
            ReceiverButton.IsEnabled = GpsButton.IsEnabled = true;
        }
    }

    private static string DescribeFix(NmeaFix fix)
    {
        string quality = fix.Quality switch
        {
            NmeaFixQuality.RtkFixed => "Fixed RTK",
            NmeaFixQuality.RtkFloat => "Float RTK",
            NmeaFixQuality.None => "No fix",
            _ => fix.Quality.ToString(),
        };
        string accuracy = fix.HorizontalAccuracyMeters is { } meters ? $"{meters:F2} m estimated" : "accuracy unavailable";
        return $"{quality}, {accuracy}, HDOP {fix.Hdop?.ToString("0.##") ?? "unavailable"}";
    }
#else
    private void OnReceiverCapture(object? sender, EventArgs e) { }
#endif
}
