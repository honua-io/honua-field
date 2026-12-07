// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.App.Maps;
using Honua.Field.App.Services;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Field.Geometry;
using Honua.Field.Core.Maps;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Presentation.Geometry;
using Honua.Field.Presentation.Platform;
using Honua.Sdk.Field.Records;
using Honua.Sdk.Geometry;
using Microsoft.Maui.Accessibility;

namespace Honua.Field.App.Views;

/// <summary>
/// Thin MAUI map-surface adapter for geometry capture over a live basemap (BACKLOG G1/G2/G4).
/// Capture state, scope validation, snap-target loading/download, GPS averaging, commit, and
/// reopen orchestration live in <see cref="GeometryCaptureCoordinator"/> (unit-tested in
/// <c>Honua.Field.Presentation.Tests</c>).
/// </summary>
public partial class GeometryCapturePage : ContentPage
{
    private const double TapThreshold = 12.0; // DIPs of movement under which a gesture is a tap
    private const double VertexHitRadius = 18.0; // DIPs
    private const int MinZoom = 2;
    private const int MaxZoom = 19;

    private readonly AppSettings _settings;
    private readonly RecordBook _records;
    private readonly OrdinaryRecordReplay _replay;
    private readonly Func<Task<DownloadedSnapCache>> _openSnapCache;
    private readonly Func<Task<CapturedGeometryStore>> _openCaptureStore;
    private readonly IAuthSessionStore _sessions;
    private readonly FieldBasemapTiles _tiles;
    private readonly IFieldLocationService _locationService;
    private readonly CaptureGeometryOverlay _map;
    private readonly GeometryCaptureCoordinator _coordinator;
#if !HONUA_FIELD_MAPVIEW
    private const int TileInvalidateIntervalMs = 33; // ~30 Hz max coalesced tile redraws
    private const int MaxBackgroundCachedTiles = 32;
    private readonly CompatibilityRasterTiles _compatibilityTiles;
    private int _tileInvalidatePending;
    private long _lastTileInvalidateTick;
    private volatile bool _pageVisible;
#endif
    private bool _reopening;
    private bool _leavingPicker;
    private CancellationTokenSource? _areaDownload;
    private PointF _gestureStart;
    private PointF _lastDrag;
    private double _moved;
    private int? _dragVertex;
    private bool _gestureActive;
    private CancellationTokenSource? _gpsCapture;
    private CancellationTokenSource? _snapDownload;
    private bool _snapDownloadCanceled;

    private MapCaptureViewModel _vm => _coordinator.ViewModel;

    public GeometryCapturePage(
#if HONUA_FIELD_MAPVIEW
        Honua.Mobile.Maui.Maps.VirtualBridge.IHonuaLocalResourceRegistry registry,
#else
        CompatibilityRasterTiles compatibilityTiles,
#endif
        FieldBasemapTiles tiles,
        AppSettings settings,
        RecordBook records,
        IAuthSessionStore sessions,
        OrdinaryRecordReplay replay,
        Func<Task<DownloadedSnapCache>> openSnapCache,
        Func<Task<CapturedGeometryStore>> openCaptureStore,
        IFieldLocationService locationService)
    {
        _openCaptureStore = openCaptureStore;
        _settings = settings;
        _records = records;
        _replay = replay;
        _openSnapCache = openSnapCache;
        _sessions = sessions;
        _tiles = tiles;
        _locationService = locationService ?? throw new ArgumentNullException(nameof(locationService));
        _coordinator = new GeometryCaptureCoordinator(CurrentCaptureScope());
        InitializeComponent();
        OfflineAreaButton.Text = OfflineAreaAction;

        _map = new CaptureGeometryOverlay(settings.BasemapAttribution, ProjectToScreen) { Vertices = _vm.Vertices };
#if HONUA_FIELD_MAPVIEW
        Canvas.Drawable = _map;
        MountMapView(registry);
#else
        _compatibilityTiles = compatibilityTiles;
        Canvas.Drawable = new CompatibilityRasterMap(compatibilityTiles, _map);
#endif

        TypePicker.SelectedIndex = 0;
        InitializeReceiverControls();
        UpdateStatus();
    }

