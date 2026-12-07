// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using Honua.Field.Core.Field.Geometry.Nmea;
using Honua.Sdk.Field.Records;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Valid;

namespace Honua.Field.Core.Field.Geometry;

/// <summary>
/// The kind of geometry being captured.
/// </summary>
public enum CapturedGeometryType
{
    /// <summary>A single position.</summary>
    Point,

    /// <summary>An ordered path of two or more vertices.</summary>
    Line,

    /// <summary>A closed ring of three or more vertices.</summary>
    Polygon,
}

/// <summary>An issue that prevents an otherwise complete polygon sketch from being exported.</summary>
public enum PolygonTopologyIssue
{
    /// <summary>The polygon boundary intersects itself.</summary>
    SelfIntersection,

    /// <summary>The vertices do not form a valid polygon ring.</summary>
    InvalidRing,
}

/// <summary>
/// Stateful geometry capture for a record (BACKLOG G1/G2): tap-to-add a point,
/// or build a line/polygon vertex by vertex with undo and vertex editing. GPS
/// averaging (G3) feeds high-accuracy vertices via <see cref="GpsAverager"/>.
/// Produces RFC 7946 GeoJSON and writes the result onto the record.
/// </summary>
public sealed class GeometryCaptureSession
{
    /// <summary>Default snap tolerance, in metres, when snapping is enabled without an explicit tolerance.</summary>
    public const double DefaultSnapToleranceMeters = 5.0;

    private static readonly GeometryFactory PolygonFactory = new();

    private readonly List<FieldGeoPoint> _vertices = [];
    private readonly Stack<(int Index, FieldGeoPoint? Previous)> _edits = new();
    private readonly List<SnapTarget> _snapTargets = [];
    private GnssCaptureMetadata? _latestGnssMetadata;

    /// <summary>Creates a capture session for a geometry type.</summary>
    /// <param name="type">Kind of geometry to capture.</param>
    public GeometryCaptureSession(CapturedGeometryType type) => Type = type;

    /// <summary>The geometry type being captured.</summary>
    public CapturedGeometryType Type { get; }

    /// <summary>
    /// Whether incoming vertices snap to nearby feature vertices/edges (BACKLOG G7).
    /// Off by default so behaviour is unchanged unless explicitly enabled.
    /// </summary>
    public bool SnapEnabled { get; set; }

    /// <summary>
    /// Maximum distance, in metres, a captured vertex may be moved to snap to a
    /// target. Only used when <see cref="SnapEnabled"/> is <see langword="true"/>.
    /// </summary>
    public double SnapToleranceMeters { get; set; } = DefaultSnapToleranceMeters;

    /// <summary>The snap target geometries currently in scope.</summary>
    public IReadOnlyList<SnapTarget> SnapTargets => _snapTargets;

    /// <summary>The captured vertices, in order.</summary>
    public IReadOnlyList<FieldGeoPoint> Vertices => _vertices;

    /// <summary>Number of vertices captured.</summary>
    public int Count => _vertices.Count;

    /// <summary>Whether a captured edit can be undone.</summary>
    public bool CanUndo => _edits.Count > 0;

    /// <summary>Whether the captured geometry is ready to export.</summary>
    public bool IsComplete => HasEnoughVertices && TopologyIssue is null;

    /// <summary>
    /// GNSS capture provenance (receiver profile, RTK fix quality, antenna height, geoid offset,
    /// vertical datum) associated with the most recent external-receiver vertex, when present.
    /// </summary>
    public GnssCaptureMetadata? LatestGnssMetadata => _latestGnssMetadata;

    /// <summary>Records GNSS provenance metadata for this geometry capture session.</summary>
    /// <param name="metadata">Metadata to attach, or <see langword="null"/> to clear.</param>
    public void SetGnssMetadata(GnssCaptureMetadata? metadata) => _latestGnssMetadata = metadata;

    /// <summary>The current polygon topology issue, if there are enough vertices to validate.</summary>
    public PolygonTopologyIssue? TopologyIssue =>
        Type == CapturedGeometryType.Polygon && HasEnoughVertices ? ValidatePolygon() : null;

