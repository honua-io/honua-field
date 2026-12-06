// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Forms;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Field.Presentation.Geometry;
using Honua.Field.Presentation.Platform;
using Honua.Sdk.Field.Records;
using NetTopologySuite.Geometries;

namespace Honua.Field.Presentation.Tests;

public class GeometryCaptureCoordinatorTests
{
    private static readonly Uri Deployment = new("https://field.example.test/");
    private static readonly CaptureScope ScopeA = new(Deployment.AbsoluteUri, "svc", 0, "form-1", "user-1");
    private static readonly CaptureScope ScopeB = new(Deployment.AbsoluteUri, "svc", 0, "form-1", "user-2");
    private static readonly OrdinaryReplayScope PullScope = new(new GeoServicesTarget(Deployment.AbsoluteUri, "svc", 0), "user-1");

    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class StreamingLocationService : IFieldLocationService
    {
        public FieldLocationPermissionStatus InitialPermission { get; set; } = FieldLocationPermissionStatus.Granted;
        public FieldLocationPermissionStatus RequestedPermission { get; set; } = FieldLocationPermissionStatus.Granted;
        public FieldLocationFailureKind StartResult { get; set; } = FieldLocationFailureKind.None;
        public Action<Action<FieldLocationReading>, Action>? OnStarted { get; set; }
        public int StopCalls { get; private set; }

        public Task<FieldLocationPermissionStatus> CheckPermissionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(InitialPermission);

        public Task<FieldLocationPermissionStatus> RequestPermissionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(RequestedPermission);

        public Task<FieldLocationReading?> GetLastKnownLocationAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<FieldLocationReading?>(null);

        public Task<FieldLocationCaptureResult> GetCurrentLocationAsync(
            FieldLocationAccuracy accuracy, TimeSpan timeout, CancellationToken cancellationToken = default)
            => Task.FromResult(FieldLocationCaptureResult.Fail(FieldLocationFailureKind.Unavailable));

        public Task<FieldLocationFailureKind> StartListeningAsync(
            FieldLocationAccuracy accuracy,
            TimeSpan minimumInterval,
            Action<FieldLocationReading> onReading,
            Action onFailed,
            CancellationToken cancellationToken = default)
        {
            if (StartResult == FieldLocationFailureKind.None)
            {
                OnStarted?.Invoke(onReading, onFailed);
            }

            return Task.FromResult(StartResult);
        }

        public void StopListening() => StopCalls++;
    }

    [Fact]
    public void SwitchGeometryType_and_FormatStatusText_reflect_mode_and_completeness()
    {
        var coordinator = new GeometryCaptureCoordinator(ScopeA);
        Assert.Equal("Point: 0 vertex(es)", coordinator.FormatStatusText());

        coordinator.ViewModel.AddVertex(new FieldGeoPoint(21.3, -157.8));
        Assert.Equal("Point: 1 vertex(es) ✓", coordinator.FormatStatusText());

        coordinator.SwitchGeometryType(CapturedGeometryType.Line, ScopeA);
        Assert.Equal(CapturedGeometryType.Line, coordinator.ViewModel.GeometryType);
        Assert.Empty(coordinator.ViewModel.Vertices);
    }

    [Fact]
    public void LocationPicker_mode_validates_scope_and_commits_picked_point()
    {
        var coordinator = new GeometryCaptureCoordinator(ScopeA);
        FieldGeoPoint? applied = null;
        var scopeCurrent = true;
        var previous = new FieldGeoPoint(21.3069, -157.8583);

        coordinator.ConfigureLocationPicker(previous, p => applied = p, () => scopeCurrent);
        Assert.True(coordinator.IsLocationPicker);
        Assert.True(coordinator.CanCommit);
        Assert.Contains("21.30690", coordinator.FormatStatusText());

        // Drift invalidates location picker
        scopeCurrent = false;
        var (outcome, msg) = coordinator.VerifyDraftScope(ScopeA);
        Assert.Equal(ScopeVerificationOutcome.LocationPickerInvalidated, outcome);
        Assert.Contains("Cancel and return", msg);
        Assert.Empty(coordinator.ViewModel.Vertices);
        Assert.Equal("Tap the map to pick a location.", coordinator.FormatStatusText());
    }

