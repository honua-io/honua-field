// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Forms;
using Honua.Field.Core.Storage;
using Honua.Mobile.Offline.Tasks;
using Honua.Sdk.Field.Tasks;

namespace Honua.Field.Core.Tests.Storage;

public sealed class AssignedWorkServerTests
{
    [SkippableFact]
    public async Task Inspection_completion_is_confirmed_after_reopening_and_asset_request_is_independent()
    {
        var fixture = Environment.GetEnvironmentVariable("HONUA_ASSIGNED_WORK_FIXTURE");
        Skip.If(string.IsNullOrEmpty(fixture), "The assigned-work CI fixture is required.");
        var server = new Uri("https://127.0.0.1:5191");
        var fixturePath = fixture!;
        using var certificate = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(Path.Combine(fixturePath, "tls.crt")));
        using var credentials = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixturePath, "worker.json")));
        using var seed = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(fixturePath, "host-task.json")));
        var worker = credentials.RootElement.GetProperty("username").GetString()!;
        var taskId = seed.RootElement.GetProperty("taskId").GetGuid();
        var service = seed.RootElement.GetProperty("serviceId").GetString()!;
        var assignee = seed.RootElement.GetProperty("assignee").GetString();
        var profileId = seed.RootElement.GetProperty("profileId").GetGuid();
        var assetId = seed.RootElement.GetProperty("assetId").GetString()!;
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        HttpClientHandler Transport() => new()
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, presented, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
                && certificate.Equals(presented)
        };

        using var verifier = new HttpClient(Transport()) { BaseAddress = server };
        using var login = await verifier.PostAsync("/sharing/rest/generateToken", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["username"] = worker,
                ["password"] = credentials.RootElement.GetProperty("password").GetString()!,
                ["client"] = "requestip",
                ["f"] = "json"
            }));
        login.EnsureSuccessStatusCode();
        using var loginBody = await login.Content.ReadFromJsonAsync<JsonDocument>();
        var token = loginBody!.RootElement.GetProperty("token").GetString();
        Assert.NotNull(token);
        verifier.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

#if HONUA_FIELD_ASSIGNED_PHOTO
        var media = Directory.CreateDirectory(Path.Combine(fixturePath, "host-media"));
#endif
        async Task<(AssignedWorkPilot Pilot, AuthSessionManager Manager)> OpenAsync(
            Func<HttpClient>? createClient = null)
        {
            var sessions = new AuthSessionStore();
            var manager = new AuthSessionManager(sessions, new FileSessionPersistence(Path.Combine(fixturePath, "host-session.json")));
            await manager.RestoreAsync();
            var records = await MobileRecordStore.OpenEncryptedAsync(Path.Combine(fixturePath, "host-records.db"), key);
            var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(records),
                createClient ?? (() => new HttpClient(Transport())), server, service)
            {
#if HONUA_FIELD_ASSIGNED_PHOTO
                MediaDirectory = media.FullName
#endif
            };
            return (pilot, manager);
        }

        var completionId = Guid.NewGuid();
        WorkTaskReceipt? committed = null;
        var (pilot, manager) = await OpenAsync(() => new HttpClient(
            new DropCompletionReceipt(Transport(), receipt => committed = receipt)));
        await manager.SignInAsync(new AuthSession
        {
            UserId = worker,
            AccessToken = token,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(15)
        });
        await pilot.SynchronizeAsync(online: true);
        var assigned = Assert.Single((await pilot.ReadAsync(worker)).Tasks, task => task.TaskId == taskId);
        Assert.Equal("assigned", assigned.Status);
        Assert.Equal(assignee, assigned.Assignee);
        Assert.Equal(assetId, assigned.AssetId);
        await pilot.QueueTransitionAsync(worker, taskId, new WorkTaskTransitionRequest
        {
            CommandId = Guid.NewGuid(), ExpectedVersion = assigned.Version, Action = "start"
        });
        await pilot.SynchronizeAsync(online: true);
        var started = Assert.Single((await pilot.ReadAsync(worker)).Tasks, task => task.TaskId == taskId);
        Assert.Equal("in_progress", started.Status);
        Assert.Equal(assigned.Version + 1, started.Version);
        Assert.NotNull(started.Form);
#if HONUA_FIELD_ASSIGNED_PHOTO
        var original = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "inspection.png"));
        var name = $"{Guid.NewGuid():N}.png";
        var path = Path.Combine(media.FullName, name);
        await File.WriteAllBytesAsync(path, original);
        var submission = new PublishedFormSubmission(started.Form.FormId, JsonSerializer.Serialize(new
        {
            formVersion = started.Form.Version,
            submittedAt = DateTimeOffset.UtcNow,
            values = new { name = "Host gate inspection" },
            attachments = new[] { new { partName = "file0", fieldId = "photo" } }
        }), [new SubmissionFile("file0", path, "image/png", name)], server.AbsoluteUri);
        var owner = Assert.IsType<AuthSession>(await manager.EnsureValidAsync());
        await AssignedInspectionCapture.QueueAsync(pilot, owner, started, null, 3, submission, completionId);
#else
        await pilot.QueueCompletionAsync(worker, taskId, new WorkTaskCompletionRequest
        {
            CommandId = completionId,
            ExpectedVersion = started.Version,
            Form = started.Form,
            ObservedAt = DateTimeOffset.UtcNow,
            Condition = 3,
            Answers = JsonSerializer.SerializeToElement(new { name = "Host gate inspection" })
        });
