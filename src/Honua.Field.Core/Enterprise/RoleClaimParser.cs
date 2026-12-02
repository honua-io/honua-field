// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;

namespace Honua.Field.Core.Enterprise;

/// <summary>
/// Extracts role and group claims from server token/session JSON payloads and
/// optional JWT access tokens into the normalized role set used by
/// <see cref="AuthSession.Roles"/> and <see cref="DeviceAuthorization"/>.
/// </summary>
public static class RoleClaimParser
{
    private const string DotNetRoleClaimUri = "http://schemas.microsoft.com/ws/2008/06/identity/claims/role";
    private static readonly string[] ClaimPropertyNames = ["roles", "role", "groups", DotNetRoleClaimUri];

    /// <summary>
    /// Extracts role claims from a JSON object and, when present, from the payload of a JWT access token.
    /// Returns an empty set when no role claims are present (fail-closed authorization).
    /// </summary>
    /// <param name="root">The parsed server response JSON object.</param>
    /// <param name="accessToken">Optional access token (parsed as a JWT when 3-segment base64url).</param>
    /// <returns>The deduplicated set of role names.</returns>
    public static IReadOnlySet<string> ExtractRoles(JsonElement root, string? accessToken = null)
    {
        TryExtractRoles(root, accessToken, out var roles);
        return roles;
    }

    /// <summary>
    /// Attempts to extract role claims from a JSON object and optional JWT access token.
    /// Returns <see langword="true"/> when at least one role/group claim property was explicitly
    /// present in the response or token payload (even if empty, allowing callers such as token
    /// refresh to distinguish revocation from omission).
    /// </summary>
    /// <param name="root">The parsed server response JSON object.</param>
    /// <param name="accessToken">Optional access token.</param>
    /// <param name="roles">The extracted role set (never null).</param>
    /// <returns><see langword="true"/> if an explicit role/group claim was found.</returns>
    public static bool TryExtractRoles(JsonElement root, string? accessToken, out IReadOnlySet<string> roles)
    {
        var collected = new HashSet<string>(StringComparer.Ordinal);
        var foundClaim = false;

        if (root.ValueKind == JsonValueKind.Object)
        {
            foundClaim |= CollectFromObject(root, collected);

            if (root.TryGetProperty("claims", out var nestedClaims) && nestedClaims.ValueKind == JsonValueKind.Object)
            {
                foundClaim |= CollectFromObject(nestedClaims, collected);
            }
        }

        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            foundClaim |= CollectFromJwtPayload(accessToken, collected);
        }

        roles = collected;
        return foundClaim;
    }

    private static bool CollectFromObject(JsonElement obj, HashSet<string> target)
    {
        var found = false;

        foreach (var propertyName in ClaimPropertyNames)
        {
            if (obj.TryGetProperty(propertyName, out var claim))
            {
                found |= CollectClaimValue(claim, target);
            }
        }

        if (obj.TryGetProperty("realm_access", out var realmAccess)
            && realmAccess.ValueKind == JsonValueKind.Object
            && realmAccess.TryGetProperty("roles", out var realmRoles))
        {
            found |= CollectClaimValue(realmRoles, target);
        }

        return found;
    }

    private static bool CollectClaimValue(JsonElement claim, HashSet<string> target)
    {
        switch (claim.ValueKind)
        {
            case JsonValueKind.String:
                AddDelimitedRoles(claim.GetString(), target);
                return true;

            case JsonValueKind.Array:
                foreach (var item in claim.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        AddDelimitedRoles(item.GetString(), target);
                    }
                }

                return true;

            default:
                return false;
        }
    }

    private static void AddDelimitedRoles(string? raw, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                target.Add(part);
            }
        }
    }

    private static bool CollectFromJwtPayload(string token, HashSet<string> target)
    {
        var firstDot = token.IndexOf('.');
        if (firstDot <= 0)
        {
            return false;
        }

        var secondDot = token.IndexOf('.', firstDot + 1);
        if (secondDot <= firstDot + 1 || token.IndexOf('.', secondDot + 1) >= 0)
        {
            return false;
        }

        var payloadSegment = token[(firstDot + 1)..secondDot];
        if (!TryDecodeBase64Url(payloadSegment, out var payloadBytes))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadBytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            return CollectFromObject(document.RootElement, target);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryDecodeBase64Url(string input, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        var normalized = input.Replace('-', '+').Replace('_', '/');
        var remainder = normalized.Length % 4;
        if (remainder == 1)
        {
            return false;
        }

        if (remainder > 0)
        {
            normalized = normalized.PadRight(normalized.Length + (4 - remainder), '=');
        }

        try
        {
            bytes = Convert.FromBase64String(normalized);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
