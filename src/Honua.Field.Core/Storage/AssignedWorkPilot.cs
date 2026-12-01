// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Sync;
using Honua.Mobile.Offline.Tasks;
using Honua.Sdk.Field.Tasks;

namespace Honua.Field.Core.Storage;

/// <summary>Connects the signed-in Field session to its encrypted assigned-work partition.</summary>
public sealed class AssignedWorkPilot(
    IAuthSessionStore sessions,
    AuthSessionManager sessionManager,
    Func<CancellationToken, Task<MobileRecordStore>> openRecords,
    Func<HttpClient> createClient,
    Uri server,
    string serviceId)
{
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    /// <summary>Reads cached work for the specified active user without accessing the network.</summary>
    public async Task<AssignedWorkSnapshot> ReadAsync(string accountSubject, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var session = RequireActiveSession(accountSubject);
        return WorkScope(session) is null
            ? new AssignedWorkSnapshot([], [])
            : await UseAsync(accountSubject, (work, token) => work.ReadAsync(token), ct, session)
                .ConfigureAwait(false);
    }

    /// <summary>Persists a versioned transition for replay by the owning user.</summary>
    public Task QueueTransitionAsync(
        string accountSubject, Guid taskId, WorkTaskTransitionRequest request, CancellationToken ct = default) =>
        UseAsync<object?>(accountSubject, async (work, token) =>
        {
            await work.QueueTransitionAsync(taskId, request, token).ConfigureAwait(false);
            return null;
        }, ct);

    /// <summary>Persists a versioned completion for replay by the owning user.</summary>
    public Task QueueCompletionAsync(
        string accountSubject, Guid taskId, WorkTaskCompletionRequest request, CancellationToken ct = default) =>
        QueueCompletionWithAttachmentsAsync(accountSubject, taskId, request, [], ct);

    /// <summary>Retains local attachment references with the owning user's completion.</summary>
    public Task QueueCompletionWithAttachmentsAsync(
        string accountSubject, Guid taskId, WorkTaskCompletionRequest request,
        IReadOnlyList<AssignedAttachmentReference> attachments, CancellationToken ct = default) =>
        UseAsync<object?>(accountSubject, async (work, token) =>
        {
            await work.QueueCompletionWithAttachmentsAsync(taskId, request, attachments, token).ConfigureAwait(false);
            return null;
        }, ct);

    /// <summary>Queues an independent request linked to an existing asset for replay by the owning user.</summary>
    public Task QueueAssetRequestAsync(
        string accountSubject, WorkTaskAssetRequest request, CancellationToken ct = default) =>
        UseAsync<object?>(accountSubject, async (work, token) =>
        {
            await work.QueueAssetRequestAsync(request, token).ConfigureAwait(false);
            return null;
        }, ct);

    /// <summary>Replays pending commands, then refreshes assigned work when connected and signed in.</summary>
    public async Task SynchronizeAsync(bool online, CancellationToken ct = default)
    {
        if (!online || sessions.Current is not { } original)
        {
            return;
        }

        await _syncGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(original, sessions.Current))
            {
                return;
            }

            var session = await sessionManager.EnsureValidAsync(ct).ConfigureAwait(false);
            if (session is null || !ReferenceEquals(session, sessions.Current)
                || !string.Equals(original.UserId, session.UserId, StringComparison.Ordinal))
            {
                return;
            }

            if (WorkScope(session) is null)
            {
                using var http = AuthorizedClient(session);
                var profile = await FieldServerActorProfile.ResolveAsync(http, session.AccessToken, ct).ConfigureAwait(false);
                if (profile?.PersonalActorId is not { } ownerId)
                {
                    return;
                }

                session = await sessionManager.BindAssignedWorkAsync(session, server.AbsoluteUri, profile.ActorId, ownerId, ct)
                    .ConfigureAwait(false);
                if (session is null)
                {
                    return;
                }
            }

            await UseAsync<object?>(session.UserId, async (work, token) =>
            {
                await work.ReplayAsync(token).ConfigureAwait(false);
                await work.RefreshAsync(token).ConfigureAwait(false);
                return null;
            }, ct, session).ConfigureAwait(false);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<T> UseAsync<T>(
        string accountSubject, Func<OfflineAssignedWork, CancellationToken, Task<T>> action,
        CancellationToken ct, AuthSession? expectedSession = null)
    {
        var session = expectedSession ?? RequireActiveSession(accountSubject);
        var scope = WorkScope(session)
            ?? throw new InvalidOperationException("Assigned work requires a server-verified account.");

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var eventGate = new object();
        var observing = true;
        sessions.Changed += CancelIfSessionChanged;
        try
        {
            CancelIfSessionChanged(null, EventArgs.Empty);
            operation.Token.ThrowIfCancellationRequested();
            var records = await openRecords(operation.Token).ConfigureAwait(false);
            operation.Token.ThrowIfCancellationRequested();
            using var http = AuthorizedClient(session);
            var result = await action(records.CreateAssignedWork(new WorkTaskClient(http), scope), operation.Token)
                .ConfigureAwait(false);
            CancelIfSessionChanged(null, EventArgs.Empty);
            operation.Token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            sessions.Changed -= CancelIfSessionChanged;
            lock (eventGate)
            {
                observing = false;
            }
        }

        void CancelIfSessionChanged(object? sender, EventArgs args)
        {
            lock (eventGate)
            {
                if (observing && !ReferenceEquals(session, sessions.Current))
                {
                    operation.Cancel();
                }
            }
        }
    }

    private AuthSession RequireActiveSession(string accountSubject)
    {
        var session = sessions.Current;
        if (session is null || session.IsExpired(DateTimeOffset.UtcNow)
            || !string.Equals(accountSubject, session.UserId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Assigned work requires the active owning account.");
        }

        return session;
    }

    private AssignedWorkScope? WorkScope(AuthSession session)
    {
        var actor = session.AssignedWorkActorId;
        var owner = session.AssignedWorkOwnerId;
        if (!string.Equals(session.AssignedWorkServer, server.AbsoluteUri, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(owner))
        {
            return null;
        }

        // A legacy partition used the assignee alone. Prefixing the verified owner with that
        // assignee keeps all legacy queues separate, even if the server returns two identical IDs.
        return new AssignedWorkScope(server.AbsoluteUri, $"{actor}/{owner}", serviceId, actor);
    }

    private HttpClient AuthorizedClient(AuthSession session)
    {
        EndpointSecurity.EnsureSecureTransport(server);
        var http = createClient();
        http.BaseAddress = EndpointSecurity.DeploymentBaseAddress(server);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return http;
    }
}
