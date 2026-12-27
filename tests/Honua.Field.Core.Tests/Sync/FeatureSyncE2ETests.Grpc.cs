// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Geospatial.V1;
using Google.Protobuf;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Field.Presentation.Sync;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Tests.Sync;

public partial class FeatureSyncE2ETests
{
    private static readonly string? GrpcServerUrl = Environment.GetEnvironmentVariable("HONUA_E2E_GRPC_SERVER");

    [SkippableFact]
    public Task Geo_grpc_single_add_lost_receipt_is_held_after_reopen()
        => VerifyGeoGrpcLostReceiptAsync(rowCount: 1, useBatch: false);

    [SkippableFact]
    public Task Geo_grpc_batch_add_lost_receipt_is_held_after_reopen()
        => VerifyGeoGrpcLostReceiptAsync(rowCount: 2, useBatch: true);

    [SkippableFact]
    public async Task Geo_grpc_projected_layer_uses_rest_for_wgs84_adds()
    {
        Skip.IfNot(Enabled && !string.IsNullOrWhiteSpace(GrpcServerUrl),
            "HONUA_E2E_SERVER and HONUA_E2E_GRPC_SERVER are required for live Geo gRPC tests.");

        var target = Target with { LayerId = 68930 };
        using var wire = new DropCommittedGrpcAddResponse();
        using var grpcHttp = Authed(wire);
        using var rest = new ObserveRestEdits();
        using var restHttp = Authed(rest);
        using var readHttp = Authed();
        var sync = new GeoServicesFeatureSync(restHttp, retryPolicy: FeatureSyncRetryPolicy.None,
            grpcHttp: grpcHttp, grpcDevelopmentBaseAddress: new Uri(GrpcServerUrl!));
        var markers = Enumerable.Range(0, 3).Select(_ => Marker()).ToArray();
        var records = markers
            .Select(marker => Site(marker, record => record.Location = new FieldGeoPoint(47, -122)))
            .ToArray();
        var createdObjectIds = new List<long>();

        try
        {
            var single = await sync.SubmitAsync(records[0], target);
            var batch = await sync.SubmitBatchAsync(records[1..], target);

            Assert.Equal(2, batch.Count);
            var allResults = batch.Prepend(single).ToArray();
            foreach (var result in allResults)
            {
                Assert.Equal(single.Success, result.Success);
                if (result.ObjectId is { } id && id > 0)
                {
                    createdObjectIds.Add(id);
                }
            }

            Assert.Empty(wire.Edits);
            Assert.Collection(rest.Edits,
                singleEdit => AssertProjectedLayerEdit(singleEdit, expectedAdds: 1),
                batchEdit => AssertProjectedLayerEdit(batchEdit, expectedAdds: 2));

            if (!single.Success)
            {
                // Older pinned servers (e.g. 5dd0f7824ae) reject mismatched edit SRIDs instead of reprojecting.
                foreach (var result in allResults)
                {
                    Assert.Null(result.ObjectId);
                    Assert.Contains("spatial reference", result.Error, StringComparison.OrdinalIgnoreCase);
                }

                using var persisted = JsonDocument.Parse(await readHttp.GetStringAsync(
                    $"{target.QueryUrl}?f=json&where=1%3D1&returnCountOnly=true"));
                Assert.Equal(0, persisted.RootElement.GetProperty("count").GetInt32());
                return;
            }

            // Newer servers (FeatureServerEditsHandler.ConvertEditGeometryToLayerWkbAsync) project 4326 -> 3857.
            Assert.Equal(3, createdObjectIds.Count);
            const double expectedX = -13_580_977.876_779;
            const double expectedY = 5_942_074.072_431;
            foreach (var marker in markers)
            {
                var queryUrl = $"{target.QueryUrl}?f=json&where=site_name%3D%27{marker}%27&outFields=*&outSR=3857&returnGeometry=true";
                using var doc = JsonDocument.Parse(await readHttp.GetStringAsync(queryUrl));
                var feature = Assert.Single(doc.RootElement.GetProperty("features").EnumerateArray());
                var geometry = feature.GetProperty("geometry");
                Assert.InRange(geometry.GetProperty("x").GetDouble(), expectedX - 1.0, expectedX + 1.0);
                Assert.InRange(geometry.GetProperty("y").GetDouble(), expectedY - 1.0, expectedY + 1.0);
                if (doc.RootElement.TryGetProperty("spatialReference", out var sr)
                    && sr.TryGetProperty("wkid", out var wkid))
                {
                    Assert.Equal(3857, wkid.GetInt32());
                }
            }
        }
        finally
        {
            var cleanup = new GeoServicesFeatureSync(readHttp, preferGrpc: false);
            foreach (var objectId in createdObjectIds.Distinct())
            {
                var deleted = await cleanup.DeleteAsync(objectId, target);
                Assert.True(deleted.Success, deleted.Error);
            }
        }

        void AssertProjectedLayerEdit((Uri Url, string Form) edit, int expectedAdds)
        {
            Assert.Equal(new Uri(target.ApplyEditsUrl).AbsolutePath, edit.Url.AbsolutePath);
            var adds = Assert.Single(edit.Form.Split('&'), entry => entry.StartsWith("adds=", StringComparison.Ordinal));
            using var features = JsonDocument.Parse(WebUtility.UrlDecode(adds["adds=".Length..]));
            Assert.Equal(expectedAdds, features.RootElement.GetArrayLength());
            foreach (var feature in features.RootElement.EnumerateArray())
            {
                var geometry = feature.GetProperty("geometry");
                Assert.Equal(-122, geometry.GetProperty("x").GetDouble());
                Assert.Equal(47, geometry.GetProperty("y").GetDouble());
                Assert.Equal(4326, geometry.GetProperty("spatialReference").GetProperty("wkid").GetInt32());
            }
        }
    }

