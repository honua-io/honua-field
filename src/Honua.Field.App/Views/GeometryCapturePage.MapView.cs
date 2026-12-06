// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_FIELD_MAPVIEW
using Honua.Field.App.Maps;
using Honua.Field.Core.Maps;
using Honua.Mobile.Maui.Controls;
using Honua.Mobile.Maui.Maps;
using Honua.Mobile.Maui.Maps.VirtualBridge;
using Honua.Sdk.Field.Records;
using Honua.Sdk.Geometry;

namespace Honua.Field.App.Views;

public partial class GeometryCapturePage
{
    private HonuaMapView _sdkMap = null!;
    private bool _rendererReady;

    private bool ViewportReady => _rendererReady && Canvas.Width > 0 && Canvas.Height > 0
        && _sdkMap.CurrentViewportTransform is { ViewportWidthDips: > 0, ViewportHeightDips: > 0 };

    private void MountMapView(IHonuaLocalResourceRegistry registry)
    {
        _map.ProjectionReady = false;
        registry.RegisterTileSource(FieldMapTileSource.Id, new FieldMapTileSource(_tiles));
        _sdkMap = new HonuaMapView
        {
            IsInteractive = false,
            InputTransparent = true,
            Center = new(_map.Center.Latitude, _map.Center.Longitude),
            // MapLibre's 512-pixel world tiles cover the same extent one zoom below the legacy 256-pixel world.
            Zoom = _map.Zoom - 1,
            MinZoom = MinZoom - 1,
            MaxZoom = MaxZoom - 1,
            StyleSource = HonuaMapStyleSource.FromJson("""
                {"version":8,"sources":{"field":{"type":"raster","tileSize":256,"maxzoom":19,
                  "tiles":["https://honua-local.invalid/offline/tiles/field-basemap/{z}/{x}/{y}"]}},
                 "layers":[{"id":"basemap","type":"raster","source":"field","paint":{"raster-fade-duration":0}}]}
                """),
        };
        RendererStatus.IsVisible = true;
        RendererStatus.Text = "Loading HonuaMapView…";
        _sdkMap.MapReady += (_, _) =>
        {
            _rendererReady = true;
            RefreshMapOverlay();
        };
        _sdkMap.CameraChanged += (_, _) => RefreshMapOverlay();
        _sdkMap.CameraIdle += (_, _) => RefreshMapOverlay();
        _sdkMap.MapError += (_, error) =>
        {
            if (!error.IsRecoverable)
            {
                _rendererReady = false;
                RendererStatus.Text = "HonuaMapView unavailable";
                ResetGesture();
                RefreshMapOverlay();
            }
        };
        Canvas.SizeChanged += (_, _) => RefreshMapOverlay();
        MapSurface.Children.Insert(0, _sdkMap);
    }

    private PointF ProjectToScreen(FieldGeoPoint coordinate, double width, double height)
    {
        var viewport = _sdkMap.CurrentViewportTransform!;
        var point = viewport.CoordinateToScreen(new(coordinate.Latitude, coordinate.Longitude));
        return new PointF((float)(point.X * width / viewport.ViewportWidthDips),
            (float)(point.Y * height / viewport.ViewportHeightDips));
    }

    private void RefreshMapOverlay()
    {
        _map.ProjectionReady = ViewportReady;
        if (_map.ProjectionReady && !string.Equals(RendererStatus.Text, "HonuaMapView ready", StringComparison.Ordinal))
        {
            RendererStatus.Text = "HonuaMapView ready";
        }

        Canvas.Invalidate();
    }

    private FieldGeoPoint ScreenToGeo(PointF point)
    {
        var viewport = _sdkMap.CurrentViewportTransform!;
        var coordinate = viewport.ScreenToCoordinate(new(point.X * viewport.ViewportWidthDips / Canvas.Width,
            point.Y * viewport.ViewportHeightDips / Canvas.Height));
        return new(coordinate.Latitude, coordinate.Longitude);
    }

    private (GeographicBoundingBox Bounds, int Zoom) VisibleTileArea()
    {
        var viewport = _sdkMap.CurrentViewportTransform!;
        var topLeft = viewport.ScreenToCoordinate(new(0, 0));
        var bottomRight = viewport.ScreenToCoordinate(new(viewport.ViewportWidthDips, viewport.ViewportHeightDips));
        var bounds = GeographicBoundingBoxExtensions.FromCorners(new(topLeft.Latitude, topLeft.Longitude),
            new(bottomRight.Latitude, bottomRight.Longitude));
        return (bounds, Math.Clamp((int)Math.Round(viewport.Zoom) + 1, MinZoom, MaxZoom));
    }

    private void PanMapView(float dx, float dy)
    {
        // Accumulate drag deltas against the requested center even when the renderer is a frame behind.
        if (!ViewportReady)
        {
            return;
        }

        var viewport = _sdkMap.CurrentViewportTransform! with
        {
            Center = new(_map.Center.Latitude, _map.Center.Longitude),
            Zoom = _map.Zoom - 1,
        };
        var center = viewport.ScreenToCoordinate(new(
            viewport.ViewportWidthDips * (0.5 - dx / Canvas.Width),
            viewport.ViewportHeightDips * (0.5 - dy / Canvas.Height)));
        _map.Center = new(center.Latitude, center.Longitude);
        ApplyMapCamera();
    }

    partial void ApplyMapCamera()
    {
        _sdkMap.Center = new(_map.Center.Latitude, _map.Center.Longitude);
        _sdkMap.Zoom = _map.Zoom - 1;
    }
}
#endif