    internal void ConfigureLocationPicker(FieldGeoPoint? previous, Action<FieldGeoPoint> apply, Func<bool> scopeIsCurrent)
    {
        _coordinator.ConfigureLocationPicker(previous, apply, scopeIsCurrent);
        Title = "Pick location";
        TypePicker.IsVisible = OfflineAreaButton.IsVisible = GpsButton.IsVisible = SavedGeometryActions.IsVisible = false;
        ReceiverActions.IsVisible = false;
        ReceiverSettingsPanel.IsVisible = false;
        CancelLocationButton.IsVisible = true;
        DoneButton.Text = "Apply location";

        if (previous is not null)
        {
            _map.Center = previous;
            ApplyMapCamera();
            Canvas.Invalidate();
        }

        UpdateStatus();
    }

    private async void OnCancelLocation(object? sender, EventArgs e)
    {
        if (_leavingPicker)
        {
            return;
        }

        _leavingPicker = true;
        try
        {
            await Navigation.PopAsync();
        }
        catch (Exception)
        {
            _leavingPicker = false;
        }
    }

    private void OnWorkspaceSizeChanged(object? sender, EventArgs e)
    {
        // Use the app window so a tablet in split screen gets the compact layout.
        bool sideBySide = Workspace.Width >= 600;
        if (sideBySide == (Grid.GetColumn(Tools) == 1))
        {
            return;
        }

        Workspace.ColumnDefinitions[1].Width = new GridLength(sideBySide ? 288 : 0);
        Grid.SetRow(Tools, sideBySide ? 0 : 1);
        Grid.SetColumn(Tools, sideBySide ? 1 : 0);
        Tools.Margin = sideBySide ? new Thickness(8, 0, 0, 0) : new Thickness(0, 8, 0, 0);
    }

    private void OnTypeChanged(object? sender, EventArgs e)
    {
        StopGpsCapture();
        ShowGpsStatus(null);
        var type = TypePicker.SelectedIndex switch
        {
            1 => CapturedGeometryType.Line,
            2 => CapturedGeometryType.Polygon,
            _ => CapturedGeometryType.Point,
        };

        ResetGesture();
        _coordinator.SwitchGeometryType(type, CurrentCaptureScope());
        SyncSnapOverlay(null);
        _map.Vertices = _vm.Vertices;
        _map.IsPolygon = type == CapturedGeometryType.Polygon;
        Canvas.Invalidate();
        UpdateStatus();
    }

    private void OnStart(object? sender, TouchEventArgs e)
    {
        ResetGesture();
        if (_reopening || !VerifyDraftScope() || !ViewportReady || e.Touches.Length != 1)
        {
            return;
        }

        _gestureActive = true;
        _gestureStart = e.Touches[0];
        _dragVertex = _gpsCapture is null && _vm.GeometryType != CapturedGeometryType.Point
            ? FindVertex(_gestureStart)
            : null;
        _lastDrag = _gestureStart;
        _moved = 0;
    }

    private void OnDrag(object? sender, TouchEventArgs e)
    {
        if (!_gestureActive || e.Touches.Length != 1)
        {
            ResetGesture();
            return;
        }

        var p = e.Touches[0];
        var dx = p.X - _lastDrag.X;
        var dy = p.Y - _lastDrag.Y;
        _moved += Math.Abs(dx) + Math.Abs(dy);
        _lastDrag = p;

        if (_dragVertex is { } index)
        {
            if (_moved > TapThreshold)
            {
                _map.VertexPreview = (index, p);
                Canvas.Invalidate();
            }

            return;
        }

        PanBy(dx, dy);
    }

    private void PanBy(float dx, float dy)
    {
        if (dx == 0 && dy == 0)
        {
            return;
        }

#if HONUA_FIELD_MAPVIEW
        // HonuaMapView raises CameraChanged/CameraIdle -> RefreshMapOverlay -> Canvas.Invalidate()
        // once the viewport transform actually moves, avoiding a duplicate stale overlay redraw.
        PanMapView(dx, dy);
#else
        var (cx, cy) = WebMercator.ToWorldPixel(_map.Center, _map.Zoom);
        _map.Center = WebMercator.FromWorldPixel(cx - dx, cy - dy, _map.Zoom);
        Canvas.Invalidate();
#endif
    }

