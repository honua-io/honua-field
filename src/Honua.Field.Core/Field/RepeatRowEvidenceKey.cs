// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Field.Core.Field.Forms;

namespace Honua.Field.Core.Field;

/// <summary>
/// Stable correlation key identifying media/evidence owned by a specific repeat row
/// and child field: <c>(RepeatFieldId, RepeatRowId, ChildFieldId)</c>.
/// </summary>
/// <param name="RepeatFieldId">Repeatable section / repeat field identifier.</param>
/// <param name="RepeatRowId">Stable durable repeat-row identifier.</param>
/// <param name="ChildFieldId">Media field identifier inside the repeat row.</param>
public sealed record RepeatRowEvidenceKey(string RepeatFieldId, string RepeatRowId, string ChildFieldId);

/// <summary>
/// Generates, validates, and stamps stable per-repeat-row identities across live
/// sessions, legacy index-only drafts, and media attachments.
/// </summary>
public static class RepeatRowIdentity
{
    /// <summary>
    /// Reserved key used to persist a row's stable <see cref="RepeatInstance.RepeatRowId"/>
    /// inside SDK <see cref="Honua.Sdk.Field.Records.FieldRepeatInstance.Values"/> until
    /// the SDK contract carries a dedicated row-identity property.
    /// </summary>
    internal const string RowIdValueKey = "_repeatRowId";

    private const string LegacyNamespacePrefix = "honua.field.repeat-row.v1";

    /// <summary>Generates a new globally unique, durable repeat-row identifier (RFC 4122 UUID).</summary>
    /// <returns>A canonical lowercase hyphenated UUID string.</returns>
    public static string CreateRowId() => Guid.NewGuid().ToString("D");

    /// <summary>
    /// Deterministically derives a stable RFC 4122 v5-shaped UUID for a legacy repeat row
    /// that was persisted without an explicit row identifier, so reopening the same legacy
    /// draft or record yields the exact same row identity until it is re-saved.
    /// </summary>
    /// <param name="recordId">Parent record or submission identifier.</param>
    /// <param name="repeatFieldId">Repeatable section identifier.</param>
    /// <param name="rowIndex">Zero-based row index in the legacy payload.</param>
    /// <returns>A deterministic canonical lowercase hyphenated UUID string.</returns>
    public static string CreateLegacyRowId(string recordId, string repeatFieldId, int rowIndex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordId);
        ArgumentException.ThrowIfNullOrWhiteSpace(repeatFieldId);
        ArgumentOutOfRangeException.ThrowIfNegative(rowIndex);

        var input = string.Create(
            CultureInfo.InvariantCulture,
            $"{LegacyNamespacePrefix}\0{recordId}\0{repeatFieldId}\0{rowIndex}");
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        Span<byte> uuid = stackalloc byte[16];
        digest.AsSpan(0, 16).CopyTo(uuid);
        uuid[6] = (byte)((uuid[6] & 0x0F) | 0x50); // Version 5 (name-based)
        uuid[8] = (byte)((uuid[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(uuid, bigEndian: true).ToString("D");
    }

    /// <summary>Returns whether <paramref name="repeatRowId"/> is a usable non-empty row identifier.</summary>
    /// <param name="repeatRowId">Candidate row identifier.</param>
    /// <returns><see langword="true"/> when non-empty and non-whitespace.</returns>
    public static bool IsValid(string? repeatRowId) => !string.IsNullOrWhiteSpace(repeatRowId);

    /// <summary>
    /// Stamps repeat-row ownership metadata onto <paramref name="attachment"/> when
    /// <paramref name="host"/> is a <see cref="RepeatInstance"/>; returns
    /// <paramref name="attachment"/> unchanged for top-level form sessions.
    /// </summary>
    /// <param name="host">Owning capture host.</param>
    /// <param name="attachment">Captured attachment to stamp.</param>
    /// <returns>The stamped attachment.</returns>
    public static CapturedMediaAttachment StampForHost(ICaptureHost host, CapturedMediaAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(attachment);

        return host is RepeatInstance row
            ? attachment with { RepeatFieldId = row.SectionId, RepeatRowId = row.RepeatRowId }
            : attachment;
    }
}
