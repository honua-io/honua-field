// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer;
using Honua.Sdk.GeoServices.FeatureServer.Models;
using Honua.Sdk.Offline;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Field.Core.Sync;

/// <summary>Uses the versioned SDK's worker-scoped replica and feature clients.</summary>
public sealed class SdkReplicaSiteTransport(Func<Func<DateTimeOffset, CancellationToken, Task>?, HttpClient> openHttp, GeoServicesTarget target) : IReplicaSiteTransport
{
    private const long MaxReceiptResponseBytes = 64L * 1024;
    private const long MinUnixTimeMilliseconds = -62135596800000L;
    private const long MaxUnixTimeMilliseconds = 253402300799999L;

    public async Task<ReplicaSiteSnapshot> DownloadSiteAsync(long objectId, ReplicaSiteEdit? previous, CancellationToken ct)
    {
        using var http = openHttp(null);
        var replicas = new ReplicaSyncClient(http);
        if (previous is { ObjectIdField: not null })
            return await RefreshAsync(http, replicas, previous, ct).ConfigureAwait(false);

        var features = new HonuaFeatureServerClient(http,
            new HonuaFeatureServerClientOptions { RootAddress = new Uri(target.BaseUrl, UriKind.Absolute) });
        var layer = await features.GetLayerInfoAsync(target.ServiceId, target.LayerId, ct).ConfigureAwait(false);
        var idField = layer.ObjectIdField;
        if (string.IsNullOrWhiteSpace(idField))
            throw new InvalidOperationException("This layer does not declare an object ID field.");
        var snapshot = await replicas.CreateFeatureReplicaAsync(new ReplicaFeatureRequest
        {
            ServiceId = target.ServiceId, ReplicaName = $"field-site-{Guid.NewGuid():N}",
            LayerId = target.LayerId, ObjectId = objectId, ObjectIdField = idField,
        }, ct).ConfigureAwait(false);
        try
        {
            if (snapshot.ExceededTransferLimit || snapshot.FeatureJson is null)
                throw new InvalidOperationException("The replica must include the complete selected site.");
            return new(snapshot.ReplicaId, snapshot.ServerGen, ReadSiteName(snapshot.FeatureJson, idField, objectId), idField);
        }
        catch (InvalidOperationException)
        {
            await replicas.UnRegisterReplicaAsync(target.ServiceId, snapshot.ReplicaId, ct).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<ReplicaSiteSnapshot> RefreshAsync(HttpClient http, ReplicaSyncClient replicas, ReplicaSiteEdit edit, CancellationToken ct)
    {
        var isHeld = edit.State == ReplicaSiteState.Held;
        var name = isHeld ? null : edit.SiteName;
        var sawObjectChange = false;
        var generation = edit.Generation;
        while (true)
        {
            var page = await replicas.SynchronizeReplicaAsync(target.ServiceId, edit.ReplicaId,
                generation, "download", ct).ConfigureAwait(false);
            if (page.ServerGen < generation || (page.ExceededTransferLimit && page.ServerGen == generation))
                throw new InvalidOperationException("The server returned an invalid replica download generation.");
            foreach (var layer in page.LayerChanges.Where(l => l.LayerId == target.LayerId))
            {
                if (layer.DeleteIds?.Contains(edit.ObjectId) == true)
                {
                    name = null;
                    sawObjectChange = true;
                }
                foreach (var added in layer.AddFeaturesJson ?? [])
                {
                    name = ReadSiteName(added, edit.ObjectIdField!, edit.ObjectId);
                    sawObjectChange = true;
                }
                foreach (var updated in layer.UpdateFeaturesJson ?? [])
                {
                    name = ReadSiteName(updated, edit.ObjectIdField!, edit.ObjectId, name);
                    sawObjectChange = true;
                }
            }
            generation = page.ServerGen;
            if (!page.ExceededTransferLimit)
            {
                if (isHeld && !sawObjectChange)
                    name = await QueryAuthoritativeSiteNameAsync(http, edit.ObjectId, edit.ObjectIdField!, ct).ConfigureAwait(false);
                return new(edit.ReplicaId, generation, name, edit.ObjectIdField!);
            }
        }
    }

    private async Task<string?> QueryAuthoritativeSiteNameAsync(
        HttpClient http, long objectId, string idField, CancellationToken ct)
    {
        var serviceSegment = HonuaPathSegment.Escape(target.ServiceId, nameof(target.ServiceId));
        var outFields = Uri.EscapeDataString($"{idField},site_name");
        var url = $"rest/services/{serviceSegment}/FeatureServer/{target.LayerId}/query?objectIds={objectId}&outFields={outFields}&returnGeometry=false&f=json";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new ReplicaSyncException($"Authoritative site lookup failed with status {(int)response.StatusCode}.", response.StatusCode, null);

        using var document = await ReadBoundedJsonAsync(response, MaxReceiptResponseBytes, ct).ConfigureAwait(false);
        var root = document.RootElement;
        ThrowIfGeoServicesError(root, response.StatusCode, "Authoritative site lookup");
        if (!root.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
            throw new ReplicaSyncException("Authoritative site lookup did not return a features array.");

        var count = features.GetArrayLength();
        if (count == 0)
            return null;
        if (count > 1)
            throw new ReplicaSyncException("Authoritative site lookup returned multiple features for one object ID.");

        return ReadSiteName(features[0].GetRawText(), idField, objectId);
    }

    private static string ReadSiteName(string json, string idField, long objectId, string? previousName = null)
    {
        using var document = JsonDocument.Parse(json);
        var attributes = document.RootElement.GetProperty("attributes");
        JsonElement id = default, siteName = default;
        foreach (var field in attributes.EnumerateObject())
        {
            if (field.Name.Equals(idField, StringComparison.OrdinalIgnoreCase))
            {
                if (id.ValueKind != JsonValueKind.Undefined)
                    throw new InvalidOperationException("The replica returned duplicate object IDs.");
                id = field.Value;
            }
            else if (field.Name.Equals("site_name", StringComparison.OrdinalIgnoreCase))
            {
                if (siteName.ValueKind != JsonValueKind.Undefined)
                    throw new InvalidOperationException("The replica returned duplicate site names.");
                siteName = field.Value;
            }
        }
        if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var actualId) || actualId != objectId)
            throw new InvalidOperationException("The replica returned an unexpected object ID.");
        return siteName.ValueKind switch
        {
            JsonValueKind.String or JsonValueKind.Null => siteName.GetString() ?? string.Empty,
            JsonValueKind.Undefined when previousName is not null => previousName,
            _ => throw new InvalidOperationException("The replica must include a text site_name field."),
        };
    }

    public async Task<string?> UploadSiteAsync(ReplicaSiteEdit edit, Func<DateTimeOffset, CancellationToken, Task> beforePost, CancellationToken ct)
    {
        using var http = openHttp(beforePost);
        try
        {
            var result = await new ReplicaSyncClient(http).UploadUpdateAsync(new ReplicaUpdateRequest
            {
                ServiceId = target.ServiceId,
                LayerId = target.LayerId,
                ReplicaId = edit.ReplicaId,
                BaseGeneration = edit.Generation,
                ObjectIdField = edit.ObjectIdField ?? "objectid",
                UploadId = edit.UploadId!,
                Feature = new FeatureEditFeature
                {
                    ObjectId = edit.ObjectId,
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["site_name"] = JsonSerializer.SerializeToElement(edit.SiteName!, ReplicaSiteJson.Default.String),
                    },
                },
            }, ct).ConfigureAwait(false);
            return result.ConflictId;
        }
        catch (ReplicaSyncException ex) when (ex.IsBaselineMismatch)
        {
            throw new ReplicaSiteBaselineChangedException(ex);
        }
        catch (ReplicaSyncException ex) when (ex.StatusCode == HttpStatusCode.RequestEntityTooLarge
            || (ex.StatusCode is null or HttpStatusCode.OK && ex.ServerErrorCode == 413))
        {
            throw new ReplicaSiteRejectedException("The site name exceeds the server's upload limit. Shorten it and save again.", ex);
        }
    }

