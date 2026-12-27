// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Net;
using System.Text.Json;
using Honua.Field.Core.Records;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Sync;

public sealed partial class GeoServicesFeatureSync
{
    /// <summary>The outcome of a single per-edit result item from a GeoServices response.</summary>
    /// <param name="Success">Whether this edit was applied.</param>
    /// <param name="ObjectId">The server-assigned object id, when present.</param>
    /// <param name="Detail">The failure detail when not successful; otherwise the supplied default.</param>
    /// <param name="Code">The per-edit error code, when present.</param>
    private readonly record struct EditOutcome(bool Success, long? ObjectId, string? Detail, int? Code);

    /// <summary>Serializes a record to the GeoServices <c>adds</c> array JSON.</summary>
    /// <param name="record">Record to serialize.</param>
    /// <returns>A one-element JSON array string with geometry + attributes.</returns>
    public static string BuildAddsJson(FieldRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return BuildFeaturesJson(record, null);
    }

    private static IReadOnlyList<FeatureSyncResult> ParseBatchResults(string body, int expectedCount, HttpStatusCode status)
    {
        var httpError = (int)status is >= 200 and < 300 ? null : (int?)status;
        var unresolved = httpError is null
            ? FeatureSyncResult.Fail("The server returned no addResults entry that confirms the outcome for this record.")
            : FeatureSyncResult.Fail($"HTTP {httpError}: {body}", httpError);

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (httpError is null && TryReadServerError(root, out var message, out var code))
            {
                unresolved = FeatureSyncResult.Fail(message, code);
            }

            var results = new FeatureSyncResult[expectedCount];
            Array.Fill(results, unresolved);
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("addResults", out var addResults)
                || addResults.ValueKind != JsonValueKind.Array
                || addResults.GetArrayLength() > expectedCount)
            {
                return results;
            }

            // A partial batch can acknowledge individual edits even alongside a request error.
            for (var i = 0; i < addResults.GetArrayLength(); i++)
            {
                var item = addResults[i];
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("success", out var success))
                {
                    continue;
                }

