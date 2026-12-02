// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Storage;
using Honua.Mobile.Offline.Tasks;
using Honua.Sdk.Field.Tasks;

namespace Honua.Field.Core.Tests.Storage;

public sealed partial class AssignedWorkPilotTests
{
    [Fact]
    public async Task Cold_offline_start_restores_only_own_work_and_replays_the_same_command()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "field.db");
            var persistence = new MemoryPersistence();
            var sessions = new AuthSessionStore();
            var manager = new AuthSessionManager(sessions, persistence);
            await manager.SignInAsync(Session("worker"));
            var task = new WorkTask
            {
                TaskId = Guid.NewGuid(), ServiceId = "assets", Assignee = "canonical-worker",
                Type = "inspection", Status = "assigned", Version = 3, Title = "Inspect"
            };
            var commandId = Guid.NewGuid();
            var sends = 0;
            var requests = new List<string>();
            var started = task with { Version = 4, Status = "in_progress" };
            var conflictId = Guid.NewGuid();
            var serverConflict = false;
            var forceFailedRefresh = false;
            var malformedReceipt = false;
            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                sends++;
                var account = request.Headers.Authorization?.Parameter;
                if (IsIdentity(request))
                    return Identity(account);
                if (request.Method == HttpMethod.Get)
                {
                    Assert.Contains("assignee=canonical-" + account, request.RequestUri!.Query);
                    if (account != "worker")
                        return Ok(new WorkTaskPage { Items = [] });
                    if (forceFailedRefresh)
                        return request.RequestUri.Query.Contains("cursor=", StringComparison.Ordinal)
                            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                            : Ok(new WorkTaskPage { Items = [], NextCursor = "next" });
                    return Ok(new WorkTaskPage { Items = serverConflict ? [] : [requests.Count == 0 ? task : started] });
                }

                Assert.Equal("worker", account);
                requests.Add(await request.Content!.ReadAsStringAsync());
                if (requests.Count == 1)
                    throw new HttpRequestException("Receipt transport closed after commit.");
                if (serverConflict)
                {
                    var conflict = new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = JsonContent.Create(new { commandId = conflictId, currentVersion = 5, reason = "version_conflict" })
                    };
                    conflict.Headers.Add("Honua-Command-Outcome", "conflict");
                    return conflict;
                }

                return Ok(new WorkTaskReceipt
                {
                    Outcome = "duplicate", CommandId = commandId,
                    Task = malformedReceipt ? started with { TaskId = Guid.NewGuid() } : started
                });
            }

            AssignedWorkPilot Create(AuthSessionStore store, AuthSessionManager lifecycle, MobileRecordStore records) =>
                new(store, lifecycle, _ => Task.FromResult(records), () => new HttpClient(new TaskHandler(Serve)),
                    new Uri("https://tasks.test"), "assets");

            var pilot = Create(sessions, manager, await MobileRecordStore.OpenEncryptedAsync(path, "pilot-test-key"));
            await pilot.SynchronizeAsync(online: true);
            var initial = Assert.Single((await pilot.ReadAsync("worker")).Tasks);
            await pilot.QueueTransitionAsync("worker", initial.TaskId, new WorkTaskTransitionRequest
            {
                CommandId = commandId, ExpectedVersion = initial.Version, Action = "start"
            });
            var lostReceipt = await Assert.ThrowsAsync<WorkTaskApiException>(() => pilot.SynchronizeAsync(online: true));
            Assert.IsType<HttpRequestException>(lostReceipt.InnerException);

            var restarted = new AuthSessionStore("ignored-fallback");
            var restartManager = new AuthSessionManager(restarted, persistence);
            Assert.Equal("worker", (await restartManager.RestoreAsync())?.UserId);
            pilot = Create(restarted, restartManager, await MobileRecordStore.OpenEncryptedAsync(path, "pilot-test-key"));
            var beforeOffline = sends;
            await pilot.SynchronizeAsync(online: false);
            var offline = await pilot.ReadAsync("worker");
            Assert.Equal(beforeOffline, sends);
            Assert.Equal(initial.TaskId, Assert.Single(offline.Tasks).TaskId);
            Assert.Equal(AssignedCommandStatus.Pending, Assert.Single(offline.Commands).Status);

            await restartManager.SignInAsync(Session("another-worker"));
            Assert.Empty((await pilot.ReadAsync("another-worker")).Tasks);
            await Assert.ThrowsAsync<InvalidOperationException>(() => pilot.ReadAsync("worker"));
            await pilot.SynchronizeAsync(online: true);
            Assert.Single(requests);
            await restartManager.SignOutAsync();
            var signedOut = sends;
            await pilot.SynchronizeAsync(online: true);
            Assert.Equal(signedOut, sends);

            await restartManager.SignInAsync(Session("worker"));
            malformedReceipt = true;
            var invalidReceipt = await Assert.ThrowsAsync<WorkTaskApiException>(() => pilot.SynchronizeAsync(online: true));
            Assert.IsType<JsonException>(invalidReceipt.InnerException);
            malformedReceipt = false;
            var awaitingValidReceipt = await pilot.ReadAsync("worker");
            Assert.Equal(AssignedCommandStatus.Pending, Assert.Single(awaitingValidReceipt.Commands).Status);
            Assert.Equal(task.Version, Assert.Single(awaitingValidReceipt.Tasks).Version);
            forceFailedRefresh = true;
            var unavailable = await Assert.ThrowsAsync<WorkTaskApiException>(() => pilot.SynchronizeAsync(online: true));
            Assert.Equal((int)HttpStatusCode.ServiceUnavailable, unavailable.HttpStatus);
            forceFailedRefresh = false;
            var accepted = await pilot.ReadAsync("worker");
            var receipt = Assert.Single(accepted.Commands);
            Assert.Equal(AssignedCommandStatus.Confirmed, receipt.Status);
            Assert.Equal("duplicate", receipt.Receipt?.Outcome);
            Assert.Equal(started.Version, Assert.Single(accepted.Tasks).Version);
            Assert.Equal(3, requests.Count);
            Assert.All(requests, replay => Assert.Equal(requests[0], replay));

            serverConflict = true;
            await pilot.QueueTransitionAsync("worker", task.TaskId, new WorkTaskTransitionRequest
            {
                CommandId = conflictId, ExpectedVersion = started.Version, Action = "cancel"
            });
            await pilot.SynchronizeAsync(online: true);
            pilot = Create(restarted, restartManager, await MobileRecordStore.OpenEncryptedAsync(path, "pilot-test-key"));
            var evidence = await pilot.ReadAsync("worker");
            Assert.Empty(evidence.Tasks);
            var conflict = Assert.Single(evidence.Commands, command => command.CommandId == conflictId);
            Assert.Equal(AssignedCommandStatus.Conflict, conflict.Status);
            Assert.Equal(409, conflict.HttpStatus);
            Assert.Equal(5, conflict.CurrentVersion);
            Assert.False((await File.ReadAllBytesAsync(path)).AsSpan().StartsWith("SQLite format 3"u8));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Reopened_worker_session_keeps_reassigned_inspection_evidence_and_confirms_separate_asset_request()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var inspection = new WorkTask
            {
                TaskId = Guid.NewGuid(), ServiceId = "assets", Assignee = "canonical-worker", AssetId = "hydrant-123",
                Type = "inspection", Status = "in_progress", Version = 2, Title = "Inspect hydrant"
            };
            var create = new WorkTaskAssetRequest
            {
                TaskId = Guid.NewGuid(), CommandId = Guid.NewGuid(), ServiceId = "assets",
                ProfileId = Guid.NewGuid(), AssetId = "hydrant-123", Title = "Replace cap"
            };
            var completion = new WorkTaskCompletionRequest
            {
                CommandId = Guid.NewGuid(), ExpectedVersion = inspection.Version, Notes = "Cap is cracked",
                Answers = JsonSerializer.SerializeToElement(new { condition = "damaged" })
            };
            var photo = new AssignedAttachmentReference("field-photo-1");
            var createBodies = new List<string>();
            var networkCalls = 0;
            var submittedCommands = 0;
            var reassigned = false;

            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                networkCalls++;
                var account = request.Headers.Authorization?.Parameter;
                if (IsIdentity(request))
                    return Identity(account);
                if (request.Method == HttpMethod.Get)
                    return Ok(new WorkTaskPage { Items = account == "worker" && !reassigned ? [inspection] : [] });

                Assert.Equal("worker", account);
                Assert.Equal(HttpMethod.Post, request.Method);
                submittedCommands++;
                if (request.RequestUri!.AbsolutePath.EndsWith("/completion", StringComparison.Ordinal))
                {
                    Assert.EndsWith($"/{inspection.TaskId}/completion", request.RequestUri.AbsolutePath);
                    Assert.Contains(completion.Notes, await request.Content!.ReadAsStringAsync());
                    var conflict = new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = JsonContent.Create(new { commandId = completion.CommandId, currentVersion = 3, reason = "version_conflict" })
                    };
                    conflict.Headers.Add("Honua-Command-Outcome", "conflict");
                    reassigned = true;
                    return conflict;
                }

                Assert.EndsWith("/tasks", request.RequestUri.AbsolutePath);
                createBodies.Add(await request.Content!.ReadAsStringAsync());
                if (createBodies.Count == 1)
                    throw new HttpRequestException("Receipt lost after request creation.");

                return Ok(new WorkTaskReceipt
                {
                    CommandId = create.CommandId, Outcome = "duplicate",
                    Task = inspection with
                    {
                        TaskId = create.TaskId, Title = create.Title, ProfileId = create.ProfileId,
                        Type = "request", Status = "unassigned", Assignee = null, Version = 1
                    }
                });
            }

            var persistence = new MemoryPersistence();
            var path = Path.Combine(directory.FullName, "field.db");
            async Task<(AssignedWorkPilot Pilot, AuthSessionManager Manager)> OpenAsync()
            {
                var sessions = new AuthSessionStore();
                var manager = new AuthSessionManager(sessions, persistence);
                await manager.RestoreAsync();
                var records = await MobileRecordStore.OpenEncryptedAsync(path, "pilot-test-key");
                return (new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(records),
                    () => new HttpClient(new TaskHandler(Serve)), new Uri("https://tasks.test"), "assets"), manager);
            }

            var (pilot, manager) = await OpenAsync();
            await manager.SignInAsync(Session("worker"));
            await pilot.SynchronizeAsync(online: true);
            var beforeQueue = networkCalls;
            await pilot.QueueAssetRequestAsync("worker", create);
            await pilot.QueueCompletionWithAttachmentsAsync("worker", inspection.TaskId, completion, [photo]);
            await pilot.SynchronizeAsync(online: false);
            Assert.Equal(beforeQueue, networkCalls);
            await Assert.ThrowsAsync<WorkTaskApiException>(() => pilot.SynchronizeAsync(online: true));

            (pilot, manager) = await OpenAsync();
            var queued = await pilot.ReadAsync("worker");
            Assert.Equal(2, queued.Commands.Count);
            Assert.All(queued.Commands, command => Assert.Equal(AssignedCommandStatus.Pending, command.Status));
            await manager.SignInAsync(Session("other"));
            await pilot.SynchronizeAsync(online: true);
            Assert.Empty((await pilot.ReadAsync("other")).Commands);
            await Assert.ThrowsAsync<InvalidOperationException>(() => pilot.QueueAssetRequestAsync("worker", create));
            Assert.Single(createBodies);

            await manager.SignInAsync(Session("worker"));
            await pilot.SynchronizeAsync(online: true);
            (pilot, _) = await OpenAsync();
            var snapshot = await pilot.ReadAsync("worker");
