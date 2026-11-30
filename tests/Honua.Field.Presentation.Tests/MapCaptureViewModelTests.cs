// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Honua.Field.Core.Field.Geometry;
using Honua.Field.Presentation.Geometry;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Presentation.Tests;

public class MapCaptureViewModelTests
{
    [Theory]
    [InlineData(CapturedGeometryType.Line)]
    [InlineData(CapturedGeometryType.Polygon)]
    public void Moving_the_first_vertex_preserves_order_and_updates_captured_geojson(CapturedGeometryType type)
    {
        var vm = new MapCaptureViewModel(type);
        var second = new FieldGeoPoint(1, 2);
        var third = new FieldGeoPoint(3, 5);
        var moved = new FieldGeoPoint(7, 8);
        var first = new FieldGeoPoint(5, 6, 3);
        vm.AddVertex(first);
        vm.AddVertex(second);
        vm.AddVertex(third);

        var originalGeoJson = vm.ToGeoJson();
        vm.MoveVertex(0, moved);

        Assert.True(vm.IsComplete);
        Assert.Equal(new[] { moved, second, third }, vm.Vertices);
        using var geometry = JsonDocument.Parse(vm.ToGeoJson());
        var coordinates = geometry.RootElement.GetProperty("coordinates");
        var isPolygon = type == CapturedGeometryType.Polygon;
        var vertices = isPolygon ? coordinates[0] : coordinates;
        Assert.Equal(isPolygon ? 4 : 3, vertices.GetArrayLength());
        Assert.Equal(8, vertices[0][0].GetDouble());
        Assert.Equal(7, vertices[0][1].GetDouble());
        if (isPolygon)
        {
            Assert.Equal(vertices[0].GetRawText(), vertices[3].GetRawText());
        }

        vm.UndoCommand.Execute(null);

        Assert.True(vm.IsComplete);
        Assert.Equal(new[] { first, second, third }, vm.Vertices);
        Assert.Same(first, vm.Vertices[0]);
        Assert.Equal(originalGeoJson, vm.ToGeoJson());

        vm.UndoCommand.Execute(null);
        Assert.Equal(new[] { first, second }, vm.Vertices);
    }

