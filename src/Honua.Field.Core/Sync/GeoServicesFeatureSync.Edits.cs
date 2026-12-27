// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Grpc.Core;
using Honua.Sdk.Field.Records;
using Honua.Sdk.GeoServices.FeatureServer.Exceptions;
using Honua.Sdk.GeoServices.FeatureServer.Models;
using Honua.Sdk.Grpc;
using NetTopologySuite.Geometries;
using GrpcEdits = Honua.Sdk.Grpc.Models;

namespace Honua.Field.Core.Sync;

public sealed partial class GeoServicesFeatureSync
{
    /// <summary>
    /// Substrings (case-insensitive) in a server error message that mean the feature
    /// being deleted no longer exists, so a delete of it is a successful no-op.
    /// </summary>
    private static readonly string[] AbsentFeaturePatterns =
        ["not found", "does not exist", "unknown object", "cannot find", "no feature"];

    /// <summary>Submits a record as an <c>add</c> edit to the target layer.</summary>
    /// <param name="record">The record to submit.</param>
    /// <param name="target">Target service/layer.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The sync result with the server-assigned object id on success.</returns>
    /// <remarks>
    /// Native gRPC uses a stable idempotency key for the exact edit and a stable
    /// client-generated GlobalID when the layer supports it. Field holds an
    /// ambiguous result for server verification without replaying the add. The
    /// GeoServices compatibility path uses the same stable GlobalID and retains
    /// its existing retry for a server-confirmed transient per-row rejection.
    /// </remarks>
    public Task<FeatureSyncResult> SubmitAsync(
        FieldRecord record,
        GeoServicesTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(target);
        return PostEditsAsync(
            async ct =>
            {
                var results = await TryGrpcAddsAsync(target, [record], rollbackOnFailure: true, ct)
                    .ConfigureAwait(false);
                if (results is not null)
                {
                    return results[0];
                }

                if (_nativeOnly)
                {
                    return NativeAddUnavailable();
                }

                string addsJson;
                try
                {
                    addsJson = BuildFeaturesJson(record, null, includeGlobalId: true);
                }
                catch (ArgumentException)
                {
                    return AddEncodingFailure();
                }

                return await AttemptAddAsync(target, addsJson, useGlobalIds: true, ct).ConfigureAwait(false);
            }, idempotent: false, cancellationToken);
    }