                if (success.ValueKind == JsonValueKind.True)
                {
                    if (item.TryGetProperty("objectId", out var objectId) && objectId.ValueKind == JsonValueKind.Number
                        && objectId.TryGetInt64(out var id) && id > 0
                        && (!item.TryGetProperty("error", out var error) || error.ValueKind == JsonValueKind.Null))
                    {
                        results[i] = FeatureSyncResult.Ok(id);
                    }
                }
                else if (success.ValueKind == JsonValueKind.False)
                {
                    var outcome = ReadEditOutcome(item, unresolved.Error ?? "Edit was not applied.");
                    results[i] = FeatureSyncResult.Fail(outcome.Detail!, outcome.Code ?? unresolved.ErrorCode) with
                    {
                        // 3005 (CommitOutcomeUnknown) explicitly signals an ambiguous commit outcome,
                        // so it must never be treated as a definitive non-committed rejection.
                        DefinitiveEditRejection = outcome.Code != 3005
                            && (!item.TryGetProperty("objectId", out var rejectedId)
                                || rejectedId.ValueKind == JsonValueKind.Null
                                || (rejectedId.ValueKind == JsonValueKind.Number
                                    && rejectedId.TryGetInt64(out var id) && id <= 0))
                    };
                }
            }

            return results;
        }
        catch (JsonException ex)
        {
            return httpError.HasValue
                ? FailEach(expectedCount, unresolved.Error!, httpError)
                : FailEach(expectedCount, $"Invalid response: {ex.Message}");
        }
    }

    private static FeaturePage ParseQueryPage(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return new FeaturePage([], 0, false, new QueryError("Invalid response: expected a JSON object.", null));
        }

        if (TryReadServerError(root, out var msg, out var code))
        {
            return new FeaturePage([], 0, false, new QueryError(msg, code));
        }

        var objectIdField = root.TryGetProperty("objectIdFieldName", out var oidf)
            && oidf.ValueKind == JsonValueKind.String
                ? oidf.GetString()
                : null;

        var records = new List<PulledRecord>();
        var rawCount = 0;
        if (root.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array)
        {
            foreach (var feature in features.EnumerateArray())
            {
                rawCount++;
                if (DecodeFeature(feature, objectIdField) is { } pulled)
                {
                    records.Add(pulled);
                }
            }
        }

        var exceeded = root.TryGetProperty("exceededTransferLimit", out var etl)
            && etl.ValueKind == JsonValueKind.True;

        return new FeaturePage(records, rawCount, exceeded, null);
    }

    private static PulledRecord? DecodeFeature(JsonElement feature, string? objectIdField)
    {
        if (feature.ValueKind != JsonValueKind.Object
            || !feature.TryGetProperty("attributes", out var attributes)
            || attributes.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        long? objectId = null;

        foreach (var attribute in attributes.EnumerateObject())
        {
            var isObjectId = (objectIdField is not null && string.Equals(attribute.Name, objectIdField, StringComparison.OrdinalIgnoreCase))
                || string.Equals(attribute.Name, "objectid", StringComparison.OrdinalIgnoreCase);

            if (isObjectId && attribute.Value.ValueKind == JsonValueKind.Number && attribute.Value.TryGetInt64(out var oid))
            {
                objectId = oid;
                continue; // the object id is transport metadata, not a captured value
            }

            values[attribute.Name] = JsonValueConverter.ToClrValue(attribute.Value);
        }

        if (objectId is null)
        {
            return null; // cannot key the feature without an object id
        }

        FieldGeoPoint? location = null;
        if (feature.TryGetProperty("geometry", out var geometry) && geometry.ValueKind == JsonValueKind.Object
            && geometry.TryGetProperty("x", out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out var lon)
            && geometry.TryGetProperty("y", out var y) && y.ValueKind == JsonValueKind.Number && y.TryGetDouble(out var lat)
            && double.IsFinite(lon) && double.IsFinite(lat))
        {
            location = new FieldGeoPoint(lat, lon);
        }

        var record = new FieldRecord
        {
            RecordId = objectId.Value.ToString(CultureInfo.InvariantCulture),
            FormId = string.Empty,
            Location = location,
            Status = RecordStatus.Submitted,
        };

        foreach (var (key, value) in values)
        {
            record.Values[key] = value;
        }

        return new PulledRecord(objectId.Value, record);
    }

    /// <summary>
    /// Reads the top-level GeoServices <c>{"error":{message,code}}</c> envelope.
    /// This is the wire contract for a failed applyEdits/query/attachment call;
    /// keeping it in one place stops the four response parsers from drifting in
    /// how they decode (and default) the server error.
    /// </summary>
    /// <param name="root">The response root element.</param>
    /// <param name="message">The error message, defaulting to <c>"Server error"</c>.</param>
    /// <param name="code">The error code, when present.</param>
    /// <returns><see langword="true"/> when the response carries a server error.</returns>
    private static bool TryReadServerError(JsonElement root, out string message, out int? code)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
        {
            message = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var m)
                && m.ValueKind == JsonValueKind.String ? m.GetString()! : "Server error";
            code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var c)
                && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var cv) ? cv : null;
            return true;
        }

        message = "Server error";
        code = null;
        return false;
    }

    /// <summary>
    /// Reads a single GeoServices per-edit result item
    /// (<c>{success, objectId, error:{description,code}}</c>) from an
    /// add, update, or delete operation.
    /// </summary>
    /// <param name="item">The per-edit result element.</param>
    /// <param name="defaultDetail">
    /// The failure detail to use when the item omits an error description
    /// </param>
    /// <returns>The decoded outcome.</returns>
    private static EditOutcome ReadEditOutcome(JsonElement item, string defaultDetail)
    {
        var success = item.TryGetProperty("success", out var s) && s.GetBoolean();
        long? oid = item.TryGetProperty("objectId", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt64(out var v) ? v : null;
        if (success)
        {
            return new EditOutcome(true, oid, null, null);
        }

        var detail = defaultDetail;
        int? errCode = null;
        if (item.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object)
        {
            detail = e.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : detail;
            errCode = e.TryGetProperty("code", out var ec) && ec.ValueKind == JsonValueKind.Number && ec.TryGetInt32(out var ecv) ? ecv : null;
        }

        return new EditOutcome(false, oid, detail, errCode);
    }

    private static string BuildFeaturesJson(
        FieldRecord record, long? objectId, string objectIdField = DefaultObjectIdField, bool includeGlobalId = false)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            WriteFeature(writer, record, objectId, objectIdField, includeGlobalId);
            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string BuildFeaturesArrayJson(IReadOnlyList<FieldRecord> records)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var record in records)
            {
                WriteFeature(writer, record, objectId: null, DefaultObjectIdField, includeGlobalId: true);
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteFeature(
        Utf8JsonWriter writer, FieldRecord record, long? objectId, string objectIdField, bool includeGlobalId)
    {
        writer.WriteStartObject();

        if (record.Location is { } location)
        {
            if (!double.IsFinite(location.Longitude) || !double.IsFinite(location.Latitude))
            {
                throw new ArgumentException("The record location must be finite.");
            }

            writer.WriteStartObject("geometry");
            writer.WriteNumber("x", location.Longitude);
            writer.WriteNumber("y", location.Latitude);
            writer.WriteStartObject("spatialReference");
            writer.WriteNumber("wkid", 4326);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteStartObject("attributes");
        if (objectId is { } oid)
        {
            // Write the id under the layer's actual object-id field so an update
            // keys the right feature (a wrong/lowercased name would be treated as
            // an unknown attribute and the update would match nothing).
            writer.WriteNumber(objectIdField, oid);
        }

        if (includeGlobalId && !string.IsNullOrWhiteSpace(record.RecordId))
        {
            // Stable client GlobalID = the at-most-once idempotency key for this add.
            // Deterministic in RecordId, so every (re)attempt of the same record
            // sends the same value and a dedupe-aware server collapses the retry.
            writer.WriteString(DefaultGlobalIdField, GlobalIdFor(record.RecordId));
        }

        foreach (var (key, value) in GetWritableAttributes(record, objectIdField, includeGlobalId))
        {
            WriteAttribute(writer, key, value);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static IEnumerable<KeyValuePair<string, object>> GetWritableAttributes(
        FieldRecord record, string objectIdField, bool includeGlobalId)
    {
        foreach (var (key, value) in record.Values)
        {
            if (value is null or JsonElement { ValueKind: JsonValueKind.Null }
                || string.Equals(key, objectIdField, StringComparison.OrdinalIgnoreCase)
                || (includeGlobalId && string.Equals(key, DefaultGlobalIdField, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            yield return new(key, value switch
            {
                string or bool => value,
                sbyte or byte or short or ushort or int or uint or long => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                float or double or decimal => (object)Convert.ToDouble(value, CultureInfo.InvariantCulture),
                JsonElement { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } => value,
                _ => value.ToString() ?? string.Empty,
            });
        }
    }

    private static void WriteAttribute(Utf8JsonWriter writer, string key, object value)
    {
        switch (value)
        {
            case string s:
                writer.WriteString(key, s);
                break;
            case bool b:
                writer.WriteBoolean(key, b);
                break;
            case long integer:
                writer.WriteNumber(key, integer);
                break;
            case double number:
                writer.WriteNumber(key, number);
                break;
            case JsonElement { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } element:
                writer.WritePropertyName(key);
                element.WriteTo(writer);
                break;
            case JsonElement { ValueKind: JsonValueKind.Null }:
                break;
            default:
                writer.WriteString(key, value.ToString() ?? string.Empty);
                break;
        }
    }
}
