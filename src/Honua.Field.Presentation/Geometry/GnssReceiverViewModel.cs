// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Field.Presentation.Mvvm;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Presentation.Geometry;

/// <summary>Outcome of capturing a high-accuracy vertex from an external GNSS receiver.</summary>
/// <param name="Succeeded">Whether a qualifying vertex was captured and committed.</param>
/// <param name="Cancelled">Whether capture was cancelled by the caller.</param>
/// <param name="Fix">Qualifying NMEA fix when captured.</param>
/// <param name="Vertex">Added geographic vertex when captured.</param>
/// <param name="Metadata">Stamped GNSS provenance metadata when captured.</param>
/// <param name="StatusMessage">User-facing status or error message.</param>
public sealed record GnssReceiverCaptureResult(
    bool Succeeded,
    bool Cancelled,
    NmeaFix? Fix = null,
    FieldGeoPoint? Vertex = null,
    GnssCaptureMetadata? Metadata = null,
    string? StatusMessage = null);

/// <summary>
/// Platform-neutral presentation view-model for external GNSS / RTK receiver configuration
/// and live fix telemetry: exposes the built-in receiver profile selector, antenna-height
/// and geoid-offset inputs with validation, live RTK fix classification and H/V accuracy
/// readout, and multi-transport (Bluetooth SPP + Android USB-serial) vertex capture.
/// </summary>
public sealed class GnssReceiverViewModel : ObservableObject
{
    private readonly IReadOnlyList<IGnssReceiverTransport> _transports;
    private readonly TimeProvider _clock;

    private GnssReceiverProfile _selectedProfile;
    private int _baudRate;
    private string _antennaHeightInput = "0";
    private double _antennaHeightMeters;
    private string _geoidUndulationInput = string.Empty;
    private double? _geoidUndulationOverrideMeters;
    private string _verticalDatum = GnssVerticalConfiguration.DefaultVerticalDatum;
    private string? _verticalConfigError;
    private GnssReceiverEndpoint? _selectedEndpoint;
    private NmeaFix? _latestFix;
    private CorrectedElevationResult? _latestCorrectedElevation;
    private GnssCaptureMetadata? _latestCaptureMetadata;
    private bool _isDiscovering;
    private bool _isCapturing;
    private string? _statusMessage;

    /// <summary>Creates a GNSS receiver view-model over optional transport providers.</summary>
    /// <param name="transports">Registered external GNSS transports (Bluetooth SPP, USB-serial, etc.).</param>
    /// <param name="clock">Optional time provider for freshness gating.</param>
    /// <param name="initialProfile">Optional starting receiver profile (defaults to <see cref="GnssReceiverProfiles.EmlidReach"/>).</param>
    public GnssReceiverViewModel(
        IEnumerable<IGnssReceiverTransport>? transports = null,
        TimeProvider? clock = null,
        GnssReceiverProfile? initialProfile = null)
    {
        _transports = transports?.Where(t => t is not null).ToArray() ?? [];
        _clock = clock ?? TimeProvider.System;
        _selectedProfile = initialProfile ?? GnssReceiverProfiles.EmlidReach;
        _baudRate = _selectedProfile.DefaultBaudRate;
        DiscoveredEndpoints = [];
        ResetFixCommand = new RelayCommand(ResetFix, () => LatestFix is not null);
    }

    /// <summary>All built-in receiver profiles available in the selector.</summary>
    public IReadOnlyList<GnssReceiverProfile> AvailableProfiles => GnssReceiverProfiles.All;

    /// <summary>Discovered Bluetooth SPP and Android USB-serial receiver endpoints.</summary>
    public ObservableCollection<GnssReceiverEndpoint> DiscoveredEndpoints { get; }

    /// <summary>Currently selected receiver profile.</summary>
    public GnssReceiverProfile SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (Equals(_selectedProfile, value))
            {
                return;
            }

