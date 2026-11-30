// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using System.Text.Json;
using Honua.Field.Core.Sync;

namespace Honua.Field.Core.Enterprise;

/// <summary>Resolves the durable actor for a Field bearer session on the configured deployment.</summary>
/// <param name="ActorId">Canonical actor ID.</param>
/// <param name="PersonalActorId">The server-verified individual account for push, when available.</param>
public sealed record FieldServerActorProfile(string ActorId, string? PersonalActorId)
{
    /// <summary>Returns the canonical actor ID when the deployment can verify the bearer.</summary>
    public static async Task<FieldServerActorProfile?> ResolveAsync(HttpClient http, string accessToken, CancellationToken cancellationToken)
    {
        var server = http.BaseAddress ?? throw new InvalidOperationException("The Field server address is required.");
        EndpointSecurity.EnsureSecureTransport(server);
        var endpoint = new UriBuilder(server)
        {
            Path = server.AbsolutePath.TrimEnd('/') + "/api/v1/auth/session",
            Query = string.Empty,
            Fragment = string.Empty,
        }.Uri;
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
            return new FieldServerActorProfile(actor.GetString()!, personalActorId);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
            ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