    private void OnEnd(object? sender, TouchEventArgs e)
    {
        if (!VerifyDraftScope() || !ViewportReady || !_gestureActive || e.Touches.Length > 1)
        {
            ResetGesture();
            return;
        }

        var point = e.Touches.Length == 1 ? e.Touches[0] : _lastDrag;
        var dragged = _moved > TapThreshold ||
            Math.Abs(point.X - _gestureStart.X) + Math.Abs(point.Y - _gestureStart.Y) > TapThreshold;
        if (dragged && _dragVertex is null)
        {
            // Android can coalesce move events; the release point carries the rest of the pan.
            PanBy(point.X - _lastDrag.X, point.Y - _lastDrag.Y);
        }

        if (_gpsCapture is null)
        {
            if (_coordinator.CheckSnapScope(ActiveSnapPrincipal(), _settings.BaseUri, _settings.FormId, _replay.MatchesPullScope) is { } staleMessage)
            {
                SyncSnapOverlay(staleMessage);
            }

            if (dragged && _dragVertex is { } index && !point.Equals(_gestureStart) &&
                point.X >= 0 && point.X < Canvas.Width && point.Y >= 0 && point.Y < Canvas.Height)
            {
                ShowSnapResult(_vm.MoveVertex(index, ScreenToGeo(point)));
            }
            else if (!dragged)
            {
                ShowSnapResult(_vm.AddVertex(ScreenToGeo(point)));
            }
        }

        ResetGesture();
        UpdateStatus();
    }

    private string? ActiveSnapPrincipal() =>
        AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(_sessions);

    private async void OnDownloadSnapFeatures(object? sender, EventArgs e)
    {
        if (_snapDownload is not null)
        {
            return;
        }

        var scope = _replay.CapturePullScope();
        using var source = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _snapDownload = source;
        _snapDownloadCanceled = false;
        DownloadSnapFeaturesButton.IsEnabled = false;
        if (scope is not null)
        {
            ShowSnapStatus("Downloading snap features…");
        }

        try
        {
            var result = await _coordinator.DownloadSnapFeaturesAsync(
                scope,
                (pullScope, offset, pageSize, ct) => _replay.PullPageAsync(pullScope, offset, pageSize, ct),
                async (pullScope, targets, ct) =>
                {
                    var cache = await _openSnapCache();
                    if (_replay.MatchesPullScope(pullScope))
                    {
                        await cache.SaveAsync(pullScope, targets, ct);
                    }
                },
                _replay.MatchesPullScope,
                source.Token);

            if (!_snapDownloadCanceled)
            {
                if (result.Succeeded)
                {
                    SyncSnapOverlay(result.StatusMessage);
                }
                else if (result.StatusMessage is not null)
                {
                    ShowSnapStatus(result.StatusMessage);
                }
            }
        }
        catch (Exception)
        {
            if (!_snapDownloadCanceled)
            {
                ShowSnapStatus("Could not download snap features. Try again.");
            }
        }
        finally
        {
            _snapDownload = null;
            DownloadSnapFeaturesButton.IsEnabled = true;
        }
    }

    private async void OnToggleSnap(object? sender, EventArgs e)
    {
        if (!VerifyDraftScope())
        {
            return;
        }

        if (_coordinator.SnapEnabled)
        {
            DisableSnap();
            return;
        }

        SnapButton.IsEnabled = false;
        try
        {
            var result = await _coordinator.EnableSnapAsync(
                ActiveSnapPrincipal(),
                _settings.BaseUri,
                _settings.FormId,
                _replay.CapturePullScope(),
                async ct =>
                {
                    await _records.InitializeAsync(ct);
                    return _records.All;
                },
                ReadDownloadedSnapTargetsAsync,
                ActiveSnapPrincipal,
                () => _settings.BaseUri,
                () => _settings.FormId,
                _replay.MatchesPullScope);

            if (result.AbortedStale)
            {
                return;
            }

            if (result.Enabled)
            {
                _map.SnapTargets = _coordinator.SnapTargets;
                Canvas.Invalidate();
                SnapButton.Text = "Disable snapping";
            }

            if (result.StatusMessage is not null)
            {
                ShowSnapStatus(result.StatusMessage);
            }
        }
        catch (Exception)
        {
            ShowSnapStatus("Could not load snap targets. Try again.");
        }
        finally
        {
            SnapButton.IsEnabled = true;
        }
    }

