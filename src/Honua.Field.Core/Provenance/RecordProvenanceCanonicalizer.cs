// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Field.Core.Field;
using Honua.Sdk.Field.Provenance;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Provenance;

/// <summary>
/// Deterministic canonical serialization helpers for binding <see cref="FieldRecord"/> field values,
/// repeat rows, GPS coordinates, media digests, and audit-chain anchors into
/// <see cref="CaptureProvenance.ContentSha256"/>.
/// </summary>
internal static class RecordProvenanceCanonicalizer
{
    internal sealed record PayloadInput(
        string RecordId,
        string FormId,
        string? FormVersion,
        string CapturingUserId,
        string DeviceId,
        DateTimeOffset CapturedAtUtc,
        FieldGeoPoint? Location,
        string AuditChainTipHash,
        long? AuditSequence,
        string FieldValuesSha256,
        IReadOnlyList<ProvenanceMediaDigest> MediaDigests);

    /// <summary>Computes the canonical lowercase-hex SHA-256 digest of a record's field values and repeats.</summary>
    internal static string ComputeFieldValuesSha256(FieldRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        var builder = new StringBuilder();
        builder.Append("HFRV1\n");
        AppendDictionary(builder, record.Values);
        builder.Append("repeats=");
        builder.Append(record.Repeats.Count.ToString(CultureInfo.InvariantCulture));
        builder.Append('\n');

        foreach (var sectionKey in record.Repeats.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var rows = record.Repeats[sectionKey] ?? [];
            builder.Append("section=");
            AppendEscaped(builder, sectionKey);
            builder.Append("|rows=");
            builder.Append(rows.Count.ToString(CultureInfo.InvariantCulture));
            builder.Append('\n');

            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var rowId = GetRepeatRowId(row);
                builder.Append("row[");
                builder.Append(i.ToString(CultureInfo.InvariantCulture));
                builder.Append("]=");
                AppendEscaped(builder, rowId ?? string.Empty);
                builder.Append('\n');
                if (row is not null)
                {
                    AppendDictionary(builder, row.Values);
                }
            }
        }

