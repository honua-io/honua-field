// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Enterprise;

namespace Honua.Field.App.Services;

/// <summary>
/// Persists the auth session in the platform secure store (Android Keystore / iOS
/// Keychain) only — never the record DB or plain config — so a session can resume
/// across restarts without leaving a readable token at rest. This keeps the
/// security review's "in-memory / encrypted-at-rest" posture: the secure store is
/// hardware-backed and per-app. Expiry is enforced on load by
/// <see cref="AuthSessionManager"/>, which discards a stale token rather than
/// presenting it.
/// </summary>
public sealed class SecureStorageSessionPersistence : ISessionPersistence
{
    private const string KeyName = "collect_auth_session";

#if HONUA_ANDROID_FCM
    private readonly string _sessionPrefix;

    /// <summary>Scopes the persisted pilot session to the configured Field server.</summary>
    public SecureStorageSessionPersistence(AppSettings settings)
    {
        _sessionPrefix = settings.BaseUri.AbsoluteUri + "\n";
    }
#endif

    /// <inheritdoc />
    public async Task<AuthSession?> LoadAsync(CancellationToken cancellationToken = default)
    {
        var json = await SecureStorage.Default.GetAsync(KeyName).ConfigureAwait(false);
#if HONUA_ANDROID_FCM
        if (json is null || !json.StartsWith(_sessionPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        json = json[_sessionPrefix.Length..];
#endif
        return AuthSessionSerializer.TryDeserialize(json);
    }

    /// <inheritdoc />
    public Task SaveAsync(AuthSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var json = AuthSessionSerializer.Serialize(session);
#if HONUA_ANDROID_FCM
        json = _sessionPrefix + json;
#endif
        return SecureStorage.Default.SetAsync(KeyName, json);
    }

#if HONUA_ANDROID_FCM
    /// <inheritdoc />
    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        // Invalidate the saved session before attempting removal. A failed remove
        // must not revive the signed-out account when a push starts a new process.
        try
        {
            await SecureStorage.Default.SetAsync(KeyName, "signed-out").ConfigureAwait(false);
        }
        finally
        {
            SecureStorage.Default.Remove(KeyName);
        }
    }
#else
    /// <inheritdoc />
    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        SecureStorage.Default.Remove(KeyName);
        return Task.CompletedTask;
    }
#endif
}
