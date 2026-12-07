// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Sync;
using Honua.Sdk.Offline.Abstractions;
using Xunit;

namespace Honua.Field.Core.Tests.Sync;

public sealed class SdkReplicaSiteTransportTests
{
    [Theory]
    [InlineData(41, true)]
    [InlineData(42, false)]
    public async Task Downloads_only_requested_site_and_returns_held_receipt(long returnedId, bool matches)
    {
        var connection = new WorkerHandler(returnedId);
        var transport = CreateTransport(connection);
        if (!matches)
        {
            await Assert.ThrowsAsync<ReplicaSyncException>(() => transport.DownloadSiteAsync(41, null, default));
            Assert.True(connection.Unregistered);
            return;
        }
        var snapshot = await transport.DownloadSiteAsync(41, null, default);
        Assert.Equal(new ReplicaSiteSnapshot("r1", 6, "Water station", "FID"), snapshot);
        Assert.Empty(connection.RequestedGenerations);
        var edit = new ReplicaSiteEdit(41, snapshot.ReplicaId, snapshot.Generation, ReplicaSiteState.Downloading,
            snapshot.SiteName, ObjectIdField: snapshot.ObjectIdField);
        var refreshed = await transport.DownloadSiteAsync(41, edit, default);
        Assert.Equal(new ReplicaSiteSnapshot("r1", 12, "Pump rebuilt", "FID"), refreshed);
        Assert.Equal(new[] { "6", "9" }, connection.RequestedGenerations);
        var upload = edit with { Generation = refreshed.Generation, State = ReplicaSiteState.Uploading, UploadId = "durable-upload", SiteName = "Pump" };
        DateTimeOffset? checkpoint = null;
        var receipt = await transport.UploadSiteAsync(upload, (date, _) =>
        {
            Assert.Equal(0, connection.Uploads);
            checkpoint = date;
            return Task.CompletedTask;
        }, default);
        Assert.Equal(connection.ServerDate, checkpoint);
        Assert.Equal("held-receipt", receipt);
    }

    [Fact]
    public async Task A_deleted_site_checkpoints_then_downloads_a_recreated_row_from_the_same_replica()
    {
        var connection = new WorkerHandler(41, deleteSite: true);
        var transport = CreateTransport(connection);
        var edit = new ReplicaSiteEdit(41, "r1", 9, ReplicaSiteState.Downloading, "Pump", ObjectIdField: "FID");
        Assert.Equal(new ReplicaSiteSnapshot("r1", 12, null, "FID"), await transport.DownloadSiteAsync(41, edit, default));
        var removed = edit with { SiteName = null, Generation = 12 };
        Assert.Equal(new ReplicaSiteSnapshot("r1", 13, "Restored", "FID"), await transport.DownloadSiteAsync(41, removed, default));
        Assert.Equal(new[] { "9", "12" }, connection.RequestedGenerations);
    }