    [Fact]
    public async Task CommitAsync_handles_location_picker_standalone_save_incomplete_and_scope_drift()
    {
        // Standalone incomplete
        var coordinator = new GeometryCaptureCoordinator(ScopeA);
        var incomplete = await coordinator.CommitAsync(
            ScopeA, new FieldGeoPoint(0, 0), 12, (_, _, _) => Task.CompletedTask, () => ScopeA);
        Assert.False(incomplete.Succeeded);
        Assert.Contains("needs more vertices", incomplete.StatusMessage);

        // Standalone save
        CapturedGeometry? savedCapture = null;
        coordinator.ViewModel.AddVertex(new FieldGeoPoint(21.3, -157.8));
        var committed = await coordinator.CommitAsync(
            ScopeA, new FieldGeoPoint(21.3, -157.8), 15,
            (_, capture, _) => { savedCapture = capture; return Task.CompletedTask; },
            () => ScopeA);
        Assert.True(committed.Succeeded);
        Assert.NotNull(committed.GeoJson);
        Assert.NotNull(savedCapture);
        Assert.Single(savedCapture.Vertices);

        // Scope drift resets capture
        var drifted = await coordinator.CommitAsync(
            ScopeB, new FieldGeoPoint(21.3, -157.8), 15, (_, _, _) => Task.CompletedTask, () => ScopeB);
        Assert.False(drifted.Succeeded);
        Assert.True(drifted.ScopeInvalidated);

        // Location picker commit
        var picker = new GeometryCaptureCoordinator(ScopeA);
        FieldGeoPoint? picked = null;
        picker.ConfigureLocationPicker(new FieldGeoPoint(10, 20), p => picked = p, () => true);
        var pickerResult = await picker.CommitAsync(
            ScopeA, new FieldGeoPoint(10, 20), 14, (_, _, _) => Task.CompletedTask, () => ScopeA);
        Assert.True(pickerResult.Succeeded);
        Assert.Equal(new FieldGeoPoint(10, 20), picked);
        Assert.Equal(picked, pickerResult.PickedLocation);
    }

    [Fact]
    public async Task ReopenAsync_restores_geometry_or_reports_missing_or_scope_change()
    {
        var coordinator = new GeometryCaptureCoordinator(ScopeA);

        var missing = await coordinator.ReopenAsync(ScopeA, (_, _) => Task.FromResult<CapturedGeometry?>(null), () => ScopeA);
        Assert.False(missing.Succeeded);
        Assert.Contains("No geometry saved", missing.StatusMessage);

        var saved = new CapturedGeometry(
            CapturedGeometryType.Line,
            [new FieldGeoPoint(0, 0), new FieldGeoPoint(0, 1)],
            new FieldGeoPoint(0, 0.5),
            14);
        var reopened = await coordinator.ReopenAsync(ScopeA, (_, _) => Task.FromResult<CapturedGeometry?>(saved), () => ScopeA);
        Assert.True(reopened.Succeeded);
        Assert.Equal(CapturedGeometryType.Line, coordinator.ViewModel.GeometryType);
        Assert.Equal(2, coordinator.ViewModel.Vertices.Count);

        var scopeChanged = await coordinator.ReopenAsync(ScopeA, (_, _) => Task.FromResult<CapturedGeometry?>(saved), () => ScopeB);
        Assert.False(scopeChanged.Succeeded);
        Assert.True(scopeChanged.ScopeChanged);
    }

