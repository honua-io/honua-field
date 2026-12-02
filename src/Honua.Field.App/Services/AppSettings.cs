// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Text.Json;
using Honua.Field.Core.Maps;
using Honua.Field.Core.Sync;

namespace Honua.Field.App.Services;

/// <summary>
/// Strongly-typed app configuration loaded from the bundled <c>appsettings.json</c>
/// asset — server endpoint and the (development-only) fallback credential. Keeps
/// connection details and keys out of compiled code so they live in configuration
/// and can be overridden per environment.
/// </summary>
public sealed record AppSettings
{
    /// <summary>Base URL of the Honua server.</summary>
    public required string ServerBaseUrl { get; init; }

    /// <summary>Feature service id of the editable layer.</summary>
    public required string ServiceId { get; init; }

    /// <summary>Published inspection form to download.</summary>
    public string FormId { get; init; } = "field_site";

    /// <summary>Layer id within the feature service.</summary>
    public required int LayerId { get; init; }

    /// <summary>Layer ids for related forms in this feature service, keyed by form id.</summary>
    public IReadOnlyDictionary<string, int> RelatedFormLayers { get; init; } = new Dictionary<string, int>();

    /// <summary>Returns the configured layer target for a related form.</summary>
    public GeoServicesTarget? GetRelatedTarget(string formId) =>
        RelatedFormLayers.TryGetValue(formId, out var layerId) ? Target with { LayerId = layerId } : null;

    /// <summary>Development fallback credential used until the user signs in; null in production.</summary>
    public string? DemoApiKey { get; init; }

    /// <summary>
    /// Optional Base64 SPKI pins for the server certificate. When non-empty, the
    /// server TLS handshake is additionally pinned to these public keys (see
    /// <see cref="CertificatePinning"/>); empty means standard platform validation.
    /// </summary>
    public IReadOnlyList<string> PinnedCertificateSpki { get; init; } = Array.Empty<string>();

    /// <summary>Optional alternate HTTP/2 port for a loopback development server.</summary>
    public Uri? GrpcDevelopmentBaseAddress { get; init; }

    /// <summary>Whether Android automatically replays pending ordinary records.</summary>
    public bool AndroidOutboxSyncEnabled { get; init; } = true;

    /// <summary>The XYZ raster tile template, using zoom, column and row.</summary>
    public string BasemapTemplate { get; init; } = OsmTileUrl.Template;
    /// <summary>The provider attribution displayed on the map.</summary>
    public string BasemapAttribution { get; init; } = "© OpenStreetMap contributors";
    /// <summary>Whether the configured tile provider authorizes offline downloads.</summary>
    public bool AllowBasemapPrefetch { get; init; }

    /// <summary>The server base address.</summary>
    public Uri BaseUri => new(ServerBaseUrl);

    /// <summary>The Honua feature-layer target derived from settings.</summary>
    public GeoServicesTarget Target => new(ServerBaseUrl, ServiceId, LayerId);

    /// <summary>
    /// Loads settings from the embedded <c>appsettings.json</c> resource. Fully
    /// synchronous so it is safe to call during MAUI startup without blocking on an
    /// async file API (which deadlocks the UI thread).
    /// </summary>
    /// <returns>The parsed settings.</returns>
    public static AppSettings Load()
    {
        var assembly = typeof(AppSettings).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .First(n => n.EndsWith("appsettings.json", StringComparison.Ordinal));

        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var server = root.GetProperty("server");
        var serverBaseUrl = server.GetProperty("baseUrl").GetString()!;

        var settings = new AppSettings
        {
            ServerBaseUrl = serverBaseUrl,
            ServiceId = server.GetProperty("serviceId").GetString()!,
            LayerId = server.GetProperty("layerId").GetInt32(),
            FormId = server.TryGetProperty("formId", out var form) ? form.GetString() ?? "field_site" : "field_site",
            RelatedFormLayers = ReadRelatedFormLayers(server),
            DemoApiKey = ReadApiKey(root), // null in source — no credential ships in the binary
            PinnedCertificateSpki = ReadPins(server),
#if DEBUG
            GrpcDevelopmentBaseAddress = ReadGrpcDevelopmentAddress(server, new Uri(serverBaseUrl, UriKind.Absolute)),
#endif
        };

        // Fail fast on a cleartext endpoint to a non-loopback host (no credential leak).
        EndpointSecurity.EnsureSecureTransport(settings.BaseUri);
        return ApplyLocalOverride(ReadBasemap(root, settings));
    }

