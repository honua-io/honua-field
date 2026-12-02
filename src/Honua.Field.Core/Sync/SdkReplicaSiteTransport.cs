// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_FIELD_REPLICA
using System.Net;
using System.Text.Json;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer;
using Honua.Sdk.GeoServices.FeatureServer.Models;
using Honua.Sdk.Offline;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Field.Core.Sync;

/// <summary>Uses the versioned SDK's worker-scoped replica and feature clients.</summary>
public sealed class SdkReplicaSiteTransport(Func<Func<DateTimeOffset, CancellationToken, Task>?, HttpClient> openHttp, GeoServicesTarget target) : IReplicaSiteTransport
{
    public async Task<ReplicaSiteSnapshot> DownloadSiteAsync(long objectId, ReplicaSiteEdit? previous, CancellationToken ct)
    {
        using var http = openHttp(null);
        var replicas = new ReplicaSyncClient(http);
        if (previous is { ObjectIdField: not null })
            return await RefreshAsync(replicas, previous, ct).ConfigureAwait(false);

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

    private async Task<ReplicaSiteSnapshot> RefreshAsync(ReplicaSyncClient replicas, ReplicaSiteEdit edit, CancellationToken ct)
    {
        var name = edit.SiteName;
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
                    name = null;
                foreach (var added in layer.AddFeaturesJson ?? [])
                    name = ReadSiteName(added, edit.ObjectIdField!, edit.ObjectId);
                foreach (var updated in layer.UpdateFeaturesJson ?? [])
                    name = ReadSiteName(updated, edit.ObjectIdField!, edit.ObjectId, name);
            }
            generation = page.ServerGen;
            if (!page.ExceededTransferLimit)
                return new(edit.ReplicaId, generation, name, edit.ObjectIdField!);
        }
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
}
#endif