#endif
        var lost = await Assert.ThrowsAsync<WorkTaskApiException>(() => pilot.SynchronizeAsync(online: true));
        Assert.IsType<HttpRequestException>(lost.InnerException);
        Assert.NotNull(committed);
        Assert.Equal("accepted", committed.Outcome);
        Assert.Equal(completionId, committed.CommandId);
        Assert.NotNull(committed.InspectionId);

        var serverTask = await verifier.GetFromJsonAsync<WorkTask>($"/api/v1/tasks/{taskId}");
        Assert.NotNull(serverTask);
        Assert.Equal("completed", serverTask.Status);
        Assert.Equal(started.Version + 1, serverTask.Version);

        var (reopened, _) = await OpenAsync();
        await reopened.SynchronizeAsync(online: false);
        var pending = Assert.Single((await reopened.ReadAsync(worker)).Commands, command => command.CommandId == completionId);
        Assert.Equal(AssignedCommandStatus.Pending, pending.Status);
#if HONUA_FIELD_ASSIGNED_PHOTO
        var photo = Assert.Single(pending.Attachments);
        var attachmentId = Assert.Single(pending.StagedAttachmentIds);
#endif
        await reopened.SynchronizeAsync(online: true);

        var request = new WorkTaskAssetRequest
        {
            CommandId = Guid.NewGuid(),
            TaskId = Guid.NewGuid(),
            ServiceId = service,
            ProfileId = profileId,
            AssetId = assetId,
            Title = "Independent asset service request"
        };
        await reopened.QueueAssetRequestAsync(worker, request);
        await reopened.SynchronizeAsync(online: true);
        var (offline, _) = await OpenAsync();
        var stored = await offline.ReadAsync(worker);
        var completion = Assert.Single(stored.Commands, command => command.CommandId == completionId);
        Assert.Equal(AssignedCommandStatus.Confirmed, completion.Status);
        Assert.Equal("duplicate", completion.Receipt?.Outcome);
#if HONUA_FIELD_ASSIGNED_PHOTO
        Assert.Equal(photo, Assert.Single(completion.Attachments));
        Assert.Equal(attachmentId, Assert.Single(completion.StagedAttachmentIds));
        var downloaded = await verifier.GetByteArrayAsync($"/api/v1/tasks/{taskId}/attachments/{attachmentId}");
        Assert.Equal(original, downloaded);
#endif
        Assert.Equal(committed.InspectionId, completion.Receipt?.InspectionId);
        Assert.Equal(serverTask.Version, completion.Receipt?.Task?.Version);

        var requestReceipt = Assert.Single(stored.Commands, command => command.CommandId == request.CommandId);
        Assert.Equal(AssignedCommandStatus.Confirmed, requestReceipt.Status);
        Assert.Equal("accepted", requestReceipt.Receipt?.Outcome);
        var created = await verifier.GetFromJsonAsync<WorkTask>($"/api/v1/tasks/{request.TaskId}");
        Assert.NotNull(created);
        Assert.Equal("request", created.Type);
        Assert.Equal("unassigned", created.Status);
        Assert.Equal(1, created.Version);
        Assert.Equal(profileId, created.ProfileId);
        Assert.Equal(assetId, created.AssetId);

        await File.WriteAllTextAsync(Path.Combine(fixturePath, "host-report.json"), JsonSerializer.Serialize(new
        {
            execution = "host-dotnet",
            taskId,
            completionCommandId = completionId,
            inspectionId = committed.InspectionId,
            expectedVersion = started.Version,
            completedVersion = serverTask.Version,
            replayOutcome = completion.Receipt!.Outcome,
            retainedLocalAttachmentReferences = completion.Attachments.Count,
#if HONUA_FIELD_ASSIGNED_PHOTO
            attachmentId,
            photoBytes = downloaded.Length,
            photoSha256 = Convert.ToHexStringLower(SHA256.HashData(downloaded)),
#endif
            requestTaskId = request.TaskId,
            requestCommandId = request.CommandId,
            requestOutcome = requestReceipt.Receipt!.Outcome
        }));
    }

    private sealed class DropCompletionReceipt(HttpMessageHandler transport, Action<WorkTaskReceipt> received)
        : DelegatingHandler(transport)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method != HttpMethod.Post || !request.RequestUri!.AbsolutePath.EndsWith("/completion", StringComparison.Ordinal))
                return response;

            using (response)
            {
                response.EnsureSuccessStatusCode();
                var receipt = await response.Content.ReadFromJsonAsync<WorkTaskReceipt>(cancellationToken);
                received(Assert.IsType<WorkTaskReceipt>(receipt));
            }
            throw new HttpRequestException("The fixture dropped the accepted completion receipt.");
        }
    }

    private sealed class FileSessionPersistence(string path) : ISessionPersistence
    {
        public async Task<AuthSession?> LoadAsync(CancellationToken cancellationToken = default) =>
            File.Exists(path) ? AuthSessionSerializer.TryDeserialize(await File.ReadAllTextAsync(path, cancellationToken)) : null;

        public Task SaveAsync(AuthSession session, CancellationToken cancellationToken = default) =>
            File.WriteAllTextAsync(path, AuthSessionSerializer.Serialize(session), cancellationToken);

        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            File.Delete(path);
            return Task.CompletedTask;
        }
    }
}
