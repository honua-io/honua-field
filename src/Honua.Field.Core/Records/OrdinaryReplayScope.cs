// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Sync;

namespace Honua.Field.Core.Records;

/// <summary>The destination and verified local identity captured with an ordinary record.</summary>
public sealed record OrdinaryReplayScope(GeoServicesTarget Target, string Principal, string? NativeBaseUrl = null)
{
    internal string StorageKey() => JsonSerializer.Serialize(
        new[] {
            new Uri(Target.BaseUrl.TrimEnd('/')).AbsoluteUri,
            new Uri(NativeOrigin).AbsoluteUri,
            Target.ServiceId,
            Target.LayerId.ToString(CultureInfo.InvariantCulture),
            Principal,
        }, ScopeKeyJson.Default.StringArray);

    /// <summary>Server-confirmed account eligible to open this capture from a push notification.</summary>
    public string? NotificationAccountId { get; init; }

    /// <summary>Captures the configured destination and identified account or development credential.</summary>
    public static OrdinaryReplayScope? Capture(GeoServicesTarget target, IAuthSessionStore sessions, string? nativeBaseUrl = null) =>
        AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions) is { } principal
            ? new OrdinaryReplayScope(target, principal, nativeBaseUrl)
            : null;

    /// <summary>Checks the deployment, service and layer, allowing equivalent base URI spellings.</summary>
    public bool MatchesTarget(GeoServicesTarget target) =>
        Target is not null && Target.LayerId == target.LayerId && Target.ServiceId == target.ServiceId
        && Uri.TryCreate(Target.BaseUrl?.TrimEnd('/'), UriKind.Absolute, out var original)
        && Uri.TryCreate(target.BaseUrl?.TrimEnd('/'), UriKind.Absolute, out var current)
        && string.Equals(original.AbsoluteUri, current.AbsoluteUri, StringComparison.Ordinal);

    /// <summary>The native origin used for dispatch, including a configured development port.</summary>
    [JsonIgnore]
    public string NativeOrigin => NativeBaseUrl ?? Target.BaseUrl;

    /// <summary>Checks the scope against the current destination and replay identity.</summary>
    public bool Matches(GeoServicesTarget target, string? principal, string? nativeBaseUrl = null) =>
        !string.IsNullOrWhiteSpace(Principal) && Principal == principal && MatchesTarget(target)
        && Uri.TryCreate(NativeOrigin, UriKind.Absolute, out var original)
        && Uri.TryCreate(nativeBaseUrl ?? target.BaseUrl, UriKind.Absolute, out var current)
        && original == current;
}

[JsonSerializable(typeof(string[]))]
internal sealed partial class ScopeKeyJson : JsonSerializerContext;