#if HONUA_FIELD_ASSIGNED_PHOTO
            // Older captures have no readable native media reference and must remain recoverable.
            Assert.Equal(inspection.TaskId, Assert.Single(snapshot.Tasks).TaskId);
#else
            Assert.Empty(snapshot.Tasks);
#endif
            var created = Assert.Single(snapshot.Commands, command => command.TaskId == create.TaskId);
            Assert.Equal(AssignedCommandStatus.Confirmed, created.Status);
            Assert.Equal(create.CommandId, created.Receipt?.CommandId);
            Assert.Equal("duplicate", created.Receipt?.Outcome);
            Assert.Equal(create.TaskId, created.Receipt?.Task?.TaskId);
            Assert.Equal(create.ServiceId, created.Receipt?.Task?.ServiceId);
            Assert.Equal(create.ProfileId, created.Receipt?.Task?.ProfileId);
            Assert.Equal(create.AssetId, created.Receipt?.Task?.AssetId);
            Assert.Equal(2, createBodies.Count);
            Assert.Equal(createBodies[0], createBodies[1]);

            var retained = Assert.Single(snapshot.Commands, command => command.TaskId == inspection.TaskId);
            #if HONUA_FIELD_ASSIGNED_PHOTO
            Assert.Equal(AssignedCommandStatus.Pending, retained.Status);
            Assert.Null(retained.CurrentVersion);
