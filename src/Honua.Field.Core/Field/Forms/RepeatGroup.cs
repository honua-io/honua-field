// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Field.Forms;

/// <summary>
/// A repeatable section and the rows captured against it. The group owns the list of
/// <see cref="RepeatInstance"/> rows, lets the UI add, reorder, and remove them, and
/// persists them back into the parent record so they travel with it through
/// validation, export, and sync.
/// </summary>
/// <remarks>
/// Rows are stored on the parent record's native <see cref="FieldRecord.Repeats"/>
/// (keyed by section id, each row a <see cref="FieldRepeatInstance"/>), so repeats
/// are part of the portable SDK record contract and round-trip through
/// serialization, sync, and export rather than relying on a product-side
/// convention in the flat <see cref="FieldRecord.Values"/> bag.
/// Each row is assigned a stable client-generated <see cref="RepeatInstance.RepeatRowId"/>
/// that is preserved across edits, reorders, deletions, drafts, retries, and corrections.
/// </remarks>
public sealed class RepeatGroup
{
    private readonly FormSection _section;
    private readonly FormDefinition _instanceForm;
    private readonly List<RepeatInstance> _instances = [];
    private readonly PublishedXlsFormExpressions? _expressions;
    private readonly FormSession? _parent;
    private readonly IReadOnlyDictionary<string, object?>? _defaults;

    internal RepeatGroup(
        FormDefinition parentForm,
        FormSection section,
        IEnumerable<SeededRepeatRow> seededRows,
        RepeatBounds? bounds = null,
        PublishedXlsFormExpressions? expressions = null,
        FormSession? parent = null,
        IReadOnlyDictionary<string, object?>? defaults = null)
    {
        _section = section;
        Bounds = bounds;
        _expressions = expressions;
        _parent = parent;
        _defaults = defaults;

        // A single-section, non-repeatable form that each row is captured against.
        _instanceForm = new FormDefinition
        {
            FormId = $"{parentForm.FormId}::{section.SectionId}",
            Name = section.Label,
            Sections = [section with { Repeatable = false }],
        };

        foreach (var row in seededRows)
        {
            Add(row.Values, row.RepeatRowId, seededMedia: row.Media);
        }
    }

    /// <summary>Section identifier this group repeats.</summary>
    public string SectionId => _section.SectionId;

    /// <summary>Section label for the UI.</summary>
    public string Label => _section.Label;

    /// <summary>Optional row-count bounds enforced by <see cref="FormSession.Validate"/>; <see langword="null"/> when unbounded.</summary>
    public RepeatBounds? Bounds { get; }

    /// <summary>The captured rows, in order.</summary>
    public IReadOnlyList<RepeatInstance> Instances => _instances;

    /// <summary>Number of captured rows.</summary>
    public int Count => _instances.Count;

    /// <summary>Adds a new row with any configured published defaults and returns it.</summary>
    /// <returns>The new row.</returns>
    public RepeatInstance AddInstance() => Add(seed: null, repeatRowId: null, _defaults);

    internal RepeatInstance AddRestoredInstance(string? repeatRowId = null) => Add(seed: null, repeatRowId);

