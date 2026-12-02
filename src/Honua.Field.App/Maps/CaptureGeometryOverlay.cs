// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry;
using Honua.Sdk.Field.Records;

namespace Honua.Field.App.Maps;

/// <summary>Draws captured geometry, snap targets and attribution using the displayed map's projection.</summary>
internal sealed class CaptureGeometryOverlay(string attribution, Func<FieldGeoPoint, double, double, PointF> project) : IDrawable
{
    private const float SnapCullMargin = 6f;

    private static readonly Color SnapStrokeColor = Color.FromArgb("#155E75");
    private static readonly Color PolygonFillColor = Color.FromArgb("#3F51B544");
    private static readonly Color OverlayStrokeColor = Color.FromArgb("#3F51B5");
    private static readonly Color VertexFillColor = Color.FromArgb("#FF5722");

    private IReadOnlyList<SnapTarget> _snapTargets = [];
    private SnapTargetBounds[] _snapTargetBounds = [];
    private PointF[] _projectedVertices = [];

    /// <summary>The geographic point shown at the centre of the viewport.</summary>
    public FieldGeoPoint Center { get; set; } = new(21.31, -157.81);

    /// <summary>The integer tile zoom level.</summary>
    public int Zoom { get; set; } = 12;

    /// <summary>The captured geometry vertices, in geographic coordinates.</summary>
    public IReadOnlyList<FieldGeoPoint> Vertices { get; set; } = [];

    /// <summary>Saved inspection points and downloaded paths available for snapping.</summary>
    public IReadOnlyList<SnapTarget> SnapTargets
    {
        get => _snapTargets;
        set
        {
            _snapTargets = value ?? [];
            _snapTargetBounds = ComputeSnapBounds(_snapTargets);
        }
    }

    public bool ProjectionReady { get; set; } = true;

    public PointF Project(FieldGeoPoint point, double width, double height) => project(point, width, height);

    /// <summary>Whether the overlay should close into a ring (polygon capture).</summary>
    public bool IsPolygon { get; set; }

    /// <summary>The screen position of the vertex being dragged.</summary>
    public (int Index, PointF Position)? VertexPreview { get; set; }

    /// <inheritdoc />
    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        if (!ProjectionReady)
        {
            return;
        }

        var w = dirtyRect.Width;
        var h = dirtyRect.Height;