#else
            Assert.Equal(AssignedCommandStatus.Conflict, retained.Status);
            Assert.Equal(3, retained.CurrentVersion);
#endif
            Assert.Equal(completion.Notes, retained.Completion?.Notes);
            Assert.Equal("damaged", retained.Completion?.Answers?.GetProperty("condition").GetString());
            Assert.Equal(photo, Assert.Single(retained.Attachments));
            var beforeRefresh = submittedCommands;
            await pilot.SynchronizeAsync(online: true);
            Assert.Equal(beforeRefresh, submittedCommands);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Reconnect_refreshes_the_owning_session_before_replaying_pending_work()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var records = await MobileRecordStore.OpenEncryptedAsync(Path.Combine(directory.FullName, "field.db"), "pilot-test-key");
            var sessions = new AuthSessionStore();
            var refreshed = Session("worker") with { AccessToken = "renewed" };
            var refreshes = 0;
            var canRefresh = false;
            var manager = new AuthSessionManager(sessions, new MemoryPersistence(), (_, _) =>
            {
                refreshes++;
                return Task.FromResult(canRefresh ? refreshed : null);
            });
            var expired = Session("worker") with
            {
                RefreshToken = "rotate", ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1)
            };
            var expiredEvents = 0;
            manager.SessionExpired += (_, _) => expiredEvents++;
            var task = new WorkTask
            {
                TaskId = Guid.NewGuid(), ServiceId = "assets", Assignee = "canonical-worker",
                Type = "inspection", Status = "in_progress", Version = 2, Title = "Inspect"
            };
            var commandId = Guid.NewGuid();
            var sent = new List<HttpMethod>();
            Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                if (IsIdentity(request))
                    return Task.FromResult(Identity(request.Headers.Authorization?.Parameter == "renewed"
                        ? "worker" : request.Headers.Authorization?.Parameter));
                if (request.Headers.Authorization?.Parameter == "worker")
                {
                    Assert.Equal(HttpMethod.Get, request.Method);
                    return Task.FromResult(Ok(new WorkTaskPage { Items = [task with { Status = "assigned", Version = 1 }] }));
                }
                Assert.Equal("renewed", request.Headers.Authorization?.Parameter);
                sent.Add(request.Method);
                return Task.FromResult(request.Method == HttpMethod.Get
                    ? Ok(new WorkTaskPage { Items = [task] })
                    : Ok(new WorkTaskReceipt { Outcome = "accepted", CommandId = commandId, Task = task }));
            }
            var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(records),
                () => new HttpClient(new TaskHandler(Serve)), new Uri("https://tasks.test"), "assets");

            await manager.SignInAsync(Session("worker"));
            await pilot.SynchronizeAsync(online: true);
            await pilot.QueueTransitionAsync("worker", task.TaskId, new WorkTaskTransitionRequest
            {
                CommandId = commandId, ExpectedVersion = 1, Action = "start"
            });
            await manager.SignInAsync(expired);
            await pilot.SynchronizeAsync(online: false);
            Assert.Equal(0, refreshes);
            await pilot.SynchronizeAsync(online: true);
            Assert.Equal(1, expiredEvents);
            Assert.Empty(sent);

            await manager.SignInAsync(Session("worker"));
            Assert.Empty((await pilot.ReadAsync("worker")).Commands);
            await manager.SignInAsync(expired);
            canRefresh = true;
            await pilot.SynchronizeAsync(online: true);
            Assert.Equal([HttpMethod.Post, HttpMethod.Get], sent);
            Assert.Equal(2, refreshes);
            Assert.Equal(AssignedCommandStatus.Confirmed, Assert.Single((await pilot.ReadAsync("worker")).Commands).Status);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Account_switch_during_refresh_does_not_publish_work_for_previous_account()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var records = await MobileRecordStore.OpenEncryptedAsync(Path.Combine(directory.FullName, "field.db"), "pilot-test-key");
            var sessions = new AuthSessionStore();
            var manager = new AuthSessionManager(sessions, new MemoryPersistence());
            var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstTask = new WorkTask
            {
                TaskId = Guid.NewGuid(), ServiceId = "assets", Assignee = "canonical-first",
                Type = "inspection", Status = "assigned", Version = 1, Title = "Inspect"
            };
            var secondTask = firstTask with { TaskId = Guid.NewGuid(), Assignee = "canonical-second" };
            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                if (IsIdentity(request))
                    return Identity(request.Headers.Authorization?.Parameter);
                if (request.Headers.Authorization?.Parameter == "first")
                {
                    began.SetResult();
                    await resumed.Task;
                    return Ok(new WorkTaskPage { Items = [firstTask] });
                }

                Assert.Equal("second", request.Headers.Authorization?.Parameter);
                return Ok(new WorkTaskPage { Items = [secondTask] });
            }

            var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(records),
                () => new HttpClient(new TaskHandler(Serve)), new Uri("https://tasks.test"), "assets");
            await manager.SignInAsync(Session("first"));
            var previousSync = pilot.SynchronizeAsync(online: true);
            await began.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await manager.SignInAsync(Session("second"));
            var currentSync = pilot.SynchronizeAsync(online: true);
            resumed.SetResult();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => previousSync);
            await currentSync;
            Assert.Equal(secondTask.TaskId, Assert.Single((await pilot.ReadAsync("second")).Tasks).TaskId);
            await manager.SignInAsync(Session("first"));
            Assert.Empty((await pilot.ReadAsync("first")).Tasks);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Same_login_name_without_a_verified_actor_cannot_open_or_sync_an_existing_partition()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var records = await MobileRecordStore.OpenEncryptedAsync(Path.Combine(directory.FullName, "field.db"), "pilot-test-key");
            var sessions = new AuthSessionStore();
            var manager = new AuthSessionManager(sessions, new MemoryPersistence());
            var task = new WorkTask
            {
                TaskId = Guid.NewGuid(), ServiceId = "assets", Assignee = "canonical-worker",
                Type = "inspection", Status = "assigned", Version = 1, Title = "Inspect"
            };
            var taskReads = 0;
            HttpResponseMessage Serve(HttpRequestMessage request)
            {
                if (IsIdentity(request))
                {
                    Assert.Equal("/deploy/field/api/v1/auth/session", request.RequestUri!.PathAndQuery);
                    Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                    return request.Headers.Authorization?.Parameter == "worker"
                        ? Identity("worker")
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                taskReads++;
                Assert.Equal("worker", request.Headers.Authorization?.Parameter);
                Assert.Contains("assignee=canonical-worker", request.RequestUri!.Query);
                return Ok(new WorkTaskPage { Items = [task] });
            }

            var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(records),
                () => new HttpClient(new TaskHandler(request => Task.FromResult(Serve(request)))),
                new Uri("https://tasks.test/deploy/field/"), "assets");
            await manager.SignInAsync(Session("worker"));
            await pilot.SynchronizeAsync(online: true);
            Assert.Equal(task.TaskId, Assert.Single((await pilot.ReadAsync("worker")).Tasks).TaskId);

            var wrongServer = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(records),
                () => throw new InvalidOperationException(), new Uri("https://other.test"), "assets");
            Assert.Empty((await wrongServer.ReadAsync("worker")).Tasks);
            await manager.SignInAsync(Session("worker") with { AccessToken = "other-identity" });
            await pilot.SynchronizeAsync(online: true);
            Assert.Empty((await pilot.ReadAsync("worker")).Tasks);
            await Assert.ThrowsAsync<InvalidOperationException>(() => pilot.QueueTransitionAsync("worker", task.TaskId,
                new WorkTaskTransitionRequest { CommandId = Guid.NewGuid(), ExpectedVersion = 1, Action = "start" }));
            Assert.Equal(1, taskReads);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static bool IsIdentity(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath.EndsWith("/api/v1/auth/session", StringComparison.Ordinal);

    private static HttpResponseMessage Identity(string? account) =>
        Ok(new { actorId = "canonical-" + account, personalActorId = "personal-" + account });

    private static AuthSession Session(string worker) => new()
    {
        UserId = worker, AccessToken = worker, ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
    };

    private static HttpResponseMessage Ok<T>(T payload) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };

    private sealed class TaskHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request);
    }

    private sealed class MemoryPersistence : ISessionPersistence
    {
        private string? _session;

        public Task<AuthSession?> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(AuthSessionSerializer.TryDeserialize(_session));

        public Task SaveAsync(AuthSession session, CancellationToken cancellationToken = default)
        {
            _session = AuthSessionSerializer.Serialize(session);
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            _session = null;
            return Task.CompletedTask;
        }
    }
}
