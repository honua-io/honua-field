// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Json;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Storage;
using Honua.Mobile.Offline.Tasks;
using Honua.Sdk.Field.Tasks;

namespace Honua.Field.Core.Tests.Storage;

public sealed partial class AssignedWorkPilotTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reopened_queue_replays_only_for_its_verified_owner_despite_equal_subject_and_assignee(bool switchByRefresh)
    {
        const string subject = "worker-7";
        const string actor = "portal:worker-7";
        var server = new Uri("https://tasks.test/deploy/");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var persistence = new MemoryPersistence();
            var path = Path.Combine(directory.FullName, "field.db");
            var taskA = new WorkTask
            {
                TaskId = Guid.NewGuid(), Assignee = actor, ServiceId = "assets",
                Type = "inspection", Status = "assigned", Title = "Inspect", Version = 1
            };
            var tasks = new Dictionary<string, WorkTask>
            {
                ["issuer-a"] = taskA, ["issuer-b"] = taskA with { TaskId = Guid.NewGuid() }
            };
            var commands = tasks.ToDictionary(entry => entry.Key, _ => Guid.NewGuid());
            var posts = new List<string>();
            var clock = new WorkerClock(DateTimeOffset.UtcNow);
            var firstExpiry = clock.GetUtcNow().AddHours(1);

            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                var credential = request.Headers.Authorization!.Parameter!;
                if (IsIdentity(request))
                    return Ok(new { actorId = actor, personalActorId = "personal:" + credential });
                var task = tasks[credential];
                if (request.Method == HttpMethod.Get)
                {
                    Assert.Contains("assignee=" + actor, Uri.UnescapeDataString(request.RequestUri!.Query));
                    return Ok(new WorkTaskPage { Items = [task] });
                }
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Contains(task.TaskId.ToString(), request.RequestUri!.AbsolutePath);
                var transition = await request.Content!.ReadFromJsonAsync<WorkTaskTransitionRequest>();
                Assert.Equal(commands[credential], transition!.CommandId);
                posts.Add(credential);
                tasks[credential] = task with { Status = "in_progress", Version = 2 };
                return Ok(new WorkTaskReceipt
                {
                    CommandId = transition.CommandId, Outcome = "accepted", Task = tasks[credential]
                });
            }

            async Task<(AuthSessionStore, AuthSessionManager, AssignedWorkPilot)> ReopenAsync()
            {
                var sessions = new AuthSessionStore();
                var manager = new AuthSessionManager(sessions, persistence,
                    (old, _) => Task.FromResult<AuthSession?>(old with
                    {
                        AccessToken = "issuer-b", ExpiresAtUtc = clock.GetUtcNow().AddHours(2)
                    }), clock);
                await manager.RestoreAsync();
                var records = await MobileRecordStore.OpenEncryptedAsync(path, "pilot-test-key");
                return (sessions, manager, new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(records),
                    () => new HttpClient(new TaskHandler(Serve)), server, "assets"));
            }

            async Task QueueAsync(AssignedWorkPilot pilot, string credential) =>
                await pilot.QueueTransitionAsync(subject, tasks[credential].TaskId, new WorkTaskTransitionRequest
                {
                    CommandId = commands[credential], ExpectedVersion = 1, Action = "start"
                });

            var (sessions, manager, pilot) = await ReopenAsync();
            await manager.SignInAsync(Session(subject) with
            {
                AccessToken = "issuer-a", RefreshToken = "refresh-token", ExpiresAtUtc = firstExpiry
            });
            await pilot.SynchronizeAsync(online: true);
            await QueueAsync(pilot, "issuer-a");
            (sessions, manager, pilot) = await ReopenAsync();
            var restoredA = await pilot.ReadAsync(subject);
            Assert.Equal(tasks["issuer-a"].TaskId, Assert.Single(restoredA.Tasks).TaskId);
            Assert.Equal(commands["issuer-a"], Assert.Single(restoredA.Commands).CommandId);

            if (switchByRefresh)
            {
                clock.UtcNow = firstExpiry.AddMinutes(-1);
                await manager.EnsureValidAsync();
            }
            else
            {
                await manager.SignInAsync(sessions.Current! with { AccessToken = "issuer-b" });
            }
            Assert.Empty((await pilot.ReadAsync(subject)).Tasks);
            await pilot.SynchronizeAsync(online: true);
            var initialB = await pilot.ReadAsync(subject);
            Assert.Equal(tasks["issuer-b"].TaskId, Assert.Single(initialB.Tasks).TaskId);
            Assert.Empty(initialB.Commands);
            Assert.Empty(posts);
            await QueueAsync(pilot, "issuer-b");
            (sessions, manager, pilot) = await ReopenAsync();
            var restoredB = await pilot.ReadAsync(subject);
            Assert.Equal(tasks["issuer-b"].TaskId, Assert.Single(restoredB.Tasks).TaskId);
            Assert.Equal(commands["issuer-b"], Assert.Single(restoredB.Commands).CommandId);
            await pilot.SynchronizeAsync(online: true);
            Assert.Equal(["issuer-b"], posts);

            await manager.SignOutAsync();
            await manager.SignInAsync(Session(subject) with
            {
                AccessToken = "issuer-a", ExpiresAtUtc = clock.GetUtcNow().AddHours(1)
            });
            await pilot.SynchronizeAsync(online: true);
            Assert.Equal(["issuer-b", "issuer-a"], posts);
            var finalA = await pilot.ReadAsync(subject);
            Assert.Equal(tasks["issuer-a"].TaskId, Assert.Single(finalA.Tasks).TaskId);
            var confirmedA = Assert.Single(finalA.Commands);
            Assert.Equal(commands["issuer-a"], confirmedA.CommandId);
            Assert.Equal(AssignedCommandStatus.Confirmed, confirmedA.Status);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Actor_only_legacy_rows_stay_intact_and_inaccessible_after_personal_identity_is_verified()
    {
        const string actor = "shared";
        var server = new Uri("https://tasks.test/");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "field.db");
            var legacyTask = new WorkTask
            {
                TaskId = Guid.NewGuid(), Assignee = actor, ServiceId = "assets",
                Type = "inspection", Status = "assigned", Title = "Previous inspection", Version = 1
            };
            var pending = new WorkTaskTransitionRequest { CommandId = Guid.NewGuid(), ExpectedVersion = 1, Action = "start" };
            using var legacyClient = new HttpClient(new TaskHandler(_ =>
                Task.FromResult(Ok(new WorkTaskPage { Items = [legacyTask] })))) { BaseAddress = server };
            var records = await MobileRecordStore.OpenEncryptedAsync(path, "pilot-test-key");
            var legacy = records.CreateAssignedWork(new WorkTaskClient(legacyClient),
                new AssignedWorkScope(server.AbsoluteUri, actor, "assets", actor));
            await legacy.RefreshAsync();
            await legacy.QueueTransitionAsync(legacyTask.TaskId, pending);

            var persistence = new MemoryPersistence();
            await persistence.SaveAsync(Session(actor) with
            {
                AssignedWorkServer = server.AbsoluteUri, AssignedWorkActorId = actor, VerifiedAccountId = actor
            });
            var sessions = new AuthSessionStore();
            var manager = new AuthSessionManager(sessions, persistence);
            await manager.RestoreAsync();
            string? personalOwner = null;
            var queries = 0;
            Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                if (IsIdentity(request))
                    return Task.FromResult(Ok(new { actorId = actor, personalActorId = personalOwner }));
                Assert.Equal(HttpMethod.Get, request.Method);
                queries++;
                return Task.FromResult(Ok(new WorkTaskPage { Items = [] }));
            }

            var reopened = await MobileRecordStore.OpenEncryptedAsync(path, "pilot-test-key");
            var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(reopened),
                () => new HttpClient(new TaskHandler(Serve)), server, "assets");
            Assert.Empty((await pilot.ReadAsync(actor)).Tasks);
            await Assert.ThrowsAsync<InvalidOperationException>(() => pilot.QueueTransitionAsync(actor, legacyTask.TaskId, pending));
            await pilot.SynchronizeAsync(online: true);
            Assert.Equal(0, queries);
            personalOwner = actor;
            await pilot.SynchronizeAsync(online: true);
            Assert.Equal(1, queries);
            var personal = await pilot.ReadAsync(actor);
            Assert.Empty(personal.Tasks);
            Assert.Empty(personal.Commands);
            var retained = await legacy.ReadAsync();
            Assert.Equal(legacyTask.TaskId, Assert.Single(retained.Tasks).TaskId);
            var command = Assert.Single(retained.Commands);
            Assert.Equal(pending.CommandId, command.CommandId);
            Assert.Equal(AssignedCommandStatus.Pending, command.Status);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class WorkerClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
