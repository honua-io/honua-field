// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Field.Core.Storage;
using Honua.Field.Presentation.Geometry;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Presentation.Tests;

public sealed class GnssReceiverViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 35, 19, TimeSpan.Zero);

    [Fact]
    public void Profile_selector_updates_baud_rate_correction_mode_and_derived_metadata()
    {
        var vm = new GnssReceiverViewModel(clock: new FixedClock(Now));

        Assert.Equal(4, vm.AvailableProfiles.Count);
        Assert.Equal("emlid-reach", vm.SelectedProfile.Id);
        Assert.Equal(115200, vm.BaudRate);
        Assert.Equal("NTRIP RTK", vm.RecommendedCorrectionModeLabel);
        Assert.Equal("No receiver fix", vm.FixSummary);
        Assert.Equal("—", vm.HorizontalAccuracyDisplay);
        Assert.Equal("—", vm.VerticalAccuracyDisplay);
        Assert.Equal("—", vm.ElevationDisplay);

        Assert.True(vm.SelectProfileById("generic-nmea"));
        Assert.Equal(9600, vm.BaudRate);
        Assert.Equal("SBAS / DGPS", vm.RecommendedCorrectionModeLabel);
        Assert.False(vm.SelectProfileById("unknown-profile"));

        vm.BaudRate = 38400;
        Assert.Equal(38400, vm.BaudRate);
        Assert.Throws<ArgumentOutOfRangeException>(() => vm.BaudRate = 50);
    }

    [Fact]
    public void Vertical_inputs_validate_antenna_height_geoid_offset_and_datum_and_recompute_elevation()
    {
        var vm = new GnssReceiverViewModel(clock: new FixedClock(Now));
        var fix = ParseFix(
            Gga("123519", 4, altitude: "545.4", geoid: "46.9"),
            Gst("123519", "0.015", "0.015", "0.025"));

        vm.UpdateLiveFix(fix, GnssTransportCapabilities.AndroidUsbSerial, "Reach RS3");
        Assert.Equal(GnssFixClassification.RtkFixed, vm.FixClassification);
        Assert.Equal("RTK Fixed", vm.FixQualityLabel);
        Assert.Contains("GST", vm.HorizontalAccuracyDisplay);
        Assert.Equal("±0.03 m", vm.VerticalAccuracyDisplay);
        Assert.Equal("545.40 m (EGM96 / MSL)", vm.ElevationDisplay);
        Assert.Contains("RTK Fixed", vm.FixSummary);

        // Apply 2.0 m survey pole height -> ground orthometric elevation drops by 2.0 m.
        vm.AntennaHeightInput = "2.0";
        Assert.True(vm.HasValidVerticalConfiguration);
        Assert.Equal(2.0, vm.AntennaHeightMeters, 3);
        Assert.Equal(543.4, vm.LatestCorrectedElevation!.OrthometricElevationMeters, 3);

        // Apply manual local geoid undulation override.
        vm.GeoidUndulationInput = "47.4";
        vm.VerticalDatum = "NAVD88 (GEOID18)";
        Assert.True(vm.HasValidVerticalConfiguration);
        Assert.Equal(542.9, vm.LatestCorrectedElevation!.OrthometricElevationMeters, 3);
        Assert.Equal("NAVD88 (GEOID18)", vm.LatestCaptureMetadata!.VerticalDatum);

        // Negative antenna height is rejected cleanly.
        vm.AntennaHeightInput = "-1.5";
        Assert.False(vm.HasValidVerticalConfiguration);
        Assert.NotNull(vm.VerticalConfigError);
        Assert.Null(vm.TryBuildVerticalConfiguration());

        // Restore valid antenna height, test absurd geoid & blank datum.
        vm.AntennaHeightInput = "";
        Assert.Equal(0, vm.AntennaHeightMeters);
        vm.GeoidUndulationInput = "300";
        Assert.False(vm.HasValidVerticalConfiguration);

        vm.GeoidUndulationInput = "";
        vm.VerticalDatum = "   ";
        Assert.False(vm.HasValidVerticalConfiguration);

        vm.VerticalDatum = "EGM96 / MSL";
        Assert.True(vm.HasValidVerticalConfiguration);

        Assert.True(vm.ResetFixCommand.CanExecute(null));
        vm.ResetFixCommand.Execute(null);
        Assert.Null(vm.LatestFix);
        Assert.False(vm.ResetFixCommand.CanExecute(null));
    }

    [Fact]
    public async Task RefreshEndpointsAsync_merges_transports_and_tolerates_unavailable_transport()
    {
        var usbEndpoint = new GnssReceiverEndpoint(
            "usb-0",
            "Reach RS3 (USB · USB CDC-ACM)",
            GnssTransportCapabilities.AndroidUsbSerial,
            GnssReceiverProfiles.EmlidReach,
            115200,
            UsbSerialChipset.CdcAcm);

        var usbTransport = new FakeTransport(
            GnssTransportCapabilities.AndroidUsbSerial,
            [usbEndpoint],
            _ => throw new NotSupportedException());
        var failingBtTransport = new FailingTransport(
            GnssTransportCapabilities.BluetoothSpp,
            new InvalidOperationException("Turn on Bluetooth to use a paired GNSS receiver."));

        var vm = new GnssReceiverViewModel([usbTransport, failingBtTransport], new FixedClock(Now));
        var discovered = await vm.RefreshEndpointsAsync();

        Assert.Single(discovered);
        Assert.Equal(usbEndpoint, vm.SelectedEndpoint);
        Assert.Equal(GnssReceiverProfiles.EmlidReach, vm.SelectedProfile);
    }

    [Fact]
    public async Task CaptureVertexAsync_reads_usb_stream_stamps_provenance_and_disposes_session()
    {
        var endpoint = new GnssReceiverEndpoint(
            "usb-1",
            "Reach RS3 (USB)",
            GnssTransportCapabilities.AndroidUsbSerial,
            GnssReceiverProfiles.EmlidReach,
            115200,
            UsbSerialChipset.CdcAcm);

        StreamGnssReceiverSession? openedSession = null;
        var closeCount = 0;
        var transport = new FakeTransport(
            GnssTransportCapabilities.AndroidUsbSerial,
            [endpoint],
            ep =>
            {
                var bytes = Encoding.ASCII.GetBytes(string.Concat(
                    Gga("123518", 5),
                    Gst("123518", "0.25", "0.25", "0.35"),
                    Gga("123519", 4, altitude: "545.4", geoid: "46.9"),
                    Gst("123519", "0.015", "0.015", "0.022")));
                openedSession = new StreamGnssReceiverSession(
                    ep,
                    new FragmentedMemoryStream(bytes),
                    onClose: () => closeCount++);
                return openedSession;
            });

        var vm = new GnssReceiverViewModel([transport], new FixedClock(Now));
        vm.AntennaHeightInput = "2.0";

        var scope = new CaptureScope("https://example.test", "svc", 0, "form-1", "crew-1");
        var coordinator = new GeometryCaptureCoordinator(scope, new FixedClock(Now));

        var result = await vm.CaptureVertexAsync(endpoint, coordinator.ViewModel);

        Assert.True(result.Succeeded);
        Assert.False(result.Cancelled);
        Assert.NotNull(result.Metadata);
        Assert.Equal("emlid-reach", result.Metadata.ReceiverProfileId);
        Assert.Equal(543.4, result.Metadata.OrthometricElevationMeters!.Value, 3);
        Assert.Equal(result.Metadata, coordinator.ViewModel.LatestGnssMetadata);
        Assert.Single(coordinator.ViewModel.Vertices);
        Assert.True(openedSession!.IsDisposed);
        Assert.Equal(1, closeCount);

        // Verify GeometryCaptureCoordinator persists and reopens the stamped GNSS provenance.
        CapturedGeometry? saved = null;
        var commit = await coordinator.CommitAsync(
            scope,
            result.Vertex!,
            18,
            (_, capture, _) =>
            {
                saved = capture;
                return Task.CompletedTask;
            },
            () => scope);

        Assert.True(commit.Succeeded);
        Assert.Equal(result.Metadata, saved?.GnssMetadata);

        var reopenCoordinator = new GeometryCaptureCoordinator(scope, new FixedClock(Now));
        var reopened = await reopenCoordinator.ReopenAsync(scope, (_, _) => Task.FromResult(saved), () => scope);
        Assert.True(reopened.Succeeded);
        Assert.Equal(result.Metadata, reopenCoordinator.ViewModel.LatestGnssMetadata);
    }

    [Fact]
    public async Task CaptureVertexAsync_supports_generic_nmea_and_handles_disconnect_cancellation_and_invalid_config()
    {
        var endpoint = new GnssReceiverEndpoint(
            "usb-generic",
            "USB NMEA",
            GnssTransportCapabilities.AndroidUsbSerial,
            GnssReceiverProfiles.GenericNmea,
            9600,
            UsbSerialChipset.Ftdi);

        // 1. Generic NMEA accepts autonomous GPS fix within its 2.0m default accuracy threshold (HDOP 0.3 * 5 = 1.5m).
        var genericTransport = new FakeTransport(
            GnssTransportCapabilities.AndroidUsbSerial,
            [endpoint],
            ep => new StreamGnssReceiverSession(
                ep,
                new MemoryStream(Encoding.ASCII.GetBytes(Gga("123519", 1, hdop: "0.3")))));

        var vm = new GnssReceiverViewModel([genericTransport], new FixedClock(Now), GnssReceiverProfiles.GenericNmea);
        var captureVm = new MapCaptureViewModel(CapturedGeometryType.Point);
        var ok = await vm.CaptureVertexAsync(endpoint, captureVm);
        Assert.True(ok.Succeeded);
        Assert.Equal(GnssFixClassification.Gps, ok.Metadata!.FixClassification);

        // 2. Invalid vertical configuration fails before opening transport.
        vm.AntennaHeightInput = "-2";
        var invalidConfig = await vm.CaptureVertexAsync(endpoint, captureVm);
        Assert.False(invalidConfig.Succeeded);
        vm.AntennaHeightInput = "0";

        // 3. Disconnect before qualifying fix disposes session cleanly.
        StreamGnssReceiverSession? disconnectedSession = null;
        var disconnectTransport = new FakeTransport(
            GnssTransportCapabilities.AndroidUsbSerial,
            [endpoint],
            ep =>
            {
                disconnectedSession = new StreamGnssReceiverSession(
                    ep,
                    new MemoryStream(Encoding.ASCII.GetBytes(Gga("123519", 0))));
                return disconnectedSession;
            });

        var disconnectVm = new GnssReceiverViewModel([disconnectTransport], new FixedClock(Now));
        var disconnected = await disconnectVm.CaptureVertexAsync(endpoint, new MapCaptureViewModel(CapturedGeometryType.Point));
        Assert.False(disconnected.Succeeded);
        Assert.False(disconnected.Cancelled);
        Assert.True(disconnectedSession!.IsDisposed);

        // 4. Cancellation reports Cancelled = true.
        var cancelled = await disconnectVm.CaptureVertexAsync(
            endpoint,
            new MapCaptureViewModel(CapturedGeometryType.Point),
            new CancellationToken(canceled: true));
        Assert.False(cancelled.Succeeded);
        Assert.True(cancelled.Cancelled);

        // 5. Missing transport returns actionable error.
        var noTransportVm = new GnssReceiverViewModel([], new FixedClock(Now));
        var missing = await noTransportVm.CaptureVertexAsync(endpoint, new MapCaptureViewModel(CapturedGeometryType.Point));
        Assert.False(missing.Succeeded);
        Assert.Contains("transport", missing.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("-9999.0", "46.9")]
    [InlineData("99999.0", "46.9")]
    [InlineData("545.4", "500.0")]
    public async Task Live_updates_and_capture_survive_out_of_range_receiver_altitude_and_geoid(
        string altitude,
        string geoid)
    {
        var endpoint = new GnssReceiverEndpoint(
            "usb-noisy",
            "Reach RS3 (USB)",
            GnssTransportCapabilities.AndroidUsbSerial,
            GnssReceiverProfiles.EmlidReach,
            115200,
            UsbSerialChipset.CdcAcm);

        var noisyTransport = new FakeTransport(
            GnssTransportCapabilities.AndroidUsbSerial,
            [endpoint],
            ep => new StreamGnssReceiverSession(
                ep,
                new MemoryStream(Encoding.ASCII.GetBytes(string.Concat(
                    Gga("123519", 4, altitude: altitude, geoid: geoid),
                    Gst("123519", "0.015", "0.015", "0.025"))))));

        var vm = new GnssReceiverViewModel([noisyTransport], new FixedClock(Now));
        var noisyFix = ParseFix(
            Gga("123519", 4, altitude: altitude, geoid: geoid),
            Gst("123519", "0.015", "0.015", "0.025"));

        // Direct live telemetry update (runs on Android MainThread) must not throw.
        vm.UpdateLiveFix(noisyFix, GnssTransportCapabilities.AndroidUsbSerial, endpoint.DisplayName);
        Assert.Equal("RTK Fixed", vm.FixQualityLabel);
        Assert.Null(vm.LatestCorrectedElevation);
        Assert.Equal("—", vm.ElevationDisplay);
        Assert.NotNull(vm.LatestCaptureMetadata);
        Assert.Null(vm.LatestCaptureMetadata.OrthometricElevationMeters);

        // Full async capture succeeds horizontally with null elevation rather than crashing.
        var captureVm = new MapCaptureViewModel(CapturedGeometryType.Point);
        var result = await vm.CaptureVertexAsync(endpoint, captureVm);
        Assert.True(result.Succeeded);
        Assert.NotNull(result.Vertex);
        Assert.NotNull(result.Metadata);
        Assert.Null(result.Metadata.OrthometricElevationMeters);
        Assert.Single(captureVm.Vertices);
    }

    private static NmeaFix ParseFix(params string[] sentences)
    {
        var asm = new NmeaFixAssembler();
        foreach (var s in sentences)
        {
            asm.Process(s);
        }

        return asm.Current;
    }

    private static string Gga(string time, int quality, string hdop = "0.5", string altitude = "545.4", string geoid = "46.9")
        => Sentence($"GNGGA,{time},4807.038,N,01131.000,E,{quality},12,{hdop},{altitude},M,{geoid},M,,");

    private static string Gst(string time, string latStd, string lonStd, string altStd)
        => Sentence($"GNGST,{time},0.006,0.023,0.020,273.6,{latStd},{lonStd},{altStd}");

    private static string Sentence(string body)
        => $"${body}*{body.Aggregate(0, (cs, c) => cs ^ c):X2}\r\n";

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FragmentedMemoryStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return base.ReadAsync(buffer[..Math.Min(5, buffer.Length)], cancellationToken);
        }
    }

    private sealed class FakeTransport(
        GnssTransportCapabilities kind,
        IReadOnlyList<GnssReceiverEndpoint> endpoints,
        Func<GnssReceiverEndpoint, IGnssReceiverSession> opener) : IGnssReceiverTransport
    {
        public GnssTransportCapabilities TransportKind => kind;

        public Task<IReadOnlyList<GnssReceiverEndpoint>> DiscoverAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(endpoints);

        public Task<IGnssReceiverSession> OpenAsync(GnssReceiverEndpoint endpoint, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(opener(endpoint));
        }
    }

    private sealed class FailingTransport(GnssTransportCapabilities kind, Exception error) : IGnssReceiverTransport
    {
        public GnssTransportCapabilities TransportKind => kind;

        public Task<IReadOnlyList<GnssReceiverEndpoint>> DiscoverAsync(CancellationToken cancellationToken = default)
            => Task.FromException<IReadOnlyList<GnssReceiverEndpoint>>(error);

        public Task<IGnssReceiverSession> OpenAsync(GnssReceiverEndpoint endpoint, CancellationToken cancellationToken = default)
            => Task.FromException<IGnssReceiverSession>(error);
    }
}
