// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Capture;
using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Field.Presentation.Platform;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Presentation.Geometry;

/// <summary>Outcome of checking whether the active draft still matches the active account/layer scope.</summary>
public enum ScopeVerificationOutcome
{
    /// <summary>Scope matches; editing may continue.</summary>
    Valid,

    /// <summary>Location picker scope drifted; picker must be disabled and cleared.</summary>
    LocationPickerInvalidated,

    /// <summary>Standalone capture scope drifted; geometry must be reset.</summary>
    CaptureReset,
}

/// <summary>Result of enabling snapping from saved inspections and downloaded layer features.</summary>
public sealed record SnapEnableResult(bool Enabled, bool AbortedStale, string? StatusMessage);

/// <summary>Result of downloading paginated snap targets from the server layer.</summary>
public sealed record SnapDownloadResult(bool Succeeded, int TargetCount, string? StatusMessage);

/// <summary>Result of committing the current geometry or picked location.</summary>
public sealed record GeometryCommitResult(
    bool Succeeded,
    bool ScopeInvalidated,
    FieldGeoPoint? PickedLocation = null,
    string? GeoJson = null,
    string? StatusMessage = null);

/// <summary>Result of reopening a previously saved geometry from device storage.</summary>
public sealed record GeometryReopenResult(
    bool Succeeded,
    bool ScopeChanged,
    CapturedGeometry? Saved = null,
    string? StatusMessage = null);

/// <summary>Result of capturing an averaged GPS vertex.</summary>
public sealed record GpsVertexCaptureResult(
    bool Succeeded,
    bool Cancelled,
    FieldGeoPoint? AddedVertex = null,
    string? StatusMessage = null);

/// <summary>
/// Platform-neutral coordinator for geometry capture workflows (geometry type state,
/// scope validation, snap target loading/download/status, GPS averaging, commit, and
/// reopen). Keeps <c>GeometryCapturePage</c> as a thin MAUI rendering and gesture adapter.
/// </summary>
public sealed class GeometryCaptureCoordinator
{
    /// <summary>Page size used when pulling snap features from the server.</summary>
    public const int SnapDownloadPageSize = 250;

    /// <summary>Maximum number of server features permitted in a single snap download.</summary>
    public const int MaxSnapDownloadFeatures = 5000;

    /// <summary>Maximum number of snap vertices permitted in a single snap download.</summary>
    public const int MaxSnapDownloadVertices = 10000;

    /// <summary>Default timeout waiting for qualifying GPS samples.</summary>
    public static readonly TimeSpan DefaultGpsTimeout = TimeSpan.FromSeconds(25);

    private readonly TimeProvider _timeProvider;
    private Action<FieldGeoPoint>? _applyLocation;
    private Func<bool>? _locationScopeIsCurrent;
    private int _snapRequest;
    private string? _snapPrincipal;
    private Uri? _snapDeployment;
    private string? _snapForm;
    private OrdinaryReplayScope? _snapScope;
    private IReadOnlyList<SnapTarget> _savedSnapTargets = [];
    private IReadOnlyList<SnapTarget> _snapTargets = [];
    private bool _hasDownloadedSnapTargets;

    /// <summary>Creates a coordinator initialized to point capture in <paramref name="initialScope"/>.</summary>
    public GeometryCaptureCoordinator(CaptureScope initialScope, TimeProvider? timeProvider = null)
    {
        DraftScope = initialScope;
        _timeProvider = timeProvider ?? TimeProvider.System;
        ViewModel = new MapCaptureViewModel(CapturedGeometryType.Point);
    }

    /// <summary>Active geometry capture view-model.</summary>
    public MapCaptureViewModel ViewModel { get; private set; }

    /// <summary>Account/service/layer/form scope captured when this draft began.</summary>
    public CaptureScope DraftScope { get; private set; }

    /// <summary>Whether the coordinator is running in single-location picker mode for a form field.</summary>
    public bool IsLocationPicker => _applyLocation is not null;

    /// <summary>Active snap targets currently loaded into <see cref="ViewModel"/>.</summary>
    public IReadOnlyList<SnapTarget> SnapTargets => _snapTargets;

    /// <summary>Whether snapping is currently enabled.</summary>
    public bool SnapEnabled => ViewModel.SnapEnabled;

