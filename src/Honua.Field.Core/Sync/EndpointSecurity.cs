// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Mobile.Sdk.Security;

namespace Honua.Field.Core.Sync;

/// <summary>
/// Field transport-security policy wrapper over <see cref="HonuaEndpointSecurity"/>:
/// HTTPS is required, with cleartext HTTP permitted only for local-development
/// loopback hosts (and in DEBUG builds or with explicit opt-in, the Android emulator's
/// host alias <c>10.0.2.2</c>). Enforced at configuration load so a misconfigured
/// plaintext endpoint fails fast rather than leaking credentials and field data over
/// the network.
/// </summary>
public static class EndpointSecurity
{
    // 10.0.2.2 is the Android emulator's alias for the host machine's loopback,
    // but on physical devices on a 10.0.0.0/8 network it is a routable RFC 1918 LAN host.
    // Permit it by default only in DEBUG builds; Release builds require real loopback or HTTPS.
#if DEBUG
    private const bool DefaultAllowEmulatorHostAlias = true;
#else
    private const bool DefaultAllowEmulatorHostAlias = false;
#endif

    /// <summary>Whether the host is a development loopback (real loopback, plus emulator alias in DEBUG builds).</summary>
    /// <param name="uri">The endpoint.</param>
    /// <returns><see langword="true"/> for allowed loopback endpoints.</returns>
    public static bool IsDevelopmentLoopback(Uri uri)
        => IsDevelopmentLoopback(uri, DefaultAllowEmulatorHostAlias);

    /// <summary>
    /// Whether the host is a development loopback, optionally allowing the Android
    /// emulator host alias (<c>10.0.2.2</c>).
    /// </summary>
    /// <param name="uri">The endpoint.</param>
    /// <param name="allowEmulatorHostAlias">Whether to treat <c>10.0.2.2</c> as loopback.</param>
    /// <returns><see langword="true"/> for allowed loopback endpoints.</returns>
    public static bool IsDevelopmentLoopback(Uri uri, bool allowEmulatorHostAlias)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return allowEmulatorHostAlias
            ? HonuaEndpointSecurity.IsDevelopmentLoopback(uri)
            : uri.IsAbsoluteUri && uri.IsLoopback;
    }

    /// <summary>Whether the endpoint is acceptable: HTTPS, or cleartext only on a dev loopback.</summary>
    /// <param name="uri">The endpoint.</param>
    /// <returns><see langword="true"/> if the transport is allowed.</returns>
    public static bool IsTransportSecure(Uri uri)
        => IsTransportSecure(uri, DefaultAllowEmulatorHostAlias);

    /// <summary>
    /// Whether the endpoint is acceptable: HTTPS, or cleartext on a dev loopback
    /// (optionally permitting <c>10.0.2.2</c>).
    /// </summary>
    /// <param name="uri">The endpoint.</param>
    /// <param name="allowEmulatorHostAlias">Whether to treat <c>10.0.2.2</c> as loopback.</param>
    /// <returns><see langword="true"/> if the transport is allowed.</returns>
    public static bool IsTransportSecure(Uri uri, bool allowEmulatorHostAlias)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (allowEmulatorHostAlias)
        {
            return HonuaEndpointSecurity.IsTransportSecure(uri, allowDevelopmentLoopback: true);
        }

        return HonuaEndpointSecurity.IsTransportSecure(uri, allowDevelopmentLoopback: false)
            || (uri.IsAbsoluteUri
                && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && uri.IsLoopback);
    }

    /// <summary>Returns a directory base URI for deployment-relative requests.</summary>
    public static Uri DeploymentBaseAddress(Uri uri) => new UriBuilder(uri)
    {
        Path = uri.AbsolutePath.TrimEnd('/') + "/",
        Query = string.Empty,
        Fragment = string.Empty,
    }.Uri;

    /// <summary>Throws if the endpoint uses cleartext HTTP to a non-loopback host.</summary>
    /// <param name="uri">The endpoint to validate.</param>
    /// <exception cref="InvalidOperationException">The endpoint is insecure.</exception>
    public static void EnsureSecureTransport(Uri uri)
    {
        if (!IsTransportSecure(uri))
        {
            throw new InvalidOperationException(
                $"Insecure server endpoint '{uri}': cleartext HTTP is only allowed for local-development " +
                "loopback hosts. Configure an https:// URL.");
        }
    }
}
