// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_FIELD_ASSIGNED_PHOTO
using System.Text.Json;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Forms;
using Honua.Field.Core.Storage;
using Honua.Mobile.Offline.Tasks;
using Honua.Sdk.Field.Tasks;

namespace Honua.Field.Core.Tests.Storage;

public sealed partial class AssignedWorkPilotTests
{
    [Theory]
    [InlineData(true, false, false, null, false)]
    [InlineData(false, false, false, null, false)]
    [InlineData(true, true, false, null, true)]
    [InlineData(true, false, true, null, true)]
    [InlineData(true, false, true, "$name == 'survey'", false)]
    public async Task Preparing_an_assigned_form_checks_offline_and_location_policy(bool offlineEnabled,
        bool requiresGeometry, bool locationRequired, string? locationRelevance, bool rejectsLocation)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var task = new WorkTask
            {
                TaskId = Guid.NewGuid(), ServiceId = "assets", Assignee = "canonical-worker", AssetId = "hydrant-123",
                Type = "inspection", Status = "in_progress", Version = 2, Title = "Inspect hydrant",
                Form = new WorkTaskFormReference { FormId = "safety", Version = 2 }
            };
            var sessions = new AuthSessionStore();
            var manager = new AuthSessionManager(sessions, new MemoryPersistence());
            var records = await MobileRecordStore.OpenEncryptedAsync(Path.Combine(directory.FullName, "field.db"), "pilot-test-key");
            HttpResponseMessage Serve(HttpRequestMessage request)
            {
                if (IsIdentity(request))
                    return Identity("worker");
                if (request.RequestUri!.AbsolutePath == "/api/v1/forms/safety")
                    return Ok(new
                    {
                        formId = "safety", version = 2, status = "published",
                        package = new { formId = "safety", schemaVersion = "honua.form-package.v1",
                            offlinePolicy = new { enabled = offlineEnabled }, submitPolicy = new { requiresGeometry },
                            fields = new object[] { new { fieldId = "name", type = "text" },
                                new { fieldId = "position", type = "geometry", required = locationRequired,
                                    relevanceExpression = locationRelevance } } }
                    });
                return Ok(new WorkTaskPage { Items = [task] });
            }
            var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(records),
                () => new HttpClient(new TaskHandler(request => Task.FromResult(Serve(request)))),
                new Uri("https://tasks.test"), "assets") { MediaDirectory = Path.Combine(directory.FullName, "media") };
            await manager.SignInAsync(Session("worker"));
            await pilot.SynchronizeAsync(online: true);
            var owner = sessions.Current!;
            if (rejectsLocation)
            {
                var fresh = await Assert.ThrowsAsync<InvalidOperationException>(() => pilot.PrepareInspectionAsync(owner, task, online: true));
                var cached = await Assert.ThrowsAsync<InvalidOperationException>(() => pilot.PrepareInspectionAsync(owner, task, online: false));
                Assert.Contains("Ask the dispatcher", fresh.Message);
                Assert.Equal(fresh.Message, cached.Message);
            }
            else if (offlineEnabled)
            {
                Assert.Equal(2, (await pilot.PrepareInspectionAsync(owner, task, online: true)).Version);
                Assert.Equal(2, (await pilot.PrepareInspectionAsync(owner, task, online: false)).Version);
            }
            else
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => pilot.PrepareInspectionAsync(owner, task, online: true));
                Assert.Contains("does not permit offline capture", failure.Message);
                await Assert.ThrowsAsync<InvalidOperationException>(() => pilot.PrepareInspectionAsync(owner, task, online: false));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Reopened_assigned_inspection_replays_same_staged_photo_after_lost_completion_receipt()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var task = new WorkTask
            {
                TaskId = Guid.NewGuid(), ServiceId = "assets", Assignee = "canonical-worker", AssetId = "hydrant-123",
                Type = "inspection", Status = "in_progress", Version = 2, Title = "Inspect hydrant",
                Form = new WorkTaskFormReference { FormId = "safety", Version = 2 }
            };
            var command = Guid.NewGuid();
            var attachmentId = Guid.NewGuid();
            var uploads = 0;
            var completions = new List<string>();
            var media = Directory.CreateDirectory(Path.Combine(directory.FullName, "media"));
            string name = $"{Guid.NewGuid():N}.jpg";
            var path = Path.Combine(media.FullName, name);
            byte[] photo = [0xff, 0xd8, 0xd9];
            await File.WriteAllBytesAsync(path, photo);
            var submission = new PublishedFormSubmission("safety", JsonSerializer.Serialize(new
            {
                formVersion = 2, submittedAt = DateTimeOffset.UtcNow, values = new { name = "Hydrant 42" },
                attachments = new[] { new { partName = "file0", fieldId = "photo" } }
            }), [new SubmissionFile("file0", path, "image/jpeg", name)], "https://tasks.test");
            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                Assert.Equal("worker", request.Headers.Authorization?.Parameter);
                if (IsIdentity(request))
                    return Identity("worker");
                if (request.Method == HttpMethod.Get)
                    return Ok(new WorkTaskPage { Items = [task] });
                if (request.RequestUri!.AbsolutePath.EndsWith("/attachments", StringComparison.Ordinal))
                {
                    Assert.EndsWith($"/{task.TaskId}/attachments", request.RequestUri.AbsolutePath);
                    var parts = Assert.IsType<MultipartFormDataContent>(request.Content);
                    Assert.Equal("photo", await parts.First().ReadAsStringAsync());
                    Assert.Equal(photo, await parts.Last().ReadAsByteArrayAsync());
                    uploads++;
                    return Ok(new { attachmentId });
                }
                Assert.EndsWith($"/{task.TaskId}/completion", request.RequestUri.AbsolutePath);
                completions.Add(await request.Content!.ReadAsStringAsync());
                if (completions.Count == 1)
                    throw new HttpRequestException("Receipt lost after completing the inspection.");
                return Ok(new WorkTaskReceipt { CommandId = command, Outcome = "duplicate", Task = task with { Status = "completed", Version = 3 } });
            }

            var persistence = new MemoryPersistence();
            async Task<(AssignedWorkPilot Pilot, AuthSessionManager Manager, AuthSessionStore Sessions)> OpenAsync()
            {
                var sessions = new AuthSessionStore();
                var manager = new AuthSessionManager(sessions, persistence);
                await manager.RestoreAsync();
                var records = await MobileRecordStore.OpenEncryptedAsync(Path.Combine(directory.FullName, "field.db"), "pilot-test-key");
                return (new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(records),
                    () => new HttpClient(new TaskHandler(Serve)), new Uri("https://tasks.test"), "assets")
                    { MediaDirectory = media.FullName }, manager, sessions);
            }

            var (pilot, manager, sessions) = await OpenAsync();
            await manager.SignInAsync(Session("worker"));
            await pilot.SynchronizeAsync(online: true);
            foreach (var invalid in new int?[] { null, 0, 6 })
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    AssignedInspectionCapture.QueueAsync(pilot, sessions.Current!, task, 17, invalid, submission, command));
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AssignedInspectionCapture.QueueAsync(pilot, sessions.Current!, task with { Type = "service" },
                    17, 4, submission, command));
            Assert.Empty((await pilot.ReadAsync("worker")).Commands);
            await AssignedInspectionCapture.QueueAsync(pilot, sessions.Current!, task, 17, 4, submission, command);
            await pilot.SynchronizeAsync(online: false);
            Assert.Empty(completions);
            Assert.Equal(0, uploads);
            (pilot, _, _) = await OpenAsync();
            await Assert.ThrowsAsync<WorkTaskApiException>(() => pilot.SynchronizeAsync(online: true));
            (pilot, _, _) = await OpenAsync();
            var pending = Assert.Single((await pilot.ReadAsync("worker")).Commands);
            Assert.Equal(attachmentId, Assert.Single(pending.StagedAttachmentIds));
            await pilot.SynchronizeAsync(online: true);
            var done = Assert.Single((await pilot.ReadAsync("worker")).Commands);
            Assert.Equal(AssignedCommandStatus.Confirmed, done.Status);
            Assert.Equal("duplicate", done.Receipt?.Outcome);
            Assert.Equal(1, uploads);
            Assert.Equal(2, completions.Count);
            Assert.Equal(completions[0], completions[1]);
            using var payload = JsonDocument.Parse(completions[0]);
            Assert.Equal(attachmentId, payload.RootElement.GetProperty("attachments")[0].GetGuid());
            Assert.Equal(command, payload.RootElement.GetProperty("commandId").GetGuid());
            Assert.Equal("Hydrant 42", payload.RootElement.GetProperty("answers").GetProperty("name").GetString());
            Assert.Equal(4, payload.RootElement.GetProperty("condition").GetInt32());
            Assert.Equal(17, payload.RootElement.GetProperty("summaryRevision").GetInt64());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
#endif
