// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_FIELD_REPLICA
using System.Text.Json;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.GeoServices.FeatureServer;
using Honua.Sdk.GeoServices.FeatureServer.Models;
using Honua.Sdk.Offline;
using Honua.Sdk.Offline.Abstractions;

namespace Honua.Field.Core.Sync;

/// <summary>Uses the versioned SDK's worker-scoped replica and feature clients.</summary>
public sealed class SdkReplicaSiteTransport(Func<HttpClient> openHttp, GeoServicesTarget target) : IReplicaSiteTransport
{
    public async Task<(string Id, long Generation)> CreateAsync(CancellationToken ct)
    {
        using var http = openHttp();
        var result = await new ReplicaSyncClient(http).CreateReplicaAsync(target.ServiceId, $"field-site-{Guid.NewGuid():N}",
            [target.LayerId], ct).ConfigureAwait(false);
        return (result.ReplicaId, result.ServerGen);
    }

    public async Task<string> DownloadSiteAsync(ReplicaSiteEdit edit, CancellationToken ct)
    {
        using var http = openHttp();
        var result = await new ReplicaSyncClient(http).SynchronizeReplicaAsync(target.ServiceId, edit.ReplicaId,
            edit.Generation, "download", ct).ConfigureAwait(false);
        if (result.ExceededTransferLimit)
            throw new InvalidOperationException("The server returned an incomplete replica download.");
        var features = new HonuaFeatureServerClient(http,
            new HonuaFeatureServerClientOptions { RootAddress = new Uri(target.BaseUrl, UriKind.Absolute) });
        var feature = await features.GetFeatureAsync(target.ServiceId, target.LayerId, edit.ObjectId,
            new FeatureServerQueryParams { OutFields = "objectid,site_name", ReturnGeometry = false }, ct).ConfigureAwait(false);
        if (feature?.Attributes is not { } attributes || !attributes.TryGetValue("objectid", out var id)
            || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var objectId) || objectId != edit.ObjectId
            || !attributes.TryGetValue("site_name", out var name)
            || name.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new InvalidOperationException("This layer must contain the selected object with a text site_name field.");
        return name.GetString() ?? string.Empty;
    }

    public async Task<long> CurrentGenerationAsync(ReplicaSiteEdit edit, CancellationToken ct)
    {
        using var http = openHttp();
        var result = await new ReplicaSyncClient(http).SynchronizeReplicaAsync(target.ServiceId, edit.ReplicaId,
            "download", ct).ConfigureAwait(false);
        if (result.ExceededTransferLimit)
            throw new InvalidOperationException("The server returned an incomplete replica download.");
        return result.ServerGen;
    }

    public async Task<string?> UploadSiteAsync(ReplicaSiteEdit edit, CancellationToken ct)
    {
        using var http = openHttp();
        var result = await new ReplicaSyncClient(http).UploadUpdateAsync(new ReplicaUpdateRequest
        {
            ServiceId = target.ServiceId,
            LayerId = target.LayerId,
            ReplicaId = edit.ReplicaId,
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
}
#endif
