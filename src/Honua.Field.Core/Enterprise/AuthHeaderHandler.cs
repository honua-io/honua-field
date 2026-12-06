// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Honua.Field.Core.Sync;
using Honua.Mobile.Sdk.Auth;

namespace Honua.Field.Core.Enterprise;

/// <summary>
/// Validates (and, when due, refreshes) the current session just before a request is
/// authenticated, returning the session to present or <see langword="null"/> when it
/// has lapsed unrecoverably. Wired to <see cref="AuthSessionManager.EnsureValidAsync"/>
/// so proactive refresh and fail-closed expiry fire on the real request path; kept as
/// a delegate so the Core transport doesn't depend on the manager.
/// </summary>
/// <param name="cancellationToken">Cancellation token.</param>
/// <returns>The session to present, or null when re-authentication is required.</returns>
public delegate Task<AuthSession?> SessionValidator(CancellationToken cancellationToken);

/// <summary>
/// A <see cref="DelegatingHandler"/> that authenticates outbound requests from the
/// current <see cref="IAuthSessionStore"/>: a live (non-expired) session presents
/// its short-lived <b>bearer token</b> (<c>Authorization: Bearer</c>), obtained by
/// exchanging credentials at the server's token endpoint. When a
/// <see cref="SessionValidator"/> is supplied, the session is validated/refreshed
/// first, so a near-expiry token is renewed before use.
/// <para>
/// Fail-closed: once a session has been established, an <em>expired</em> token that
/// can't be refreshed is NOT silently downgraded to the anonymous fallback API key —
/// the request goes out with no credential, surfacing a 401 and the lifecycle's
/// re-sign-in prompt rather than quietly acting as an anonymous client. The fallback
/// key is only ever used when no session has been signed in (e.g. local dev). An
/// explicit header on the request is always left untouched.
/// </para>
/// </summary>
public sealed class AuthHeaderHandler : DelegatingHandler
{
    /// <summary>The legacy API-key header used for the signed-out fallback.</summary>
    public const string ApiKeyHeader = HonuaAuthHttpMessageHandler.ApiKeyHeader;

    private const string AnonymousPrincipal = "anonymous";
    private const string ReplayPrincipalHeader = "X-Honua-Local-Replay-Principal";

    /// <summary>Captures the current account or development credential without storing the credential itself.</summary>
    public static string CaptureReplayPrincipal(IAuthSessionStore sessions) =>
        sessions.Current is { } session ? Fingerprint("account", session.UserId)
            : sessions.FallbackApiKey is { Length: > 0 } key ? Fingerprint("key", key) : AnonymousPrincipal;

    /// <summary>Captures the identified local account or development credential, if one is configured.</summary>
    public static string? CaptureIdentifiedReplayPrincipal(IAuthSessionStore sessions)
    {
        var principal = CaptureReplayPrincipal(sessions);
        return principal == AnonymousPrincipal ? null : principal;
    }

    /// <summary>Captures the live worker that this specific deployment verified, if available.</summary>
    public static string? CaptureReplicaPrincipal(AuthSession? session, string deployment, DateTimeOffset now) =>
        session is { VerifiedReplicaActorId: { Length: > 0 } actor, AccessToken.Length: > 0 }
        && !session.IsExpired(now)
        && Uri.TryCreate(deployment, UriKind.Absolute, out var uri)
        && StringComparer.Ordinal.Equals(EndpointSecurity.DeploymentBaseAddress(uri).AbsoluteUri, session.VerifiedReplicaDeployment)
            ? Fingerprint("replica", actor) : null;

    internal static void BindReplayClient(HttpClient client, string principal)
    {
        client.DefaultRequestHeaders.Remove(ReplayPrincipalHeader);
        client.DefaultRequestHeaders.Add(ReplayPrincipalHeader, principal);
    }

    private static string Fingerprint(string kind, string value) =>
        kind + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private readonly IAuthSessionStore _sessions;
    private readonly SessionValidator? _validate;
    private readonly TimeProvider _time;

