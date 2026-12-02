// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using System.Text.Json;
using Honua.Field.Core.Sync;

namespace Honua.Field.Core.Enterprise;

/// <summary>Resolves the durable actor for a Field bearer session on the configured deployment.</summary>
/// <param name="ActorId">Canonical actor ID.</param>
/// <param name="PersonalActorId">The server-verified individual account for personal storage and push, when available.</param>
/// <param name="Roles">Optional role claims returned by the session profile endpoint.</param>
public sealed record FieldServerActorProfile(string ActorId, string? PersonalActorId, IReadOnlySet<string>? Roles = null)
{
    /// <summary>Returns the canonical actor ID when the deployment can verify the bearer.</summary>
    public static async Task<FieldServerActorProfile?> ResolveAsync(HttpClient http, string accessToken, CancellationToken cancellationToken)
    {
        var server = http.BaseAddress ?? throw new InvalidOperationException("The Field server address is required.");
        EndpointSecurity.EnsureSecureTransport(server);
        var endpoint = new Uri(EndpointSecurity.DeploymentBaseAddress(server), "api/v1/auth/session");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var profile = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (profile.RootElement.ValueKind != JsonValueKind.Object ||
                !profile.RootElement.TryGetProperty("actorId", out var actor) ||
                actor.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(actor.GetString()))
            {
                return null;
            }

            var personalActorId = profile.RootElement.TryGetProperty("personalActorId", out var personal) &&
                personal.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(personal.GetString())
                ? personal.GetString()
                : null;
            var roles = RoleClaimParser.TryExtractRoles(profile.RootElement, accessToken: null, out var parsedRoles)
                ? parsedRoles
                : null;
            return new FieldServerActorProfile(actor.GetString()!, personalActorId, roles);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException ||
            ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
