// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Net.Http.Headers;
using Honua.Field.Core.Sync;

namespace Honua.Field.Core.Enterprise;

/// <summary>Local guards and durable checkpoints for one ordinary native replay operation.</summary>
public sealed class OrdinaryReplayRequest(string principal, string nativeOrigin, Func<bool> matchesContext, Func<Task>? beforeFeatureEdit = null)
{
    private static readonly AsyncLocal<OrdinaryReplayRequest?> Ambient = new();
    internal static readonly HttpRequestOptionsKey<OrdinaryReplayRequest> Option = new("Honua.OrdinaryReplay");

    internal static OrdinaryReplayRequest? Current => Ambient.Value;

    internal string Principal { get; } = principal;
    internal string NativeOrigin { get; } = nativeOrigin;
    internal Func<bool> MatchesContext { get; } = matchesContext;

    /// <summary>Requires a live bearer session verified by this deployment.</summary>
    public bool RequiresWorkerSession { get; init; }

    /// <summary>Freezes a replica edit against the deployment clock immediately before its authenticated POST.</summary>
    public Func<DateTimeOffset, CancellationToken, Task>? BeforeReplicaUpload { get; init; }
    private (DateTimeOffset Date, long Started)? _replicaClock;

    /// <summary>Whether the authorization handler prevented dispatch.</summary>
    public bool WasBlocked { get; private set; }

    /// <summary>Whether a feature edit was handed to the native transport.</summary>
    public bool WasFeatureEditDispatched { get; private set; }

    internal Func<Task>? BeforeFeatureEdit { get; } = beforeFeatureEdit;
    internal Func<Task>? BeforeAttachmentCommit { get; set; }

    /// <summary>Binds this replay request to the current async execution flow until disposed.</summary>
    public static IDisposable EnterAmbient(OrdinaryReplayRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var previous = Ambient.Value;
        Ambient.Value = request;
        return new AmbientScope(previous);
    }

    /// <summary>
    /// Wraps <paramref name="inner"/> so each request reads its <see cref="OrdinaryReplayRequest"/>
    /// from the active <see cref="EnterAmbient"/> scope, enabling reuse of underlying HTTP/gRPC channels
    /// while isolating per-operation guards and checkpoints. Fails closed when no scope is active.
    /// </summary>
    public static HttpMessageHandler BindAmbient(HttpMessageHandler inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        return new BoundHandler(null, inner);
    }

    /// <summary>Attaches local replay guards to each request using the host's authenticated native pipeline.</summary>
    public HttpMessageHandler Bind(HttpMessageHandler inner) => new BoundHandler(this, inner);

    internal void Reject(HttpRequestMessage? checkpointed = null)
    {
        WasBlocked = true;
        if (BeforeReplicaUpload is not null && checkpointed?.Method == HttpMethod.Post)
            throw new ReplicaSiteNotDispatchedException("Reconnect to the original layer and account before uploading.");
        throw new HttpRequestException("Reconnect to the original layer and sign in with the original account before syncing.");
    }

    internal Task CheckpointAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (BeforeReplicaUpload is { } freeze && request.Method == HttpMethod.Post)
            return freeze(FreshReplicaDate ?? throw new InvalidOperationException(
                "Reconnect to obtain the server time before uploading this edit."), ct);

        var path = request.RequestUri?.AbsolutePath;
        if (path?.EndsWith("/ApplyEdits", StringComparison.Ordinal) == true && BeforeFeatureEdit is { } feature)
        {
            return feature();
        }

        return path?.EndsWith("/CommitAttachmentUpload", StringComparison.Ordinal) == true
            && BeforeAttachmentCommit is { } attachment
            ? attachment() : Task.CompletedTask;
    }

    private DateTimeOffset? FreshReplicaDate => _replicaClock is { } sample
        && Stopwatch.GetElapsedTime(sample.Started) < TimeSpan.FromMinutes(1) ? sample.Date : null;

    internal void RecordDispatch(HttpRequestMessage request)
    {
        if (BeforeReplicaUpload is not null && request.Method == HttpMethod.Post)
        {
            if (FreshReplicaDate is null)
                throw new ReplicaSiteNotDispatchedException("Reconnect to obtain the server time before uploading this edit.");
            _replicaClock = null;
        }
        if (request.RequestUri?.AbsolutePath.EndsWith("/ApplyEdits", StringComparison.Ordinal) == true)
        {
            WasFeatureEditDispatched = true;
        }
    }

    private sealed class AmbientScope(OrdinaryReplayRequest? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Ambient.Value = previous;
            }
        }
    }

    private sealed class BoundHandler(OrdinaryReplayRequest? pinned, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var binding = pinned ?? Ambient.Value;
            if (binding is null)
            {
                throw new HttpRequestException("Reconnect to the original layer and sign in with the original account before syncing.");
            }

            if (!Uri.TryCreate(binding.NativeOrigin, UriKind.Absolute, out var expected)
                || request.RequestUri is not { IsAbsoluteUri: true } destination
                || !StringComparer.OrdinalIgnoreCase.Equals(expected.GetLeftPart(UriPartial.Authority),
                    destination.GetLeftPart(UriPartial.Authority))
                || (binding.RequiresWorkerSession && !EndpointSecurity.DeploymentBaseAddress(expected).IsBaseOf(destination)))
            {
                binding.Reject();
            }

            request.Options.Set(Option, binding);
            // Each upload has its own client. Its SDK metadata GET validates the frozen generation
            // before the upload POST. Ask the deployment for its current clock even after a restart.
            if (binding.BeforeReplicaUpload is null || request.Method != HttpMethod.Get)
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            binding._replicaClock = null;
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            var started = Stopwatch.GetTimestamp();
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode && response.Headers.Date is { } date
                && !(response.Headers.Age > TimeSpan.Zero))
                binding._replicaClock = (date, started);
            return response;
        }
    }
}
