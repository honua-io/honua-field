// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Sdk.Field.Records;
using Honua.Sdk.Geometry;

namespace Honua.Field.Core.Maps;

/// <summary>
/// Field-specific helpers bridging <see cref="FieldGeoPoint"/> to the SDK's
/// <see cref="GeographicBoundingBox"/> for offline basemap area planning.
/// </summary>
public static class GeographicBoundingBoxExtensions
{
    /// <summary>
    /// Builds a <see cref="GeographicBoundingBox"/> from two opposite corners, in any order.
    /// </summary>
    /// <param name="a">One corner.</param>
    /// <param name="b">The opposite corner.</param>
    /// <returns>The normalised WGS84 bounding box.</returns>
    public static GeographicBoundingBox FromCorners(FieldGeoPoint a, FieldGeoPoint b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);

        return new GeographicBoundingBox(
            minLongitude: Math.Min(a.Longitude, b.Longitude),
            minLatitude: Math.Min(a.Latitude, b.Latitude),
            maxLongitude: Math.Max(a.Longitude, b.Longitude),
            maxLatitude: Math.Max(a.Latitude, b.Latitude));
    }

    /// <summary>Returns the geographic centre of <paramref name="bbox"/>.</summary>
    /// <param name="bbox">The bounding box.</param>
    /// <returns>The midpoint as a <see cref="FieldGeoPoint"/>.</returns>
    public static FieldGeoPoint GetCenter(this GeographicBoundingBox bbox)
    {
        ArgumentNullException.ThrowIfNull(bbox);

        var centerLatitude = (bbox.MinLatitude + bbox.MaxLatitude) / 2.0;
        var centerLongitude = bbox.CrossesAntimeridian
            ? NormalizeLongitude(bbox.MinLongitude + bbox.LongitudeSpan / 2.0)
            : (bbox.MinLongitude + bbox.MaxLongitude) / 2.0;

        return new FieldGeoPoint(centerLatitude, centerLongitude);
    }

    private static double NormalizeLongitude(double longitude)
    {
        var wrapped = ((longitude + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;
        return wrapped == -180.0 && longitude > 0 ? 180.0 : wrapped;
    }
}