    /// <summary>Whether the Done/Apply button should be enabled.</summary>
    public bool CanCommit => ViewModel.TopologyWarning is null && (!IsLocationPicker || ViewModel.IsComplete);

    /// <summary>Configures single-location picker mode for a form field.</summary>
    public void ConfigureLocationPicker(FieldGeoPoint? previous, Action<FieldGeoPoint> apply, Func<bool> scopeIsCurrent)
    {
        _applyLocation = apply ?? throw new ArgumentNullException(nameof(apply));
        _locationScopeIsCurrent = scopeIsCurrent ?? throw new ArgumentNullException(nameof(scopeIsCurrent));
        if (previous is not null)
        {
            ViewModel.AddVertex(previous);
        }
    }

    /// <summary>Switches the active geometry type and resets snap state and draft scope.</summary>
    public void SwitchGeometryType(CapturedGeometryType type, CaptureScope currentScope)
    {
        DraftScope = currentScope;
        DisableSnap();
        ViewModel = new MapCaptureViewModel(type);
    }

    /// <summary>Verifies that the active account/layer/form scope still matches the draft.</summary>
    public (ScopeVerificationOutcome Outcome, string? StatusMessage) VerifyDraftScope(CaptureScope currentScope)
    {
        if (_locationScopeIsCurrent is { } scopeIsCurrent && (!scopeIsCurrent() || DraftScope != currentScope))
        {
            ViewModel.ClearCommand.Execute(null);
            DisableSnap();
            return (ScopeVerificationOutcome.LocationPickerInvalidated,
                "Account, form or layer changed. Cancel and return to the original inspection.");
        }

        if (DraftScope == currentScope)
        {
            return (ScopeVerificationOutcome.Valid, null);
        }

        SwitchGeometryType(ViewModel.GeometryType, currentScope);
        return (ScopeVerificationOutcome.CaptureReset, "Account or layer changed. Start a new capture.");
    }

    /// <summary>
    /// Checks whether active snap targets belong to a stale account, deployment, form, or layer,
    /// disabling snapping if so and returning the user-facing status message.
    /// </summary>
    public string? CheckSnapScope(
        string? currentPrincipal,
        Uri currentDeployment,
        string currentFormId,
        Func<OrdinaryReplayScope, bool> matchesPullScope)
    {
        ArgumentNullException.ThrowIfNull(currentDeployment);
        ArgumentNullException.ThrowIfNull(matchesPullScope);

        if (ViewModel.SnapEnabled
            && (_snapPrincipal != currentPrincipal
                || _snapDeployment != currentDeployment
                || _snapForm != currentFormId
                || (_snapScope is { } scope && !matchesPullScope(scope))))
        {
            const string message = "Account or layer changed. Enable snapping again.";
            DisableSnap();
            return message;
        }

        return null;
    }

    /// <summary>Disables snapping and clears all cached snap target metadata.</summary>
    public void DisableSnap()
    {
        _snapRequest++;
        _snapPrincipal = null;
        _snapDeployment = null;
        _snapForm = null;
        _snapScope = null;
        _savedSnapTargets = [];
        _snapTargets = [];
        _hasDownloadedSnapTargets = false;
        ViewModel.SnapEnabled = false;
        ViewModel.SetSnapTargets(null);
    }

    /// <summary>Formats the user-facing status announcement for a snap result.</summary>
    public string? FormatSnapResult(SnapResult result)
    {
        if (!ViewModel.SnapEnabled)
        {
            return null;
        }

        return result.Kind switch
        {
            SnapKind.Edge => "Snapped to a downloaded feature edge.",
            SnapKind.Vertex when _savedSnapTargets.Any(target =>
                target.Vertices[0].Latitude == result.Point.Latitude &&
                target.Vertices[0].Longitude == result.Point.Longitude) =>
                "Snapped to a saved inspection point.",
            SnapKind.Vertex => "Snapped to a downloaded feature vertex.",
            _ => _hasDownloadedSnapTargets
                ? "No snap target within 5 m."
                : "No saved inspection point within 5 m.",
        };
    }

