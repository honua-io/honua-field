// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Geometry;

namespace Honua.Field.App.Maps;

/// <summary>Renders the basemap for the Mobile alpha.2 capture page.</summary>
internal sealed class CompatibilityRasterMap(CompatibilityRasterTiles tiles, CaptureGeometryOverlay overlay) : IDrawable
{
    private static readonly Color PlaceholderColor = Color.FromArgb("#E8EAED");

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        canvas.FillColor = PlaceholderColor;
        canvas.FillRectangle(dirtyRect);
        DrawTiles(canvas, dirtyRect.Width, dirtyRect.Height);
        overlay.Draw(canvas, dirtyRect);
    }

    private void DrawTiles(ICanvas canvas, float w, float h)
    {
        const int tile = WebMercator.TileSize;
        var max = (1 << overlay.Zoom) - 1;

        // World-pixel of the viewport's top-left corner.
        var (cx, cy) = WebMercator.ToWorldPixel(overlay.Center, overlay.Zoom);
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

                if (tiles.TryAcquire(overlay.Zoom, tx, ty, out var lease))
                {
                    using (lease)
                    {
                        canvas.DrawImage(lease.Image, screenX, screenY, tile, tile);
                    }
                }
            }
        }
    }
}