    [Fact]
    public void Polygon_warning_appears_for_crossing_edit_and_clears_after_undo()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Polygon);
        vm.AddVertex(new FieldGeoPoint(0, 0));
        vm.AddVertex(new FieldGeoPoint(0, 2));
        Assert.Null(vm.TopologyWarning);
        vm.AddVertex(new FieldGeoPoint(2, 2));
        vm.AddVertex(new FieldGeoPoint(2, 0));
        Assert.True(vm.IsComplete);
        var changes = new List<string?>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MapCaptureViewModel.TopologyWarning))
            {
                changes.Add(vm.TopologyWarning);
            }
        };

        vm.MoveVertex(0, new FieldGeoPoint(1, 3));
        Assert.False(vm.IsComplete);
        Assert.Equal("Polygon edges cross. Move a vertex or undo the last edit.", vm.TopologyWarning);

        vm.UndoCommand.Execute(null);
        Assert.True(vm.IsComplete);
        Assert.Null(vm.TopologyWarning);
        Assert.Equal(new string?[] { "Polygon edges cross. Move a vertex or undo the last edit.", null }, changes);
    }

    [Fact]
    public void Returning_to_the_same_coordinates_leaves_the_last_add_on_top_of_undo_history()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Line);
        var first = new FieldGeoPoint(1, 2, 3);
        vm.AddVertex(first);
        vm.AddVertex(new FieldGeoPoint(4, 5));

        vm.MoveVertex(0, new FieldGeoPoint(1, 2));

        Assert.Same(first, vm.Vertices[0]);
        vm.UndoCommand.Execute(null);
        Assert.Same(first, Assert.Single(vm.Vertices));
    }

    [Fact]
    public void Undo_restores_the_previous_point_after_gps_and_tap_replacements()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);
        var first = new FieldGeoPoint(1, 2, 3);
        vm.AddVertex(first);
        vm.AddAveragedVertex(new[] { new FieldGeoPoint(4, 5, 6) });
        var averaged = Assert.Single(vm.Vertices);
        vm.AddVertex(new FieldGeoPoint(7, 8));

        vm.UndoCommand.Execute(null);
        Assert.Same(averaged, Assert.Single(vm.Vertices));
        vm.UndoCommand.Execute(null);
        Assert.Same(first, Assert.Single(vm.Vertices));
        vm.UndoCommand.Execute(null);
        Assert.Empty(vm.Vertices);
        Assert.False(vm.UndoCommand.CanExecute(null));
    }

    [Fact]
    public void Snapping_disabled_by_default_keeps_the_tapped_vertex()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Line);
        vm.SetSnapTargets([new SnapTarget([new(0.0, 0.0), new(0.0, 0.01)])]);

        var snap = vm.AddVertex(new FieldGeoPoint(0.00002, 0.0)); // ~2 m off a vertex

        Assert.False(vm.SnapEnabled);
        Assert.Equal(SnapKind.None, snap.Kind);
        Assert.Equal(0.00002, vm.Vertices[0].Latitude, 6);
    }

    [Fact]
    public void Snapping_enabled_snaps_a_near_vertex_to_the_target()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Line)
        {
            SnapEnabled = true,
            SnapToleranceMeters = 5,
        };
        vm.SetSnapTargets([new SnapTarget([new(0.0, 0.0), new(0.0, 0.01)])]);

        var snap = vm.AddVertex(new FieldGeoPoint(0.00002, 0.0));

        Assert.Equal(SnapKind.Vertex, snap.Kind);
        Assert.Equal(0.0, vm.Vertices[0].Latitude, 6);
        Assert.Equal(0.0, vm.Vertices[0].Longitude, 6);
    }

    [Fact]
    public void Drag_snaps_and_undo_restores_original_vertex_while_gps_keeps_measured_position()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Line) { SnapEnabled = true };
        var saved = new FieldGeoPoint(0, 0);
        var original = new FieldGeoPoint(0.001, 0);
        var measured = new FieldGeoPoint(0.00002, 0, 3);
        vm.SetSnapTargets([new SnapTarget([saved])]);
        vm.AddVertex(original);

        var snap = vm.MoveVertex(0, measured);

        Assert.Equal(SnapKind.Vertex, snap.Kind);
        Assert.Equal(saved, Assert.Single(vm.Vertices));
        vm.UndoCommand.Execute(null);
        Assert.Same(original, Assert.Single(vm.Vertices));

        vm.AddAveragedVertex([measured]);

        Assert.Equal(measured.Latitude, vm.Vertices[1].Latitude, 6);
        Assert.Equal(measured.AccuracyMeters, vm.Vertices[1].AccuracyMeters);
    }

    [Fact]
    public void SnapEnabled_raises_property_changed()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.SnapEnabled = true;

        Assert.Contains(nameof(MapCaptureViewModel.SnapEnabled), raised);
    }

    [Fact]
    public void Averaging_a_batch_of_fixes_commits_a_single_tightened_vertex()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);

        vm.AddAveragedVertex(new FieldGeoPoint[]
        {
            new(10.0, 20.0, 4),
            new(10.2, 20.2, 4),
            new(9.8, 19.8, 4),
            new(10.0, 20.0, 4),
        });

        Assert.Single(vm.Vertices);
        Assert.Equal(10.0, vm.Vertices[0].Latitude, 3);
        Assert.Equal(20.0, vm.Vertices[0].Longitude, 3);
        // mean accuracy 4 m reduced by sqrt(4) = 2 -> 2 m.
        Assert.Equal(2.0, vm.Vertices[0].AccuracyMeters!.Value, 3);
    }

    [Fact]
    public void Live_averaging_run_accumulates_then_commits_one_vertex()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);

        Assert.False(vm.IsAveraging);
        vm.BeginGpsAveraging();
        Assert.True(vm.IsAveraging);

        vm.AddGpsSample(new FieldGeoPoint(5.0, 5.0, 6));
        vm.AddGpsSample(new FieldGeoPoint(5.0, 5.0, 6));
        Assert.Equal(2, vm.AveragingSampleCount);

        vm.CommitAveragedVertex();

        Assert.False(vm.IsAveraging);
        Assert.Equal(0, vm.AveragingSampleCount);
        Assert.Single(vm.Vertices);
        Assert.Equal(5.0, vm.Vertices[0].Latitude, 3);
    }

    [Fact]
    public void Device_averaging_rejects_stale_duplicate_and_inaccurate_fixes()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);
        var now = DateTimeOffset.UnixEpoch.AddDays(1);
        vm.BeginGpsAveraging();

        Assert.False(vm.TryAddDeviceGpsSample(10, 20, 2, now.AddSeconds(-6), now));
        Assert.False(vm.TryAddDeviceGpsSample(10, 20, 2, now.AddSeconds(1), now));
        Assert.False(vm.TryAddDeviceGpsSample(10, 20, null, now, now));
        Assert.False(vm.TryAddDeviceGpsSample(10, 20, 50, now, now));
        Assert.False(vm.TryAddDeviceGpsSample(double.NaN, 20, 2, now, now));
        Assert.True(vm.TryAddDeviceGpsSample(10, 20, 6, now, now));
        Assert.False(vm.TryAddDeviceGpsSample(10, 20, 6, now, now));
        Assert.True(vm.TryAddDeviceGpsSample(10.0001, 20.0001, 6, now.AddSeconds(1), now.AddSeconds(1)));
        Assert.True(vm.TryAddDeviceGpsSample(10.0002, 20.0002, 6, now.AddSeconds(2), now.AddSeconds(2)));
        Assert.False(vm.TryAddDeviceGpsSample(10.0003, 20.0003, 6, now.AddSeconds(3), now.AddSeconds(3)));

        Assert.Equal(MapCaptureViewModel.RequiredDeviceSamples, vm.AveragingSampleCount);
        vm.CommitAveragedVertex();
        var vertex = Assert.Single(vm.Vertices);
        Assert.Equal(10.0001, vertex.Latitude, 6);
        Assert.Equal(20.0001, vertex.Longitude, 6);
        Assert.Equal(6 / Math.Sqrt(3), vertex.AccuracyMeters!.Value, 6);
    }

    [Fact]
    public void Device_callback_after_cancellation_cannot_change_geometry()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Line);
        var now = DateTimeOffset.UnixEpoch.AddDays(1);
        var existing = new FieldGeoPoint(1, 2);
        vm.AddVertex(existing);
        vm.BeginGpsAveraging();
        Assert.True(vm.TryAddDeviceGpsSample(10, 20, 6, now, now));

        vm.CancelGpsAveraging();

        Assert.False(vm.TryAddDeviceGpsSample(11, 21, 6, now.AddSeconds(1), now.AddSeconds(1)));
        Assert.Equal(existing, Assert.Single(vm.Vertices));
    }

    [Fact]
    public void Cancelling_an_averaging_run_commits_nothing()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);
        vm.BeginGpsAveraging();
        vm.AddGpsSample(new FieldGeoPoint(1, 1));

        vm.CancelGpsAveraging();

        Assert.False(vm.IsAveraging);
        Assert.Empty(vm.Vertices);
    }

    [Fact]
    public void Averaging_an_empty_batch_throws()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);
        Assert.Throws<ArgumentException>(() => vm.AddAveragedVertex(Array.Empty<FieldGeoPoint>()));
    }

    [Fact]
    public void SnapEnabled_set_to_same_value_is_a_no_op()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Line);
        var changes = 0;
        vm.PropertyChanged += (_, _) => changes++;

        vm.SnapEnabled = false; // already false

        Assert.Equal(0, changes);
    }

    [Fact]
    public void SnapTolerance_changes_only_on_a_new_value()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Line);
        var original = vm.SnapToleranceMeters;
        var changes = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.SnapToleranceMeters)) changes++; };

        vm.SnapToleranceMeters = original; // no-op
        Assert.Equal(0, changes);

        vm.SnapToleranceMeters = original + 5;
        Assert.Equal(1, changes);
    }

    [Fact]
    public void Undo_and_Clear_remove_vertices_and_gate_their_commands()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Line);
        Assert.False(vm.UndoCommand.CanExecute(null));
        Assert.False(vm.ClearCommand.CanExecute(null));

        vm.AddVertex(new FieldGeoPoint(1, 1));
        vm.AddVertex(new FieldGeoPoint(2, 2));
        Assert.True(vm.UndoCommand.CanExecute(null));

        vm.UndoCommand.Execute(null);
        Assert.Single(vm.Vertices);

        vm.ClearCommand.Execute(null);
        Assert.Empty(vm.Vertices);
        Assert.False(vm.ClearCommand.CanExecute(null));
        Assert.False(vm.UndoCommand.CanExecute(null));

        vm.AddVertex(new FieldGeoPoint(3, 3));
        vm.UndoCommand.Execute(null);
        Assert.Empty(vm.Vertices);
        Assert.False(vm.UndoCommand.CanExecute(null));
    }

    [Fact]
    public void AddGpsSample_before_begin_throws()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);
        Assert.Throws<InvalidOperationException>(() => vm.AddGpsSample(new FieldGeoPoint(1, 1)));
    }

    [Fact]
    public void Commit_without_samples_throws()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);
        vm.BeginGpsAveraging();
        Assert.Throws<InvalidOperationException>(() => vm.CommitAveragedVertex());
    }

    [Fact]
    public void Cancel_with_no_run_is_a_no_op()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);
        vm.CancelGpsAveraging(); // no run in progress
        Assert.False(vm.IsAveraging);
    }

    [Fact]
    public void ApplyTo_and_ToGeoJson_emit_the_captured_geometry()
    {
        var vm = new MapCaptureViewModel(CapturedGeometryType.Point);
        vm.AddVertex(new FieldGeoPoint(12.5, -1.25));
        Assert.True(vm.IsComplete);

        var json = vm.ToGeoJson();
        Assert.Contains("Point", json, StringComparison.OrdinalIgnoreCase);

        var record = new FieldRecord { RecordId = "r", FormId = "f" };
        vm.ApplyTo(record, "geom");
        Assert.NotNull(record.Location);
    }
}