    [Fact]
    public async Task EnableSnapAsync_loads_saved_and_downloaded_targets_and_detects_staleness()
    {
        var coordinator = new GeometryCaptureCoordinator(ScopeA);

        // Unauthenticated
        var unauth = await coordinator.EnableSnapAsync(
            null, Deployment, "form-1", PullScope,
            _ => Task.FromResult<IReadOnlyList<FieldRecordEntry>>([]),
            (_, _) => Task.FromResult(Array.Empty<SnapTarget>()),
            () => null, () => Deployment, () => "form-1", _ => true);
        Assert.False(unauth.Enabled);
        Assert.Contains("Sign in", unauth.StatusMessage);

        // Empty targets
        var empty = await coordinator.EnableSnapAsync(
            "user-1", Deployment, "form-1", PullScope,
            _ => Task.FromResult<IReadOnlyList<FieldRecordEntry>>([]),
            (_, _) => Task.FromResult(Array.Empty<SnapTarget>()),
            () => "user-1", () => Deployment, () => "form-1", _ => true);
        Assert.False(empty.Enabled);
        Assert.Contains("Save an inspection", empty.StatusMessage);

        // Valid targets (saved inspection point + downloaded line edge)
        var savedEntry = new FieldRecordEntry(new FieldRecord
        {
            RecordId = "r1",
            FormId = "form-1",
            Location = new FieldGeoPoint(21.3000, -157.8000),
            Status = RecordStatus.Submitted,
        })
        {
            PublishedSubmission = new PublishedFormSubmission("form-1", """{"idempotencyKey":"snap-1"}""", [], Deployment.AbsoluteUri)
            {
                ReplayPrincipal = "user-1",
            },
        };
        var downloaded = new[]
        {
            new SnapTarget([new FieldGeoPoint(21.3100, -157.8100), new FieldGeoPoint(21.3105, -157.8105)]),
        };

        var enabled = await coordinator.EnableSnapAsync(
            "user-1", Deployment, "form-1", PullScope,
            _ => Task.FromResult<IReadOnlyList<FieldRecordEntry>>([savedEntry]),
            (_, _) => Task.FromResult(downloaded),
            () => "user-1", () => Deployment, () => "form-1", _ => true);

        Assert.True(enabled.Enabled);
        Assert.True(coordinator.SnapEnabled);
        Assert.Equal(2, coordinator.SnapTargets.Count);

        // FormatSnapResult branches
        Assert.Equal("Snapped to a saved inspection point.",
            coordinator.FormatSnapResult(new SnapResult(SnapKind.Vertex, new FieldGeoPoint(21.3000, -157.8000), 0.5)));
        Assert.Equal("Snapped to a downloaded feature vertex.",
            coordinator.FormatSnapResult(new SnapResult(SnapKind.Vertex, new FieldGeoPoint(21.3100, -157.8100), 0.5)));
        Assert.Equal("Snapped to a downloaded feature edge.",
            coordinator.FormatSnapResult(new SnapResult(SnapKind.Edge, new FieldGeoPoint(21.3102, -157.8102), 0.5)));
        Assert.Equal("No snap target within 5 m.",
            coordinator.FormatSnapResult(new SnapResult(SnapKind.None, new FieldGeoPoint(0, 0), 0)));

        // Stale scope disables snap
        var staleMsg = coordinator.CheckSnapScope("user-2", Deployment, "form-1", _ => true);
        Assert.Equal("Account or layer changed. Enable snapping again.", staleMsg);
        Assert.False(coordinator.SnapEnabled);
        Assert.Null(coordinator.FormatSnapResult(new SnapResult(SnapKind.None, new FieldGeoPoint(0, 0), 0)));
    }