    /// <summary>Finds a row by its stable <see cref="RepeatInstance.RepeatRowId"/>.</summary>
    /// <param name="repeatRowId">Stable row identifier.</param>
    /// <returns>The matching row, or <see langword="null"/> if not present.</returns>
    public RepeatInstance? FindInstance(string repeatRowId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repeatRowId);
        return _instances.FirstOrDefault(i => string.Equals(i.RepeatRowId, repeatRowId, StringComparison.Ordinal));
    }

    /// <summary>Gets a row by its stable <see cref="RepeatInstance.RepeatRowId"/>.</summary>
    /// <param name="repeatRowId">Stable row identifier.</param>
    /// <returns>The matching row.</returns>
    /// <exception cref="KeyNotFoundException">Thrown when no row with <paramref name="repeatRowId"/> exists.</exception>
    public RepeatInstance GetInstance(string repeatRowId)
        => FindInstance(repeatRowId)
            ?? throw new KeyNotFoundException($"Repeat section '{SectionId}' has no row '{repeatRowId}'.");

    /// <summary>
    /// Moves a row to <paramref name="targetIndex"/> without altering its stable
    /// <see cref="RepeatInstance.RepeatRowId"/> or its attached evidence.
    /// </summary>
    /// <param name="repeatRowId">Stable row identifier.</param>
    /// <param name="targetIndex">Zero-based destination index within <see cref="Instances"/>.</param>
    /// <returns><see langword="true"/> if the row was moved; <see langword="false"/> when not found or already at <paramref name="targetIndex"/>.</returns>
    public bool MoveInstance(string repeatRowId, int targetIndex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repeatRowId);
        if (targetIndex < 0 || targetIndex >= _instances.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(targetIndex), "Target index must be within the group's row count.");
        }

        var currentIndex = _instances.FindIndex(i => string.Equals(i.RepeatRowId, repeatRowId, StringComparison.Ordinal));
        if (currentIndex < 0 || currentIndex == targetIndex)
        {
            return false;
        }

        var instance = _instances[currentIndex];
        _instances.RemoveAt(currentIndex);
        _instances.Insert(targetIndex, instance);
        return true;
    }

    /// <summary>Removes a row by its instance id.</summary>
    /// <param name="instanceId">Row identifier.</param>
    /// <returns><see langword="true"/> if a row was removed.</returns>
    public bool RemoveInstance(string instanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        return _instances.RemoveAll(i => string.Equals(i.RepeatRowId, instanceId, StringComparison.Ordinal)) > 0;
    }

    private RepeatInstance Add(
        IReadOnlyDictionary<string, object?>? seed,
        string? repeatRowId,
        IReadOnlyDictionary<string, object?>? defaults = null,
        IReadOnlyList<FieldMediaAttachment>? seededMedia = null)
    {
        var rowId = ResolveUniqueRowId(repeatRowId);
        var record = new FieldRecord { RecordId = rowId, FormId = _instanceForm.FormId };

        if (seed is not null)
        {
            foreach (var pair in seed)
            {
                if (!string.Equals(pair.Key, RepeatRowIdentity.RowIdValueKey, StringComparison.OrdinalIgnoreCase))
                {
                    record.Values[pair.Key] = pair.Value;
                }
            }
        }

        if (defaults is not null)
        {
            FormSession.ApplyResolvedDefaults(_instanceForm, record, defaults);
        }

        var instance = new RepeatInstance(SectionId, rowId, FormSession.OpenPublished(_instanceForm, record, repeatBounds: null, _expressions, _parent));
        if (seededMedia is { Count: > 0 })
        {
            var knownFields = new HashSet<string>(_section.Fields.Select(f => f.FieldId), StringComparer.OrdinalIgnoreCase);
            foreach (var media in seededMedia)
            {
                if (string.IsNullOrWhiteSpace(media.FieldId) || !knownFields.Contains(media.FieldId))
                {
                    continue;
                }

                instance.AddMedia(new CapturedMediaAttachment
                {
                    AttachmentId = media.AttachmentId,
                    FieldId = media.FieldId,
                    LocalPath = string.IsNullOrWhiteSpace(media.FileName) ? media.AttachmentId : media.FileName,
                    MediaType = media.MediaType,
                    ContentType = media.ContentType,
                    SizeBytes = media.SizeBytes,
                    CaptureLocation = media.CaptureLocation,
                    CapturedAtUtc = media.CapturedAtUtc,
                    RequiresFaceBlur = media.RequiresFaceBlur,
                });
            }
        }

        _instances.Add(instance);
        return instance;
    }

    private string ResolveUniqueRowId(string? requested)
    {
        var candidate = requested?.Trim();
        if (RepeatRowIdentity.IsValid(candidate)
            && !_instances.Any(i => string.Equals(i.RepeatRowId, candidate, StringComparison.Ordinal)))
        {
            return candidate!;
        }

        return RepeatRowIdentity.CreateRowId();
    }

    /// <summary>Writes the rows back into the parent record's native repeat store.</summary>
    /// <param name="parent">Parent record to persist into.</param>
    internal void PersistInto(FieldRecord parent)
    {
        // Retire any value left by the former flat-Values storage convention.
        parent.Values.Remove(SectionId);

        if (_instances.Count == 0)
        {
            parent.Repeats.Remove(SectionId);
            return;
        }

        parent.Repeats[SectionId] = _instances
            .Select(i =>
            {
                var values = new Dictionary<string, object?>(i.SnapshotValues(), StringComparer.OrdinalIgnoreCase)
                {
                    [RepeatRowIdentity.RowIdValueKey] = i.RepeatRowId,
                };
                var repeatInstance = new FieldRepeatInstance { Values = values };
                foreach (var media in i.SnapshotSdkMedia())
                {
                    repeatInstance.Media.Add(media);
                }

                return repeatInstance;
            })
            .ToList<FieldRepeatInstance>();
    }

    /// <summary>Reads previously-persisted rows for a section from a parent record.</summary>
    /// <param name="parent">Parent record.</param>
    /// <param name="sectionId">Repeatable section id.</param>
    /// <returns>The stored rows with their stable or deterministic fallback identities, or an empty sequence.</returns>
    internal static IReadOnlyList<SeededRepeatRow> ReadRows(FieldRecord parent, string sectionId)
    {
        if (!parent.Repeats.TryGetValue(sectionId, out var rows) || rows is null)
        {
            return [];
        }

        var result = new List<SeededRepeatRow>(rows.Count);
        var recordId = string.IsNullOrWhiteSpace(parent.RecordId) ? "legacy-record" : parent.RecordId;
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            string? persistedId = null;

            foreach (var pair in row.Values)
            {
                if (string.Equals(pair.Key, RepeatRowIdentity.RowIdValueKey, StringComparison.OrdinalIgnoreCase))
                {
                    persistedId = ExtractRowId(pair.Value);
                    continue;
                }

                values[pair.Key] = pair.Value;
            }

            var rowId = RepeatRowIdentity.IsValid(persistedId)
                ? persistedId!
                : RepeatRowIdentity.CreateLegacyRowId(recordId, sectionId, index);
            var media = row.Media is { Count: > 0 } ? row.Media.ToList() : [];
            result.Add(new SeededRepeatRow(rowId, values, media));
        }

        return result;
    }

    private static string? ExtractRowId(object? value) => value switch
    {
        string text when !string.IsNullOrWhiteSpace(text) => text.Trim(),
        JsonElement { ValueKind: JsonValueKind.String } json when !string.IsNullOrWhiteSpace(json.GetString()) => json.GetString()!.Trim(),
        _ => null,
    };
}

internal sealed record SeededRepeatRow(
    string RepeatRowId,
    IReadOnlyDictionary<string, object?> Values,
    IReadOnlyList<FieldMediaAttachment> Media);
