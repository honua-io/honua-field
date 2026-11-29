// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Records;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Field.Geometry;

/// <summary>Selects local inspection positions for the active capture scope.</summary>
public static class SavedInspectionSnapTargets
{
    /// <summary>Returns unassigned points from saved submissions for the active server, form, and account.</summary>
    public static IReadOnlyList<SnapTarget> Select(IEnumerable<FieldRecordEntry> entries, Uri server,
        string formId, string? replayPrincipal, string? editingRecordId = null)
    {
        if (string.IsNullOrWhiteSpace(replayPrincipal))
        {
            return [];
        }

        var targets = new List<SnapTarget>();
        foreach (var entry in entries)
        {
            var record = entry.Record;
            if (record.RecordId == editingRecordId || record.Status is RecordStatus.Draft or RecordStatus.Deleted
                || !string.IsNullOrEmpty(record.AssignedUserId) || record.FormId != formId
                || entry.PublishedSubmission is not { } submission || submission.FormId != formId
                || submission.ReplayPrincipal != replayPrincipal
                || !Uri.TryCreate(submission.ServerBaseUrl, UriKind.Absolute, out var source) || source != server
                || record.Location is not { Latitude: >= -WebMercator.MaxLatitude and <= WebMercator.MaxLatitude, Longitude: >= -180 and <= 180 } point)
            {
                continue;
            }

            targets.Add(new SnapTarget([point]));
        }

        return targets;
    }
}