    /// <summary>Creates the handler over the session store.</summary>
    /// <param name="sessions">The source of the current credential.</param>
    /// <param name="validate">
    /// Optional pre-request validate/refresh hook (typically
    /// <see cref="AuthSessionManager.EnsureValidAsync"/>); when null the handler reads
    /// the stored session directly without refreshing.
    /// </param>
    /// <param name="time">Clock for expiry checks (defaults to the system clock).</param>
    public AuthHeaderHandler(IAuthSessionStore sessions, SessionValidator? validate = null, TimeProvider? time = null)
    {
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _validate = validate;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        request.Options.TryGetValue(OrdinaryReplayRequest.Option, out var replay);
        string? requiredPrincipal = null;
        if (replay is not null && !replay.MatchesContext())
        {
            replay.Reject();
        }

        if (request.Headers.TryGetValues(ReplayPrincipalHeader, out var principals))
        {
            requiredPrincipal = principals.Single();
            request.Headers.Remove(ReplayPrincipalHeader);
            if (request.Headers.Authorization is not null || request.Headers.Contains(ApiKeyHeader))
            {
                throw new PublishedReplayIdentityException();
            }
        }

        if (replay is not null && (request.Headers.Authorization is not null || request.Headers.Contains(ApiKeyHeader)))
        {
            replay.Reject();
        }

        // An explicit Authorization header always wins on ordinary requests.
        if (request.Headers.Authorization is not null)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var authenticatedPrincipal = await ApplySessionAsync(request,
            replay is { RequiresWorkerSession: true } ? replay.NativeOrigin : null, cancellationToken).ConfigureAwait(false);

        if (replay is not null)
        {
            if (!StringComparer.Ordinal.Equals(replay.Principal, authenticatedPrincipal) || !MatchesOrdinaryContext(replay))
            {
                replay.Reject();
            }

            await replay.CheckpointAsync(request, cancellationToken).ConfigureAwait(false);
            if (!MatchesOrdinaryContext(replay))
            {
                replay.Reject(request);
            }
        }

        if (requiredPrincipal is not null && !StringComparer.Ordinal.Equals(requiredPrincipal, authenticatedPrincipal))
        {
            throw new PublishedReplayIdentityException();
        }

        replay?.RecordDispatch(request);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Applies the current Field session to a request to the configured server.</summary>
    public Task<string?> ApplySessionAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => ApplySessionAsync(request, null, cancellationToken);

    private async Task<string?> ApplySessionAsync(HttpRequestMessage request, string? replicaDeployment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? authenticatedPrincipal = _sessions.Current is null && string.IsNullOrEmpty(_sessions.FallbackApiKey)
            ? AnonymousPrincipal : null;

        // Snapshot whether a session was ever signed in BEFORE validating: if the
        // validator expires and signs out a lapsed session, we must still fail closed
        // (no anonymous fallback) rather than treating it as a never-signed-in client.
        var hadSession = _sessions.Current is not null;

        // Validate/refresh the session just-in-time. A near-expiry token is renewed;
        // an unrecoverably expired one is signed out and yields null here.
        var session = _validate is not null
            ? await _validate(cancellationToken).ConfigureAwait(false)
            : _sessions.Current;

        if (session is { } live
            && !string.IsNullOrEmpty(live.AccessToken)
            && !live.IsExpired(_time.GetUtcNow()))
        {
            // Short-lived bearer token from the credential→token exchange.
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", live.AccessToken);
            authenticatedPrincipal = replicaDeployment is null ? Fingerprint("account", live.UserId)
                : CaptureReplicaPrincipal(live, replicaDeployment, _time.GetUtcNow());
        }
        else if (replicaDeployment is null && !hadSession
            && _sessions.FallbackApiKey is { Length: > 0 } key
            && !request.Headers.Contains(ApiKeyHeader))
        {
            // Fallback key is only for the never-signed-in case (e.g. local dev). A
            // session that lapsed fails closed: no silent downgrade to anonymous.
            request.Headers.Add(ApiKeyHeader, key);
            authenticatedPrincipal = Fingerprint("key", key);
        }

        return authenticatedPrincipal;
    }

    private bool MatchesOrdinaryContext(OrdinaryReplayRequest replay) =>
        StringComparer.Ordinal.Equals(replay.Principal, replay.RequiresWorkerSession
            ? CaptureReplicaPrincipal(_sessions.Current, replay.NativeOrigin, _time.GetUtcNow())
            : CaptureIdentifiedReplayPrincipal(_sessions))
        && replay.MatchesContext();
}

internal sealed class PublishedReplayIdentityException() : HttpRequestException(
    "Sign in with the account that captured this inspection before syncing.");