        return ContentHash.Sha256Hex(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    /// <summary>
    /// Extracts deterministic sorted media digests from <see cref="FieldRecord.Media"/>, repeat-row media,
    /// and any supplied raw media bytes.
    /// </summary>
    internal static bool TryExtractMediaDigests(
        FieldRecord record,
        IReadOnlyDictionary<string, byte[]>? mediaBytesByAttachmentId,
        out IReadOnlyList<ProvenanceMediaDigest> digests,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(record);

        var collected = new List<ProvenanceMediaDigest>();
        var seenAttachmentIds = new HashSet<string>(StringComparer.Ordinal);

        if (!CollectAttachments(
                record.Media,
                repeatFieldId: null,
                repeatRowId: null,
                mediaBytesByAttachmentId,
                collected,
                seenAttachmentIds,
                out error))
        {
            digests = [];
            return false;
        }

        foreach (var sectionKey in record.Repeats.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var rows = record.Repeats[sectionKey];
            if (rows is null)
            {
                continue;
            }

            for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            {
                var row = rows[rowIndex];
                if (row is null)
                {
                    continue;
                }

                var rowId = GetRepeatRowId(row) ?? rowIndex.ToString(CultureInfo.InvariantCulture);
                if (!CollectAttachments(
                        row.Media,
                        repeatFieldId: sectionKey,
                        repeatRowId: rowId,
                        mediaBytesByAttachmentId,
                        collected,
                        seenAttachmentIds,
                        out error))
                {
                    digests = [];
                    return false;
                }
            }
        }

        if (mediaBytesByAttachmentId is not null)
        {
            foreach (var pair in mediaBytesByAttachmentId.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (seenAttachmentIds.Contains(pair.Key))
                {
                    continue;
                }

                if (pair.Value is null)
                {
                    digests = [];
                    error = $"Media attachment '{pair.Key}' byte buffer is null.";
                    return false;
                }

                collected.Add(new ProvenanceMediaDigest
                {
                    AttachmentId = pair.Key,
                    Sha256 = ContentHash.Sha256Hex(pair.Value),
                });
            }
        }

        collected.Sort(CompareDigests);
        digests = collected;
        error = null;
        return true;
    }

    /// <summary>Builds the canonical UTF-8 payload byte encoding hashed into <see cref="CaptureProvenance.ContentSha256"/>.</summary>
    internal static byte[] BuildPayloadBytes(PayloadInput input)
    {
        var builder = new StringBuilder();
        builder.Append(SignedRecordProvenance.CurrentSchemaVersion).Append('\n');
        builder.Append("recordId=");
        AppendEscaped(builder, input.RecordId);
        builder.Append('\n');
        builder.Append("formId=");
        AppendEscaped(builder, input.FormId);
        builder.Append('\n');
        builder.Append("formVersion=");
        AppendEscaped(builder, input.FormVersion ?? string.Empty);
        builder.Append('\n');
        builder.Append("user=");
        AppendEscaped(builder, input.CapturingUserId);
        builder.Append('\n');
        builder.Append("device=");
        AppendEscaped(builder, input.DeviceId);
        builder.Append('\n');
        builder.Append("capturedAt=");
        builder.Append(input.CapturedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        builder.Append('\n');
        builder.Append("lat=");
        builder.Append(FormatDouble(input.Location?.Latitude));
        builder.Append('\n');
        builder.Append("lon=");
        builder.Append(FormatDouble(input.Location?.Longitude));
        builder.Append('\n');
        builder.Append("acc=");
        builder.Append(FormatDouble(input.Location?.AccuracyMeters));
        builder.Append('\n');
        builder.Append("auditTip=");
        AppendEscaped(builder, input.AuditChainTipHash);
        builder.Append('\n');
        builder.Append("auditSeq=");
        builder.Append(input.AuditSequence?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
        builder.Append('\n');
        builder.Append("fieldsSha256=");
        builder.Append(input.FieldValuesSha256);
        builder.Append('\n');
        builder.Append("mediaCount=");
        builder.Append(input.MediaDigests.Count.ToString(CultureInfo.InvariantCulture));

        for (var i = 0; i < input.MediaDigests.Count; i++)
        {
            var m = input.MediaDigests[i];
            builder.Append('\n');
            builder.Append("media[");
            builder.Append(i.ToString(CultureInfo.InvariantCulture));
            builder.Append("]=");
            AppendEscaped(builder, m.AttachmentId);
            builder.Append('|');
            AppendEscaped(builder, m.FieldId ?? string.Empty);
            builder.Append('|');
            AppendEscaped(builder, m.RepeatFieldId ?? string.Empty);
            builder.Append('|');
            AppendEscaped(builder, m.RepeatRowId ?? string.Empty);
            builder.Append('|');
            builder.Append(m.Sha256.ToLowerInvariant());
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    internal static bool MediaDigestsEqual(
        IReadOnlyList<ProvenanceMediaDigest> left,
        IReadOnlyList<ProvenanceMediaDigest> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (!string.Equals(a.AttachmentId, b.AttachmentId, StringComparison.Ordinal)
                || !string.Equals(a.FieldId, b.FieldId, StringComparison.Ordinal)
                || !string.Equals(a.RepeatFieldId, b.RepeatFieldId, StringComparison.Ordinal)
                || !string.Equals(a.RepeatRowId, b.RepeatRowId, StringComparison.Ordinal)
                || !string.Equals(a.Sha256, b.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool LocationsEqual(FieldGeoPoint? liveLocation, CaptureProvenance manifest)
    {
        return DoublesEqual(liveLocation?.Latitude, manifest.Latitude)
            && DoublesEqual(liveLocation?.Longitude, manifest.Longitude)
            && DoublesEqual(liveLocation?.AccuracyMeters, manifest.AccuracyMeters);
    }

    private static string? GetRepeatRowId(FieldRepeatInstance? row)
    {
        if (row is null)
        {
            return null;
        }

        return row.Values.TryGetValue(RepeatRowIdentity.RowIdValueKey, out var value)
            ? value as string
            : null;
    }

    private static bool CollectAttachments(
        IEnumerable<FieldMediaAttachment> attachments,
        string? repeatFieldId,
        string? repeatRowId,
        IReadOnlyDictionary<string, byte[]>? mediaBytesByAttachmentId,
        List<ProvenanceMediaDigest> collected,
        HashSet<string> seenAttachmentIds,
        out string? error)
    {
        foreach (var attachment in attachments)
        {
            if (attachment is null)
            {
                continue;
            }

            seenAttachmentIds.Add(attachment.AttachmentId);
            var declaredHash = string.IsNullOrWhiteSpace(attachment.Sha256)
                ? null
                : attachment.Sha256.Trim().ToLowerInvariant();

            string resolvedHash;
            if (mediaBytesByAttachmentId is not null
                && mediaBytesByAttachmentId.TryGetValue(attachment.AttachmentId, out var bytes))
            {
                if (bytes is null)
                {
                    error = $"Media attachment '{attachment.AttachmentId}' byte buffer is null.";
                    return false;
                }

                var computed = ContentHash.Sha256Hex(bytes);
                if (declaredHash is not null && !string.Equals(declaredHash, computed, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Media attachment '{attachment.AttachmentId}' bytes do not match declared SHA-256 digest.";
                    return false;
                }

                resolvedHash = computed;
            }
            else
            {
                resolvedHash = declaredHash ?? string.Empty;
            }

            collected.Add(new ProvenanceMediaDigest
            {
                AttachmentId = attachment.AttachmentId,
                FieldId = attachment.FieldId,
                RepeatFieldId = repeatFieldId,
                RepeatRowId = repeatRowId,
                Sha256 = resolvedHash,
            });
        }

        error = null;
        return true;
    }

    private static int CompareDigests(ProvenanceMediaDigest a, ProvenanceMediaDigest b)
    {
        var cmp = StringComparer.Ordinal.Compare(a.AttachmentId, b.AttachmentId);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = StringComparer.Ordinal.Compare(a.FieldId, b.FieldId);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = StringComparer.Ordinal.Compare(a.RepeatFieldId, b.RepeatFieldId);
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.RepeatRowId, b.RepeatRowId);
    }

    private static void AppendDictionary(StringBuilder builder, IDictionary<string, object?> values)
    {
        builder.Append("count=");
        builder.Append(values.Count.ToString(CultureInfo.InvariantCulture));
        builder.Append('\n');

        foreach (var key in values.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            builder.Append("k=");
            AppendEscaped(builder, key);
            builder.Append("|v=");
            AppendValue(builder, values[key]);
            builder.Append('\n');
        }
    }

    private static void AppendValue(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null:
                builder.Append("null");
                break;
            case bool b:
                builder.Append(b ? "bool:true" : "bool:false");
                break;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                builder.Append("int:");
                builder.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
            case float f:
                builder.Append("num:");
                builder.Append(f.ToString("R", CultureInfo.InvariantCulture));
                break;
            case double d:
                builder.Append("num:");
                builder.Append(d.ToString("R", CultureInfo.InvariantCulture));
                break;
            case decimal dec:
                builder.Append("dec:");
                builder.Append(dec.ToString(CultureInfo.InvariantCulture));
                break;
            case string s:
                builder.Append("str:");
                AppendEscaped(builder, s);
                break;
            case DateTimeOffset dto:
                builder.Append("dto:");
                builder.Append(dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateTime dt:
                builder.Append("dt:");
                builder.Append(dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                break;
            case FieldGeoPoint geo:
                builder.Append("geo:");
                builder.Append(geo.Latitude.ToString("R", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(geo.Longitude.ToString("R", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(FormatDouble(geo.AccuracyMeters));
                break;
            case FieldBarcodeValue barcode:
                builder.Append("barcode:");
                AppendEscaped(builder, barcode.Value);
                builder.Append('|');
                AppendEscaped(builder, barcode.Format ?? string.Empty);
                builder.Append('|');
                builder.Append(barcode.ScannedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                break;
            case FieldRecordLinkValue link:
                builder.Append("link:");
                AppendEscaped(builder, link.FormId ?? string.Empty);
                builder.Append('|');
                AppendEscaped(builder, link.SourceId ?? string.Empty);
                builder.Append('|');
                AppendEscaped(builder, link.RecordId);
                builder.Append('|');
                AppendEscaped(builder, link.Label ?? string.Empty);
                break;
            case FieldAddressValue addr:
                builder.Append("addr:");
                AppendEscaped(builder, addr.Formatted ?? string.Empty);
                builder.Append('|');
                AppendEscaped(builder, addr.Locality ?? string.Empty);
                builder.Append('|');
                AppendEscaped(builder, addr.Region ?? string.Empty);
                builder.Append('|');
                AppendEscaped(builder, addr.PostalCode ?? string.Empty);
                builder.Append('|');
                AppendEscaped(builder, addr.Country ?? string.Empty);
                break;
            case JsonElement jsonElement:
                builder.Append("json:");
                builder.Append(jsonElement.GetRawText());
                break;
            case IEnumerable enumerable:
                builder.Append("list:[");
                var first = true;
                foreach (var item in enumerable)
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    AppendValue(builder, item);
                }

                builder.Append(']');
                break;
            default:
                builder.Append("obj:");
                builder.Append(value.GetType().Name);
                builder.Append(':');
                AppendEscaped(builder, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                break;
        }
    }

    private static void AppendEscaped(StringBuilder builder, string value)
        => builder.Append(JsonSerializer.Serialize(value));

    private static string FormatDouble(double? value)
        => value?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty;

    private static bool DoublesEqual(double? left, double? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return BitConverter.DoubleToInt64Bits(left.Value) == BitConverter.DoubleToInt64Bits(right.Value);
    }
}
