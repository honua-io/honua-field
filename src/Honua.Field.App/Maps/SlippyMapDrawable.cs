// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry;
using Honua.Sdk.Field.Records;

namespace Honua.Field.App.Maps;

/// <summary>
/// Renders an OSM slippy-map basemap for the current <see cref="Center"/> /
/// <see cref="Zoom"/> viewport and draws the captured geometry overlay on top
/// (vertices + the connecting line/ring). All screen↔geographic mapping goes
/// through <see cref="WebMercator"/>, so the overlay stays registered to the
/// basemap as the user pans and zooms. The tile/image work lives in the app
/// layer; the projection math it relies on is unit-tested in Core.
/// </summary>
public sealed class SlippyMapDrawable : IDrawable
{
    private readonly OsmTileLoader _tiles;

    private readonly string _attribution;

    public SlippyMapDrawable(OsmTileLoader tiles, string attribution)
    {
        _tiles = tiles;
        _attribution = attribution;
    }

    /// <summary>The geographic point shown at the centre of the viewport.</summary>
    public FieldGeoPoint Center { get; set; } = new(21.31, -157.81);

    /// <summary>The integer tile zoom level.</summary>
    public int Zoom { get; set; } = 12;

    /// <summary>The captured geometry vertices, in geographic coordinates.</summary>
    public IReadOnlyList<FieldGeoPoint> Vertices { get; set; } = [];

    /// <summary>Saved inspection points and downloaded paths available for snapping.</summary>
    public IReadOnlyList<SnapTarget> SnapTargets { get; set; } = [];

    /// <summary>Projects overlays using the camera of the native map drawn below this canvas.</summary>
    public Func<FieldGeoPoint, PointF>? NativeProjection { get; set; }

    public bool ProjectionReady { get; set; } = true;

    public PointF Project(FieldGeoPoint point, double width, double height)
    {
        if (NativeProjection is not null)
        {
            return NativeProjection(point);
        }

        var (x, y) = WebMercator.ToScreen(point, Center, Zoom, width, height);
        return new PointF((float)x, (float)y);
    }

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

        if (NativeProjection is null)
        {
            canvas.FillColor = Color.FromArgb("#E8EAED");
            canvas.FillRectangle(dirtyRect);
            DrawTiles(canvas, w, h);
        }

        DrawSnapTargets(canvas, w, h);
        DrawOverlay(canvas, w, h);
        DrawAttribution(canvas, w, h);
    }

    private void DrawTiles(ICanvas canvas, float w, float h)
    {
        const int tile = WebMercator.TileSize;
        var max = (1 << Zoom) - 1;

        // World-pixel of the viewport's top-left corner.
        var (cx, cy) = WebMercator.ToWorldPixel(Center, Zoom);
        var originX = cx - w / 2.0;
        var originY = cy - h / 2.0;

        var firstCol = (int)Math.Floor(originX / tile);
        var firstRow = (int)Math.Floor(originY / tile);
        var lastCol = (int)Math.Floor((originX + w) / tile);
        var lastRow = (int)Math.Floor((originY + h) / tile);

        for (var ty = firstRow; ty <= lastRow; ty++)
        {
            if (ty < 0 || ty > max)
            {
                continue;
            }

            for (var tx = firstCol; tx <= lastCol; tx++)
            {
                if (tx < 0 || tx > max)
                {
                    continue;
                }

                var screenX = (float)(tx * tile - originX);
                var screenY = (float)(ty * tile - originY);

                var image = _tiles.Get(Zoom, tx, ty);
                if (image is not null)
                {
                    canvas.DrawImage(image, screenX, screenY, tile, tile);
                }
            }
        }
    }

    private void DrawSnapTargets(ICanvas canvas, float w, float h)
    {
        canvas.FillColor = Colors.White;
        canvas.StrokeColor = Color.FromArgb("#155E75");
        canvas.StrokeSize = 2;
        var worldSize = WebMercator.MapSize(Zoom);
        foreach (var target in SnapTargets)
        {
            if (target.Vertices.Count == 0)
            {
                continue;
            }

            var first = Project(target.Vertices[0]);
            var previous = first;
            DrawVertex(first);
            for (var i = 1; i < target.Vertices.Count; i++)
            {
                var current = Project(target.Vertices[i]);
                DrawEdge(previous, current);
                DrawVertex(current);
                previous = current;
            }

            if (target.Closed)
            {
                DrawEdge(previous, first);
            }
        }

        PointF Project(FieldGeoPoint point) => this.Project(point, w, h);

        void DrawVertex(PointF point)
        {
            if (point.X >= 0 && point.X <= w && point.Y >= 0 && point.Y <= h)
            {
                canvas.FillCircle(point.X, point.Y, 5);
                canvas.DrawCircle(point.X, point.Y, 5);
            }
        }

        void DrawEdge(PointF from, PointF to)
        {
            if (Math.Abs(from.X - to.X) <= worldSize / 2)
            {
                canvas.DrawLine(from.X, from.Y, to.X, to.Y);
            }
        }
    }

    private void DrawOverlay(ICanvas canvas, float w, float h)
    {
        if (Vertices.Count == 0)
        {
            return;
        }

        var pts = new PointF[Vertices.Count];
        for (var i = 0; i < Vertices.Count; i++)
        {
            if (VertexPreview is { } preview && preview.Index == i)
            {
                pts[i] = preview.Position;
                continue;
            }

            pts[i] = Project(Vertices[i], w, h);
        }

        if (pts.Length > 1)
        {
            var path = new PathF();
            path.MoveTo(pts[0].X, pts[0].Y);
            for (var i = 1; i < pts.Length; i++)
            {
                path.LineTo(pts[i].X, pts[i].Y);
            }

            if (IsPolygon && pts.Length >= 3)
            {
                path.Close();
                canvas.FillColor = Color.FromArgb("#3F51B544"); // translucent fill
                canvas.FillPath(path);
            }

            canvas.StrokeColor = Color.FromArgb("#3F51B5");
            canvas.StrokeSize = 3;
            canvas.DrawPath(path);
        }

        foreach (var p in pts)
        {
            canvas.FillColor = Colors.White;
            canvas.FillCircle(p.X, p.Y, 7);
            canvas.FillColor = Color.FromArgb("#FF5722");
            canvas.FillCircle(p.X, p.Y, 5);
        }
    }

    private void DrawAttribution(ICanvas canvas, float w, float h)
    {
        canvas.FontColor = Colors.Black;
        canvas.FontSize = 10;
        canvas.DrawString(_attribution, w - 4, h - 4, HorizontalAlignment.Right);
    }
}