    /// <summary>
    /// Submits many records as a single <c>applyEdits</c> with a multi-feature
    /// <c>adds</c> array — one HTTP round-trip for the whole batch instead of one per
    /// record. This is the bulk field-submission path: pushing hundreds of queued
    /// captures one-at-a-time is a throughput and battery sink, whereas a single
    /// batched call lets the server apply them together.
    /// </summary>
    /// <param name="records">The records to add, in order.</param>
    /// <param name="target">Target service/layer.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// One result per input record, aligned by index (the server returns
    /// <c>addResults</c> in submitted order). A whole-request failure yields a failed
    /// result for every record.
    /// </returns>
    /// <remarks>
    /// Native gRPC keys the complete ordered batch. The Outbox holds each
    /// unacknowledged add for server verification after an ambiguous response.
    /// <c>rollbackOnFailure</c> is intentionally <em>not</em> set for the batch so one
    /// bad record does not reject the whole batch; each record's outcome is reported
    /// independently in its result.
    /// </remarks>
    public async Task<IReadOnlyList<FeatureSyncResult>> SubmitBatchAsync(
        IReadOnlyList<FieldRecord> records,
        GeoServicesTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(target);
        if (records.Count == 0)
        {
            return [];
        }

        try
        {
            var results = await TryGrpcAddsAsync(target, records, rollbackOnFailure: false, cancellationToken)
                .ConfigureAwait(false);
            if (results is not null)
            {
                return results;
            }

            if (_nativeOnly)
            {
                return Enumerable.Repeat(NativeAddUnavailable(), records.Count).ToArray();
            }

            string addsJson;
            try
            {
                addsJson = BuildFeaturesArrayJson(records);
            }
            catch (ArgumentException)
            {
                return Enumerable.Repeat(AddEncodingFailure(), records.Count).ToArray();
            }

            return await AttemptBatchAsync(target, addsJson, records.Count, useGlobalIds: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return FailEach(records.Count, ex.Message);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return FailEach(records.Count, ex.Message); // request timeout
        }
    }

    /// <summary>Updates an existing feature, identified by its object id.</summary>
    /// <param name="objectId">Server object id to update.</param>
    /// <param name="record">Record carrying the new attribute/geometry values.</param>
    /// <param name="target">Target service/layer.</param>
    /// <param name="objectIdField">
    /// The layer's object-id field name to write the id under. Defaults to
    /// <c>objectid</c> (this product's layer convention); pass the layer's actual
    /// <c>objectIdFieldName</c> (e.g. <c>OBJECTID</c>, <c>FID</c>) when it differs,
    /// so the update keys the correct feature instead of silently creating an
    /// unrecognized attribute and updating nothing.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result for the update.</returns>
    public Task<FeatureSyncResult> UpdateAsync(
        long objectId,
        FieldRecord record,
        GeoServicesTarget target,
        string objectIdField = DefaultObjectIdField,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(objectIdField);
        if (_nativeOnly)
        {
            return EditNativeAsync(target, objectId, record, cancellationToken);
        }

        string updateJson;
        try
        {
            updateJson = BuildFeaturesJson(record, objectId, objectIdField);
        }
        catch (ArgumentException)
        {
            return Task.FromResult(new FeatureSyncResult(
                false,
                null,
                "The upload could not be prepared. Check the record values and location.",
                Attempts: 0));
        }

        using var document = JsonDocument.Parse(updateJson);
        var feature = document.RootElement[0];
        var attributes = feature.GetProperty("attributes").EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
        var update = new FeatureServerFeature
        {
            Attributes = attributes,
            Geometry = feature.TryGetProperty("geometry", out var geometry) ? geometry.Clone() : null
        };
        var client = CreateFeatureServerClient(_http, target);
        return PostEditsAsync(
            ct => AttemptTypedEditAsync(async () =>
                (await client.UpdateFeaturesAsync(target.ServiceId, target.LayerId, [update], cancellationToken: ct)
                    .ConfigureAwait(false)).UpdateResults, "updateResults"),
            idempotent: true, cancellationToken);
    }

    /// <summary>Deletes a feature by its object id.</summary>
    /// <param name="objectId">Server object id to delete.</param>
    /// <param name="target">Target service/layer.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result for the delete.</returns>
    /// <remarks>
    /// Delete is idempotent: deleting a feature the server has already removed is
    /// the desired end state, not an error. A "feature not found"/"does not exist"
    /// rejection is therefore coerced to success so a retried delete, or a delete of
    /// a record another client already removed, does not surface a spurious failure
    /// (the delete→delete path the audit flagged). Combined with the non-retry of an
    /// ambiguous transport failure, a delete never duplicates work.
    /// </remarks>
    public async Task<FeatureSyncResult> DeleteAsync(
        long objectId,
        GeoServicesTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var result = _nativeOnly
            ? await EditNativeAsync(target, objectId, null, cancellationToken).ConfigureAwait(false)
            : await PostEditsAsync(
            ct => AttemptTypedEditAsync(async () =>
                (await CreateFeatureServerClient(_http, target).DeleteFeaturesAsync(target.ServiceId, target.LayerId, [objectId], cancellationToken: ct)
                    .ConfigureAwait(false)).DeleteResults, "deleteResults"),
            idempotent: true, cancellationToken)
            .ConfigureAwait(false);

        if (!result.Success && IsAlreadyAbsent(result))
        {
            // The feature is already gone: report the deletion as achieved.
            return FeatureSyncResult.Ok(objectId) with { Attempts = result.Attempts };
        }

        return result;
    }

    private async Task<IReadOnlyList<FeatureSyncResult>?> TryGrpcAddsAsync(
        GeoServicesTarget target,
        IReadOnlyList<FieldRecord> records,
        bool rollbackOnFailure,
        CancellationToken cancellationToken)
    {
        var address = GetNativeAddress(target);
        if (address is null)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        GrpcEdits.Feature[] adds;
        string key;
        try
        {
            adds = records.Select(record => BuildGrpcFeature(record, includeGlobalId: true)).ToArray();
            key = BuildGrpcAddKey(target, records, adds, rollbackOnFailure);
        }
        catch (ArgumentException)
        {
            return Enumerable.Repeat(AddEncodingFailure(), records.Count).ToArray();
        }

        // The native point payload carries coordinates in layer units without a
        // source CRS. Keep a mixed batch together on REST unless its target is
        // confirmed to accept the captured WGS84 coordinates directly.
        if (adds.Any(add => add.NtsGeometry is not null)
            && !await HasWgs84LayerAsync(target, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var grpc = GetNativeClient(address);
        var request = new GrpcEdits.ApplyEditsRequest
        {
            ServiceId = target.ServiceId,
            LayerId = target.LayerId,
            Adds = adds,
            UseGlobalIds = true,
            RollbackOnFailure = rollbackOnFailure,
            IdempotencyKey = key,
        };

        try
        {
            var response = await grpc.ApplyEditsAsync(request, cancellationToken).ConfigureAwait(false);
            return ReadGrpcAddResults(response, adds);
        }
        catch (HonuaGrpcException ex) when (ex.InnerException is RpcException
            { StatusCode: StatusCode.FailedPrecondition, Status.Detail: "The layer does not declare a global-ID field." })
        {
            // The server validates this layer schema before any edits. Keep the
            // batch on gRPC and deduplicate it using the receipt key instead.
            cancellationToken.ThrowIfCancellationRequested();
            var unkeyedAdds = adds.Select(add => new GrpcEdits.Feature
            {
                Attributes = add.Attributes,
                NtsGeometry = add.NtsGeometry,
            }).ToArray();
            try
            {
                var response = await grpc.ApplyEditsAsync(request with
                {
                    Adds = unkeyedAdds,
                    UseGlobalIds = false,
                    IdempotencyKey = key + "-no-global-id",
                }, cancellationToken).ConfigureAwait(false);
                return ReadGrpcAddResults(response, unkeyedAdds);
            }
            catch (HonuaGrpcException retryError)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return FailEach(records.Count, retryError.Message);
            }
        }
        catch (HonuaGrpcException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A native unsupported-method response proves dispatch never reached ApplyEdits.
            // HTTP failures can also map to Unimplemented and do not prove this.
            if (ex.InnerException is RpcException rpc && IsUnsupportedGrpcMethod(rpc))
            {
                return null;
            }

            return FailEach(records.Count, ex.Message);
        }
    }

    private static bool IsUnsupportedGrpcMethod(RpcException rpc) =>
        rpc.StatusCode == StatusCode.Unimplemented
        && (rpc.Status.Detail is "Method is unimplemented." or "Service is unimplemented.");

    private async Task<bool> HasWgs84LayerAsync(GeoServicesTarget target, CancellationToken cancellationToken)
    {
        try
        {
            if (_nativeOnly)
            {
                var nativeLayer = await DescribeNativeLayerAsync(target, cancellationToken).ConfigureAwait(false);
                return IsNativeWgs84(nativeLayer.SpatialReference);
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_http.Timeout);
            var client = CreateFeatureServerClient(_http, target);
            var layer = await client.GetLayerInfoAsync(target.ServiceId, target.LayerId, deadline.Token)
                .ConfigureAwait(false);
            var declared = layer.SpatialReference;
            var extent = layer.Extent?.SpatialReference;
            return layer.Id == target.LayerId
                && IsWgs84(declared ?? extent)
                && (extent is null || IsWgs84(extent));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException
            && ex is Honua.Sdk.Abstractions.HonuaException or HttpRequestException or JsonException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    private static bool IsWgs84(FeatureServerSpatialReference? reference) =>
        reference is { Wkid: 4326, LatestWkid: 0 or 4326 } or { Wkid: 0, LatestWkid: 4326 };

    private static GrpcEdits.Feature BuildGrpcFeature(FieldRecord record, bool includeGlobalId)
    {
        var attributes = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in GetWritableAttributes(record, DefaultObjectIdField, includeGlobalId))
        {
            attributes.Add(key, value switch
            {
                JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt64(out var integer) => integer,
                JsonElement { ValueKind: JsonValueKind.Number } element => (object)element.GetDouble(),
                // A persisted whole-valued double can rehydrate as a JSON integer.
                double number when number == Math.Truncate(number)
                    && long.TryParse(number.ToString("R", CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer) => integer,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                JsonElement { ValueKind: JsonValueKind.False } => false,
                _ => value,
            });
        }

        Point? point = null;
        if (record.Location is { } location)
        {
            if (!double.IsFinite(location.Longitude) || !double.IsFinite(location.Latitude))
            {
                throw new ArgumentException("The record location must be finite.");
            }

            point = new Point(location.Longitude, location.Latitude) { SRID = 4326 };
        }

        return new GrpcEdits.Feature
        {
            GlobalId = !includeGlobalId || string.IsNullOrWhiteSpace(record.RecordId) ? string.Empty : Guid.Parse(GlobalIdFor(record)).ToString("D"),
            Attributes = attributes,
            NtsGeometry = point,
        };
    }

    private static string BuildGrpcAddKey(
        GeoServicesTarget target, IReadOnlyList<FieldRecord> records,
        IReadOnlyList<GrpcEdits.Feature> adds, bool rollbackOnFailure)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(target.ServiceId);
            writer.WriteNumberValue(target.LayerId);
            writer.WriteBooleanValue(rollbackOnFailure);
            for (var index = 0; index < adds.Count; index++)
            {
                var add = adds[index];
                writer.WriteStartArray();
                writer.WriteStringValue(records[index].RecordId);
                writer.WriteStringValue(add.GlobalId);
                if (add.NtsGeometry is Point point)
                {
                    writer.WriteNumberValue(point.X);
                    writer.WriteNumberValue(point.Y);
                }
                writer.WriteStartArray();
                foreach (var (key, value) in add.Attributes)
                {
                    writer.WriteStartObject();
                    writer.WriteBoolean("double", value is double);
                    writer.WriteString("name", key);
                    WriteAttribute(writer, "value", value!);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
        }

        return "field-add-v1-" + Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    private static IReadOnlyList<FeatureSyncResult> ReadGrpcAddResults(
        GrpcEdits.ApplyEditsResponse response, IReadOnlyList<GrpcEdits.Feature> adds)
    {
        var unresolved = FeatureSyncResult.Fail(
            response.Error?.Message ?? "The server returned no add result that confirms the outcome for this record.",
            response.Error?.Code);
        var results = new FeatureSyncResult[adds.Count];
        Array.Fill(results, unresolved);
        if (response.Error is not null || response.AddResults.Count > adds.Count
            || response.UpdateResults.Count != 0 || response.DeleteResults.Count != 0)
        {
            return results;
        }

        var repeatedObjectIds = response.AddResults.Where(edit => edit.ObjectId > 0)
            .GroupBy(edit => edit.ObjectId).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        for (var index = 0; index < response.AddResults.Count; index++)
        {
            var edit = response.AddResults[index];
            var matchesGlobalId = adds[index].GlobalId.Length == 0
                || (Guid.TryParse(edit.GlobalId, out var returnedId) && returnedId == Guid.Parse(adds[index].GlobalId));
            if (edit.Success && edit.ObjectId > 0 && edit.Error is null
                && matchesGlobalId && !repeatedObjectIds.Contains(edit.ObjectId))
            {
                results[index] = FeatureSyncResult.Ok(edit.ObjectId);
            }
            else if (!edit.Success && edit.ObjectId <= 0 && edit.Error is { } error
                && (string.IsNullOrEmpty(edit.GlobalId) || matchesGlobalId))
            {
                results[index] = FeatureSyncResult.Fail(error.Message, error.Code) with
                {
                    DefinitiveEditRejection = error.Code != 3005
                };
            }
        }

        return results;
    }

    private static FeatureSyncResult AddEncodingFailure() =>
        new(false, null, "The upload could not be prepared. Check the record values and location.", Attempts: 0)
        {
            AddNotDispatched = true
        };

    private async Task<IReadOnlyList<FeatureSyncResult>> AttemptBatchAsync(
        GeoServicesTarget target,
        string addsJson,
        int count,
        bool useGlobalIds,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>
        {
            ["f"] = "json",
            ["adds"] = addsJson,
            // Report each record's outcome independently.
            ["rollbackOnFailure"] = "false",
        };

        if (useGlobalIds)
        {
            fields["useGlobalIds"] = "true";
        }

        using var content = new FormUrlEncodedContent(fields);
        using var response = await _http.PostAsync(target.ApplyEditsUrl, content, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (useGlobalIds && IsUnsupportedGlobalIdResponse(response.StatusCode, body))
        {
            return await AttemptBatchAsync(target, addsJson, count, useGlobalIds: false, cancellationToken)
                .ConfigureAwait(false);
        }

        return ParseBatchResults(body, count, response.StatusCode);
    }

    private static IReadOnlyList<FeatureSyncResult> FailEach(int count, string error, int? code = null)
    {
        var results = new FeatureSyncResult[count];
        Array.Fill(results, FeatureSyncResult.Fail(error, code));
        return results;
    }

    /// <summary>
    /// Whether a failed result indicates the target feature is already absent — the
    /// signal a delete should treat as an idempotent no-op rather than a failure.
    /// </summary>
    private static bool IsAlreadyAbsent(FeatureSyncResult result)
    {
        if (result.ErrorCode == 1011)
        {
            return true;
        }

        var message = result.Error ?? string.Empty;
        return AbsentFeaturePatterns.Any(p => message.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<FeatureSyncResult> AttemptTypedEditAsync(
        Func<Task<IReadOnlyList<FeatureServerEditResult>>> send, string resultKey)
    {
        try
        {
            var results = await send().ConfigureAwait(false);
            if (results is not { Count: 1 })
            {
                return FeatureSyncResult.Fail($"Unexpected response: expected one {resultKey} entry.");
            }

            if (results[0] is not { } result)
            {
                return FeatureSyncResult.Fail($"Unexpected response: missing {resultKey} entry.");
            }

            return result.Success
                ? new FeatureSyncResult(true, result.ObjectId, null)
                : new FeatureSyncResult(false, result.ObjectId,
                    result.Error?.Description ?? result.Error?.Message ?? "Edit was not applied.", result.Error?.Code);
        }
        catch (HonuaFeatureServerException ex)
        {
            var status = (int)ex.StatusCode;
            return status >= 400
                ? new FeatureSyncResult(false, null, $"HTTP {status}: {ex.ResponseBody ?? ex.Message}", status)
                : new FeatureSyncResult(false, null, ex.Message, ex.GeoServicesErrorCode);
        }
        catch (JsonException ex)
        {
            return FeatureSyncResult.Fail($"Invalid response: {ex.Message}");
        }
    }

    private async Task<FeatureSyncResult> PostEditsAsync(
        Func<CancellationToken, Task<FeatureSyncResult>> send,
        bool idempotent,
        CancellationToken cancellationToken)
    {
        FeatureSyncResult result = new(false, null, "No attempt was made.");

        for (var attempt = 1; attempt <= Math.Max(1, _retry.MaxAttempts); attempt++)
        {
            var isLast = attempt >= _retry.MaxAttempts;
            try
            {
                result = await send(cancellationToken).ConfigureAwait(false);
                if (result.AddNotDispatched)
                {
                    return result with { Attempts = attempt - 1 };
                }

                result = result with { Attempts = attempt };

                if (result.Success || isLast || (!idempotent && !result.DefinitiveEditRejection)
                    || !IsRetryable(result, idempotent))
                {
                    return result;
                }
            }
            catch (HttpRequestException ex)
            {
                result = new FeatureSyncResult(false, null, ex.Message, Attempts: attempt);
                // A transport failure left no server response, so a non-idempotent
                // add is ambiguous (it may have committed) — never auto-retry it.
                if (!idempotent || isLast)
                {
                    return result;
                }
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                result = new FeatureSyncResult(false, null, ex.Message, Attempts: attempt); // request timeout
                if (!idempotent || isLast)
                {
                    return result;
                }
            }

            await Task.Delay(BackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<FeatureSyncResult> AttemptAddAsync(
        GeoServicesTarget target,
        string addsJson,
        bool useGlobalIds,
        CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>
        {
            ["f"] = "json",
            ["adds"] = addsJson,
            ["rollbackOnFailure"] = "true",
        };

        if (useGlobalIds)
        {
            // The edit carries a stable client GlobalID; tell a dedupe-aware server
            // to key on it so a re-sent add is a no-op rather than a duplicate.
            fields["useGlobalIds"] = "true";
        }

        using var content = new FormUrlEncodedContent(fields);

        using var response = await _http.PostAsync(target.ApplyEditsUrl, content, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (useGlobalIds && IsUnsupportedGlobalIdResponse(response.StatusCode, body))
        {
            // The server rejected the edit mode before applying any writes. Keep the
            // same attributes and let the layer allocate its own object ID.
            return await AttemptAddAsync(target, addsJson, useGlobalIds: false, cancellationToken)
                .ConfigureAwait(false);
        }

        return ParseBatchResults(body, 1, response.StatusCode)[0];
    }

    private static bool IsUnsupportedGlobalIdResponse(HttpStatusCode statusCode, string body)
    {
        if (statusCode is not (HttpStatusCode.OK or HttpStatusCode.BadRequest))
        {
            return false;
        }

        static bool IsUnsupportedDetail(string? value) =>
            string.Equals(value, "useGlobalIds is not supported", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "useGlobalIds is not supported for this layer", StringComparison.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || document.RootElement.TryGetProperty("addResults", out _)
                || document.RootElement.TryGetProperty("updateResults", out _)
                || document.RootElement.TryGetProperty("deleteResults", out _)
                || !document.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object
                || !error.TryGetProperty("code", out var code)
                || code.ValueKind != JsonValueKind.Number
                || !code.TryGetInt32(out var status)
                || status != 400)
            {
                return false;
            }

            return (error.TryGetProperty("message", out var message)
                    && message.ValueKind == JsonValueKind.String
                    && IsUnsupportedDetail(message.GetString()))
                || (error.TryGetProperty("details", out var details)
                    && details.ValueKind == JsonValueKind.Array
                    && details.EnumerateArray().Any(detail => detail.ValueKind == JsonValueKind.String
                        && IsUnsupportedDetail(detail.GetString())));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