        DrawSnapTargets(canvas, w, h);
        DrawOverlay(canvas, w, h);
        DrawAttribution(canvas, w, h);
    }

    private void DrawSnapTargets(ICanvas canvas, float w, float h)
    {
        if (_snapTargets.Count == 0)
        {
            return;
        }

        canvas.FillColor = Colors.White;
        canvas.StrokeColor = SnapStrokeColor;
        canvas.StrokeSize = 2;
        var worldSize = WebMercator.MapSize(Zoom);
        var halfWorld = worldSize / 2;
        var minX = -SnapCullMargin;
        var maxX = w + SnapCullMargin;
        var minY = -SnapCullMargin;
        var maxY = h + SnapCullMargin;

        for (var t = 0; t < _snapTargets.Count; t++)
        {
            var target = _snapTargets[t];
            var vertexCount = target.Vertices.Count;
            if (vertexCount == 0)
            {
                continue;
            }

            // Fast bounding-box reject for multi-vertex features that do not span the antimeridian.
            if (vertexCount > 4 && t < _snapTargetBounds.Length)
            {
                var bounds = _snapTargetBounds[t];
                if (!bounds.SpansAntimeridian && IsBoundsOutsideViewport(bounds, w, h, minX, maxX, minY, maxY, halfWorld))
                {
                    continue;
                }
            }

            var first = Project(target.Vertices[0], w, h);
            var previous = first;
            DrawVertex(first);
            for (var i = 1; i < vertexCount; i++)
            {
                var current = Project(target.Vertices[i], w, h);
                DrawEdge(previous, current);
                DrawVertex(current);
                previous = current;
            }

            if (target.Closed && vertexCount > 1)
            {
                DrawEdge(previous, first);
            }
        }

        void DrawVertex(PointF point)
        {
            if (point.X >= minX && point.X <= maxX && point.Y >= minY && point.Y <= maxY)
            {
                canvas.FillCircle(point.X, point.Y, 5);
                canvas.DrawCircle(point.X, point.Y, 5);
            }
        }

        void DrawEdge(PointF from, PointF to)
        {
            if (Math.Abs(from.X - to.X) > halfWorld)
            {
                return;
            }

            if ((from.X < minX && to.X < minX) || (from.X > maxX && to.X > maxX)
                || (from.Y < minY && to.Y < minY) || (from.Y > maxY && to.Y > maxY))
            {
                return;
            }

            canvas.DrawLine(from.X, from.Y, to.X, to.Y);
        }
    }

    private bool IsBoundsOutsideViewport(
        SnapTargetBounds bounds,
        float w,
        float h,
        float minX,
        float maxX,
        float minY,
        float maxY,
        double halfWorld)
    {
        var sw = Project(new FieldGeoPoint(bounds.MinLat, bounds.MinLon), w, h);
        var ne = Project(new FieldGeoPoint(bounds.MaxLat, bounds.MaxLon), w, h);
        var nw = Project(new FieldGeoPoint(bounds.MaxLat, bounds.MinLon), w, h);
        var se = Project(new FieldGeoPoint(bounds.MinLat, bounds.MaxLon), w, h);

        var bMinX = Math.Min(Math.Min(sw.X, ne.X), Math.Min(nw.X, se.X));
        var bMaxX = Math.Max(Math.Max(sw.X, ne.X), Math.Max(nw.X, se.X));
        if (bMaxX - bMinX > halfWorld)
        {
            return false;
        }

        var bMinY = Math.Min(Math.Min(sw.Y, ne.Y), Math.Min(nw.Y, se.Y));
        var bMaxY = Math.Max(Math.Max(sw.Y, ne.Y), Math.Max(nw.Y, se.Y));
        return bMaxX < minX || bMinX > maxX || bMaxY < minY || bMinY > maxY;
    }

    private static SnapTargetBounds[] ComputeSnapBounds(IReadOnlyList<SnapTarget> targets)
    {
        if (targets.Count == 0)
        {
            return [];
        }

        var result = new SnapTargetBounds[targets.Count];
        for (var i = 0; i < targets.Count; i++)
        {
            var vertices = targets[i].Vertices;
            if (vertices.Count == 0)
            {
                continue;
            }

            var minLat = double.PositiveInfinity;
            var maxLat = double.NegativeInfinity;
            var minLon = double.PositiveInfinity;
            var maxLon = double.NegativeInfinity;
            for (var v = 0; v < vertices.Count; v++)
            {
                var pt = vertices[v];
                if (pt.Latitude < minLat) minLat = pt.Latitude;
                if (pt.Latitude > maxLat) maxLat = pt.Latitude;
                if (pt.Longitude < minLon) minLon = pt.Longitude;
                if (pt.Longitude > maxLon) maxLon = pt.Longitude;
            }

            result[i] = new SnapTargetBounds(minLat, maxLat, minLon, maxLon, maxLon - minLon > 180.0);
        }

        return result;
    }

    private void DrawOverlay(ICanvas canvas, float w, float h)
    {
        var count = Vertices.Count;
        if (count == 0)
        {
            return;
        }

        if (_projectedVertices.Length < count)
        {
            _projectedVertices = new PointF[Math.Max(count, Math.Max(8, _projectedVertices.Length * 2))];
        }

        var pts = _projectedVertices;
        for (var i = 0; i < count; i++)
        {
            if (VertexPreview is { } preview && preview.Index == i)
            {
                pts[i] = preview.Position;
                continue;
            }

            pts[i] = Project(Vertices[i], w, h);
        }

        if (count > 1)
        {
            var path = new PathF();
            path.MoveTo(pts[0].X, pts[0].Y);
            for (var i = 1; i < count; i++)
            {
                path.LineTo(pts[i].X, pts[i].Y);
            }

            if (IsPolygon && count >= 3)
            {
                path.Close();
                canvas.FillColor = PolygonFillColor; // translucent fill
                canvas.FillPath(path);
            }

            canvas.StrokeColor = OverlayStrokeColor;
            canvas.StrokeSize = 3;
            canvas.DrawPath(path);
        }

        for (var i = 0; i < count; i++)
        {
            var p = pts[i];
            canvas.FillColor = Colors.White;
            canvas.FillCircle(p.X, p.Y, 7);
            canvas.FillColor = VertexFillColor;
            canvas.FillCircle(p.X, p.Y, 5);
        }
    }

    private void DrawAttribution(ICanvas canvas, float w, float h)
    {
        canvas.FontColor = Colors.Black;
        canvas.FontSize = 10;
        canvas.DrawString(attribution, w - 4, h - 4, HorizontalAlignment.Right);
    }

    private readonly record struct SnapTargetBounds(
        double MinLat,
        double MaxLat,
        double MinLon,
        double MaxLon,
        bool SpansAntimeridian);
}