    /// <summary>Loads saved inspection points and cached downloaded features and enables snapping.</summary>
    public async Task<SnapEnableResult> EnableSnapAsync(
        string? principal,
        Uri deployment,
        string formId,
        OrdinaryReplayScope? scope,
        Func<CancellationToken, Task<IReadOnlyList<FieldRecordEntry>>> loadRecordsAsync,
        Func<OrdinaryReplayScope, CancellationToken, Task<SnapTarget[]>> readDownloadedAsync,
        Func<string?> currentPrincipalProvider,
        Func<Uri> currentDeploymentProvider,
        Func<string> currentFormProvider,
        Func<OrdinaryReplayScope, bool> matchesPullScope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentNullException.ThrowIfNull(loadRecordsAsync);
        ArgumentNullException.ThrowIfNull(readDownloadedAsync);
        ArgumentNullException.ThrowIfNull(currentPrincipalProvider);
        ArgumentNullException.ThrowIfNull(currentDeploymentProvider);
        ArgumentNullException.ThrowIfNull(currentFormProvider);
        ArgumentNullException.ThrowIfNull(matchesPullScope);

        if (principal is null)
        {
            return new SnapEnableResult(false, false, "Sign in to use saved inspection points or downloaded features.");
        }

        var request = ++_snapRequest;
        try
        {
            var records = await loadRecordsAsync(cancellationToken);
            var downloaded = scope is null
                ? []
                : await readDownloadedAsync(scope, cancellationToken);

            if (request != _snapRequest
                || principal != currentPrincipalProvider()
                || deployment != currentDeploymentProvider()
                || formId != currentFormProvider()
                || (scope is not null && !matchesPullScope(scope)))
            {
                return new SnapEnableResult(false, AbortedStale: true, null);
            }

            var saved = SavedInspectionSnapTargets.Select(records, deployment, formId, principal);
            IReadOnlyList<SnapTarget> targets = [.. saved, .. downloaded];
            if (targets.Count == 0)
            {
                return new SnapEnableResult(false, false,
                    "Save an inspection with a location or download snap features first.");
            }

            _snapPrincipal = principal;
            _snapDeployment = deployment;
            _snapForm = formId;
            _snapScope = scope;
            _savedSnapTargets = saved;
            _snapTargets = targets;
            _hasDownloadedSnapTargets = downloaded.Length > 0;
            ViewModel.SetSnapTargets(targets);
            ViewModel.SnapEnabled = true;
            return new SnapEnableResult(true, false,
                "Zoom in and tap or drag within 5 m of a marked point or edge.");
        }
        catch (Exception) when (request == _snapRequest)
        {
            return new SnapEnableResult(false, false, "Could not load snap targets. Try again.");
        }
        catch (Exception)
        {
            return new SnapEnableResult(false, AbortedStale: true, null);
        }
    }

    /// <summary>Downloads paginated snap features from the configured layer with feature/vertex caps.</summary>
    public async Task<SnapDownloadResult> DownloadSnapFeaturesAsync(
        OrdinaryReplayScope? scope,
        Func<OrdinaryReplayScope, int, int, CancellationToken, Task<InboxPage>> pullPageAsync,
        Func<OrdinaryReplayScope, SnapTarget[], CancellationToken, Task> saveCacheAsync,
        Func<OrdinaryReplayScope, bool> matchesPullScope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pullPageAsync);
        ArgumentNullException.ThrowIfNull(saveCacheAsync);
        ArgumentNullException.ThrowIfNull(matchesPullScope);

        if (scope is null)
        {
            return new SnapDownloadResult(false, 0, "Sign in to download features from the configured layer.");
        }

