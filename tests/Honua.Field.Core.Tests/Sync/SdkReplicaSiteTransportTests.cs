// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_FIELD_REPLICA
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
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
        HttpClient OpenHttp() => new(connection, disposeHandler: false) { BaseAddress = new Uri("https://field.example/") };
        var transport = new SdkReplicaSiteTransport(OpenHttp, new("https://field.example", "water", 9));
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
        Assert.Equal("held-receipt", await transport.UploadSiteAsync(upload, default));
    }

    [Fact]
    public async Task A_deleted_site_checkpoints_then_downloads_a_recreated_row_from_the_same_replica()
    {
        var connection = new WorkerHandler(41, deleteSite: true);
        HttpClient OpenHttp() => new(connection, disposeHandler: false) { BaseAddress = new Uri("https://field.example/") };
        var transport = new SdkReplicaSiteTransport(OpenHttp, new("https://field.example", "water", 9));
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
        HttpClient OpenHttp() => new(connection, disposeHandler: false) { BaseAddress = new Uri("https://field.example/") };
        var transport = new SdkReplicaSiteTransport(OpenHttp, new("https://field.example", "water", 9));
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
        HttpClient OpenHttp() => new(connection, disposeHandler: false) { BaseAddress = new Uri("https://field.example/") };
        var transport = new SdkReplicaSiteTransport(OpenHttp, new("https://field.example", "water", 9));
        var stale = new ReplicaSiteEdit(41, "r1", 5, ReplicaSiteState.Uploading, "Frozen", "durable-upload", ObjectIdField: "FID");
        await Assert.ThrowsAsync<ReplicaSiteBaselineChangedException>(() => transport.UploadSiteAsync(stale, default));
        Assert.Equal(0, connection.Uploads);
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(5, false)]
    public async Task Refuses_non_advancing_or_regressing_replica_windows(long generation, bool incomplete)
    {
        var connection = new WorkerHandler(41, generation, incomplete);
        HttpClient OpenHttp() => new(connection, disposeHandler: false) { BaseAddress = new Uri("https://field.example/") };
        var transport = new SdkReplicaSiteTransport(OpenHttp, new("https://field.example", "water", 9));
        var edit = new ReplicaSiteEdit(41, "r1", 6, ReplicaSiteState.Downloading, "Pump", ObjectIdField: "FID");
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.DownloadSiteAsync(41, edit, default));
        Assert.Equal(new[] { "6" }, connection.RequestedGenerations);
    }

    [Fact]
    public async Task Releases_registration_when_initial_site_name_is_malformed()
    {
        var connection = new WorkerHandler(41, malformedSiteName: true);
        HttpClient OpenHttp() => new(connection, disposeHandler: false) { BaseAddress = new Uri("https://field.example/") };
        var transport = new SdkReplicaSiteTransport(OpenHttp, new("https://field.example", "water", 9));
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
        HttpClient OpenHttp() => new(connection, disposeHandler: false) { BaseAddress = new Uri("https://field.example/") };
        var transport = new SdkReplicaSiteTransport(OpenHttp, new("https://field.example", "water", 9));
        var upload = new ReplicaSiteEdit(41, "r1", 6, ReplicaSiteState.Uploading, "Pump", "durable-upload", ObjectIdField: "FID");
        if (editable)
            await Assert.ThrowsAsync<ReplicaSiteRejectedException>(() => transport.UploadSiteAsync(upload, default));
        else
            await Assert.ThrowsAsync<ReplicaSyncException>(() => transport.UploadSiteAsync(upload, default));
    }

    private sealed class WorkerHandler(long returnedId, long firstGeneration = 9, bool firstPageIncomplete = true,
        bool malformedSiteName = false, (HttpStatusCode Status, int Code)? uploadError = null, bool deleteSite = false,
        string? downloadResponse = null) : HttpMessageHandler
    {
        private long _registeredGeneration = 6;
        public bool Unregistered { get; private set; }
        public int Uploads { get; private set; }

        public List<string> RequestedGenerations { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("field.example", uri.Host);
            Assert.StartsWith("/rest/services/water/FeatureServer/", uri.AbsolutePath);
            var parameters = HttpUtility.ParseQueryString(request.Content is null ? uri.Query : await request.Content.ReadAsStringAsync(ct));
            string json;
            if (uri.AbsolutePath.EndsWith("/createReplica", StringComparison.Ordinal))
            {
                Assert.Equal("9", parameters["layers"]);
                Assert.Contains("FID=41", parameters["layerQueries"]);
                json = $$$"""{"replicaID":"r1","syncModel":"perReplica","serverGen":6,"layers":[{"id":9,"features":[{"attributes":{"fID":{{{returnedId}}},"site_name":{{{(malformedSiteName ? "false" : "\"Water station\"")}}}}}]}]}""";
            }
            else if (uri.AbsolutePath.EndsWith("/unRegisterReplica", StringComparison.Ordinal))
            {
                Assert.Equal("r1", parameters["replicaID"]);
                Unregistered = true;
                json = "{}";
            }
            else if (uri.AbsolutePath.EndsWith("/replicas/r1", StringComparison.Ordinal))
            {
                Assert.Equal(HttpMethod.Get, request.Method);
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
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
#endif