    [Fact]
    public async Task DownloadSnapFeaturesAsync_pages_saves_and_enforces_limits()
    {
        var coordinator = new GeometryCaptureCoordinator(ScopeA);

        // Null scope
        var noScope = await coordinator.DownloadSnapFeaturesAsync(
            null, (_, _, _, _) => throw new InvalidOperationException(), (_, _, _) => Task.CompletedTask, _ => true);
        Assert.False(noScope.Succeeded);
        Assert.Contains("Sign in", noScope.StatusMessage);

        // Multi-page success
        SnapTarget[]? savedTargets = null;
        var page1 = new InboxPage(
            [new PulledRecord(1, new FieldRecord { RecordId = "1", FormId = "f" }) { Wgs84Geometry = new Point(-157.8, 21.3) }],
            HasMore: true,
            NextOffset: 1);
        var page2 = new InboxPage(
            [new PulledRecord(2, new FieldRecord { RecordId = "2", FormId = "f" }) { Wgs84Geometry = new Point(-157.9, 21.4) }],
            HasMore: false,
            NextOffset: 2);

        var ok = await coordinator.DownloadSnapFeaturesAsync(
            PullScope,
            (_, offset, _, _) => Task.FromResult(offset == 0 ? page1 : page2),
            (_, targets, _) => { savedTargets = targets; return Task.CompletedTask; },
            _ => true);
        Assert.True(ok.Succeeded);
        Assert.Equal(2, ok.TargetCount);
        Assert.NotNull(savedTargets);
        Assert.Equal(2, savedTargets.Length);
        Assert.Contains("Snap features downloaded", ok.StatusMessage);

        // Feature limit exceeded
        var tooManyFeatures = await coordinator.DownloadSnapFeaturesAsync(
            PullScope,
            (_, _, _, _) => Task.FromResult(new InboxPage([], HasMore: true, NextOffset: 5000)),
            (_, _, _) => Task.CompletedTask,
            _ => true);
        Assert.False(tooManyFeatures.Succeeded);
        Assert.Contains("5,000-feature", tooManyFeatures.StatusMessage);

        // Vertex limit exceeded
        var bigCoords = Enumerable.Range(0, 10001).Select(i => new Coordinate(-157.8 + i * 0.00001, 21.3)).ToArray();
        var tooManyVertices = await coordinator.DownloadSnapFeaturesAsync(
            PullScope,
            (_, _, _, _) => Task.FromResult(new InboxPage(
                [new PulledRecord(1, new FieldRecord { RecordId = "1", FormId = "f" }) { Wgs84Geometry = new LineString(bigCoords) }],
                HasMore: false,
                NextOffset: 1)),
            (_, _, _) => Task.CompletedTask,
            _ => true);
        Assert.False(tooManyVertices.Succeeded);
        Assert.Contains("10,000-vertex", tooManyVertices.StatusMessage);

        // Cancellation
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceled = await coordinator.DownloadSnapFeaturesAsync(
            PullScope,
            (_, _, _, ct) => Task.FromCanceled<InboxPage>(ct),
            (_, _, _) => Task.CompletedTask,
            _ => true,
            cts.Token);
        Assert.False(canceled.Succeeded);
        Assert.Contains("interrupted", canceled.StatusMessage);
    }

    [Fact]
    public async Task CaptureGpsVertexAsync_averages_three_samples_and_stops_listening()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var coordinator = new GeometryCaptureCoordinator(ScopeA, clock);
        var loc = new StreamingLocationService
        {
            InitialPermission = FieldLocationPermissionStatus.Denied,
            RequestedPermission = FieldLocationPermissionStatus.Granted,
            OnStarted = (onReading, _) =>
            {
                // Stale sample before start is ignored; 3 valid samples trigger commit
                onReading(new FieldLocationReading(21.0, -157.0, 5.0, null, now.AddSeconds(-10)));
                clock.Now = now.AddSeconds(1);
                onReading(new FieldLocationReading(21.3000, -157.8000, 4.0, null, now.AddSeconds(1)));
                clock.Now = now.AddSeconds(2);
                onReading(new FieldLocationReading(21.3002, -157.8002, 4.0, null, now.AddSeconds(2)));
                clock.Now = now.AddSeconds(3);
                onReading(new FieldLocationReading(21.3004, -157.8004, 4.0, null, now.AddSeconds(3)));
            },
        };

