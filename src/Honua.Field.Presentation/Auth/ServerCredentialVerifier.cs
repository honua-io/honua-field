// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Sync;
using Honua.Sdk.Field.Tasks;

namespace Honua.Field.Presentation.Auth;

/// <summary>
/// Exchanges sign-in credentials for a short-lived bearer token at the server's
/// GeoServices REST-style token endpoint (<c>/sharing/rest/generateToken</c>). On success it
/// returns an <see cref="AuthSession"/> whose <see cref="AuthSession.AccessToken"/>
/// is the server-issued token (NOT the user's password) and whose expiry is the
/// server's — so the transport never carries the raw password and stale tokens are
/// withheld. Extracted from the login page so the exchange is unit-testable.
/// </summary>
public sealed class ServerCredentialVerifier
{
    /// <summary>Default deployment-relative GeoServices REST token endpoint path.</summary>
    public const string DefaultTokenEndpoint = "sharing/rest/generateToken";

    private readonly HttpClient _http;
    private readonly Uri _tokenEndpoint;
    private readonly bool _verifyAccount;

    /// <summary>Creates the verifier.</summary>
    /// <param name="http">HTTP client pointed at the server (base address set).</param>
    /// <param name="tokenEndpoint">The token-issuing endpoint path.</param>
    /// <param name="verifyAccount">Resolve the deployment and its canonical bearer account.</param>
    public ServerCredentialVerifier(HttpClient http, string tokenEndpoint = DefaultTokenEndpoint, bool verifyAccount = false)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenEndpoint);
        _tokenEndpoint = ResolveTokenEndpoint(http, tokenEndpoint);
        _verifyAccount = verifyAccount;
    }

    internal static Uri ResolveTokenEndpoint(HttpClient http, string tokenEndpoint) =>
        tokenEndpoint == DefaultTokenEndpoint && http.BaseAddress is { } deployment
            ? new Uri(EndpointSecurity.DeploymentBaseAddress(deployment), tokenEndpoint)
            : new Uri(tokenEndpoint, UriKind.RelativeOrAbsolute);

    /// <summary>A <see cref="CredentialVerifier"/> over this verifier — pass to a <see cref="LoginViewModel"/>.</summary>
    public async Task<AuthSession?> VerifyAsync(string username, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        // IP-bound token avoids carrying a Referer on every later request.
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = password,
            ["client"] = "ip",
            ["f"] = "json",
        });

        using var response = await _http.PostAsync(_tokenEndpoint, form, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var session = ParseTokenResponse(username, body);
        if (session is null || !_verifyAccount)
        {
            return session;
        }

        var profile = await new FieldActorSessionClient(_http)
            .ResolveAsync(session.AccessToken, cancellationToken)
            .ConfigureAwait(false);
        var roles = session.Roles;
        if (profile?.Roles is { Count: > 0 } profileRoles)
        {
            var merged = new HashSet<string>(roles, StringComparer.Ordinal);
            merged.UnionWith(profileRoles);
            roles = merged;
        }

        return session with
        {
            Roles = roles,
            VerifiedAccountId = profile?.PersonalActorId,
            VerifiedReplicaActorId = profile?.ActorId,
            VerifiedReplicaDeployment = profile is null ? null : EndpointSecurity.DeploymentBaseAddress(_http.BaseAddress!).AbsoluteUri,
        };
    }

    /// <summary>
    /// Parses a GeoServices REST <c>generateToken</c> response into a session, or null for an
    /// error/invalid-credentials body (which has no <c>token</c>). Testable without HTTP.
    /// </summary>
    public static AuthSession? ParseTokenResponse(string username, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("token", out var tokenElement)
                || tokenElement.ValueKind != JsonValueKind.String)
            {
                return null; // error / wrong credentials — no token issued
            }

            var token = tokenElement.GetString();
            if (string.IsNullOrEmpty(token))
            {
                return null;
            }

            DateTimeOffset expiresUtc;
            if (root.TryGetProperty("expires", out var e) && e.ValueKind == JsonValueKind.Number)
            {
                if (!e.TryGetInt64(out var ms) || ms is < -62_135_596_800_000L or > 253_402_300_799_999L)
                {
                    return null;
                }

                expiresUtc = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }
            else
            {
                expiresUtc = DateTimeOffset.UtcNow.AddHours(1);
            }

            var roles = RoleClaimParser.ExtractRoles(root, token);

            return new AuthSession
            {
                UserId = username,
                DisplayName = username,
                AccessToken = token,
                ExpiresAtUtc = expiresUtc,
                Scopes = new HashSet<string>(StringComparer.Ordinal) { "collect.sync" },
                Roles = roles,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