            _selectedProfile = value;
            _baudRate = value.DefaultBaudRate;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BaudRate));
            OnPropertyChanged(nameof(RecommendedCorrectionModeLabel));
            RecomputeDerivedTelemetry();
        }
    }

    /// <summary>Active serial baud rate (defaults to <see cref="GnssReceiverProfile.DefaultBaudRate"/>).</summary>
    public int BaudRate
    {
        get => _baudRate;
        set
        {
            if (value is < 300 or > 921600)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Baud rate must be between 300 and 921600.");
            }

            SetProperty(ref _baudRate, value);
        }
    }

    /// <summary>Human-readable recommended correction mode for the selected profile.</summary>
    public string RecommendedCorrectionModeLabel => SelectedProfile.RecommendedCorrectionMode switch
    {
        GnssCorrectionMode.NtripRtk => "NTRIP RTK",
        GnssCorrectionMode.BaseRoverRtk => "Base/Rover RTK",
        GnssCorrectionMode.SbasDgps => "SBAS / DGPS",
        _ => "Autonomous",
    };

    /// <summary>Currently selected discovered receiver endpoint, if any.</summary>
    public GnssReceiverEndpoint? SelectedEndpoint
    {
        get => _selectedEndpoint;
        set
        {
            if (SetProperty(ref _selectedEndpoint, value) && value is not null)
            {
                SelectedProfile = value.Profile;
                BaudRate = value.BaudRate;
            }
        }
    }

    /// <summary>Text input for antenna pole/rod height in metres (bound to UI Entry).</summary>
    public string AntennaHeightInput
    {
        get => _antennaHeightInput;
        set
        {
            var normalized = value ?? string.Empty;
            if (!SetProperty(ref _antennaHeightInput, normalized))
            {
                return;
            }

            ValidateVerticalInputs();
        }
    }

    /// <summary>Validated antenna height above ground in metres.</summary>
    public double AntennaHeightMeters
    {
        get => _antennaHeightMeters;
        private set => SetProperty(ref _antennaHeightMeters, value);
    }

    /// <summary>Optional text input for manual geoid undulation override in metres (blank uses NMEA GGA).</summary>
    public string GeoidUndulationInput
    {
        get => _geoidUndulationInput;
        set
        {
            var normalized = value ?? string.Empty;
            if (!SetProperty(ref _geoidUndulationInput, normalized))
            {
                return;
            }

            ValidateVerticalInputs();
        }
    }

    /// <summary>Validated manual geoid undulation override in metres, or <see langword="null"/> to use GGA.</summary>
    public double? GeoidUndulationOverrideMeters
    {
        get => _geoidUndulationOverrideMeters;
        private set => SetProperty(ref _geoidUndulationOverrideMeters, value);
    }

    /// <summary>Vertical datum label stamped onto captured provenance.</summary>
    public string VerticalDatum
    {
        get => _verticalDatum;
        set
        {
            var normalized = value ?? string.Empty;
            if (!SetProperty(ref _verticalDatum, normalized))
            {
                return;
            }

            ValidateVerticalInputs();
        }
    }

    /// <summary>Validation error for antenna height / geoid / vertical datum configuration, or <see langword="null"/> when valid.</summary>
    public string? VerticalConfigError
    {
        get => _verticalConfigError;
        private set
        {
            if (SetProperty(ref _verticalConfigError, value))
            {
                OnPropertyChanged(nameof(HasValidVerticalConfiguration));
            }
        }
    }

    /// <summary>Whether the current vertical configuration is valid and ready for capture.</summary>
    public bool HasValidVerticalConfiguration => VerticalConfigError is null;

    /// <summary>Most recent assembled NMEA fix received from the external receiver.</summary>
    public NmeaFix? LatestFix
    {
        get => _latestFix;
        private set
        {
            if (SetProperty(ref _latestFix, value))
            {
                (ResetFixCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>High-level fix classification (<c>RTK Fixed</c>, <c>RTK Float</c>, <c>DGPS</c>, <c>GPS</c>, <c>Invalid</c>).</summary>
    public GnssFixClassification FixClassification
        => LatestFix is { } fix ? GnssFixClassifier.Classify(fix) : GnssFixClassification.Invalid;

    /// <summary>Operator-facing fix quality label.</summary>
    public string FixQualityLabel => GnssFixClassifier.DisplayLabel(FixClassification);

    /// <summary>Formatted horizontal accuracy readout.</summary>
    public string HorizontalAccuracyDisplay
    {
        get
        {
            if (LatestFix?.HorizontalAccuracyMeters is not { } h)
            {
                return "—";
            }

            var source = LatestFix.HasGstHorizontalAccuracy ? "GST" : "HDOP";
            return string.Format(CultureInfo.InvariantCulture, "±{0:F2} m ({1})", h, source);
        }
    }

    /// <summary>Formatted vertical accuracy readout.</summary>
    public string VerticalAccuracyDisplay => LatestFix?.VerticalAccuracyMeters is { } v
        ? string.Format(CultureInfo.InvariantCulture, "±{0:F2} m", v)
        : "—";

    /// <summary>Formatted corrected orthometric elevation readout.</summary>
    public string ElevationDisplay => LatestCorrectedElevation is { } elev
        ? string.Format(CultureInfo.InvariantCulture, "{0:F2} m ({1})", elev.OrthometricElevationMeters, elev.VerticalDatum)
        : "—";

    /// <summary>Single-line live receiver readout combining fix quality, H/V accuracy, satellites, and elevation.</summary>
    public string FixSummary
    {
        get
        {
            if (LatestFix is null)
            {
                return "No receiver fix";
            }

            var parts = new List<string>(5)
            {
                FixQualityLabel,
                $"H {HorizontalAccuracyDisplay}",
            };

            if (LatestFix.VerticalAccuracyMeters is not null)
            {
                parts.Add($"V {VerticalAccuracyDisplay}");
            }

            if (LatestFix.SatellitesUsed is { } sats)
            {
                parts.Add($"{sats} sat");
            }

            if (LatestCorrectedElevation is not null)
            {
                parts.Add($"Elev {ElevationDisplay}");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>Latest antenna/geoid-corrected ground elevation, when altitude is available.</summary>
    public CorrectedElevationResult? LatestCorrectedElevation
    {
        get => _latestCorrectedElevation;
        private set => SetProperty(ref _latestCorrectedElevation, value);
    }

    /// <summary>Latest capture provenance metadata derived from <see cref="LatestFix"/> and configuration.</summary>
    public GnssCaptureMetadata? LatestCaptureMetadata
    {
        get => _latestCaptureMetadata;
        private set => SetProperty(ref _latestCaptureMetadata, value);
    }

    /// <summary>Whether endpoint discovery is currently in progress.</summary>
    public bool IsDiscovering
    {
        get => _isDiscovering;
        private set => SetProperty(ref _isDiscovering, value);
    }

    /// <summary>Whether a receiver vertex capture is currently in flight.</summary>
    public bool IsCapturing
    {
        get => _isCapturing;
        private set => SetProperty(ref _isCapturing, value);
    }

    /// <summary>Latest user-facing status or error message.</summary>
    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    /// <summary>Clears the live fix readout.</summary>
    public ICommand ResetFixCommand { get; }

    /// <summary>Selects a built-in receiver profile by ID (case-insensitive).</summary>
    /// <param name="profileId">Profile identifier.</param>
    /// <returns><see langword="true"/> when matched.</returns>
    public bool SelectProfileById(string? profileId)
    {
        if (!GnssReceiverProfiles.TryGetById(profileId, out var profile) || profile is null)
        {
            return false;
        }

        SelectedProfile = profile;
        return true;
    }

    /// <summary>Builds a validated <see cref="GnssVerticalConfiguration"/>, or returns <see langword="null"/> when inputs have errors.</summary>
    /// <returns>Validated configuration or <see langword="null"/>.</returns>
    public GnssVerticalConfiguration? TryBuildVerticalConfiguration()
    {
        if (!HasValidVerticalConfiguration)
        {
            return null;
        }

        return new GnssVerticalConfiguration
        {
            AntennaHeightMeters = AntennaHeightMeters,
            GeoidUndulationOverrideMeters = GeoidUndulationOverrideMeters,
            VerticalDatum = VerticalDatum.Trim(),
        }.Validate();
    }

    /// <summary>Pushes a live NMEA fix into the view-model and updates all accuracy, quality, and elevation readouts.</summary>
    /// <param name="fix">Assembled fix update.</param>
    /// <param name="transport">Optional transport that delivered the fix.</param>
    /// <param name="deviceName">Optional device label.</param>
    public void UpdateLiveFix(
        NmeaFix fix,
        GnssTransportCapabilities transport = GnssTransportCapabilities.None,
        string? deviceName = null)
    {
        ArgumentNullException.ThrowIfNull(fix);
        LatestFix = fix;
        RecomputeDerivedTelemetry(transport, deviceName);
    }

    /// <summary>Clears the live fix and provenance readouts.</summary>
    public void ResetFix()
    {
        LatestFix = null;
        LatestCorrectedElevation = null;
        LatestCaptureMetadata = null;
        NotifyFixReadouts();
    }

    /// <summary>Discovers available receiver endpoints across all registered transports.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>All discovered endpoints.</returns>
    public async Task<IReadOnlyList<GnssReceiverEndpoint>> RefreshEndpointsAsync(CancellationToken cancellationToken = default)
    {
        IsDiscovering = true;
        var discovered = new List<GnssReceiverEndpoint>();
        var failures = new List<string>();

        try
        {
            foreach (var transport in _transports)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var endpoints = await transport.DiscoverAsync(cancellationToken).ConfigureAwait(false);
                    discovered.AddRange(endpoints);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failures.Add(ex.Message);
                }
            }

            DiscoveredEndpoints.Clear();
            foreach (var endpoint in discovered)
            {
                DiscoveredEndpoints.Add(endpoint);
            }

            if (discovered.Count > 0 && (SelectedEndpoint is null || !discovered.Contains(SelectedEndpoint)))
            {
                SelectedEndpoint = discovered[0];
            }

            StatusMessage = discovered.Count > 0
                ? $"Found {discovered.Count} external GNSS receiver(s)."
                : failures.Count > 0
                    ? failures[0]
                    : "No external GNSS receivers detected.";

            return discovered;
        }
        finally
        {
            IsDiscovering = false;
        }
    }

    /// <summary>
    /// Opens <paramref name="endpoint"/> on its matching transport, reads a qualifying fix using
    /// the active receiver profile and vertical configuration, stamps <see cref="GnssCaptureMetadata"/>
    /// onto <paramref name="captureViewModel"/>, commits the vertex, and guarantees session disposal.
    /// </summary>
    /// <param name="endpoint">Endpoint to connect to.</param>
    /// <param name="captureViewModel">Geometry capture view-model to receive the vertex and provenance.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured capture result.</returns>
    public async Task<GnssReceiverCaptureResult> CaptureVertexAsync(
        GnssReceiverEndpoint endpoint,
        MapCaptureViewModel captureViewModel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(captureViewModel);

        var verticalConfig = TryBuildVerticalConfiguration();
        if (verticalConfig is null)
        {
            StatusMessage = VerticalConfigError;
            return new GnssReceiverCaptureResult(false, false, StatusMessage: VerticalConfigError);
        }

        var transport = _transports.FirstOrDefault(t => t.TransportKind == endpoint.Transport);
        if (transport is null)
        {
            const string missingTransport = "No transport is available for the selected receiver.";
            StatusMessage = missingTransport;
            return new GnssReceiverCaptureResult(false, false, StatusMessage: missingTransport);
        }

        IsCapturing = true;
        StatusMessage = $"Connecting to {endpoint.DisplayName}...";

        try
        {
            await using var session = await transport.OpenAsync(endpoint, cancellationToken).ConfigureAwait(false);
            var fix = await ReceiverVertexCapture.ReadAsync(
                session,
                SelectedProfile,
                _clock,
                update =>
                {
                    UpdateLiveFix(update, endpoint.Transport, endpoint.DisplayName);
                    StatusMessage = FixSummary;
                },
                cancellationToken).ConfigureAwait(false);

            UpdateLiveFix(fix, endpoint.Transport, endpoint.DisplayName);
            var metadata = GnssCaptureMetadata.FromFix(
                fix,
                SelectedProfile,
                verticalConfig,
                endpoint.Transport,
                endpoint.DisplayName);
            LatestCaptureMetadata = metadata;

            captureViewModel.SetGnssMetadata(metadata);
            captureViewModel.AddAveragedVertex([fix.ToFieldGeoPoint()]);
            var added = captureViewModel.Vertices[^1];

            StatusMessage = $"Receiver vertex added. {FixSummary}";
            return new GnssReceiverCaptureResult(true, false, fix, added, metadata, StatusMessage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StatusMessage = "Receiver capture cancelled.";
            return new GnssReceiverCaptureResult(false, Cancelled: true, StatusMessage: StatusMessage);
        }
        catch (EndOfStreamException ex)
        {
            StatusMessage = ex.Message;
            return new GnssReceiverCaptureResult(false, false, StatusMessage: ex.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            StatusMessage = ex.Message;
            return new GnssReceiverCaptureResult(false, false, StatusMessage: ex.Message);
        }
        finally
        {
            IsCapturing = false;
        }
    }

    private void ValidateVerticalInputs()
    {
        if (string.IsNullOrWhiteSpace(_antennaHeightInput))
        {
            AntennaHeightMeters = 0;
        }
        else if (!double.TryParse(_antennaHeightInput.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var antennaHeight)
            || !double.IsFinite(antennaHeight)
            || antennaHeight < 0
            || antennaHeight > GnssVerticalConfiguration.MaxAntennaHeightMeters)
        {
            VerticalConfigError = $"Antenna height must be between 0 and {GnssVerticalConfiguration.MaxAntennaHeightMeters} m.";
            RecomputeDerivedTelemetry();
            return;
        }
        else
        {
            AntennaHeightMeters = antennaHeight;
        }

        if (string.IsNullOrWhiteSpace(_geoidUndulationInput))
        {
            GeoidUndulationOverrideMeters = null;
        }
        else if (!double.TryParse(_geoidUndulationInput.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var geoid)
            || !double.IsFinite(geoid)
            || geoid < GnssVerticalConfiguration.MinGeoidUndulationMeters
            || geoid > GnssVerticalConfiguration.MaxGeoidUndulationMeters)
        {
            VerticalConfigError =
                $"Geoid offset must be between {GnssVerticalConfiguration.MinGeoidUndulationMeters} and {GnssVerticalConfiguration.MaxGeoidUndulationMeters} m.";
            RecomputeDerivedTelemetry();
            return;
        }
        else
        {
            GeoidUndulationOverrideMeters = geoid;
        }

        if (string.IsNullOrWhiteSpace(_verticalDatum))
        {
            VerticalConfigError = "Vertical datum cannot be blank.";
            RecomputeDerivedTelemetry();
            return;
        }

        VerticalConfigError = null;
        RecomputeDerivedTelemetry();
    }

    private void RecomputeDerivedTelemetry(
        GnssTransportCapabilities transport = GnssTransportCapabilities.None,
        string? deviceName = null)
    {
        if (LatestFix is { } fix && TryBuildVerticalConfiguration() is { } config)
        {
            GnssElevationCalculator.TryCalculateFromFix(fix, config, out var corrected);
            LatestCorrectedElevation = corrected;
            var effectiveTransport = transport != GnssTransportCapabilities.None
                ? transport
                : SelectedEndpoint?.Transport ?? GnssTransportCapabilities.None;
            var effectiveDevice = deviceName ?? SelectedEndpoint?.DisplayName;
            LatestCaptureMetadata = GnssCaptureMetadata.FromFix(
                fix,
                SelectedProfile,
                config,
                effectiveTransport,
                effectiveDevice);
        }
        else
        {
            LatestCorrectedElevation = null;
            LatestCaptureMetadata = null;
        }

        NotifyFixReadouts();
    }

    private void NotifyFixReadouts()
    {
        OnPropertyChanged(nameof(FixClassification));
        OnPropertyChanged(nameof(FixQualityLabel));
        OnPropertyChanged(nameof(HorizontalAccuracyDisplay));
        OnPropertyChanged(nameof(VerticalAccuracyDisplay));
        OnPropertyChanged(nameof(ElevationDisplay));
        OnPropertyChanged(nameof(FixSummary));
    }
}
