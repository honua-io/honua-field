// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Field.Core.Enterprise;

/// <summary>
/// Serializes an <see cref="AuthSession"/> to and from a compact JSON string for
/// secure-storage persistence. Lives in Core (not the platform layer) so the
/// round-trip — and the defensive handling of absent/garbage payloads — is
/// unit-tested without a device secure store. A payload missing the identifying
/// fields (user id / access token) is treated as unreadable rather than producing
/// a half-formed session.
/// </summary>
public static class AuthSessionSerializer
{
    private sealed record Dto(
        [property: JsonPropertyName("uid")] string? UserId,
        [property: JsonPropertyName("name")] string? DisplayName,
        [property: JsonPropertyName("at")] string? AccessToken,
        [property: JsonPropertyName("rt")] string? RefreshToken,
        [property: JsonPropertyName("exp")] DateTimeOffset ExpiresAtUtc,
        [property: JsonPropertyName("scopes")] string[]? Scopes,
        [property: JsonPropertyName("roles")] string[]? Roles,
        [property: JsonPropertyName("assignedWorkActor")] string? AssignedWorkActorId,
        [property: JsonPropertyName("assignedWorkOwner")] string? AssignedWorkOwnerId,
        [property: JsonPropertyName("assignedWorkServer")] string? AssignedWorkServer,
        [property: JsonPropertyName("verifiedActor")] string? VerifiedAccountId,
        [property: JsonPropertyName("replicaActor")] string? VerifiedReplicaActorId,
        [property: JsonPropertyName("replicaDeployment")] string? VerifiedReplicaDeployment);

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Serializes a session to a JSON string.</summary>
    /// <param name="session">The session to serialize.</param>
    /// <returns>A JSON representation suitable for secure-storage persistence.</returns>
    public static string Serialize(AuthSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var dto = new Dto(
            session.UserId,
            session.DisplayName,
            session.AccessToken,
            session.RefreshToken,
            session.ExpiresAtUtc,
            session.Scopes.ToArray(),
            session.Roles.ToArray(),
            session.AssignedWorkActorId,
            session.AssignedWorkOwnerId,
            session.AssignedWorkServer,
            session.VerifiedAccountId,
            session.VerifiedReplicaActorId,
            session.VerifiedReplicaDeployment);
        return JsonSerializer.Serialize(dto, Options);
    }

    /// <summary>
    /// Parses a session from JSON, returning null for a null/blank/garbage payload
    /// or one missing the required identifying fields — so a corrupt store can never
    /// resume a malformed session.
    /// </summary>
    /// <param name="json">The stored JSON, or null.</param>
    /// <returns>The parsed session, or null when unreadable.</returns>
    public static AuthSession? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        Dto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<Dto>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }

        if (dto is null || string.IsNullOrEmpty(dto.UserId) || string.IsNullOrEmpty(dto.AccessToken))
        {
            return null;
        }

        return new AuthSession
        {
            UserId = dto.UserId,
            DisplayName = dto.DisplayName,
            AccessToken = dto.AccessToken,
            RefreshToken = dto.RefreshToken,
            ExpiresAtUtc = dto.ExpiresAtUtc,
            Scopes = new HashSet<string>(dto.Scopes ?? Array.Empty<string>(), StringComparer.Ordinal),
            AssignedWorkActorId = dto.AssignedWorkActorId,
            AssignedWorkOwnerId = dto.AssignedWorkOwnerId,
            AssignedWorkServer = dto.AssignedWorkServer,
            VerifiedAccountId = dto.VerifiedAccountId,
            VerifiedReplicaActorId = dto.VerifiedReplicaActorId,
            VerifiedReplicaDeployment = dto.VerifiedReplicaDeployment,
            Roles = new HashSet<string>(dto.Roles ?? Array.Empty<string>(), StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// Serializes a session prefixed with its configured server <see cref="Uri.AbsoluteUri"/>
    /// so persisted sessions are bound to the server they were issued for on all platforms.
    /// </summary>
    /// <param name="session">The session to serialize.</param>
    /// <param name="serverBaseUri">The configured Field server base URI.</param>
    /// <returns>A server-scoped payload suitable for secure-storage persistence.</returns>
    public static string SerializeScoped(AuthSession session, Uri serverBaseUri)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(serverBaseUri);
        return serverBaseUri.AbsoluteUri + "\n" + Serialize(session);
    }

    /// <summary>
    /// Parses a server-scoped session payload, returning null when the payload is absent,
    /// unprefixed, signed-out, or bound to a different server URI.
    /// </summary>
    /// <param name="payload">The stored server-scoped payload, or null.</param>
    /// <param name="serverBaseUri">The configured Field server base URI.</param>
    /// <returns>The parsed session when scoped to <paramref name="serverBaseUri"/>; otherwise null.</returns>
    public static AuthSession? TryDeserializeScoped(string? payload, Uri serverBaseUri)
    {
        ArgumentNullException.ThrowIfNull(serverBaseUri);
        var prefix = serverBaseUri.AbsoluteUri + "\n";
        if (payload is null || !payload.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        return TryDeserialize(payload[prefix.Length..]);
    }
}