    // Mirrors ReplicaSyncClient.GetConflictReceiptAsync until the published SDK train carries that method.
    public async Task<ReplicaSiteConflictReceipt> GetConflictReceiptAsync(ReplicaSiteEdit edit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ArgumentException.ThrowIfNullOrWhiteSpace(edit.ReplicaId);
        ArgumentException.ThrowIfNullOrWhiteSpace(edit.ConflictId);

        using var http = openHttp(null);
        var serviceSegment = HonuaPathSegment.Escape(target.ServiceId, nameof(target.ServiceId));
        var replicaSegment = HonuaPathSegment.Escape(edit.ReplicaId, nameof(edit.ReplicaId));
        var conflictSegment = HonuaPathSegment.Escape(edit.ConflictId, nameof(edit.ConflictId));
        var url = $"rest/services/{serviceSegment}/FeatureServer/replicas/{replicaSegment}/conflicts/{conflictSegment}?f=json";

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Relative));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ReplicaSyncException(
                $"Conflict receipt lookup failed with status {(int)response.StatusCode}.",
                response.StatusCode,
                serverErrorCode: null);
        }

        using var document = await ReadBoundedJsonAsync(response, MaxReceiptResponseBytes, ct).ConfigureAwait(false);
        return ParseConflictReceipt(document.RootElement, response.StatusCode, edit);
    }

    private static async Task<JsonDocument> ReadBoundedJsonAsync(
        HttpResponseMessage response, long maxBytes, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            throw new ReplicaSyncException($"Response declared {declared} bytes, exceeding the {maxBytes}-byte limit.", response.StatusCode, null);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new ReplicaSyncException($"Response exceeded the {maxBytes}-byte limit.", response.StatusCode, null);
            buffer.Write(chunk, 0, read);
        }

        try
        {
            return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        }
        catch (JsonException ex)
        {
            throw new ReplicaSyncException("Replica server returned malformed JSON.", ex);
        }
    }

    private static void ThrowIfGeoServicesError(JsonElement root, HttpStatusCode statusCode, string operation)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var code = error.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number && codeEl.TryGetInt32(out var parsedCode)
            ? parsedCode : (int?)null;
        var message = error.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String
            ? msgEl.GetString() : "Unknown server error";
        throw new ReplicaSyncException($"{operation} error: {message}", statusCode, code);
    }

    private ReplicaSiteConflictReceipt ParseConflictReceipt(JsonElement root, HttpStatusCode statusCode, ReplicaSiteEdit edit)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new ReplicaSyncException("Replica conflict receipt payload was not a JSON object.");

        ThrowIfGeoServicesError(root, statusCode, "Replica conflict receipt");

        var names = new HashSet<string>(StringComparer.Ordinal);
        if (!root.EnumerateObject().All(p => names.Add(p.Name)) ||
            !root.TryGetProperty("conflictId", out var cid) || cid.ValueKind != JsonValueKind.String || !cid.ValueEquals(edit.ConflictId!) ||
            !root.TryGetProperty("replicaID", out var rid) || rid.ValueKind != JsonValueKind.String || !rid.ValueEquals(edit.ReplicaId) ||
            !root.TryGetProperty("layerId", out var lid) || lid.ValueKind != JsonValueKind.Number || !lid.TryGetInt32(out var layerId) || layerId != target.LayerId ||
            !root.TryGetProperty("objectId", out var oid) || oid.ValueKind != JsonValueKind.Number || !oid.TryGetInt64(out var objectId) || objectId != edit.ObjectId)
        {
            throw new ReplicaSyncException("Replica conflict receipt did not match the requested held conflict.");
        }

        if (!root.TryGetProperty("status", out var statusEl) || statusEl.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("resolved", out var resolvedEl) || resolvedEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ReplicaSyncException("Replica conflict receipt did not report a valid resolution status.");
        }

        var status = statusEl.GetString() switch
        {
            "pending" => ReplicaSiteConflictStatus.Pending,
            "resolved" => ReplicaSiteConflictStatus.Resolved,
            "deferred" => ReplicaSiteConflictStatus.Deferred,
            _ => throw new ReplicaSyncException("Replica conflict receipt reported an unrecognized status."),
        };

        if (resolvedEl.GetBoolean() != (status == ReplicaSiteConflictStatus.Resolved))
            throw new ReplicaSyncException("Replica conflict receipt status and resolved flag disagreed.");

        ValidateRequiredEpochMs(root, "detectedAt");
        ValidateOptionalResolvedEpochMs(root, status);

        long? resolvedGen = null;
        if (root.TryGetProperty("resolvedServerGeneration", out var genEl) && genEl.ValueKind != JsonValueKind.Null)
        {
            if (status != ReplicaSiteConflictStatus.Resolved || genEl.ValueKind != JsonValueKind.Number || !genEl.TryGetInt64(out var parsedGen) || parsedGen < 0)
                throw new ReplicaSyncException("Replica conflict receipt reported an invalid resolvedServerGeneration.");
            resolvedGen = parsedGen;
        }

        return new(edit.ConflictId!, edit.ReplicaId, objectId, status, resolvedGen);
    }

    private static void ValidateRequiredEpochMs(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var el) || el.ValueKind != JsonValueKind.Number ||
            !el.TryGetInt64(out var ms) || ms < MinUnixTimeMilliseconds || ms > MaxUnixTimeMilliseconds)
        {
            throw new ReplicaSyncException($"Replica conflict receipt did not include a valid '{propertyName}' timestamp.");
        }
    }

    private static void ValidateOptionalResolvedEpochMs(JsonElement root, ReplicaSiteConflictStatus status)
    {
        if (!root.TryGetProperty("resolvedAt", out var el) || el.ValueKind == JsonValueKind.Null)
            return;

        if (status != ReplicaSiteConflictStatus.Resolved)
            throw new ReplicaSyncException("An unresolved conflict receipt must not report a resolvedAt timestamp.");

        ValidateRequiredEpochMs(root, "resolvedAt");
    }
}