    [Theory]
    [InlineData("""{"attributes":{"FID":41,"site_name":"Replacement"}}""", true)]
    [InlineData("""{"attributes":{"FID":41}}""", false)]
    [InlineData("""{"attributes":{"FID":42,"fid":41,"site_name":"Replacement"}}""", false)]
    [InlineData("""{"attributes":{"FID":41,"site_name":"Old","SITE_NAME":"Replacement"}}""", false)]
    public async Task Same_page_replacement_requires_a_complete_site(string feature, bool complete)
    {
        var response = $$$"""{"serverGen":12,"edits":[{"id":9,"deleteIds":[41],"addFeatures":[{{{feature}}}]}]}""";
        var connection = new WorkerHandler(41, downloadResponse: response);
        var transport = CreateTransport(connection);
        var applied = new ReplicaSiteEdit(41, "r1", 9, ReplicaSiteState.Applied, "Original", ObjectIdField: "FID");
        if (complete)
            Assert.Equal(new ReplicaSiteSnapshot("r1", 12, "Replacement", "FID"), await transport.DownloadSiteAsync(41, applied, default));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => transport.DownloadSiteAsync(41, applied, default));
    }

    [Fact]
    public async Task A_stale_queued_generation_prevents_upload_before_any_edit_is_posted()
    {
        var connection = new WorkerHandler(41);
        var transport = CreateTransport(connection);
        var stale = new ReplicaSiteEdit(41, "r1", 5, ReplicaSiteState.Uploading, "Frozen", "durable-upload", ObjectIdField: "FID");
        await Assert.ThrowsAsync<ReplicaSiteBaselineChangedException>(() => transport.UploadSiteAsync(stale, (_, _) => throw new InvalidOperationException("Unexpected dispatch."), default));
        Assert.Equal(0, connection.Uploads);
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(5, false)]
    public async Task Refuses_non_advancing_or_regressing_replica_windows(long generation, bool incomplete)
    {
        var connection = new WorkerHandler(41, generation, incomplete);
        var transport = CreateTransport(connection);
        var edit = new ReplicaSiteEdit(41, "r1", 6, ReplicaSiteState.Downloading, "Pump", ObjectIdField: "FID");
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.DownloadSiteAsync(41, edit, default));
        Assert.Equal(new[] { "6" }, connection.RequestedGenerations);
    }

    [Fact]
    public async Task Releases_registration_when_initial_site_name_is_malformed()
    {
        var connection = new WorkerHandler(41, malformedSiteName: true);
        var transport = CreateTransport(connection);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.DownloadSiteAsync(41, null, default));
        Assert.True(connection.Unregistered);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, 413, true)]
    [InlineData(HttpStatusCode.OK, 413, true)]
    [InlineData(HttpStatusCode.InternalServerError, 500, false)]
    public async Task Only_a_definitive_size_rejection_returns_the_worker_to_editing(
        HttpStatusCode status, int code, bool editable)
    {
        var connection = new WorkerHandler(41, uploadError: (status, code));
        var transport = CreateTransport(connection);
        var upload = new ReplicaSiteEdit(41, "r1", 6, ReplicaSiteState.Uploading, "Pump", "durable-upload", ObjectIdField: "FID");
        if (editable)
            await Assert.ThrowsAsync<ReplicaSiteRejectedException>(() => transport.UploadSiteAsync(upload, static (_, _) => Task.CompletedTask, default));
        else
            await Assert.ThrowsAsync<ReplicaSyncException>(() => transport.UploadSiteAsync(upload, static (_, _) => Task.CompletedTask, default));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 120)]
    public async Task A_missing_or_cached_deployment_clock_prevents_freezing_and_posting(bool hasDate, int ageSeconds)
    {
        var connection = new WorkerHandler(41) { CacheAge = TimeSpan.FromSeconds(ageSeconds) };
        if (!hasDate)
            connection.ServerDate = null;
        var transport = CreateTransport(connection);
        var edit = new ReplicaSiteEdit(41, "r1", 6, ReplicaSiteState.Saved, "Pump", "durable-upload", ObjectIdField: "FID");
        var checkpoints = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.UploadSiteAsync(edit, (_, _) =>
        {
            checkpoints++;
            return Task.CompletedTask;
        }, default));
        Assert.Equal(0, checkpoints);
        Assert.Equal(0, connection.Uploads);
    }

    [Fact]
    public async Task Signing_out_during_a_checkpoint_reports_that_the_post_was_never_sent()
    {
        var connection = new WorkerHandler(41);
        bool signedIn = true;
        var transport = CreateTransport(connection, () => signedIn);
        var edit = new ReplicaSiteEdit(41, "r1", 6, ReplicaSiteState.Saved, "Pump", "durable-upload", ObjectIdField: "FID");
        await Assert.ThrowsAsync<ReplicaSiteNotDispatchedException>(() => transport.UploadSiteAsync(edit, (_, _) =>
        {
            signedIn = false;
            return Task.CompletedTask;
        }, default));
        Assert.Equal(0, connection.Uploads);
    }

    private static SdkReplicaSiteTransport CreateTransport(WorkerHandler connection, Func<bool>? matches = null)
    {
        const string origin = "https://field.example/";
        var sessions = new AuthSessionStore();
        sessions.Set(new AuthSession
        {
            UserId = "worker", AccessToken = "worker-bearer", ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
            VerifiedReplicaActorId = "worker-id", VerifiedReplicaDeployment = origin,
        });
        var principal = AuthHeaderHandler.CaptureReplicaPrincipal(sessions.Current, origin, DateTimeOffset.UtcNow)!;
        HttpClient OpenHttp(Func<DateTimeOffset, CancellationToken, Task>? beforePost)
        {
            var binding = new OrdinaryReplayRequest(principal, origin, matches ?? (() => true))
            {
                RequiresWorkerSession = true, BeforeReplicaUpload = beforePost,
            };
            return new HttpClient(binding.Bind(new AuthHeaderHandler(sessions) { InnerHandler = connection }))
            {
                BaseAddress = new Uri(origin),
            };
        }
        return new SdkReplicaSiteTransport(OpenHttp, new(origin, "water", 9));
    }

    [Fact]
    public async Task GetConflictReceiptAsync_parses_owner_scoped_receipt_and_rejects_mismatched_payloads()
    {
        var connection = new WorkerHandler(41)
        {
            ConflictReceiptResponse = """{"conflictId":"held-receipt","replicaID":"r1","layerId":9,"objectId":41,"status":"resolved","resolved":true,"detectedAt":1700000000000,"resolvedAt":1700000005000,"resolvedServerGeneration":12}""",
        };
        var transport = CreateTransport(connection);
        var held = new ReplicaSiteEdit(41, "r1", 6, ReplicaSiteState.Held, "Worker rejected name", "durable-upload", "held-receipt", ObjectIdField: "FID");

        var receipt = await transport.GetConflictReceiptAsync(held, default);
        Assert.Equal(new ReplicaSiteConflictReceipt("held-receipt", "r1", 41, ReplicaSiteConflictStatus.Resolved, 12), receipt);

        connection.ConflictReceiptResponse = """{"conflictId":"other-conflict","replicaID":"r1","layerId":9,"objectId":41,"status":"resolved","resolved":true,"detectedAt":1700000000000}""";
        await Assert.ThrowsAsync<ReplicaSyncException>(() => transport.GetConflictReceiptAsync(held, default));

        connection.ConflictReceiptResponse = """{"conflictId":"held-receipt","replicaID":"r1","layerId":9,"objectId":41,"status":"pending","resolved":true,"detectedAt":1700000000000}""";
        await Assert.ThrowsAsync<ReplicaSyncException>(() => transport.GetConflictReceiptAsync(held, default));

        connection.ConflictReceiptResponse = """{"conflictId":"held-receipt","replicaID":"r1","layerId":9,"objectId":41,"status":"pending","resolved":false}""";
        await Assert.ThrowsAsync<ReplicaSyncException>(() => transport.GetConflictReceiptAsync(held, default));

        connection.ConflictReceiptResponse = """{"conflictId":"held-receipt","replicaID":"r1","layerId":9,"objectId":41,"status":"pending","resolved":false,"detectedAt":1700000000000,"resolvedAt":1700000005000}""";
        await Assert.ThrowsAsync<ReplicaSyncException>(() => transport.GetConflictReceiptAsync(held, default));

        connection.ConflictReceiptResponse = "{not-valid-json";
        await Assert.ThrowsAsync<ReplicaSyncException>(() => transport.GetConflictReceiptAsync(held, default));
    }

    [Fact]
    public async Task Refreshing_held_site_with_no_delta_fetches_authoritative_server_state_without_leaking_a_new_replica()
    {
        var connection = new WorkerHandler(41, downloadResponse: """{"serverGen":9,"edits":[]}""");
        var transport = CreateTransport(connection);
        var held = new ReplicaSiteEdit(41, "r1", 6, ReplicaSiteState.Held, "Withheld local draft", "durable-upload", "held-receipt", ObjectIdField: "FID");

        var snapshot = await transport.DownloadSiteAsync(41, held, default);
        Assert.Equal("Authoritative station", snapshot.SiteName);
        Assert.Equal("r1", snapshot.ReplicaId);
        Assert.Equal(9, snapshot.Generation);
        Assert.Equal(0, connection.CreatedReplicas);
        Assert.Equal(1, connection.AuthoritativeQueries);
    }

    private sealed class WorkerHandler(long returnedId, long firstGeneration = 9, bool firstPageIncomplete = true,
        bool malformedSiteName = false, (HttpStatusCode Status, int Code)? uploadError = null, bool deleteSite = false,
        string? downloadResponse = null) : HttpMessageHandler
    {
        public string? ConflictReceiptResponse { get; set; }
        public DateTimeOffset? ServerDate { get; set; } = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        public TimeSpan? CacheAge { get; init; }
        private long _registeredGeneration = 6;
        public bool Unregistered { get; private set; }
        public int CreatedReplicas { get; private set; }
        public int AuthoritativeQueries { get; private set; }
        public int Uploads { get; private set; }

        public List<string> RequestedGenerations { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("worker-bearer", request.Headers.Authorization?.Parameter);
            Assert.Equal("field.example", uri.Host);
            Assert.StartsWith("/rest/services/water/FeatureServer/", uri.AbsolutePath);
            var parameters = HttpUtility.ParseQueryString(request.Content is null ? uri.Query : await request.Content.ReadAsStringAsync(ct));
            string json;
            if (uri.AbsolutePath.EndsWith("/createReplica", StringComparison.Ordinal))
            {
                CreatedReplicas++;
                Assert.Equal("9", parameters["layers"]);
                Assert.Contains("FID=41", parameters["layerQueries"]);
                json = $$$"""{"replicaID":"r1","syncModel":"perReplica","serverGen":6,"layers":[{"id":9,"features":[{"attributes":{"fID":{{{returnedId}}},"site_name":{{{(malformedSiteName ? "false" : "\"Water station\"")}}}}}]}]}""";
            }
            else if (uri.AbsolutePath.EndsWith("/9/query", StringComparison.Ordinal))
            {
                AuthoritativeQueries++;
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("41", parameters["objectIds"]);
                json = """{"features":[{"attributes":{"FID":41,"site_name":"Authoritative station"}}]}""";
            }
            else if (uri.AbsolutePath.EndsWith("/unRegisterReplica", StringComparison.Ordinal))
            {
                Assert.Equal("r1", parameters["replicaID"]);
                Unregistered = true;
                json = "{}";
            }
            else if (uri.AbsolutePath.Contains("/replicas/r1/conflicts/", StringComparison.Ordinal))
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.True(request.Headers.CacheControl?.NoCache);
                Assert.True(request.Headers.CacheControl?.NoStore);
                json = ConflictReceiptResponse ?? """{"conflictId":"held-receipt","replicaID":"r1","layerId":9,"objectId":41,"status":"pending","resolved":false,"detectedAt":1700000000000}""";
            }
            else if (uri.AbsolutePath.EndsWith("/replicas/r1", StringComparison.Ordinal))
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.True(request.Headers.CacheControl?.NoCache);
                Assert.True(request.Headers.CacheControl?.NoStore);
                json = $$"""{"replicaID":"r1","syncModel":"perReplica","replicaServerGen":{{_registeredGeneration}}}""";
            }
            else if (uri.AbsolutePath.EndsWith("/9", StringComparison.Ordinal))
                json = """{"id":9,"name":"Sites","objectIdField":"FID","fields":[{"name":"FID","type":"esriFieldTypeOID"}]}""";
            else
            {
                Assert.EndsWith("/synchronizeReplica", uri.AbsolutePath);
                Assert.Equal("r1", parameters["replicaID"]);
                if (parameters["syncDirection"] == "upload")
                {
                    Uploads++;
                    Assert.Equal("durable-upload", parameters["editsUploadID"]);
                    Assert.Equal("manualReview", parameters["conflictHandling"]);
                    Assert.Contains("\"FID\":41", parameters["edits"]);
                    if (uploadError is { } error)
                        return new HttpResponseMessage(error.Status) { Content = new StringContent(
                            $$$"""{"error":{"code":{{{error.Code}}},"message":"Upload rejected"}}""", Encoding.UTF8, "application/json") };
                    json = """{"replicaID":"r1","syncDirection":"upload","editsUploadID":"durable-upload","success":true,"appliedAdds":0,"appliedDeletes":0,"appliedUpdates":0,"conflicts":[{"editIndex":0,"layerId":9,"objectId":41,"applied":false,"conflictId":"held-receipt"}]}""";
                }
                else
                {
                    Assert.Equal("download", parameters["syncDirection"]);
                    var generation = parameters["replicaServerGen"]!;
                    RequestedGenerations.Add(generation);
                    json = downloadResponse ?? generation switch
                    {
                        "6" => $$"""{"serverGen":{{firstGeneration}},"exceededTransferLimit":{{(firstPageIncomplete ? "true" : "false")}}}""",
                        "9" when deleteSite => """{"serverGen":12,"edits":[{"id":9,"deleteIds":[41]}]}""",
                        "12" when deleteSite => """{"serverGen":13,"edits":[{"id":9,"addFeatures":[{"attributes":{"FID":41,"site_name":"Restored"}}]}]}""",
                        "9" => """{"serverGen":12,"edits":[{"id":9,"updateFeatures":[{"attributes":{"FID":41,"site_name":"Pump rebuilt"}}]}]}""",
                        _ => throw new InvalidOperationException("Unexpected generation window."),
                    };
                    using var page = JsonDocument.Parse(json);
                    _registeredGeneration = page.RootElement.GetProperty("serverGen").GetInt64();
                }
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            response.Headers.Date = ServerDate;
            response.Headers.Age = CacheAge;
            return response;
        }
    }
}
