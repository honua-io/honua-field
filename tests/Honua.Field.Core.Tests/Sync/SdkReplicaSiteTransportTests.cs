// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

#if HONUA_FIELD_REPLICA
using System.Net;
using System.Text;
using System.Web;
using Honua.Field.Core.Sync;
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
        var (id, generation) = await transport.CreateAsync(default);
        var edit = new ReplicaSiteEdit(41, id, generation, ReplicaSiteState.Downloading);
        Assert.Equal(6, generation);
        if (!matches)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => transport.DownloadSiteAsync(edit, default));
            return;
        }
        Assert.Equal(("Water station", 12L), await transport.DownloadSiteAsync(edit, default));
        Assert.Equal(new[] { "6", "9" }, connection.RequestedGenerations);
        var upload = edit with { State = ReplicaSiteState.Uploading, UploadId = "durable-upload", SiteName = "Pump" };
        Assert.Equal("held-receipt", await transport.UploadSiteAsync(upload, default));
    }

    [Theory]
    [InlineData(6, true)]
    [InlineData(5, false)]
    public async Task Refuses_non_advancing_or_regressing_replica_windows(long generation, bool incomplete)
    {
        var connection = new WorkerHandler(41, generation, incomplete);
        HttpClient OpenHttp() => new(connection, disposeHandler: false) { BaseAddress = new Uri("https://field.example/") };
        var transport = new SdkReplicaSiteTransport(OpenHttp, new("https://field.example", "water", 9));
        var edit = new ReplicaSiteEdit(41, "r1", 6, ReplicaSiteState.Downloading);
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.DownloadSiteAsync(edit, default));
        Assert.Equal(new[] { "6" }, connection.RequestedGenerations);
    }

    private sealed class WorkerHandler(long returnedId, long firstGeneration = 9, bool firstPageIncomplete = true) : HttpMessageHandler
    {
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
                json = """{"replicaID":"r1","syncModel":"perReplica","serverGen":6}""";
            }
            else if (uri.AbsolutePath.EndsWith("/9/query", StringComparison.Ordinal))
            {
                Assert.Equal("41", parameters["objectIds"]);
                Assert.Equal("objectid,site_name", parameters["outFields"]);
                json = """{"features":[{"attributes":{"objectid":OBJECT_ID,"site_name":"Water station"}}]}"""
                    .Replace("OBJECT_ID", returnedId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
            }
            else
            {
                Assert.EndsWith("/synchronizeReplica", uri.AbsolutePath);
                Assert.Equal("r1", parameters["replicaID"]);
                if (parameters["syncDirection"] == "upload")
                {
                    Assert.Equal("durable-upload", parameters["editsUploadID"]);
                    Assert.Equal("manualReview", parameters["conflictHandling"]);
                    json = """{"success":true,"appliedUpdates":0,"conflicts":[{"layerId":9,"objectId":41,"applied":false,"conflictId":"held-receipt"}]}""";
                }
                else
                {
                    Assert.Equal("download", parameters["syncDirection"]);
                    var generation = parameters["replicaServerGen"]!;
                    RequestedGenerations.Add(generation);
                    json = generation switch
                    {
                        "6" => $$"""{"serverGen":{{firstGeneration}},"exceededTransferLimit":{{(firstPageIncomplete ? "true" : "false")}}}""",
                        "9" => """{"serverGen":12}""",
                        _ => throw new InvalidOperationException("Unexpected generation window."),
                    };
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
#endif
