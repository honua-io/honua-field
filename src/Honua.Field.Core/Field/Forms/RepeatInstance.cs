// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Field.Forms;

/// <summary>
/// One filled-in row of a repeatable section. Each instance is a self-contained capture
/// scope: it reuses the full <see cref="FormSession"/> runtime — visibility,
/// calculated fields, validation, media — over a synthesized single-section
/// form, so a repeat row behaves exactly like a mini-form.
/// </summary>
public sealed class RepeatInstance : ICaptureHost
{
    private readonly FormSession _session;

    internal RepeatInstance(string sectionId, string repeatRowId, FormSession session)
    {
        SectionId = sectionId;
        RepeatRowId = repeatRowId;
        _session = session;
    }

    /// <summary>Repeatable section identifier that owns this row.</summary>
    public string SectionId { get; }

    /// <summary>
    /// Stable, durable identifier for this row that survives edits, reorders,
    /// deletions of sibling rows, draft serialization, retries, and corrections.
    /// </summary>
    public string RepeatRowId { get; }

    /// <summary>Stable identifier for this row within its group (mirrors <see cref="RepeatRowId"/>).</summary>
    public string InstanceId => RepeatRowId;

    /// <summary>Field states for the row, in section order.</summary>
    public IReadOnlyList<FieldState> Fields => _session.Fields;

    /// <summary>Field states currently visible in the row.</summary>
    public IEnumerable<FieldState> VisibleFields => _session.VisibleFields;

    /// <summary>Gets the live state for a field in the row.</summary>
    /// <param name="fieldId">Field identifier.</param>
    /// <returns>The field state.</returns>
    public FieldState GetField(string fieldId) => _session.GetField(fieldId);

    /// <summary>Gets the current value of a field in the row.</summary>
    /// <param name="fieldId">Field identifier.</param>
    /// <returns>The current value, or <see langword="null"/>.</returns>
    public object? GetValue(string fieldId) => _session.GetValue(fieldId);

    /// <summary>Sets a field value in the row and recomputes the row.</summary>
    /// <param name="fieldId">Field identifier.</param>
    /// <param name="value">New value.</param>
    public void SetValue(string fieldId, object? value) => _session.SetValue(fieldId, value);

    /// <summary>
    /// Adds a captured media attachment to a field in the row, stamping this row's
    /// <see cref="SectionId"/> and <see cref="RepeatRowId"/> onto the attachment.
    /// </summary>
    /// <param name="attachment">Captured media.</param>
    public void AddMedia(CapturedMediaAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        _session.AddMedia(StampRowIdentity(attachment));
    }

    /// <summary>Removes a captured media attachment from a field in the row.</summary>
    /// <param name="fieldId">Field the attachment is bound to.</param>
    /// <param name="attachmentId">Attachment identifier.</param>
    /// <returns><see langword="true"/> if an attachment was removed.</returns>
    public bool RemoveMedia(string fieldId, string attachmentId) => _session.RemoveMedia(fieldId, attachmentId);

    /// <summary>
    /// Replaces an existing captured media attachment in the row, preserving this row's
    /// <see cref="SectionId"/> and <see cref="RepeatRowId"/> on the updated attachment.
    /// </summary>
    /// <param name="attachment">Updated attachment.</param>
    /// <returns><see langword="true"/> if a matching attachment was replaced.</returns>
    public bool ReplaceMedia(CapturedMediaAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        return _session.ReplaceMedia(StampRowIdentity(attachment));
    }

    /// <summary>
    /// Returns the media attachments captured on this row, optionally filtered to a
    /// single child field.
    /// </summary>
    /// <param name="childFieldId">Optional child field identifier to filter by.</param>
    /// <returns>Matching captured media attachments in capture order.</returns>
    public IReadOnlyList<CapturedMediaAttachment> GetMedia(string? childFieldId = null)
    {
        if (!string.IsNullOrWhiteSpace(childFieldId))
        {
            return _session.GetField(childFieldId).Media;
        }

        return _session.Fields.SelectMany(f => f.Media).ToList();
    }

    /// <summary>Validates the row in isolation.</summary>
    /// <returns>The row's validation result.</returns>
    public FormValidationResult Validate() => _session.Validate();

    /// <summary>A snapshot of the row's captured values, for persistence into the parent record.</summary>
    /// <returns>A copy of the row's value map.</returns>
    internal Dictionary<string, object?> SnapshotValues()
        => new(_session.Record.Values, StringComparer.OrdinalIgnoreCase);

    /// <summary>A snapshot of the row's portable SDK media attachments, for persistence into the parent record.</summary>
    /// <returns>A copy of the row's SDK media list.</returns>
    internal List<FieldMediaAttachment> SnapshotSdkMedia()
        => _session.Record.Media.ToList();

    private CapturedMediaAttachment StampRowIdentity(CapturedMediaAttachment attachment)
        => attachment with { RepeatFieldId = SectionId, RepeatRowId = RepeatRowId };
}
