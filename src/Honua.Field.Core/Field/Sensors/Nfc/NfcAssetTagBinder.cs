// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using Honua.Field.Core.Assignments;
using Honua.Field.Core.Field.Forms;
using Honua.Mobile.Sdk.Sensors.Nfc;
using Honua.Sdk.Field.Forms;

namespace Honua.Field.Core.Field.Sensors.Nfc;

/// <summary>
/// Resolved asset identity, optional target form/assignment identifiers, and prefill values
/// extracted from a decoded <see cref="NfcTagPayload"/>.
/// </summary>
public sealed record NfcAssetResolution
{
    /// <summary>Resolved asset identifier (from structured payload, URI, plain text, or hardware UID).</summary>
    public required string AssetId { get; init; }

    /// <summary>Optional target form identifier encoded on the tag.</summary>
    public string? FormId { get; init; }

    /// <summary>Optional target assignment identifier encoded on the tag.</summary>
    public string? AssignmentId { get; init; }

    /// <summary>Key/value field prefill hints encoded on the tag.</summary>
    public IReadOnlyDictionary<string, string> PrefillValues { get; init; } = new Dictionary<string, string>();

    /// <summary>Hardware tag UID, when available.</summary>
    public string? TagId { get; init; }

    /// <summary>Underlying decoded NFC tag payload.</summary>
    public required NfcTagPayload Payload { get; init; }
}

/// <summary>Outcome of applying an <see cref="NfcAssetResolution"/> to a <see cref="FormSession"/>.</summary>
/// <param name="AppliedAny">Whether at least one form field was populated.</param>
/// <param name="AppliedFieldIds">Field IDs that received values from the NFC tag.</param>
/// <param name="SkippedFieldIds">Field IDs present in bindings or prefill data that were absent or failed type coercion.</param>
public sealed record NfcFormPrefillResult(
    bool AppliedAny,
    IReadOnlyList<string> AppliedFieldIds,
    IReadOnlyList<string> SkippedFieldIds);

/// <summary>
/// Resolves decoded NFC asset tags (plain text asset IDs, Honua/HTTPS URIs, key-value strings,
/// compact JSON payloads, or hardware UIDs) into structured <see cref="NfcAssetResolution"/>
/// objects, applies prefill bindings to a <see cref="FormSession"/>, and matches dispatched
/// <see cref="FieldAssignment"/> records.
/// </summary>
public static class NfcAssetTagBinder
{
    /// <summary>Maximum length permitted for resolved asset, form, or assignment identifiers.</summary>
    public const int MaxIdentifierLength = 256;

    /// <summary>Maximum number of prefill entries accepted from a single NFC tag.</summary>
    public const int MaxPrefillEntries = 32;

    /// <summary>Maximum character length for a single prefill value.</summary>
    public const int MaxPrefillValueLength = 512;

