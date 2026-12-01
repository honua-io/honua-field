// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Sync;

namespace Honua.Field.Core.Enterprise;

/// <summary>Local guards and durable checkpoints for one ordinary native replay operation.</summary>
public sealed class OrdinaryReplayRequest(string principal, string nativeOrigin, Func<bool> matchesContext, Func<Task>? beforeFeatureEdit = null)
{
    internal static readonly HttpRequestOptionsKey<OrdinaryReplayRequest> Option = new("Honua.OrdinaryReplay");

    internal string Principal { get; } = principal;
    internal string NativeOrigin { get; } = nativeOrigin;
    internal Func<bool> MatchesContext { get; } = matchesContext;

    /// <summary>Requires a live bearer session verified by this deployment.</summary>
    public bool RequiresWorkerSession { get; init; }

    /// <summary>Whether the authorization handler prevented dispatch.</summary>
    public bool WasBlocked { get; private set; }

    /// <summary>Whether a feature edit was handed to the native transport.</summary>
    public bool WasFeatureEditDispatched { get; private set; }

    internal Func<Task>? BeforeFeatureEdit { get; } = beforeFeatureEdit;
    internal Func<Task>? BeforeAttachmentCommit { get; set; }

    /// <summary>Attaches local replay guards to each request using the host's authenticated native pipeline.</summary>
    public HttpMessageHandler Bind(HttpMessageHandler inner) => new BoundHandler(this, inner);

    internal void Reject()
    {
        WasBlocked = true;
        throw new HttpRequestException("Reconnect to the original layer and sign in with the original account before syncing.");
    }

    internal Task CheckpointAsync(HttpRequestMessage request)
    {
        var path = request.RequestUri?.AbsolutePath;
        if (path?.EndsWith("/ApplyEdits", StringComparison.Ordinal) == true && BeforeFeatureEdit is { } feature)
        {
            return feature();
        }

        return path?.EndsWith("/CommitAttachmentUpload", StringComparison.Ordinal) == true
            && BeforeAttachmentCommit is { } attachment
            ? attachment() : Task.CompletedTask;
    }

    internal void RecordDispatch(HttpRequestMessage request)
    {
        if (request.RequestUri?.AbsolutePath.EndsWith("/ApplyEdits", StringComparison.Ordinal) == true)
        {
            WasFeatureEditDispatched = true;
        }
    }

    private sealed class BoundHandler(OrdinaryReplayRequest binding, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(binding.NativeOrigin, UriKind.Absolute, out var expected)
                || request.RequestUri is not { IsAbsoluteUri: true } destination
                || !StringComparer.OrdinalIgnoreCase.Equals(expected.GetLeftPart(UriPartial.Authority),
                    destination.GetLeftPart(UriPartial.Authority))
                || (binding.RequiresWorkerSession && !EndpointSecurity.DeploymentBaseAddress(expected).IsBaseOf(destination)))
            {
                binding.Reject();
            }

            request.Options.Set(Option, binding);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
