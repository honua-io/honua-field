// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_FIELD_MAPVIEW
using Honua.Field.App.Services;
using Honua.Field.Core.Enterprise;
using Honua.Mobile.Maui.Maps.VirtualBridge;

namespace Honua.Field.App.Maps;

internal sealed class FieldMapTileSource(FieldBasemapTiles tiles) : IHonuaOfflineTileSource
{
    internal const string Id = "field-basemap";

    public async ValueTask<byte[]?> ReadTileAsync(string sourceId, int z, int x, int y, CancellationToken ct = default)
    {
        if (sourceId != Id || z is < 0 or > 19 || x < 0 || y < 0 || x >= 1 << z || y >= 1 << z)
        {
            return null;
        }

        try
        {
            return await tiles.ReadVisibleTileAsync(new(z, x, y), ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }
}

internal sealed class FieldMapProxyAuthorizer(AppSettings settings, AuthHeaderHandler auth) : IHonuaMapProxyAuthorizer
{
    public async ValueTask ApplyAuthorizationAsync(HttpRequestMessage request, CancellationToken ct = default)
    {
        var uri = request.RequestUri;
        if (uri is null || !settings.BaseUri.IsBaseOf(uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new HttpRequestException("Map credentials require the configured HTTPS server.");
        }

        await auth.ApplySessionAsync(request, ct).ConfigureAwait(false);
    }
}
#endif