    private static readonly HashSet<string> AllowedUriSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "https",
        "http",
        "honua",
        "urn",
    };

    private static readonly string[] DefaultAssetFieldNames = ["assetId", "asset_id"];

    /// <summary>
    /// Resolves a decoded <see cref="NfcTagPayload"/> into an <see cref="NfcAssetResolution"/>.
    /// Rejects unsafe URI schemes, control characters, oversized identifiers, and malformed JSON.
    /// </summary>
    /// <param name="payload">Decoded NFC tag payload.</param>
    /// <param name="resolution">Resolved asset metadata when successful.</param>
    /// <param name="error">User-safe rejection message when resolution fails.</param>
    /// <returns><see langword="true"/> when an asset identity was resolved.</returns>
    public static bool TryResolve(
        NfcTagPayload payload,
        out NfcAssetResolution? resolution,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(payload);

        if (payload.Text is { } text && !string.IsNullOrWhiteSpace(text))
        {
            var trimmed = text.Trim();
            if (trimmed.StartsWith('{'))
            {
                return TryResolveJson(trimmed, payload, out resolution, out error);
            }

            if (TryResolveKeyValueText(trimmed, payload, out resolution, out error))
            {
                return true;
            }

            if (error is not null)
            {
                resolution = null;
                return false;
            }

            if (!IsSafeIdentifier(trimmed))
            {
                resolution = null;
                error = "NFC text tag contains invalid characters or exceeds the maximum asset ID length.";
                return false;
            }

            resolution = new NfcAssetResolution
            {
                AssetId = trimmed,
                TagId = payload.TagId,
                Payload = payload,
            };
            error = null;
            return true;
        }

        if (payload.Uri is { } uriText && !string.IsNullOrWhiteSpace(uriText))
        {
            return TryResolveUri(uriText.Trim(), payload, out resolution, out error);
        }

        if (payload.TagId is { } tagId && !string.IsNullOrWhiteSpace(tagId))
        {
            var trimmedId = tagId.Trim();
            if (!IsSafeIdentifier(trimmedId))
            {
                resolution = null;
                error = "NFC hardware UID contains invalid characters or exceeds the maximum length.";
                return false;
            }

            resolution = new NfcAssetResolution
            {
                AssetId = trimmedId,
                TagId = trimmedId,
                Payload = payload,
            };
            error = null;
            return true;
        }

        resolution = null;
        error = "NFC tag does not contain an asset ID, URI, or hardware UID.";
        return false;
    }

    /// <summary>
    /// Applies explicit <see cref="NfcFieldBinding"/> rules, structured prefill values, and
    /// conventional <c>assetId</c>/<c>asset_id</c> fallback into <paramref name="session"/>.
    /// Unknown fields and uncoercible values are skipped cleanly without mutating the session.
    /// </summary>
    /// <param name="resolution">Resolved NFC asset payload.</param>
    /// <param name="session">Target form capture session.</param>
    /// <param name="fieldBindings">Optional explicit field bindings.</param>
    /// <returns>Summary of applied and skipped field IDs.</returns>
    public static NfcFormPrefillResult ApplyToForm(
        NfcAssetResolution resolution,
        FormSession session,
        IReadOnlyList<NfcFieldBinding>? fieldBindings = null)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        ArgumentNullException.ThrowIfNull(session);

        var knownFields = session.Fields.ToDictionary(
            f => f.FieldId,
            f => f.Field,
            StringComparer.OrdinalIgnoreCase);

        var applied = new List<string>();
        var skipped = new List<string>();
        var appliedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (fieldBindings is not null)
        {
            foreach (var binding in fieldBindings)
            {
                if (binding is null)
                {
                    continue;
                }

                if (!knownFields.TryGetValue(binding.FieldId, out var field))
                {
                    skipped.Add(binding.FieldId);
                    continue;
                }

                if (binding.Apply(resolution.Payload, session))
                {
                    applied.Add(field.FieldId);
                    appliedSet.Add(field.FieldId);
                }
                else
                {
                    skipped.Add(field.FieldId);
                }
            }
        }

        foreach (var (key, rawValue) in resolution.PrefillValues)
        {
            if (!knownFields.TryGetValue(key, out var field))
            {
                skipped.Add(key);
                continue;
            }

            if (appliedSet.Contains(field.FieldId))
            {
                continue;
            }

            if (TryCoerceValue(rawValue, field.Type, out var coerced))
            {
                session.SetValue(field.FieldId, coerced);
                applied.Add(field.FieldId);
                appliedSet.Add(field.FieldId);
            }
            else
            {
                skipped.Add(field.FieldId);
            }
        }

        // Populate conventional assetId/asset_id field if not already filled by explicit bindings or prefill.
        foreach (var candidateName in DefaultAssetFieldNames)
        {
            if (knownFields.TryGetValue(candidateName, out var assetField)
                && !appliedSet.Contains(assetField.FieldId)
                && TryCoerceValue(resolution.AssetId, assetField.Type, out var coercedAsset))
            {
                session.SetValue(assetField.FieldId, coercedAsset);
                applied.Add(assetField.FieldId);
                appliedSet.Add(assetField.FieldId);
                break;
            }
        }

        return new NfcFormPrefillResult(applied.Count > 0, applied, skipped);
    }

    /// <summary>
    /// Looks up the best matching dispatched <see cref="FieldAssignment"/> for a resolved NFC tag:
    /// prefers exact <see cref="NfcAssetResolution.AssignmentId"/> match, then exact
    /// <see cref="FieldAssignment.AssignmentId"/> / <see cref="FieldAssignment.RecordId"/> match
    /// against <see cref="NfcAssetResolution.AssetId"/>, then exact token match in assignment title
    /// or instructions (preferring open assignments and matching <see cref="NfcAssetResolution.FormId"/>).
    /// </summary>
    /// <param name="resolution">Resolved NFC tag metadata.</param>
    /// <param name="assignments">Candidate assignments.</param>
    /// <returns>The matched assignment, or <see langword="null"/> when none matches.</returns>
    public static FieldAssignment? FindMatchingAssignment(
        NfcAssetResolution resolution,
        IEnumerable<FieldAssignment> assignments)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        ArgumentNullException.ThrowIfNull(assignments);

        var candidates = assignments.Where(a => a is not null).ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(resolution.AssignmentId))
        {
            var byAssignmentId = candidates.FirstOrDefault(a =>
                string.Equals(a.AssignmentId, resolution.AssignmentId, StringComparison.OrdinalIgnoreCase));
            if (byAssignmentId is not null)
            {
                return byAssignmentId;
            }
        }

        var ordered = candidates
            .OrderByDescending(a => a.IsOpen)
            .ThenByDescending(a => !string.IsNullOrWhiteSpace(resolution.FormId)
                && string.Equals(a.FormId, resolution.FormId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var exact = ordered.FirstOrDefault(a =>
            string.Equals(a.AssignmentId, resolution.AssetId, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(a.RecordId)
                && string.Equals(a.RecordId, resolution.AssetId, StringComparison.OrdinalIgnoreCase)));
        if (exact is not null)
        {
            return exact;
        }

        return ordered.FirstOrDefault(a =>
            ContainsIdentifierToken(a.Title, resolution.AssetId)
            || ContainsIdentifierToken(a.Instructions, resolution.AssetId));
    }

    private static bool TryResolveJson(
        string json,
        NfcTagPayload payload,
        out NfcAssetResolution? resolution,
        out string? error)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                resolution = null;
                error = "NFC JSON tag must encode a JSON object.";
                return false;
            }

            var root = doc.RootElement;
            var assetId = ReadStringProperty(root, "assetId", "asset_id", "id");
            var formId = ReadStringProperty(root, "formId", "form_id", "form");
            var assignmentId = ReadStringProperty(root, "assignmentId", "assignment_id", "assignment");

            if (string.IsNullOrWhiteSpace(assetId))
            {
                assetId = payload.TagId;
            }

            if (string.IsNullOrWhiteSpace(assetId) || !IsSafeIdentifier(assetId))
            {
                resolution = null;
                error = "NFC JSON tag is missing a valid assetId.";
                return false;
            }

            if (formId is not null && !IsSafeIdentifier(formId))
            {
                resolution = null;
                error = "NFC JSON tag contains an invalid formId.";
                return false;
            }

            if (assignmentId is not null && !IsSafeIdentifier(assignmentId))
            {
                resolution = null;
                error = "NFC JSON tag contains an invalid assignmentId.";
                return false;
            }

            var prefill = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (TryGetObjectProperty(root, out var prefillObj, "prefill", "fields"))
            {
                foreach (var prop in prefillObj.EnumerateObject())
                {
                    if (prefill.Count >= MaxPrefillEntries)
                    {
                        break;
                    }

                    if (!IsSafeIdentifier(prop.Name))
                    {
                        continue;
                    }

                    var valueText = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.Number => prop.Value.GetRawText(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        _ => null,
                    };

                    if (valueText is not null && IsSafePrefillValue(valueText))
                    {
                        prefill[prop.Name] = valueText.Trim();
                    }
                }
            }

            resolution = new NfcAssetResolution
            {
                AssetId = assetId.Trim(),
                FormId = formId?.Trim(),
                AssignmentId = assignmentId?.Trim(),
                PrefillValues = prefill,
                TagId = payload.TagId,
                Payload = payload,
            };
            error = null;
            return true;
        }
        catch (JsonException)
        {
            resolution = null;
            error = "NFC tag contains malformed JSON.";
            return false;
        }
    }

    private static bool TryResolveKeyValueText(
        string text,
        NfcTagPayload payload,
        out NfcAssetResolution? resolution,
        out string? error)
    {
        error = null;
        resolution = null;
        if (!text.Contains('='))
        {
            return false;
        }

        var parts = text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts)
        {
            var idx = part.IndexOf('=');
            if (idx <= 0 || idx == part.Length - 1)
            {
                return false;
            }

            var k = part[..idx].Trim();
            var v = part[(idx + 1)..].Trim();
            if (!IsSafeIdentifier(k))
            {
                error = "NFC key-value tag contains an invalid field name.";
                return false;
            }

            if (entries.Count < MaxPrefillEntries && IsSafePrefillValue(v))
            {
                entries[k] = v;
            }
        }

        var assetId = TakeFirst(entries, "assetId", "asset_id", "asset", "id");
        if (assetId is null)
        {
            return false;
        }

        var formId = TakeFirst(entries, "formId", "form_id", "form");
        var assignmentId = TakeFirst(entries, "assignmentId", "assignment_id", "assignment");

        if (!IsSafeIdentifier(assetId)
            || (formId is not null && !IsSafeIdentifier(formId))
            || (assignmentId is not null && !IsSafeIdentifier(assignmentId)))
        {
            error = "NFC key-value tag contains an invalid identifier.";
            return false;
        }

        resolution = new NfcAssetResolution
        {
            AssetId = assetId,
            FormId = formId,
            AssignmentId = assignmentId,
            PrefillValues = entries,
            TagId = payload.TagId,
            Payload = payload,
        };
        return true;
    }

    private static bool TryResolveUri(
        string uriText,
        NfcTagPayload payload,
        out NfcAssetResolution? resolution,
        out string? error)
    {
        if (!Uri.TryCreate(uriText, UriKind.Absolute, out var uri) || !AllowedUriSchemes.Contains(uri.Scheme))
        {
            resolution = null;
            error = "NFC URI tag uses an unsupported or invalid scheme.";
            return false;
        }

        if (string.Equals(uri.Scheme, "urn", StringComparison.OrdinalIgnoreCase))
        {
            var segments = uri.AbsolutePath.Split(':', StringSplitOptions.RemoveEmptyEntries);
            var urnAsset = segments.Length > 0 ? Uri.UnescapeDataString(segments[^1]).Trim() : null;
            if (string.IsNullOrWhiteSpace(urnAsset) || !IsSafeIdentifier(urnAsset))
            {
                resolution = null;
                error = "NFC URN tag does not contain a valid asset identifier.";
                return false;
            }

            resolution = new NfcAssetResolution
            {
                AssetId = urnAsset,
                TagId = payload.TagId,
                Payload = payload,
            };
            error = null;
            return true;
        }

        var query = ParseQuery(uri.Query);
        var assetId = TakeFirst(query, "assetId", "asset_id", "asset");
        var formId = TakeFirst(query, "formId", "form_id", "form");
        var assignmentId = TakeFirst(query, "assignmentId", "assignment_id", "assignment");

        if (string.IsNullOrWhiteSpace(assetId))
        {
            var pathSegments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (pathSegments.Length > 0)
            {
                assetId = Uri.UnescapeDataString(pathSegments[^1]).Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(assetId) || !IsSafeIdentifier(assetId))
        {
            resolution = null;
            error = "NFC URI tag does not contain a valid asset identifier.";
            return false;
        }

        if ((formId is not null && !IsSafeIdentifier(formId))
            || (assignmentId is not null && !IsSafeIdentifier(assignmentId)))
        {
            resolution = null;
            error = "NFC URI tag contains an invalid form or assignment identifier.";
            return false;
        }

        resolution = new NfcAssetResolution
        {
            AssetId = assetId,
            FormId = formId,
            AssignmentId = assignmentId,
            PrefillValues = query,
            TagId = payload.TagId,
            Payload = payload,
        };
        error = null;
        return true;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query))
        {
            return result;
        }

        var span = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in span.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (result.Count >= MaxPrefillEntries)
            {
                break;
            }

            var eq = pair.IndexOf('=');
            if (eq <= 0 || eq == pair.Length - 1)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..eq].Replace('+', ' ')).Trim();
            var value = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')).Trim();
            if (IsSafeIdentifier(key) && IsSafePrefillValue(value))
            {
                result[key] = value;
            }
        }

        return result;
    }

    private static string? TakeFirst(Dictionary<string, string> values, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (values.Remove(key, out var found) && !string.IsNullOrWhiteSpace(found))
            {
                return found.Trim();
            }
        }

        return null;
    }

    private static string? ReadStringProperty(JsonElement obj, params string[] names)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.String)
                {
                    var value = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        return value.Trim();
                    }
                }
            }
        }

        return null;
    }

    private static bool TryGetObjectProperty(JsonElement obj, out JsonElement found, params string[] names)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    found = prop.Value;
                    return true;
                }
            }
        }

        found = default;
        return false;
    }

    private static bool TryCoerceValue(string raw, FormFieldType type, out object? value)
    {
        switch (type)
        {
            case FormFieldType.Numeric:
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    && double.IsFinite(number))
                {
                    value = number;
                    return true;
                }

                value = null;
                return false;

            case FormFieldType.YesNo:
                if (bool.TryParse(raw, out var flag))
                {
                    value = flag;
                    return true;
                }

                value = null;
                return false;

            case FormFieldType.Text:
            case FormFieldType.Hyperlink:
            case FormFieldType.Barcode:
            case FormFieldType.RecordLink:
            case FormFieldType.SingleChoice:
                value = raw;
                return true;

            default:
                value = null;
                return false;
        }
    }

    private static bool ContainsIdentifierToken(string? text, string identifier)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(identifier))
        {
            return false;
        }

        var index = 0;
        while ((index = text.IndexOf(identifier, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var leftOk = index == 0 || !IsTokenChar(text[index - 1]);
            var end = index + identifier.Length;
            var rightOk = end == text.Length || !IsTokenChar(text[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            index = end;
        }

        return false;
    }

    private static bool IsTokenChar(char ch) => char.IsLetterOrDigit(ch) || ch is '-' or '_';

    private static bool IsSafeIdentifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxIdentifierLength)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafePrefillValue(string value)
    {
        if (value.Length > MaxPrefillValueLength)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (char.IsControl(ch) && ch is not ('\t' or '\n' or '\r'))
            {
                return false;
            }
        }

        return true;
    }
}
