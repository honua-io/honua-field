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
using Honua.Sdk.Field.Records;
using Honua.Sdk.Geometry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Accessibility;

namespace Honua.Field.App.Views;

/// <summary>
/// Geometry capture over a live OpenStreetMap basemap (BACKLOG G1/G2/G4): pan by
/// dragging, zoom with the +/– buttons, and tap to drop a vertex for a point,
/// line, or polygon. The active renderer projects screen taps to geographic
/// coordinates for the <see cref="MapCaptureViewModel"/> and its GeoJSON export.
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
    private readonly CaptureGeometryOverlay _map;
#if !HONUA_FIELD_MAPVIEW
    private const int TileInvalidateIntervalMs = 33; // ~30 Hz max coalesced tile redraws
    private const int MaxBackgroundCachedTiles = 32;
    private readonly CompatibilityRasterTiles _compatibilityTiles;
    private int _tileInvalidatePending;
    private long _lastTileInvalidateTick;
    private volatile bool _pageVisible;
#endif
    private bool _reopening;
    private Action<FieldGeoPoint>? _applyLocation;
    private Func<bool>? _locationScopeIsCurrent;
    private bool _leavingPicker;
    private MapCaptureViewModel _vm = new(CapturedGeometryType.Point);

    private CaptureScope _draftScope;
    private CancellationTokenSource? _areaDownload;
    private PointF _gestureStart;
    private PointF _lastDrag;
    private double _moved;
    private int? _dragVertex;
    private bool _gestureActive;
    private CancellationTokenSource? _gpsCapture;
    private int _snapRequest;
    private string? _snapPrincipal;
    private Uri? _snapDeployment;
    private string? _snapForm;
    private OrdinaryReplayScope? _snapScope;
    private IReadOnlyList<SnapTarget> _savedSnapTargets = [];
    private bool _hasDownloadedSnapTargets;
    private CancellationTokenSource? _snapDownload;
    private bool _snapDownloadCanceled;

    public GeometryCapturePage(
#if HONUA_FIELD_MAPVIEW
        Honua.Mobile.Maui.Maps.VirtualBridge.IHonuaLocalResourceRegistry registry,
#else
        CompatibilityRasterTiles compatibilityTiles,
#endif
        FieldBasemapTiles tiles, AppSettings settings, RecordBook records,
        IAuthSessionStore sessions, OrdinaryRecordReplay replay, Func<Task<DownloadedSnapCache>> openSnapCache,
        Func<Task<CapturedGeometryStore>> openCaptureStore)
    {
        _openCaptureStore = openCaptureStore;
        _settings = settings;
        _records = records;
        _replay = replay;
        _openSnapCache = openSnapCache;
        _sessions = sessions;
        _tiles = tiles;
        _draftScope = CurrentCaptureScope();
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
        UpdateStatus();
    }

    internal void ConfigureLocationPicker(FieldGeoPoint? previous, Action<FieldGeoPoint> apply, Func<bool> scopeIsCurrent)
    {
        _applyLocation = apply;
        _locationScopeIsCurrent = scopeIsCurrent;
        Title = "Pick location";
        TypePicker.IsVisible = OfflineAreaButton.IsVisible = GpsButton.IsVisible = SavedGeometryActions.IsVisible = false;
        ReceiverButton.IsVisible = false;
        CancelLocationButton.IsVisible = true;
        DoneButton.Text = "Apply location";

        if (previous is not null)
        {
            _vm.AddVertex(previous);
            _map.Center = previous;
            ApplyMapCamera();
            Canvas.Invalidate();
        }

        UpdateStatus();
    }

    private async void OnCancelLocation(object? sender, EventArgs e)
    {
        if (!_leavingPicker)
        {
            _leavingPicker = true;
            await Navigation.PopAsync();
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
        _draftScope = CurrentCaptureScope();
        StopGpsCapture();
        ShowGpsStatus(null);
        var type = TypePicker.SelectedIndex switch
        {
            1 => CapturedGeometryType.Line,
            2 => CapturedGeometryType.Polygon,
            _ => CapturedGeometryType.Point,
        };

        ResetGesture();
        DisableSnap();
        _vm = new MapCaptureViewModel(type);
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
        PanMapView(dx, dy);
#else
        var (cx, cy) = WebMercator.ToWorldPixel(_map.Center, _map.Zoom);
        _map.Center = WebMercator.FromWorldPixel(cx - dx, cy - dy, _map.Zoom);
#endif
        Canvas.Invalidate();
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
            if (_vm.SnapEnabled && (_snapPrincipal != ActiveSnapPrincipal() || _snapDeployment != _settings.BaseUri
                || _snapForm != _settings.FormId || (_snapScope is { } scope && !_replay.MatchesPullScope(scope))))
            {
                DisableSnap("Account or layer changed. Enable snapping again.");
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

        if (_replay.CapturePullScope() is not { } scope)
        {
            ShowSnapStatus("Sign in to download features from the configured layer.");
            return;
        }

        const int pageSize = 250;
        const int maxFeatures = 5000;
        const int maxVertices = 10000;
        using var source = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        _snapDownload = source;
        _snapDownloadCanceled = false;
        DownloadSnapFeaturesButton.IsEnabled = false;
        ShowSnapStatus("Downloading snap features…");
        try
        {
            List<SnapTarget> targets = [];
            var vertexCount = 0;
            var offset = 0;
            while (true)
            {
                var page = await _replay.PullPageAsync(scope, offset, pageSize, source.Token);
                foreach (var record in page.Records)
                {
                    foreach (var target in DownloadedFeatureSnapTargets.FromGeometry(record.Wgs84Geometry))
                    {
                        vertexCount += target.Vertices.Count;
                        if (vertexCount > maxVertices)
                        {
                            throw new InvalidOperationException("The layer exceeds the 10,000-vertex download limit.");
                        }

                        targets.Add(target);
                    }
                }

                if (page.NextOffset > maxFeatures || (page.HasMore && page.NextOffset >= maxFeatures))
                {
                    throw new InvalidOperationException("The layer exceeds the 5,000-feature download limit.");
                }

                if (!page.HasMore)
                {
                    break;
                }

                offset = page.NextOffset;
            }

            var cache = await _openSnapCache();
            if (!_replay.MatchesPullScope(scope))
            {
                return;
            }

            await cache.SaveAsync(scope, targets.ToArray(), source.Token);
            if (!source.IsCancellationRequested && _replay.MatchesPullScope(scope))
            {
                DisableSnap(targets.Count == 0
                    ? "No usable geometry was found in the configured layer."
                    : "Snap features downloaded. Enable snapping to use them offline.");
            }
        }
        catch (OperationCanceledException)
        {
            // Disappearing or backgrounding the editor cancels the download.
            if (!_snapDownloadCanceled)
            {
                ShowSnapStatus("Snap feature download interrupted. Try again.");
            }
        }
        catch (Exception ex)
        {
            if (!_snapDownloadCanceled)
            {
                ShowSnapStatus(ex is InvalidOperationException ? ex.Message : "Could not download snap features. Try again.");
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

        if (_vm.SnapEnabled)
        {
            DisableSnap();
            return;
        }

        if (ActiveSnapPrincipal() is not { } principal)
        {
            ShowSnapStatus("Sign in to use saved inspection points or downloaded features.");
            return;
        }

        SnapButton.IsEnabled = false;
        var request = ++_snapRequest;
        var scope = _replay.CapturePullScope();
        var deployment = _settings.BaseUri;
        var form = _settings.FormId;
        try
        {
            await _records.InitializeAsync();
            var downloaded = scope is null ? [] : await ReadDownloadedSnapTargetsAsync(scope);
            if (request != _snapRequest || principal != ActiveSnapPrincipal()
                || deployment != _settings.BaseUri || form != _settings.FormId
                || (scope is not null && !_replay.MatchesPullScope(scope)))
            {
                return;
            }

            var saved = SavedInspectionSnapTargets.Select(_records.All, deployment, form, principal);
            IReadOnlyList<SnapTarget> targets = [.. saved, .. downloaded];
            if (targets.Count == 0)
            {
                ShowSnapStatus("Save an inspection with a location or download snap features first.");
                return;
            }

            _snapPrincipal = principal;
            _snapDeployment = deployment;
            _snapForm = form;
            _snapScope = scope;
            _savedSnapTargets = saved;
            _hasDownloadedSnapTargets = downloaded.Length > 0;
            _vm.SetSnapTargets(targets);
            _vm.SnapEnabled = true;
            _map.SnapTargets = targets;
            Canvas.Invalidate();
            SnapButton.Text = "Disable snapping";
            ShowSnapStatus("Zoom in and tap or drag within 5 m of a marked point or edge.");
        }
        catch (Exception)
        {
            if (request == _snapRequest)
            {
                ShowSnapStatus("Could not load snap targets. Try again.");
            }
        }
        finally
        {
            SnapButton.IsEnabled = true;
        }
    }

    private async Task<SnapTarget[]> ReadDownloadedSnapTargetsAsync(OrdinaryReplayScope scope)
    {
        try
        {
            return await (await _openSnapCache()).ReadAsync(scope);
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
        _snapRequest++;
        _snapPrincipal = null;
        _snapDeployment = null;
        _snapForm = null;
        _snapScope = null;
        _savedSnapTargets = [];
        _hasDownloadedSnapTargets = false;
        _vm.SnapEnabled = false;
        _vm.SetSnapTargets(null);
        _map.SnapTargets = [];
        Canvas.Invalidate();
        SnapButton.Text = "Enable snapping";
        ShowSnapStatus(message);
    }

    private void ShowSnapResult(SnapResult result)
    {
        if (_vm.SnapEnabled)
        {
            ShowSnapStatus(result.Kind switch
            {
                SnapKind.Edge => "Snapped to a downloaded feature edge.",
                SnapKind.Vertex when _savedSnapTargets.Any(target =>
                    target.Vertices[0].Latitude == result.Point.Latitude &&
                    target.Vertices[0].Longitude == result.Point.Longitude) =>
                    "Snapped to a saved inspection point.",
                SnapKind.Vertex => "Snapped to a downloaded feature vertex.",
                _ => _hasDownloadedSnapTargets ? "No snap target within 5 m." : "No saved inspection point within 5 m.",
            });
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
        if (!VerifyDraftScope())
        {
            return;
        }

        if (_vm.TopologyWarning is not null)
        {
            UpdateStatus();
            return;
        }

        if (!_vm.IsComplete)
        {
            StatusLabel.Text = $"{_vm.GeometryType} needs more vertices.";
            return;
        }

        if (_applyLocation is { } apply)
        {
            if (!_leavingPicker)
            {
                _leavingPicker = true;
                apply(_vm.Vertices[0]);
                await Navigation.PopAsync();
            }

            return;
        }

        var scope = CurrentCaptureScope();
        var capture = new CapturedGeometry(_vm.GeometryType, [.. _vm.Vertices], _map.Center, _map.Zoom);
        var geoJson = _vm.ToGeoJson();
        try
        {
            await (await _openCaptureStore()).SaveAsync(scope, capture);
            if (scope == CurrentCaptureScope())
            {
                await DisplayAlertAsync("Geometry captured", geoJson, "OK");
            }
        }
        catch (Exception ex) when (IsCaptureStorageError(ex))
        {
            StatusLabel.Text = "Could not save geometry on this device.";
        }
    }

    private bool VerifyDraftScope()
    {
        if (_locationScopeIsCurrent is { } scopeIsCurrent && (!scopeIsCurrent() || _draftScope != CurrentCaptureScope()))
        {
            OnClear(this, EventArgs.Empty);
            DisableSnap();
            DoneButton.IsEnabled = false;
            StatusLabel.Text = "Account, form or layer changed. Cancel and return to the original inspection.";
            return false;
        }

        if (_draftScope == CurrentCaptureScope())
        {
            return true;
        }

        OnTypeChanged(TypePicker, EventArgs.Empty);
        StatusLabel.Text = "Account or layer changed. Start a new capture.";
        return false;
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

        var scope = CurrentCaptureScope();
        _reopening = true;
        Workspace.IsEnabled = false;
        ResetGesture();
        StopGpsCapture();
        try
        {
            var saved = await (await _openCaptureStore()).ReadAsync(scope);
            if (scope != CurrentCaptureScope())
            {
                return;
            }

            if (saved is null)
            {
                StatusLabel.Text = "No geometry saved for this account and layer.";
                return;
            }

            if (TypePicker.SelectedIndex == (int)saved.Type)
            {
                OnTypeChanged(TypePicker, EventArgs.Empty);
            }
            else
            {
                TypePicker.SelectedIndex = (int)saved.Type;
            }

            foreach (var vertex in saved.Vertices)
            {
                _vm.AddVertex(vertex);
            }

            _map.Center = saved.Center;
            SetZoom(saved.Zoom);
            UpdateStatus();
        }
        catch (Exception ex) when (IsCaptureStorageError(ex))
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
        var vm = _vm;
        var geolocation = Geolocation.Default;
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        var startedAt = DateTimeOffset.MaxValue;

        void OnLocationChanged(object? source, GeolocationLocationChangedEventArgs update)
        {
            var location = update.Location;
            var receivedAt = DateTimeOffset.UtcNow;
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (capture.IsCancellationRequested || finished.Task.IsCompleted || location.Timestamp < startedAt ||
                    !vm.TryAddDeviceGpsSample(
                        location.Latitude, location.Longitude, location.Accuracy, location.Timestamp, receivedAt))
                {
                    return;
                }

                ShowGpsProgress(vm);
                if (vm.AveragingSampleCount == MapCaptureViewModel.RequiredDeviceSamples)
                {
                    finished.TrySetResult(true);
                }
            });
        }

        void OnListeningFailed(object? source, GeolocationListeningFailedEventArgs error)
            => finished.TrySetResult(false);

        vm.BeginGpsAveraging();
        GpsButton.Text = "Cancel GPS";
        ReceiverButton.IsEnabled = false;
        ShowGpsProgress(vm);
        try
        {
            var permission = await Permissions.CheckStatusAsync<Permissions.LocationWhenInUse>();
            if (permission != PermissionStatus.Granted)
            {
                capture.Token.ThrowIfCancellationRequested();
                permission = await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
            }

            capture.Token.ThrowIfCancellationRequested();
            if (permission != PermissionStatus.Granted)
            {
                ShowGpsStatus("Location permission is required. Enable precise location and retry.");
                return;
            }

            startedAt = DateTimeOffset.UtcNow;
            geolocation.LocationChanged += OnLocationChanged;
            geolocation.ListeningFailed += OnListeningFailed;
            started = await geolocation.StartListeningForegroundAsync(
                new GeolocationListeningRequest(GeolocationAccuracy.Best, TimeSpan.FromSeconds(1)));
            capture.Token.ThrowIfCancellationRequested();
            if (!started || !await finished.Task.WaitAsync(TimeSpan.FromSeconds(25), capture.Token))
            {
                ShowGpsStatus("Could not receive GPS fixes. Check location settings and retry.");
                return;
            }

            capture.Token.ThrowIfCancellationRequested();
            vm.CommitAveragedVertex();
            _map.Center = vm.Vertices[^1];
            ApplyMapCamera();
            Canvas.Invalidate();
            UpdateStatus();
            ShowGpsStatus($"GPS vertex added. Estimated accuracy {vm.Vertices[^1].AccuracyMeters:F1} m.");
        }
        catch (TimeoutException)
        {
            ShowGpsStatus("GPS accuracy was too low or fixes stopped. Move into the open and retry.");
        }
        catch (PermissionException)
        {
            if (!capture.IsCancellationRequested)
            {
                ShowGpsStatus("Location permission is required. Enable precise location and retry.");
            }
        }
        catch (FeatureNotEnabledException)
        {
            if (!capture.IsCancellationRequested)
            {
                ShowGpsStatus("Device location is off. Turn it on and retry.");
            }
        }
        catch (FeatureNotSupportedException)
        {
            if (!capture.IsCancellationRequested)
            {
                ShowGpsStatus("This device does not support GPS capture.");
            }
        }
        catch (OperationCanceledException) when (capture.IsCancellationRequested)
        {
        }
        finally
        {
            geolocation.LocationChanged -= OnLocationChanged;
            geolocation.ListeningFailed -= OnListeningFailed;
            if (started)
            {
                geolocation.StopListeningForeground();
            }

            vm.CancelGpsAveraging();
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

    private void ShowGpsProgress(MapCaptureViewModel vm)
        => ShowGpsStatus($"Hold still for GPS fixes ({vm.AveragingSampleCount}/{MapCaptureViewModel.RequiredDeviceSamples}).");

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
        DoneButton.IsEnabled = warning is null && (_applyLocation is null || _vm.IsComplete);
        if (warningChanged && warning is not null)
        {
            SemanticScreenReader.Default.Announce(warning);
        }

        if (_applyLocation is not null)
        {
            StatusLabel.Text = _vm.Vertices.Count == 0 ? "Tap the map to pick a location."
                : Honua.Field.Core.Field.Capture.MediaCaptureMetadata.FormatGeotag(_vm.Vertices[0]);
            return;
        }

        StatusLabel.Text = $"{_vm.GeometryType}: {_vm.Vertices.Count} vertex(es){(_vm.IsComplete ? " ✓" : string.Empty)}";
    }
}