    private async Task<SnapTarget[]> ReadDownloadedSnapTargetsAsync(OrdinaryReplayScope scope, CancellationToken ct)
    {
        try
        {
            return await (await _openSnapCache()).ReadAsync(scope, ct);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private void CancelSnapDownload()
    {
        _snapDownloadCanceled = true;
        _snapDownload?.Cancel();
    }

    private void DisableSnap(string? message = null)
    {
        _coordinator.DisableSnap();
        SyncSnapOverlay(message);
    }

    private void SyncSnapOverlay(string? message)
    {
        _map.SnapTargets = _coordinator.SnapTargets;
        Canvas.Invalidate();
        SnapButton.Text = _coordinator.SnapEnabled ? "Disable snapping" : "Enable snapping";
        ShowSnapStatus(message);
    }

    private void ShowSnapResult(SnapResult result)
    {
        if (_coordinator.FormatSnapResult(result) is { } message)
        {
            ShowSnapStatus(message);
        }
    }

    private void ShowSnapStatus(string? message)
    {
        SnapStatus.Text = message;
        SnapStatus.IsVisible = message is not null;
        if (message is not null)
        {
            SemanticScreenReader.Default.Announce(message);
        }
    }

    private int? FindVertex(PointF point)
    {
        int? nearest = null;
        var bestDistanceSquared = VertexHitRadius * VertexHitRadius;
        for (var i = 0; i < _vm.Vertices.Count; i++)
        {
            var projected = _map.Project(_vm.Vertices[i], Canvas.Width, Canvas.Height);
            var dx = projected.X - point.X;
            var dy = projected.Y - point.Y;
            var distanceSquared = dx * dx + dy * dy;
            if (distanceSquared < bestDistanceSquared)
            {
                nearest = i;
                bestDistanceSquared = distanceSquared;
            }
        }

        return nearest;
    }

#if !HONUA_FIELD_MAPVIEW
    private bool ViewportReady => Canvas.Width > 0 && Canvas.Height > 0;

    private PointF ProjectToScreen(FieldGeoPoint point, double width, double height)
    {
        var (x, y) = WebMercator.ToScreen(point, _map.Center, _map.Zoom, width, height);
        return new PointF((float)x, (float)y);
    }

    private void OnTileLoaded(object? sender, EventArgs e)
    {
        if (!_pageVisible || Interlocked.Exchange(ref _tileInvalidatePending, 1) != 0)
        {
            return;
        }

        var elapsedMs = Environment.TickCount64 - Volatile.Read(ref _lastTileInvalidateTick);
        var delayMs = TileInvalidateIntervalMs - elapsedMs;
        if (delayMs <= 0)
        {
            Dispatcher.Dispatch(FlushTileInvalidate);
        }
        else
        {
            Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(delayMs), FlushTileInvalidate);
        }
    }

    private void FlushTileInvalidate()
    {
        Volatile.Write(ref _lastTileInvalidateTick, Environment.TickCount64);
        Volatile.Write(ref _tileInvalidatePending, 0);
        if (_pageVisible)
        {
            Canvas.Invalidate();
        }
    }

    private (GeographicBoundingBox Bounds, int Zoom) VisibleTileArea()
    {
        var topLeft = ScreenToGeo(new PointF(0, 0));
        var bottomRight = ScreenToGeo(new PointF((float)Canvas.Width, (float)Canvas.Height));
        return (GeographicBoundingBoxExtensions.FromCorners(topLeft, bottomRight), _map.Zoom);
    }

    private FieldGeoPoint ScreenToGeo(PointF point) =>
        WebMercator.FromScreen(point.X, point.Y, _map.Center, _map.Zoom, Canvas.Width, Canvas.Height);
#endif

    private void OnCancelInteraction(object? sender, EventArgs e) => ResetGesture();

    private void ResetGesture()
    {
        _gestureActive = false;
        _dragVertex = null;
        _map.VertexPreview = null;
        Canvas.Invalidate();
    }

    private void OnZoomIn(object? sender, EventArgs e) => SetZoom(_map.Zoom + 1);

    private void OnZoomOut(object? sender, EventArgs e) => SetZoom(_map.Zoom - 1);

    private void SetZoom(int zoom)
    {
        ResetGesture();
        _map.Zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        ApplyMapCamera();
        Canvas.Invalidate();
    }

    private string OfflineAreaAction => _tiles.SupportsOfflineDownloads ? "Download area" : "Check offline area";

    private async void OnDownloadArea(object? sender, EventArgs e)
    {
        if (_areaDownload is not null)
        {
            _areaDownload.Cancel();
            return;
        }

        if (!ViewportReady)
        {
            return;
        }

        var (bbox, zoom) = VisibleTileArea();
        using var cancellation = new CancellationTokenSource();
        _areaDownload = cancellation;
        OfflineAreaButton.Text = "Cancel";
        OfflineAreaStatus.IsVisible = true;
        var status = _tiles.SupportsOfflineDownloads ? "Downloading offline area…" : "Checking offline area…";
        OfflineAreaStatus.Text = status;
        var displayed = 0;
        try
        {
            var maxZoom = _tiles.SupportsOfflineDownloads ? Math.Min(zoom + 2, MaxZoom) : zoom;
            var plan = OfflineAreaPlanner.Plan(bbox, zoom, maxZoom);
            var progress = new Progress<int>(cached =>
            {
                if (_areaDownload == cancellation && !cancellation.IsCancellationRequested && cached > displayed)
                {
                    displayed = cached;
                    OfflineAreaStatus.Text = $"{status} {cached}/{plan.Count}";
                }
            });

            var result = await _tiles.PrefetchAreaAsync(plan, progress, cancellation.Token);
            OfflineAreaStatus.Text = result switch
            {
                { Plan.ExceedsCap: true } => "Area too large. Zoom in and retry.",
                { IsReady: true } => $"Offline area ready: {result.Cached} tiles cached (zoom {zoom}–{maxZoom}).",
                _ when !_tiles.SupportsOfflineDownloads =>
                    $"Offline area incomplete: {result.Cached}/{plan.Count} tiles cached. This basemap only caches viewed tiles.",
                _ => $"Offline area incomplete: {result.Cached}/{plan.Count} tiles cached. Retry when connected.",
            };
            Canvas.Invalidate();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            OfflineAreaStatus.Text = "Offline area check cancelled. Cached tiles were kept.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            OfflineAreaStatus.Text = "Could not check the offline area. Retry when storage and connection are available.";
        }
        catch (Exception)
        {
            OfflineAreaStatus.Text = "Could not check the offline area. Try again.";
        }
        finally
        {
            _areaDownload = null;
            OfflineAreaButton.Text = OfflineAreaAction;
        }
    }

    private void OnUndo(object? sender, EventArgs e)
    {
        StopGpsCapture();
        ResetGesture();
        if (_vm.UndoCommand.CanExecute(null))
        {
            _vm.UndoCommand.Execute(null);
            Canvas.Invalidate();
            UpdateStatus();
        }
    }

    private void OnClear(object? sender, EventArgs e)
    {
        StopGpsCapture();
        ResetGesture();
        _vm.ClearCommand.Execute(null);
        Canvas.Invalidate();
        UpdateStatus();
    }

    private async void OnDone(object? sender, EventArgs e)
    {
        StopGpsCapture();
        if (_coordinator.IsLocationPicker && _leavingPicker)
        {
            return;
        }

        try
        {
            var result = await _coordinator.CommitAsync(
                CurrentCaptureScope(),
                _map.Center,
                _map.Zoom,
                async (scope, capture, ct) => await (await _openCaptureStore()).SaveAsync(scope, capture, ct),
                CurrentCaptureScope);

            if (result.ScopeInvalidated)
            {
                ApplyScopeResetUi(result.StatusMessage);
                return;
            }

            if (!result.Succeeded)
            {
                UpdateStatus();
                if (result.StatusMessage is not null)
                {
                    StatusLabel.Text = result.StatusMessage;
                }

                return;
            }

            if (result.PickedLocation is not null)
            {
                _leavingPicker = true;
                await Navigation.PopAsync();
                return;
            }

            if (result.GeoJson is not null)
            {
                await DisplayAlertAsync("Geometry captured", result.GeoJson, "OK");
            }
        }
        catch (Exception ex) when (IsCaptureStorageError(ex))
        {
            StatusLabel.Text = "Could not save geometry on this device.";
        }
        catch (Exception)
        {
            _leavingPicker = false;
            StatusLabel.Text = "Could not complete geometry capture. Try again.";
        }
    }

    private bool VerifyDraftScope()
    {
        var (outcome, statusMessage) = _coordinator.VerifyDraftScope(CurrentCaptureScope());
        if (outcome == ScopeVerificationOutcome.Valid)
        {
            return true;
        }

        ApplyScopeResetUi(statusMessage, outcome);
        return false;
    }

    private void ApplyScopeResetUi(string? statusMessage, ScopeVerificationOutcome? outcome = null)
    {
        StopGpsCapture();
        ShowGpsStatus(null);
        ResetGesture();
        SyncSnapOverlay(null);
        _map.Vertices = _vm.Vertices;
        _map.IsPolygon = _vm.GeometryType == CapturedGeometryType.Polygon;
        Canvas.Invalidate();
        UpdateStatus();

        if (outcome == ScopeVerificationOutcome.LocationPickerInvalidated || _coordinator.IsLocationPicker)
        {
            DoneButton.IsEnabled = false;
        }

        if (statusMessage is not null)
        {
            StatusLabel.Text = statusMessage;
        }
    }

    private CaptureScope CurrentCaptureScope() => new(_settings.BaseUri.AbsoluteUri, _settings.ServiceId,
        _settings.LayerId, _settings.FormId, AuthHeaderHandler.CaptureReplayPrincipal(_sessions));

    private static bool IsCaptureStorageError(Exception ex) => ex is Microsoft.Data.Sqlite.SqliteException
        or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
        or System.Security.Cryptography.CryptographicException or InvalidOperationException;

    private async void OnReopen(object? sender, EventArgs e)
    {
        if (_reopening)
        {
            return;
        }

        _reopening = true;
        Workspace.IsEnabled = false;
        ResetGesture();
        StopGpsCapture();
        try
        {
            var result = await _coordinator.ReopenAsync(
                CurrentCaptureScope(),
                async (scope, ct) => await (await _openCaptureStore()).ReadAsync(scope, ct),
                CurrentCaptureScope);

            if (result.ScopeChanged)
            {
                return;
            }

            if (!result.Succeeded || result.Saved is not { } saved)
            {
                if (result.StatusMessage is not null)
                {
                    StatusLabel.Text = result.StatusMessage;
                }

                return;
            }

            // Re-sync the picker UI without discarding the vertices already restored by the coordinator.
            if (TypePicker.SelectedIndex != (int)saved.Type)
            {
                TypePicker.SelectedIndexChanged -= OnTypeChanged;
                try
                {
                    TypePicker.SelectedIndex = (int)saved.Type;
                }
                finally
                {
                    TypePicker.SelectedIndexChanged += OnTypeChanged;
                }
            }

            SyncSnapOverlay(null);
            _map.Vertices = _vm.Vertices;
            _map.IsPolygon = saved.Type == CapturedGeometryType.Polygon;
            _map.Center = saved.Center;
            SetZoom(saved.Zoom);
            UpdateStatus();
        }
        catch (Exception ex) when (IsCaptureStorageError(ex))
        {
            StatusLabel.Text = "Could not reopen geometry on this device.";
        }
        catch (Exception)
        {
            StatusLabel.Text = "Could not reopen geometry on this device.";
        }
        finally
        {
            Workspace.IsEnabled = true;
            _reopening = false;
        }
    }

    partial void ApplyMapCamera();

    protected override void OnAppearing()
    {
        base.OnAppearing();
        VerifyDraftScope();
#if !HONUA_FIELD_MAPVIEW
        _pageVisible = true;
        _compatibilityTiles.TileLoaded += OnTileLoaded;
#endif
        if (Window is { } window)
        {
            window.Stopped += OnWindowStopped;
        }
    }

    private void OnWindowStopped(object? sender, EventArgs e)
    {
        CancelSnapDownload();
        DisableSnap();
        StopGpsCapture();
#if !HONUA_FIELD_MAPVIEW
        _compatibilityTiles.Trim(MaxBackgroundCachedTiles);
#endif
    }

    protected override void OnDisappearing()
    {
        CancelSnapDownload();
        if (Window is { } window)
        {
            window.Stopped -= OnWindowStopped;
        }

        ResetGesture();
        _areaDownload?.Cancel();
        DisableSnap();
        StopGpsCapture();
#if !HONUA_FIELD_MAPVIEW
        _pageVisible = false;
        Volatile.Write(ref _tileInvalidatePending, 0);
        _compatibilityTiles.TileLoaded -= OnTileLoaded;
#endif
        base.OnDisappearing();
    }

    private async void OnGpsCapture(object? sender, EventArgs e)
    {
        if (_gpsCapture is not null)
        {
            StopGpsCapture();
            return;
        }

        ResetGesture();
        using var capture = new CancellationTokenSource();
        _gpsCapture = capture;
        GpsButton.Text = "Cancel GPS";
        ReceiverButton.IsEnabled = false;
        try
        {
            var result = await _coordinator.CaptureGpsVertexAsync(
                _locationService,
                progress => MainThread.BeginInvokeOnMainThread(() =>
                {
                    if (_gpsCapture == capture && !capture.IsCancellationRequested)
                    {
                        ShowGpsStatus(progress);
                    }
                }),
                cancellationToken: capture.Token);

            if (result.Succeeded && result.AddedVertex is { } added)
            {
                _map.Center = added;
                ApplyMapCamera();
                Canvas.Invalidate();
                UpdateStatus();
            }

            if (!result.Cancelled && result.StatusMessage is not null)
            {
                ShowGpsStatus(result.StatusMessage);
            }
        }
        catch (Exception)
        {
            if (!capture.IsCancellationRequested)
            {
                ShowGpsStatus("Could not receive GPS fixes. Check location settings and retry.");
            }
        }
        finally
        {
            _gpsCapture = null;
            GpsButton.Text = "Add GPS vertex";
            ReceiverButton.IsEnabled = GpsButton.IsEnabled = true;
        }
    }

    private void StopGpsCapture()
    {
        if (_gpsCapture is null || _gpsCapture.IsCancellationRequested)
        {
            return;
        }

        _gpsCapture.Cancel();
        ReceiverButton.IsEnabled = GpsButton.IsEnabled = false;
        ShowGpsStatus(null);
    }

    private void ShowGpsStatus(string? text)
    {
        GpsStatus.Text = text;
        GpsStatus.IsVisible = text is not null;
    }

    private void UpdateStatus()
    {
        MoveHint.IsVisible = _vm.GeometryType != CapturedGeometryType.Point;
        var warning = _vm.TopologyWarning;
        var warningChanged = !string.Equals(TopologyWarningLabel.Text, warning, StringComparison.Ordinal);
        TopologyWarningLabel.Text = warning;
        TopologyWarningLabel.IsVisible = warning is not null;
        DoneButton.IsEnabled = _coordinator.CanCommit;
        if (warningChanged && warning is not null)
        {
            SemanticScreenReader.Default.Announce(warning);
        }

        StatusLabel.Text = _coordinator.FormatStatusText();
    }
}
