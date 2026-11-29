// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Sdk.Field.Records;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Field.Core.Field.Geometry;

/// <summary>Adapts the geometry decoded by the SDK into independently snappable map paths.</summary>
public static class DownloadedFeatureSnapTargets
{
    /// <summary>Returns targets for the feature's points, line parts, and polygon rings.</summary>
    public static IEnumerable<SnapTarget> FromGeometry(NtsGeometry? geometry)
    {
        switch (geometry)
        {
            case null or { IsEmpty: true }:
                yield break;
            case Polygon polygon:
                if (FromCoordinates(polygon.ExteriorRing.Coordinates, closed: true) is { } exterior)
                {
                    yield return exterior;
                }

                for (var i = 0; i < polygon.NumInteriorRings; i++)
                {
                    if (FromCoordinates(polygon.GetInteriorRingN(i).Coordinates, closed: true) is { } hole)
                    {
                        yield return hole;
                    }
                }

                yield break;
            case GeometryCollection collection:
                for (var i = 0; i < collection.NumGeometries; i++)
                {
                    foreach (var target in FromGeometry(collection.GetGeometryN(i)))
                    {
                        yield return target;
                    }
                }

                yield break;
            default:
                if (FromCoordinates(geometry.Coordinates, closed: false) is { } targetPath)
                {
                    yield return targetPath;
                }

                yield break;
        }
    }

    private static SnapTarget? FromCoordinates(Coordinate[] coordinates, bool closed)
    {
        if (coordinates.Length == 0 || coordinates.Any(coordinate =>
                !double.IsFinite(coordinate.X) || !double.IsFinite(coordinate.Y)
                || Math.Abs(coordinate.X) > 180 || Math.Abs(coordinate.Y) > 85.05112878))
        {
            return null;
        }

        var count = closed && coordinates.Length > 1 && coordinates[0].Equals2D(coordinates[^1])
            ? coordinates.Length - 1
            : coordinates.Length;
        var vertices = new FieldGeoPoint[count];
        for (var i = 0; i < count; i++)
        {
            vertices[i] = new FieldGeoPoint(coordinates[i].Y, coordinates[i].X);
        }

        return new SnapTarget(vertices, closed);
    }
}