        try
        {
            List<SnapTarget> targets = [];
            var vertexCount = 0;
            var offset = 0;
            while (true)
            {
                var page = await pullPageAsync(scope, offset, SnapDownloadPageSize, cancellationToken).ConfigureAwait(false);
                foreach (var record in page.Records)
                {
                    foreach (var target in DownloadedFeatureSnapTargets.FromGeometry(record.Wgs84Geometry))
                    {
                        vertexCount += target.Vertices.Count;
                        if (vertexCount > MaxSnapDownloadVertices)
                        {
                            throw new InvalidOperationException("The layer exceeds the 10,000-vertex download limit.");
                        }

                        targets.Add(target);
                    }
                }

                if (page.NextOffset > MaxSnapDownloadFeatures || (page.HasMore && page.NextOffset >= MaxSnapDownloadFeatures))
                {
                    throw new InvalidOperationException("The layer exceeds the 5,000-feature download limit.");
                }

                if (!page.HasMore)
                {
                    break;
                }

                offset = page.NextOffset;
            }

            if (!matchesPullScope(scope))
            {
                return new SnapDownloadResult(false, 0, null);
            }

            await saveCacheAsync(scope, targets.ToArray(), cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested || !matchesPullScope(scope))
            {
                return new SnapDownloadResult(false, 0, null);
            }

            DisableSnap();
            return new SnapDownloadResult(
                true,
                targets.Count,
                targets.Count == 0
                    ? "No usable geometry was found in the configured layer."
                    : "Snap features downloaded. Enable snapping to use them offline.");
        }
        catch (OperationCanceledException)
        {
            return new SnapDownloadResult(false, 0, "Snap feature download interrupted. Try again.");
        }
        catch (InvalidOperationException ex)
        {
            return new SnapDownloadResult(false, 0, ex.Message);
        }
        catch (Exception)
        {
            return new SnapDownloadResult(false, 0, "Could not download snap features. Try again.");
        }
    }

    /// <summary>Validates and commits either a picked location or a standalone captured geometry.</summary>
    public async Task<GeometryCommitResult> CommitAsync(
        CaptureScope currentScope,
        FieldGeoPoint center,
        int zoom,
        Func<CaptureScope, CapturedGeometry, CancellationToken, Task> saveAsync,
        Func<CaptureScope> latestScopeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(center);
        ArgumentNullException.ThrowIfNull(saveAsync);
        ArgumentNullException.ThrowIfNull(latestScopeProvider);

        var (outcome, scopeMessage) = VerifyDraftScope(currentScope);
        if (outcome != ScopeVerificationOutcome.Valid)
        {
            return new GeometryCommitResult(false, ScopeInvalidated: true, StatusMessage: scopeMessage);
        }

        if (ViewModel.TopologyWarning is not null)
        {
            return new GeometryCommitResult(false, ScopeInvalidated: false);
        }

        if (!ViewModel.IsComplete)
        {
            return new GeometryCommitResult(false, ScopeInvalidated: false,
                StatusMessage: $"{ViewModel.GeometryType} needs more vertices.");
        }

        if (_applyLocation is { } apply)
        {
            var picked = ViewModel.Vertices[0];
            apply(picked);
            return new GeometryCommitResult(true, ScopeInvalidated: false, PickedLocation: picked);
        }

        var capture = new CapturedGeometry(
            ViewModel.GeometryType,
            [.. ViewModel.Vertices],
            center,
            zoom,
            ViewModel.LatestGnssMetadata);
        var geoJson = ViewModel.ToGeoJson();
        await saveAsync(currentScope, capture, cancellationToken);
        return currentScope == latestScopeProvider()
            ? new GeometryCommitResult(true, ScopeInvalidated: false, GeoJson: geoJson)
            : new GeometryCommitResult(true, ScopeInvalidated: true);
    }

    /// <summary>Reopens the last saved geometry for <paramref name="currentScope"/>.</summary>
    public async Task<GeometryReopenResult> ReopenAsync(
        CaptureScope currentScope,
        Func<CaptureScope, CancellationToken, Task<CapturedGeometry?>> readAsync,
        Func<CaptureScope> latestScopeProvider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readAsync);
        ArgumentNullException.ThrowIfNull(latestScopeProvider);

        var saved = await readAsync(currentScope, cancellationToken);
        if (currentScope != latestScopeProvider())
        {
            return new GeometryReopenResult(false, ScopeChanged: true);
        }

        if (saved is null)
        {
            return new GeometryReopenResult(false, ScopeChanged: false,
                StatusMessage: "No geometry saved for this account and layer.");
        }

        SwitchGeometryType(saved.Type, currentScope);
        foreach (var vertex in saved.Vertices)
        {
            ViewModel.AddVertex(vertex);
        }

        ViewModel.SetGnssMetadata(saved.GnssMetadata);
        return new GeometryReopenResult(true, ScopeChanged: false, Saved: saved);
    }

    /// <summary>
    /// Runs a foreground GPS averaging session over <paramref name="locationService"/>,
    /// collecting <see cref="MapCaptureViewModel.RequiredDeviceSamples"/> accurate fixes
    /// and committing the averaged vertex.
    /// </summary>
    public async Task<GpsVertexCaptureResult> CaptureGpsVertexAsync(
        IFieldLocationService locationService,
        Action<string> reportProgress,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(locationService);
        ArgumentNullException.ThrowIfNull(reportProgress);

        var vm = ViewModel;
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listening = false;
        var startedAt = DateTimeOffset.MaxValue;
        var sampleGate = new object();

        void OnReading(FieldLocationReading reading)
        {
            var receivedAt = _timeProvider.GetUtcNow();
            int sampleCount;
            bool completed;
            lock (sampleGate)
            {
                if (cancellationToken.IsCancellationRequested || finished.Task.IsCompleted || reading.Timestamp < startedAt ||
                    !vm.TryAddDeviceGpsSample(
                        reading.Latitude, reading.Longitude, reading.AccuracyMeters, reading.Timestamp, receivedAt))
                {
                    return;
                }

                sampleCount = vm.AveragingSampleCount;
                completed = sampleCount == MapCaptureViewModel.RequiredDeviceSamples;
            }

            reportProgress($"Hold still for GPS fixes ({sampleCount}/{MapCaptureViewModel.RequiredDeviceSamples}).");
            if (completed)
            {
                finished.TrySetResult(true);
            }
        }

        void OnFailed() => finished.TrySetResult(false);

        vm.BeginGpsAveraging();
        reportProgress($"Hold still for GPS fixes (0/{MapCaptureViewModel.RequiredDeviceSamples}).");

        try
        {
            var permission = await locationService.CheckPermissionAsync(cancellationToken);
            if (permission != FieldLocationPermissionStatus.Granted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                permission = await locationService.RequestPermissionAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (permission != FieldLocationPermissionStatus.Granted)
            {
                return new GpsVertexCaptureResult(false, false,
                    StatusMessage: "Location permission is required. Enable precise location and retry.");
            }

            startedAt = _timeProvider.GetUtcNow();
            var startStatus = await locationService.StartListeningAsync(
                FieldLocationAccuracy.Best,
                TimeSpan.FromSeconds(1),
                OnReading,
                OnFailed,
                cancellationToken);

            // Record active listening immediately so finally stops the platform listener
            // even if cancellation arrived while StartListeningAsync was pending.
            if (startStatus == FieldLocationFailureKind.None)
            {
                listening = true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (startStatus != FieldLocationFailureKind.None)
            {
                return new GpsVertexCaptureResult(false, false, StatusMessage: startStatus switch
                {
                    FieldLocationFailureKind.PermissionDenied =>
                        "Location permission is required. Enable precise location and retry.",
                    FieldLocationFailureKind.LocationDisabled =>
                        "Device location is off. Turn it on and retry.",
                    FieldLocationFailureKind.NotSupported =>
                        "This device does not support GPS capture.",
                    _ => "Could not receive GPS fixes. Check location settings and retry.",
                });
            }

            var effectiveTimeout = timeout ?? DefaultGpsTimeout;
            if (!await finished.Task.WaitAsync(effectiveTimeout, cancellationToken))
            {
                return new GpsVertexCaptureResult(false, false,
                    StatusMessage: "Could not receive GPS fixes. Check location settings and retry.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            vm.CommitAveragedVertex();
            var added = vm.Vertices[^1];
            return new GpsVertexCaptureResult(true, false, added,
                $"GPS vertex added. Estimated accuracy {added.AccuracyMeters:F1} m.");
        }
        catch (TimeoutException)
        {
            return new GpsVertexCaptureResult(false, false,
                StatusMessage: "GPS accuracy was too low or fixes stopped. Move into the open and retry.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new GpsVertexCaptureResult(false, Cancelled: true);
        }
        finally
        {
            if (listening)
            {
                locationService.StopListening();
            }

            vm.CancelGpsAveraging();
        }
    }

    /// <summary>Formats the primary geometry/location status line for the page footer.</summary>
    public string FormatStatusText()
    {
        if (IsLocationPicker)
        {
            return ViewModel.Vertices.Count == 0
                ? "Tap the map to pick a location."
                : MediaCaptureMetadata.FormatGeotag(ViewModel.Vertices[0]) ?? string.Empty;
        }

        return $"{ViewModel.GeometryType}: {ViewModel.Vertices.Count} vertex(es){(ViewModel.IsComplete ? " ✓" : string.Empty)}";
    }
}