    private static async Task VerifyGeoGrpcLostReceiptAsync(int rowCount, bool useBatch)
    {
        Skip.IfNot(Enabled && !string.IsNullOrWhiteSpace(GrpcServerUrl),
            "HONUA_E2E_SERVER and HONUA_E2E_GRPC_SERVER are required for live Geo gRPC tests.");

        var markers = Enumerable.Range(0, rowCount).Select(_ => Marker()).ToArray();
        var entries = markers.Select((marker, index) =>
        {
            var record = Site(marker, r =>
            {
                r.Status = RecordStatus.Submitted;
                r.Values["sync_version"] = index + 1;
            });
            var entry = new FieldRecordEntry(record);
            entry.MarkPending();
            return entry;
        }).ToArray();
        using var wire = new DropCommittedGrpcAddResponse();
        using var grpcHttp = Authed(wire);
        using var rest = new ObserveRestEdits();
        using var restHttp = Authed(rest);
        using var readHttp = Authed();
        var grpcAddress = new Uri(GrpcServerUrl!);
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "field.db");
        const string key = "geo-grpc-lost-receipt-test-key";

        SyncCenterViewModel OpenCenter(MobileRecordStore store, IReadOnlyList<FieldRecordEntry> pending)
        {
            var sync = new GeoServicesFeatureSync(restHttp, grpcHttp: grpcHttp, grpcDevelopmentBaseAddress: grpcAddress);
            return new(pending, (entry, ct) => sync.SubmitAsync(entry.Record, Target, ct), null, null,
                persist: entry => store.SaveAsync(entry),
                batchUploader: useBatch
                    ? (batch, ct) => sync.SubmitBatchAsync(batch.Select(entry => entry.Record).ToArray(), Target, ct)
                    : null);
        }