        List<string> progress = [];
        var result = await coordinator.CaptureGpsVertexAsync(loc, progress.Add, TimeSpan.FromSeconds(5));

        Assert.True(result.Succeeded);
        Assert.False(result.Cancelled);
        Assert.NotNull(result.AddedVertex);
        Assert.Single(coordinator.ViewModel.Vertices);
        Assert.Contains("GPS vertex added", result.StatusMessage);
        Assert.Equal(1, loc.StopCalls);
        Assert.False(coordinator.ViewModel.IsAveraging);
        Assert.Contains(progress, p => p.Contains("(3/3)"));
    }

    [Theory]
    [InlineData(FieldLocationFailureKind.PermissionDenied, "Location permission is required")]
    [InlineData(FieldLocationFailureKind.LocationDisabled, "Device location is off")]
    [InlineData(FieldLocationFailureKind.NotSupported, "does not support GPS")]
    [InlineData(FieldLocationFailureKind.Unavailable, "Could not receive GPS fixes")]
    public async Task CaptureGpsVertexAsync_maps_start_listening_failures(
        FieldLocationFailureKind failureKind, string expectedFragment)
    {
        var coordinator = new GeometryCaptureCoordinator(ScopeA);
        var loc = new StreamingLocationService { StartResult = failureKind };

        var result = await coordinator.CaptureGpsVertexAsync(loc, _ => { }, TimeSpan.FromSeconds(1));

        Assert.False(result.Succeeded);
        Assert.Contains(expectedFragment, result.StatusMessage);
        Assert.False(coordinator.ViewModel.IsAveraging);
    }

    [Fact]
    public async Task CaptureGpsVertexAsync_handles_denied_permission_failed_listener_timeout_and_cancel()
    {
        var coordinator = new GeometryCaptureCoordinator(ScopeA);

        var denied = await coordinator.CaptureGpsVertexAsync(
            new StreamingLocationService
            {
                InitialPermission = FieldLocationPermissionStatus.Denied,
                RequestedPermission = FieldLocationPermissionStatus.Denied,
            },
            _ => { });
        Assert.False(denied.Succeeded);
        Assert.Contains("Location permission is required", denied.StatusMessage);

        var failed = await coordinator.CaptureGpsVertexAsync(
            new StreamingLocationService { OnStarted = (_, onFailed) => onFailed() },
            _ => { });
        Assert.False(failed.Succeeded);
        Assert.Contains("Could not receive GPS fixes", failed.StatusMessage);

        var timedOut = await coordinator.CaptureGpsVertexAsync(
            new StreamingLocationService(),
            _ => { },
            timeout: TimeSpan.FromMilliseconds(20));
        Assert.False(timedOut.Succeeded);
        Assert.Contains("GPS accuracy was too low", timedOut.StatusMessage);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceled = await coordinator.CaptureGpsVertexAsync(
            new StreamingLocationService(),
            _ => { },
            cancellationToken: cts.Token);
        Assert.False(canceled.Succeeded);
        Assert.True(canceled.Cancelled);
    }

    [Fact]
    public async Task CaptureGpsVertexAsync_stops_listener_when_cancelled_while_start_is_pending()
    {
        var coordinator = new GeometryCaptureCoordinator(ScopeA);
        using var cts = new CancellationTokenSource();
        var loc = new StreamingLocationService
        {
            OnStarted = (_, _) => cts.Cancel(),
        };

        var result = await coordinator.CaptureGpsVertexAsync(loc, _ => { }, cancellationToken: cts.Token);

        Assert.False(result.Succeeded);
        Assert.True(result.Cancelled);
        Assert.Equal(1, loc.StopCalls);
        Assert.False(coordinator.ViewModel.IsAveraging);
    }
}