    private bool HasEnoughVertices => Type switch
    {
        CapturedGeometryType.Point => _vertices.Count == 1,
        CapturedGeometryType.Line => _vertices.Count >= 2,
        CapturedGeometryType.Polygon => _vertices.Count >= 3,
        _ => false,
    };

    /// <summary>
    /// Replaces the snap targets used when <see cref="SnapEnabled"/> is set
    /// (BACKLOG G7). Passing an empty set (or <see langword="null"/>) clears them.
    /// </summary>
    /// <param name="targets">Candidate features to snap captured vertices to.</param>
    public void SetSnapTargets(IEnumerable<SnapTarget>? targets)
    {
        _snapTargets.Clear();
        if (targets is not null)
        {
            _snapTargets.AddRange(targets.Where(t => t is not null && t.Vertices.Count > 0));
        }
    }

    /// <summary>
    /// Adds a vertex. For a point, the single vertex is replaced rather than
    /// appended. When <see cref="SnapEnabled"/> is set and the vertex lies within
    /// <see cref="SnapToleranceMeters"/> of a snap target, the snapped position is
    /// stored instead (BACKLOG G7).
    /// </summary>
    /// <param name="vertex">Vertex position.</param>
    /// <returns>The snap result describing whether (and how) the vertex was snapped.</returns>
    public SnapResult AddVertex(FieldGeoPoint vertex)
    {
        ArgumentNullException.ThrowIfNull(vertex);

        var snap = ResolveSnap(vertex);
        AppendVertex(snap.Point);
        return snap;
    }

    private SnapResult ResolveSnap(FieldGeoPoint vertex) =>
        SnapEnabled && _snapTargets.Count > 0
            ? GeoSnapping.Snap(vertex, _snapTargets, SnapToleranceMeters)
            : new SnapResult(SnapKind.None, vertex, double.PositiveInfinity);

    private void AppendVertex(FieldGeoPoint vertex)
    {
        if (Type == CapturedGeometryType.Point && _vertices.Count > 0)
        {
            _edits.Push((0, _vertices[0]));
            _vertices[0] = vertex;
        }
        else
        {
            _edits.Push((_vertices.Count, null));
            _vertices.Add(vertex);
        }
    }

    /// <summary>Adds the averaged position from a GPS averager as a vertex.</summary>
    /// <param name="averager">A GPS averager with at least one sample.</param>
    public void AddAveragedVertex(GpsAverager averager)
    {
        ArgumentNullException.ThrowIfNull(averager);
        AppendVertex(averager.Average());
    }

    /// <summary>Reverts the most recent vertex addition, movement, or replacement.</summary>
    /// <returns><see langword="true"/> if an edit was reverted.</returns>
    public bool Undo()
    {
        if (!_edits.TryPop(out var edit))
        {
            return false;
        }

        if (edit.Previous is { } previous)
        {
            _vertices[edit.Index] = previous;
        }
        else
        {
            _vertices.RemoveAt(edit.Index);
        }

        return true;
    }