        try
        {
            var store = await MobileRecordStore.OpenEncryptedAsync(path, key);
            foreach (var entry in entries)
            {
                await store.SaveAsync(entry);
            }

            var acknowledged = await OpenCenter(store, entries).SyncAsync();
            var request = Assert.Single(wire.Edits);
            Assert.Equal(ServiceId, request.ServiceId);
            Assert.Equal(LayerId, request.LayerId);
            Assert.True(request.UseGlobalIds);
            Assert.Matches("^field-add-v1-[0-9A-F]{64}$", request.IdempotencyKey);
            Assert.Equal(!useBatch, request.RollbackOnFailure);
            Assert.Equal(rowCount, request.Adds.Count);
            Assert.Empty(request.Updates);
            Assert.Empty(request.Deletes);
            Assert.True(wire.Committed is not null, wire.ResponseOutcome);
            var response = wire.Committed;
            Assert.Equal(0, acknowledged);
            Assert.Equal(rowCount, response.AddResults.Count);
            var objectIds = new Dictionary<Guid, long>();
            for (var index = 0; index < rowCount; index++)
            {
                var globalId = Guid.Parse(GeoServicesFeatureSync.GlobalIdFor(entries[index].Record));
                var add = Assert.Single(request.Adds, feature => feature.Attributes["site_name"].StringValue == markers[index]);
                Assert.Equal(globalId, Guid.Parse(add.GlobalId));
                var result = Assert.Single(response.AddResults, result => Guid.Parse(result.GlobalId) == globalId);
                Assert.True(result.ObjectId > 0);
                objectIds.Add(globalId, result.ObjectId);
            }

            var reopened = await MobileRecordStore.OpenEncryptedAsync(path, key);
            var held = await reopened.LoadAllAsync();
            Assert.Equal(rowCount, held.Count);
            foreach (var entry in entries)
            {
                var restored = Assert.Single(held, candidate => candidate.Record.RecordId == entry.Record.RecordId);
                Assert.True(restored.RequiresServerVerification);
                Assert.False(restored.IsPendingUpload);
            }

            Assert.Equal(0, await OpenCenter(reopened, held).SyncAsync());
            Assert.Single(wire.Edits);
            Assert.Empty(rest.Edits);
            for (var index = 0; index < rowCount; index++)
            {
                var feature = Assert.Single((await QueryByNameAsync(readHttp, markers[index])).EnumerateArray());
                var attributes = feature.GetProperty("attributes");
                var globalId = Guid.Parse(GeoServicesFeatureSync.GlobalIdFor(entries[index].Record));
                Assert.Equal(objectIds[globalId], ReadLong(attributes, "objectid"));
                Assert.Equal(globalId, Guid.Parse(attributes.GetProperty("globalid").GetString()!));
                Assert.Equal(index + 1, ReadLong(attributes, "sync_version"));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
            var cleanup = new GeoServicesFeatureSync(readHttp, preferGrpc: false);
            foreach (var marker in markers)
            {
                foreach (var feature in (await QueryByNameAsync(readHttp, marker)).EnumerateArray())
                {
                    var deleted = await cleanup.DeleteAsync(ReadLong(feature.GetProperty("attributes"), "objectid"), Target);
                    Assert.True(deleted.Success, deleted.Error);
                }
            }
        }
    }

    private sealed class DropCommittedGrpcAddResponse() : DelegatingHandler(new HttpClientHandler())
    {
        public List<ApplyEditsRequest> Edits { get; } = [];
        public ApplyEditsResponse? Committed { get; private set; }
        public string ResponseOutcome { get; private set; } = "No gRPC response received.";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/geospatial.v1.FeatureService/ApplyEdits", request.RequestUri?.AbsolutePath);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(HttpVersion.Version20, request.Version);
            var content = Assert.IsAssignableFrom<HttpContent>(request.Content);
            Assert.Equal("application/grpc", content.Headers.ContentType?.MediaType);
            Edits.Add(ApplyEditsRequest.Parser.ParseFrom(Unframe(await content.ReadAsByteArrayAsync(ct))));