    private static AppSettings ReadBasemap(JsonElement root, AppSettings settings)
    {
        if (!root.TryGetProperty("basemap", out var basemap))
        {
            return settings;
        }

        var template = basemap.GetProperty("template").GetString();
        var attribution = basemap.GetProperty("attribution").GetString();
        if (string.IsNullOrWhiteSpace(template) || string.IsNullOrWhiteSpace(attribution)
            || !template.Contains("{0}", StringComparison.Ordinal)
            || !template.Contains("{1}", StringComparison.Ordinal)
            || !template.Contains("{2}", StringComparison.Ordinal)
            || !Uri.TryCreate(template, UriKind.Absolute, out var uri)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !Uri.IsWellFormedUriString(OsmTileUrl.For(template, 2, 1, 0), UriKind.Absolute)
            || uri.Scheme is not ("http" or "https"))
        {
            throw new FormatException("Basemap configuration requires an absolute XYZ tile template and an attribution.");
        }

        EndpointSecurity.EnsureSecureTransport(uri);
        return settings with
        {
            BasemapTemplate = template,
            BasemapAttribution = attribution,
            AllowBasemapPrefetch = basemap.TryGetProperty("allowOfflinePrefetch", out var allow)
                && allow.ValueKind == JsonValueKind.True,
        };
    }

    private static IReadOnlyDictionary<string, int> ReadRelatedFormLayers(JsonElement server)
    {
        var layers = new Dictionary<string, int>(StringComparer.Ordinal);
        if (server.TryGetProperty("relatedFormLayers", out var mapping))
        {
            foreach (var form in mapping.EnumerateObject())
            {
                var layer = form.Value.GetInt32();
                ArgumentOutOfRangeException.ThrowIfNegative(layer);
                layers.Add(form.Name, layer);
            }
        }

        return layers;
    }

    private static IReadOnlyList<string> ReadPins(JsonElement server)
    {
        if (!server.TryGetProperty("pinnedCertificates", out var pins) || pins.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        return pins.EnumerateArray()
            .Where(p => p.ValueKind == JsonValueKind.String)
            .Select(p => p.GetString()!)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();
    }

    private static string? ReadApiKey(JsonElement root)
        => root.TryGetProperty("demo", out var demo)
            && demo.TryGetProperty("apiKey", out var key)
            && key.ValueKind == JsonValueKind.String
            ? key.GetString()
            : null;

#if DEBUG
    private static Uri? ReadGrpcDevelopmentAddress(JsonElement server, Uri endpoint) =>
        server.TryGetProperty("grpcDevelopmentBaseUrl", out var value)
            && value.ValueKind == JsonValueKind.String
            && Uri.TryCreate(value.GetString(), UriKind.Absolute, out var address)
            && endpoint.Scheme == Uri.UriSchemeHttp && address.Scheme == Uri.UriSchemeHttp
            && EndpointSecurity.IsDevelopmentLoopback(address)
            && string.Equals(endpoint.Host, address.Host, StringComparison.OrdinalIgnoreCase)
            && address.PathAndQuery == "/" && address.Fragment.Length == 0 && address.UserInfo.Length == 0
            ? address : null;
#endif

    /// <summary>
    /// Overlays an optional, gitignored <c>appsettings.local.json</c> from the app
    /// data directory (a local-dev credential convenience). Read with synchronous
    /// file IO so startup never blocks on an async API; absent in normal/CI builds.
    /// </summary>
    private static AppSettings ApplyLocalOverride(AppSettings settings)
    {
        try
        {
            var path = Path.Combine(FileSystem.AppDataDirectory, "appsettings.local.json");
            if (!File.Exists(path))
            {
                return settings;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
#if DEBUG
            if (document.RootElement.TryGetProperty("server", out var server))
            {
                var endpoint = new Uri(server.GetProperty("baseUrl").GetString()!, UriKind.Absolute);
                if (!EndpointSecurity.IsDevelopmentLoopback(endpoint) || endpoint.Scheme is not ("http" or "https"))
                {
                    return settings;
                }

                var grpcDevelopmentAddress = ReadGrpcDevelopmentAddress(server, endpoint);
                settings = settings with
                {
                    ServerBaseUrl = endpoint.AbsoluteUri,
                    GrpcDevelopmentBaseAddress = grpcDevelopmentAddress,
                    ServiceId = server.TryGetProperty("serviceId", out var service) && service.ValueKind == JsonValueKind.String
                        ? service.GetString() ?? settings.ServiceId : settings.ServiceId,
                    LayerId = server.TryGetProperty("layerId", out var layer) && layer.TryGetInt32(out var layerId)
                        ? layerId : settings.LayerId,
                    AndroidOutboxSyncEnabled = server.TryGetProperty("androidOutboxSync", out var backgroundSync)
                        && backgroundSync.ValueKind == JsonValueKind.True,
                    RelatedFormLayers = ReadRelatedFormLayers(server),
                    FormId = server.TryGetProperty("formId", out var id) ? id.GetString() ?? settings.FormId : settings.FormId,
                };
            }

            settings = ReadBasemap(document.RootElement, settings);
#endif
            return settings with { DemoApiKey = ReadApiKey(document.RootElement) ?? settings.DemoApiKey };
        }
        catch (Exception)
        {
            return settings; // a malformed local override must not break startup
        }
    }
}