    /// <summary>Moves an existing vertex (drag-to-edit).</summary>
    /// <param name="index">Zero-based vertex index.</param>
    /// <param name="vertex">New position.</param>
    /// <returns>The snap result at the new position.</returns>
    public SnapResult MoveVertex(int index, FieldGeoPoint vertex)
    {
        ArgumentNullException.ThrowIfNull(vertex);
        if (index < 0 || index >= _vertices.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        var snap = ResolveSnap(vertex);
        var previous = _vertices[index];
        if (!previous.Latitude.Equals(snap.Point.Latitude) || !previous.Longitude.Equals(snap.Point.Longitude))
        {
            _edits.Push((index, previous));
            _vertices[index] = snap.Point;
        }

        return snap;
    }

    /// <summary>Clears all vertices and their edit history.</summary>
    public void Clear()
    {
        _vertices.Clear();
        _edits.Clear();
        _latestGnssMetadata = null;
    }

    private PolygonTopologyIssue? ValidatePolygon()
    {
        var coordinates = new Coordinate[_vertices.Count + 1];
        var longitudeOffset = 0;
        for (var index = 0; index < _vertices.Count; index++)
        {
            var vertex = _vertices[index];
            if (vertex.Longitude is not (>= -180 and <= 180) || vertex.Latitude is not (>= -90 and <= 90))
            {
                return PolygonTopologyIssue.InvalidRing;
            }

            if (index > 0)
            {
                longitudeOffset += LongitudeOffset(vertex.Longitude - _vertices[index - 1].Longitude);
            }

            coordinates[index] = new Coordinate(vertex.Longitude + longitudeOffset, vertex.Latitude);
        }

        // Validate in a continuous longitude frame so short edges crossing the date line
        // follow the same path as a local sketch. Export still uses the captured vertices.
        longitudeOffset += LongitudeOffset(_vertices[0].Longitude - _vertices[^1].Longitude);
        if (longitudeOffset != 0)
        {
            return PolygonTopologyIssue.InvalidRing;
        }

        coordinates[^1] = coordinates[0].Copy();
        return new IsValidOp(PolygonFactory.CreatePolygon(coordinates)).ValidationError?.ErrorType switch
        {
            null => null,
            TopologyValidationErrors.SelfIntersection or TopologyValidationErrors.RingSelfIntersection =>
                PolygonTopologyIssue.SelfIntersection,
            _ => PolygonTopologyIssue.InvalidRing,
        };
    }

    private static int LongitudeOffset(double longitudeDelta) => longitudeDelta switch
    {
        > 180 => -360,
        < -180 => 360,
        _ => 0,
    };

    /// <summary>Serializes the captured geometry as RFC 7946 GeoJSON.</summary>
    /// <returns>GeoJSON geometry text.</returns>
    public string ToGeoJson()
    {
        if (!HasEnoughVertices)
        {
            throw new InvalidOperationException($"{Type} geometry is incomplete ({Count} vertex/vertices).");
        }

        if (TopologyIssue is { } issue)
        {
            throw new InvalidOperationException($"Polygon geometry has a topology issue: {issue}.");
        }

        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            switch (Type)
            {
                case CapturedGeometryType.Point:
                    writer.WriteString("type", "Point");
                    WritePosition(writer, "coordinates", _vertices[0]);
                    break;
                case CapturedGeometryType.Line:
                    writer.WriteString("type", "LineString");
                    writer.WriteStartArray("coordinates");
                    foreach (var v in _vertices)
                    {
                        WritePositionArray(writer, v);
                    }

                    writer.WriteEndArray();
                    break;
                case CapturedGeometryType.Polygon:
                    writer.WriteString("type", "Polygon");
                    writer.WriteStartArray("coordinates");
                    writer.WriteStartArray(); // single exterior ring
                    foreach (var v in _vertices)
                    {
                        WritePositionArray(writer, v);
                    }

                    WritePositionArray(writer, _vertices[0]); // close the ring
                    writer.WriteEndArray();
                    writer.WriteEndArray();
                    break;
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Writes the captured geometry onto a record: a point sets
    /// <see cref="FieldRecord.Location"/>; a line/polygon stores GeoJSON under the
    /// given field id (and the first vertex as the record location for mapping).
    /// </summary>
    /// <param name="record">Record to write to.</param>
    /// <param name="fieldId">Field id to store line/polygon GeoJSON under.</param>
    public void ApplyTo(FieldRecord record, string fieldId)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldId);

        if (Type == CapturedGeometryType.Point)
        {
            if (!HasEnoughVertices)
            {
                throw new InvalidOperationException($"{Type} geometry is incomplete ({Count} vertex/vertices).");
            }

            record.Location = _vertices[0];
            _latestGnssMetadata?.StampOnto(record);
            return;
        }

        record.Values[fieldId] = ToGeoJson();
        record.Location ??= _vertices[0];
        _latestGnssMetadata?.StampOnto(record);
    }

    private static void WritePosition(Utf8JsonWriter writer, string property, FieldGeoPoint point)
    {
        writer.WriteStartArray(property);
        writer.WriteNumberValue(point.Longitude);
        writer.WriteNumberValue(point.Latitude);
        writer.WriteEndArray();
    }

    private static void WritePositionArray(Utf8JsonWriter writer, FieldGeoPoint point)
    {
        writer.WriteStartArray();
        writer.WriteNumberValue(point.Longitude);
        writer.WriteNumberValue(point.Latitude);
        writer.WriteEndArray();
    }
}