            HttpResponseMessage response;
            try
            {
                response = await base.SendAsync(request, ct);
            }
            catch (HttpRequestException exception)
            {
                ResponseOutcome = $"gRPC request failed before response headers ({exception.HttpRequestError}).";
                throw;
            }

            Assert.Equal(HttpVersion.Version20, response.Version);
            ResponseOutcome = $"HTTP {(int)response.StatusCode}.";
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            var status = ResponseHeader(response, "grpc-status", out var statusSource);
            var message = ResponseHeader(response, "grpc-message", out var messageSource);
            ResponseOutcome += $" gRPC status {Diagnostic(status)}{statusSource}, {bytes.Length} response bytes.";
            if (message is not null)
            {
                ResponseOutcome += $" gRPC message {Diagnostic(Uri.UnescapeDataString(message))}{messageSource}.";
            }

            if (!response.IsSuccessStatusCode || status != "0" || bytes.Length == 0)
            {
                return response;
            }

            var encoding = ResponseHeader(response, "grpc-encoding", out _);
            var receipt = ApplyEditsResponse.Parser.ParseFrom(Unframe(bytes, encoding));
            ResponseOutcome += $" Received {receipt.AddResults.Count} of {Edits[^1].Adds.Count} add results.";
            if (receipt.Error is { } error)
            {
                ResponseOutcome += $" Edit error {error.Code}: {Diagnostic(error.Message)}.";
            }

            for (var index = 0; index < receipt.AddResults.Count; index++)
            {
                var result = receipt.AddResults[index];
                if (!result.Success || result.Error is not null)
                {
                    ResponseOutcome += $" Add result {index + 1}: {result.Error?.Code}, {Diagnostic(result.Error?.Message)}.";
                }
            }

            if (receipt.Error is not null || receipt.AddResults.Count != Edits[^1].Adds.Count ||
                receipt.AddResults.Any(result => !result.Success || result.Error is not null))
            {
                return response;
            }

            Committed = receipt;
            response.Dispose();
            throw new HttpRequestException("The committed Geo gRPC add receipt was lost.");
        }

        private static string? ResponseHeader(HttpResponseMessage response, string name, out string source)
        {
            if (response.TrailingHeaders.TryGetValues(name, out var trailers))
            {
                source = " (trailers)";
                return trailers.SingleOrDefault();
            }

            if (response.Headers.TryGetValues(name, out var headers))
            {
                source = " (headers)";
                return headers.SingleOrDefault();
            }

            source = string.Empty;
            return null;
        }

        private static string Diagnostic(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "(absent)";
            }

            if (!string.IsNullOrWhiteSpace(ApiKey))
            {
                value = value.Replace(ApiKey, "[redacted]", StringComparison.Ordinal)
                    .Replace(Uri.EscapeDataString(ApiKey), "[redacted]", StringComparison.Ordinal);
            }

            return new string(value.Take(240).Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray());
        }

        private static byte[] Unframe(byte[] frame, string? encoding = null)
        {
            Assert.True(frame.Length >= 5, "Expected a complete unary gRPC frame.");
            Assert.Equal(frame.Length - 5, BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(1, 4)));
            if (frame[0] == 0)
            {
                return frame[5..];
            }

            Assert.Equal(1, (int)frame[0]);
            Assert.Equal("gzip", encoding);
            using var payload = new MemoryStream(frame, 5, frame.Length - 5);
            using var gzip = new GZipStream(payload, CompressionMode.Decompress);
            using var decoded = new MemoryStream();
            gzip.CopyTo(decoded);
            return decoded.ToArray();
        }
    }

    private sealed class ObserveRestEdits() : DelegatingHandler(new HttpClientHandler())
    {
        public List<(Uri Url, string Form)> Edits { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                var content = Assert.IsAssignableFrom<HttpContent>(request.Content);
                Edits.Add((request.RequestUri!, await content.ReadAsStringAsync(ct)));
            }

            return await base.SendAsync(request, ct);
        }
    }
}
