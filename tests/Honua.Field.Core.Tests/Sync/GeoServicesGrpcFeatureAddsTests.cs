// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Geospatial.V1;
using Google.Protobuf;
using Grpc.Core;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Field.Presentation.Sync;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Tests.Sync;

public class GeoServicesGrpcFeatureAddsTests
{
    private static readonly GeoServicesTarget Target = new("https://example.test", "svc", 3);

    [Theory]
    [InlineData("refresh", false)]
    [InlineData("refresh", true)]
    [InlineData("account", false)]
    [InlineData("account", true)]
    [InlineData("checkpoint", false)]
    [InlineData("checkpoint", true)]
    [InlineData("origin", true)]
    public async Task Scoped_native_edits_validate_the_actual_dispatch_and_checkpoint(string change, bool batch)
    {
        var sessions = new AuthSessionStore();
        var original = new AuthSession
        {
            UserId = "original",
            AccessToken = "original-token",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
        };
        var updated = original with { AccessToken = "fresh-token" };
        var other = updated with { UserId = "different" };
        sessions.Set(original);
        var scope = OrdinaryReplayScope.Capture(Target, sessions)!;
        var checkpoints = 0;
        using var wire = new EditWire((request, _) => Reply(new ApplyEditsResponse
        {
            AddResults =
            {
                request.Adds.Select((feature, index) => new EditResult
                    { Success = true, ObjectId = 401 + index, GlobalId = feature.GlobalId }),
            },
        }), nativeWkid: 4326);
        var auth = new AuthHeaderHandler(sessions, _ =>
        {
            sessions.Set(change == "account" ? other : updated);
            return Task.FromResult(sessions.Current);
        }) { InnerHandler = wire };
        var binding = new OrdinaryReplayRequest(scope.Principal,
            change == "origin" ? "https://example.test:8443" : scope.NativeOrigin,
            () => scope.Matches(Target, AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions)),
            () =>
            {
                checkpoints++;
                if (change == "checkpoint")
                {
                    sessions.Set(other);
                }

                return Task.CompletedTask;
            });
        using var http = new HttpClient(binding.Bind(auth));
        var sync = new GeoServicesFeatureSync(http, nativeOnly: true, nativeReplay: binding);

        IReadOnlyList<FeatureSyncResult> results = batch
            ? await sync.SubmitBatchAsync([Site("one"), Site("two")], Target)
            : [await sync.SubmitAsync(Site("one"), Target)];

        Assert.All(results, result => Assert.Equal(change == "refresh", result.Success));
        Assert.Equal(change != "refresh", binding.WasBlocked);
        Assert.Equal(change == "refresh", binding.WasFeatureEditDispatched);
        Assert.Equal(change is "refresh" or "checkpoint" ? 1 : 0, checkpoints);
        Assert.Equal<string?>(change == "refresh" ? ["fresh-token"] : [], wire.EditAuthorization);
        Assert.Equal(0, wire.RestRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scoped_add_leaves_a_durable_hold_only_after_dispatch(bool sendFirstEdit)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var database = Path.Combine(directory.FullName, "records.db");
            var sessions = new AuthSessionStore();
            var original = new AuthSession
            {
                UserId = "original",
                AccessToken = "original-token",
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
            };
            var other = original with { UserId = "different" };
            sessions.Set(original);
            var scope = OrdinaryReplayScope.Capture(Target, sessions)!;
            var store = await MobileRecordStore.OpenEncryptedAsync(database, "device-test-key");
            var book = new RecordBook(store);
            var record = Site("durable");
            record.Status = RecordStatus.Submitted;
            var entry = await book.AddSubmittedAsync(record, ordinaryReplayScope: scope);
            Func<Task>? rollback = null;

            using var wire = new EditWire((_, _) =>
            {
                sessions.Set(other);
                return GrpcFailure(StatusCode.FailedPrecondition, "The layer does not declare a global-ID field.");
            }, nativeWkid: 4326);
            var binding = new OrdinaryReplayRequest(scope.Principal, scope.NativeOrigin, () => true, async () =>
            {
                rollback = await entry.CheckpointOrdinaryAddAsync(e => book.SaveAsync(e));
                if (!sendFirstEdit)
                {
                    sessions.Set(other);
                }
            });
            using var http = new HttpClient(binding.Bind(new AuthHeaderHandler(sessions) { InnerHandler = wire }));
            var sync = new GeoServicesFeatureSync(http, nativeOnly: true, nativeReplay: binding);

            var result = await sync.SubmitAsync(entry.Record, Target);

            Assert.False(result.Success);
            Assert.True(binding.WasBlocked);
            Assert.Equal(sendFirstEdit, binding.WasFeatureEditDispatched);
            Assert.Equal(sendFirstEdit ? 1 : 0, wire.Requests.Count);
            Assert.NotNull(rollback);
            if (!binding.WasFeatureEditDispatched)
            {
                await rollback();
            }

            var reopened = await MobileRecordStore.OpenEncryptedAsync(database, "device-test-key");
            var durable = Assert.Single(await reopened.LoadAllAsync());
            Assert.Equal(sendFirstEdit, durable.RequiresServerVerification);
            Assert.Equal(!sendFirstEdit, durable.IsPendingUpload);
            Assert.Equal(scope, durable.OrdinaryReplayScope);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scoped_update_and_delete_do_not_dispatch_after_account_changes(bool delete)
    {
        var sessions = new AuthSessionStore();
        var original = new AuthSession
        {
            UserId = "original",
            AccessToken = "original-token",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
        };
        sessions.Set(original);
        var scope = OrdinaryReplayScope.Capture(Target, sessions)!;
        using var wire = new EditWire((_, _) => throw new InvalidOperationException("Edit reached the server."), nativeWkid: 4326);
        var auth = new AuthHeaderHandler(sessions, _ =>
        {
            sessions.Set(original with { UserId = "different" });
            return Task.FromResult(sessions.Current);
        }) { InnerHandler = wire };
        var binding = new OrdinaryReplayRequest(scope.Principal, scope.NativeOrigin,
            () => scope.Matches(Target, AuthHeaderHandler.CaptureIdentifiedReplayPrincipal(sessions)));
        using var http = new HttpClient(binding.Bind(auth));
        var sync = new GeoServicesFeatureSync(http, nativeOnly: true, nativeReplay: binding);

        var result = delete ? await sync.DeleteAsync(7, Target) : await sync.UpdateAsync(7, Site("one"), Target);

        Assert.False(result.Success);
        Assert.True(binding.WasBlocked);
        Assert.Empty(wire.EditAuthorization);
        Assert.Equal(0, wire.RestRequests);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Scoped_attachment_does_not_commit_after_account_changes(bool duringCheckpoint, bool useMobileStore)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            const string name = "capture.jpg";
            byte[] bytes = [1, 2, 3];
            var hash = SHA256.HashData(bytes);
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, name), bytes);
            var sessions = new AuthSessionStore();
            var original = new AuthSession
            {
                UserId = "original",
                AccessToken = "original-token",
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
            };
            sessions.Set(original);
            var scope = OrdinaryReplayScope.Capture(Target, sessions)!;
            var photo = new OrdinaryFeaturePhoto(Guid.NewGuid(), name, "image/jpeg", name, Convert.ToHexString(hash), Target);
            var database = Path.Combine(directory.FullName, "records.db");
            async Task<IRecordStore> OpenStoreAsync() => useMobileStore
                ? await MobileRecordStore.OpenEncryptedAsync(database, "device-test-key")
                : await SqliteRecordStore.OpenEncryptedAsync(database, "device-test-key");

            var store = await OpenStoreAsync();
            var record = Site("photo");
            record.Status = RecordStatus.Submitted;
            var entry = new FieldRecordEntry(record) { OrdinaryReplayScope = scope };
            entry.AddOrdinaryPhoto(photo);
            entry.MarkSynced("7");
            await store.SaveAsync(entry);
            entry = Assert.Single(await store.LoadAllAsync());
            var requests = new List<string>();
            using var wire = new AttachmentWire((route, _) =>
            {
                requests.Add(route);
                if (route == "BeginAttachmentUpload")
                {
                    if (!duringCheckpoint)
                    {
                        sessions.Set(original with { UserId = "different" });
                    }

                    return Reply(new BeginAttachmentUploadResponse
                    {
                        Session = new AttachmentUploadSession
                        {
                            SessionId = "session", MaxChunkBytes = bytes.Length, NextOffsetBytes = bytes.Length,
                        },
                    });
                }

                throw new InvalidOperationException("Attachment commit reached the server.");
            });
            var binding = new OrdinaryReplayRequest(scope.Principal, scope.NativeOrigin, () => true);
            using var http = new HttpClient(binding.Bind(new AuthHeaderHandler(sessions) { InnerHandler = wire }));
            var sync = new GeoServicesFeatureSync(http, nativeOnly: true, nativeReplay: binding);
            var persistedStates = new List<OrdinaryPhotoState>();

            Assert.False(await OrdinaryPhotoReplay.ReplayAsync(entry, sync, Target, directory.FullName, async current =>
            {
                await store.SaveAsync(current);
                var durable = Assert.Single(await store.LoadAllAsync());
                var durablePhoto = Assert.Single(durable.OrdinaryPhotos);
                persistedStates.Add(durablePhoto.State);
                if (durablePhoto.State == OrdinaryPhotoState.NeedsVerification)
                {
                    Assert.Equal("session", durablePhoto.NativeCommit?.SessionId);
                    if (duringCheckpoint)
                    {
                        sessions.Set(original with { UserId = "different" });
                    }
                }
            }));

            Assert.True(binding.WasBlocked);
            Assert.Equal(["BeginAttachmentUpload"], requests);
            Assert.Equal(photo, Assert.Single(entry.OrdinaryPhotos));
            Assert.Equal<OrdinaryPhotoState>(
                duringCheckpoint ? [OrdinaryPhotoState.NeedsVerification, OrdinaryPhotoState.Pending] : [], persistedStates);

            var reopened = Assert.Single(await (await OpenStoreAsync()).LoadAllAsync());
            Assert.Equal(scope, reopened.OrdinaryReplayScope);
            Assert.Equal("7", reopened.RemoteId);
            Assert.Equal(photo, Assert.Single(reopened.OrdinaryPhotos));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Native_attachment_upload_keeps_its_existing_durable_key()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "capture.jpg");
            await File.WriteAllBytesAsync(path, [1, 2, 3]);
            using var wire = new EditWire((_, _) => throw new InvalidOperationException("Unexpected edit"),
                beginUpload: request =>
                {
                    var upload = request.Upload;
                    var fileHash = Convert.ToHexString(SHA256.HashData(new byte[] { 1, 2, 3 }));
                    var originalJson = $$"""["svc","3","7","capture.jpg","image/jpeg; name=\u0022capture\u0022","{{fileHash}}"]""";
                    var expectedKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(originalJson)));
                    Assert.Equal(expectedKey, upload.IdempotencyKey);
                    return new BeginAttachmentUploadResponse();
                });
            using var http = new HttpClient(wire);
            var sync = new GeoServicesFeatureSync(http, nativeOnly: true);

            var result = await sync.AddAttachmentAsync(7, path, "image/jpeg; name=\"capture\"", Target);

            Assert.Equal("The server returned an invalid attachment upload session.", result.Error);
            Assert.Equal(1, wire.NativeAttachmentRequests);
            Assert.Equal(0, wire.RestRequests);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("begin-unavailable")]
    [InlineData("chunk-timeout")]
    [InlineData("chunk-invalid-progress")]
    [InlineData("checkpoint-io")]
    [InlineData("commit-unavailable")]
    [InlineData("crash-before-commit")]
    public async Task Native_photo_restart_resumes_before_commit_and_verifies_after_commit(string fault)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            const string name = "capture.jpg";
            byte[] bytes = [1, 2, 3];
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, name), bytes);
            var hash = SHA256.HashData(bytes);
            var record = Site("photo");
            var persisted = new OrdinaryFeaturePhoto(Guid.NewGuid(), name, "image/jpeg", name, Convert.ToHexString(hash), Target);
            var key = "";
            var offset = 0L;
            var commits = 0;
            var publications = 0;
            var begins = 0;
            var restarting = false;
            using var stop = new CancellationTokenSource();
            using var wire = new AttachmentWire((route, data) =>
            {
                AttachmentUploadSession Session(long next) => new() { SessionId = "session", MaxChunkBytes = 2, NextOffsetBytes = next };

                switch (route)
                {
                    case "BeginAttachmentUpload":
                        begins++;
                        var begin = BeginAttachmentUploadRequest.Parser.ParseFrom(data);
                        if (key.Length == 0)
                        {
                            key = begin.Upload.IdempotencyKey;
                            Assert.NotEmpty(key);
                        }
                        Assert.Equal(key, begin.Upload.IdempotencyKey);
                        Assert.Equal(OrdinaryPhotoState.Pending, persisted.State);
                        return fault == "begin-unavailable" && !restarting
                            ? GrpcFailure(StatusCode.Unavailable, "Begin response lost.")
                            : Reply(new BeginAttachmentUploadResponse { Session = Session(offset) });
                    case "UploadAttachmentChunk":
                        var chunk = UploadAttachmentChunkRequest.Parser.ParseFrom(data);
                        Assert.Equal(offset, chunk.OffsetBytes);
                        Assert.Equal("session", chunk.SessionId);
                        Assert.Equal(bytes.Skip((int)offset).Take(2), chunk.Content);
                        Assert.Equal(OrdinaryPhotoState.Pending, persisted.State);
                        offset += chunk.Content.Length;
                        if (!restarting && offset == 2)
                        {
                            if (fault == "chunk-timeout")
                            {
                                return GrpcFailure(StatusCode.DeadlineExceeded, "Chunk receipt timed out.");
                            }
                            if (fault == "chunk-invalid-progress")
                            {
                                return Reply(new UploadAttachmentChunkResponse { Session = Session(0) });
                            }
                        }
                        return Reply(new UploadAttachmentChunkResponse { Session = Session(offset) });
                    case "CommitAttachmentUpload":
                        commits++;
                        Assert.Equal("session", CommitAttachmentUploadRequest.Parser.ParseFrom(data).SessionId);
                        Assert.Equal(bytes.Length, offset);
                        Assert.Equal(OrdinaryPhotoState.NeedsVerification, persisted.State);
                        Assert.Equal("session", persisted.NativeCommit?.SessionId);
                        if (commits == 1)
                        {
                            publications++;
                        }
                        if (fault == "commit-unavailable" && !restarting)
                        {
                            return GrpcFailure(StatusCode.Unavailable, "Commit response lost.");
                        }
                        if (fault == "crash-before-commit" && commits == 1)
                        {
                            // Even a mismatched receipt on the first restart must keep the same session.
                            var wrong = Attachment();
                            wrong.Sha256 = ByteString.CopyFrom(new byte[32]);
                            return Reply(new CommitAttachmentUploadResponse { Attachment = wrong });
                        }
                        return Reply(new CommitAttachmentUploadResponse { Attachment = Attachment() });
                    default:
                        throw new InvalidOperationException($"Unexpected attachment route {route}");
                }
            });
            using var http = new HttpClient(wire);
            AttachmentDescriptor Attachment() => new()
            {
                AttachmentId = 99,
                Name = name,
                ContentType = "image/jpeg",
                SizeBytes = bytes.Length,
                Sha256 = ByteString.CopyFrom(hash),
            };
            async Task<bool> Replay()
            {
                var entry = new FieldRecordEntry(record);
                entry.MarkSynced("42");
                entry.RestoreOrdinaryPhotos([persisted]);
                var sync = new GeoServicesFeatureSync(http, nativeOnly: true);
                return await OrdinaryPhotoReplay.ReplayAsync(entry, sync, Target, directory.FullName, current =>
                {
                    if (fault == "checkpoint-io" && !restarting)
                    {
                        return Task.FromException(new IOException("Checkpoint write failed."));
                    }
                    var metadata = Honua.Field.Core.Storage.RecordStoreJsonContext.Default.OrdinaryFeaturePhotoArray;
                    persisted = Assert.Single(JsonSerializer.Deserialize(
                        JsonSerializer.Serialize(current.OrdinaryPhotos.ToArray(), metadata), metadata)!);
                    if (fault == "crash-before-commit" && !restarting)
                    {
                        stop.Cancel();
                    }
                    return Task.CompletedTask;
                }, restarting ? CancellationToken.None : stop.Token);
            }

            if (fault == "checkpoint-io")
            {
                await Assert.ThrowsAsync<IOException>(Replay);
            }
            else if (fault == "crash-before-commit")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Replay);
            }
            else
            {
                Assert.False(await Replay());
            }
            var staged = fault is "commit-unavailable" or "crash-before-commit";
            Assert.Equal(staged ? OrdinaryPhotoState.NeedsVerification : OrdinaryPhotoState.Pending, persisted.State);
            Assert.Equal(fault == "commit-unavailable" ? 1 : 0, commits);
            Assert.Equal(staged, persisted.NativeCommit is not null);

            restarting = true;
            if (staged)
            {
                File.Delete(Path.Combine(directory.FullName, name));
            }
            if (fault == "crash-before-commit")
            {
                Assert.False(await Replay());
                Assert.Equal("session", persisted.NativeCommit?.SessionId);
            }
            Assert.True(await Replay());
            Assert.Equal(OrdinaryPhotoState.Synced, persisted.State);
            Assert.Equal(99L, persisted.ServerAttachmentId);
            Assert.Null(persisted.NativeCommit);
            Assert.Equal(staged ? 1 : 2, begins);
            Assert.Equal(staged ? 2 : 1, commits);
            Assert.Equal(1, publications);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Staged_native_photo_only_reconciles_missing_or_expired_sessions(bool expired, bool matching)
    {
        var entry = new FieldRecordEntry(Site("native-photo-expired"));
        entry.MarkSynced("42");
        var hash = System.Security.Cryptography.SHA256.HashData([1, 2, 3]);
        entry.RestoreOrdinaryPhotos([new OrdinaryFeaturePhoto(Guid.NewGuid(), "capture.jpg", "image/jpeg",
            "capture.jpg", Convert.ToHexString(hash), Target, OrdinaryPhotoState.NeedsVerification)
        {
            NativeCommit = new NativePhotoCommit("session", new Uri(Target.BaseUrl), 42, 3)
        }]);
        var calls = new List<string>();
        using var wire = new AttachmentWire((route, data) =>
        {
            calls.Add(route);
            if (route == "CommitAttachmentUpload")
            {
                Assert.Equal("session", CommitAttachmentUploadRequest.Parser.ParseFrom(data).SessionId);
                return GrpcFailure(StatusCode.NotFound, expired
                    ? "The attachment operation could not be completed."
                    : "The layer was not found.");
            }

            Assert.Equal("ListAttachments", route);
            Assert.Equal(42, ListAttachmentsRequest.Parser.ParseFrom(data).Parent.ObjectId);
            return Reply(new ListAttachmentsResponse
            {
                Attachments =
                {
                    new AttachmentDescriptor
                    {
                        AttachmentId = 99, Name = "capture.jpg", SizeBytes = 3,
                        Sha256 = ByteString.CopyFrom(matching ? hash : new byte[32])
                    }
                }
            });
        });
        using var http = new HttpClient(wire);
        var sync = new GeoServicesFeatureSync(http, nativeOnly: true);

        Assert.Equal(matching, await OrdinaryPhotoReplay.ReplayAsync(entry, sync, Target, "", _ => Task.CompletedTask));

        var photo = Assert.Single(entry.OrdinaryPhotos);
        Assert.Equal(matching ? OrdinaryPhotoState.Synced : OrdinaryPhotoState.NeedsVerification, photo.State);
        if (matching)
        {
            Assert.Equal(99L, photo.ServerAttachmentId);
            Assert.Null(photo.NativeCommit);
        }
        else
        {
            Assert.Equal("session", photo.NativeCommit?.SessionId);
        }
        Assert.Equal(expired ? ["CommitAttachmentUpload", "ListAttachments"] : ["CommitAttachmentUpload"], calls);
    }

    [Fact]
    public async Task Legacy_native_photo_marker_reconciles_through_listing_only()
    {
        byte[] hash = SHA256.HashData([1, 2, 3]);
        var entry = new FieldRecordEntry(Site("legacy-photo"));
        entry.MarkSynced("42");
        entry.RestoreOrdinaryPhotos([new OrdinaryFeaturePhoto(
            Guid.NewGuid(), "capture.jpg", "image/jpeg", "capture.jpg", Convert.ToHexString(hash),
            Target, OrdinaryPhotoState.NeedsVerification)]);
        var listRequests = 0;
        using var wire = new AttachmentWire((route, data) =>
        {
            listRequests++;
            Assert.Equal("ListAttachments", route);
            Assert.Equal(42, ListAttachmentsRequest.Parser.ParseFrom(data).Parent.ObjectId);
            return Reply(new ListAttachmentsResponse
            {
                Attachments =
                {
                    new AttachmentDescriptor { AttachmentId = 99, Name = "capture.jpg", Sha256 = ByteString.CopyFrom(hash) }
                }
            });
        });
        using var http = new HttpClient(wire);
        var sync = new GeoServicesFeatureSync(http, nativeOnly: true);

        Assert.True(await OrdinaryPhotoReplay.ReplayAsync(entry, sync, Target, "", _ => Task.CompletedTask));

        Assert.Equal(99L, Assert.Single(entry.OrdinaryPhotos).ServerAttachmentId);
        Assert.Equal(1, listRequests);
    }

    [Fact]
    public async Task Default_single_add_sends_a_stable_key_and_decodes_the_native_receipt()
    {
        using var wire = new EditWire((edit, _) => Reply(new EditResult
        {
            Success = true,
            ObjectId = 101,
            GlobalId = edit.Adds[0].GlobalId,
        }));
        using var http = new HttpClient(wire);
        var sync = new GeoServicesFeatureSync(http);
        var first = Site("record-1");
        first.Values["status"] = "ready";
        first.Values["count"] = 2d;
        var reordered = Site("record-1");
        reordered.Values["count"] = JsonSerializer.SerializeToElement(2d);
        reordered.Values["status"] = "ready";

        Assert.Equal(101, (await sync.SubmitAsync(first, Target)).ObjectId);
        Assert.Equal(101, (await sync.SubmitAsync(reordered, Target)).ObjectId);
        reordered.Values["count"] = 3L;
        Assert.Equal(101, (await sync.SubmitAsync(reordered, Target)).ObjectId);

        var request = wire.Requests[0];
        Assert.Equal("svc", request.ServiceId);
        Assert.Equal(3, request.LayerId);
        Assert.Equal(3, wire.MetadataRequests);
        Assert.Equal(0, wire.RestRequests);
        Assert.True(request.UseGlobalIds);
        Assert.True(request.RollbackOnFailure);
        Assert.Equal(Guid.Parse(GeoServicesFeatureSync.GlobalIdFor(first)), Guid.Parse(request.Adds[0].GlobalId));
        Assert.Equal("ready", request.Adds[0].Attributes["status"].StringValue);
        Assert.Matches("^field-add-v1-[0-9A-F]{64}$", request.IdempotencyKey);
        Assert.Equal(request.IdempotencyKey, wire.Requests[1].IdempotencyKey);
        Assert.NotEqual(request.IdempotencyKey, wire.Requests[2].IdempotencyKey);
    }

    [Fact]
    public async Task Batch_preserves_confirmed_rows_when_the_response_omits_an_outcome()
    {
        using var wire = new EditWire((edit, _) => Reply(new EditResult
        {
            Success = true,
            ObjectId = 201,
            GlobalId = edit.Adds[0].GlobalId,
        }));
        using var http = new HttpClient(wire);
        var sync = new GeoServicesFeatureSync(http);

        var results = await sync.SubmitBatchAsync([Site("one"), Site("two")], Target);

        var request = Assert.Single(wire.Requests);
        Assert.False(request.RollbackOnFailure);
        Assert.Equal(2, request.Adds.Count);
        Assert.Equal(201, results[0].ObjectId);
        Assert.False(results[1].Success);
        Assert.False(results[1].DefinitiveEditRejection);
        Assert.Equal(0, wire.RestRequests);
    }

    [Fact]
    public async Task Batch_aggregate_error_invalidates_claimed_row_success()
    {
        using var wire = new EditWire((edit, _) => Reply(new EditResult
        {
            Success = true,
            ObjectId = 202,
            GlobalId = edit.Adds[0].GlobalId,
        }, new ErrorDetail { Code = 400, Message = "Aggregate write error" }));
        using var http = new HttpClient(wire);
        var sync = new GeoServicesFeatureSync(http);

        var results = await sync.SubmitBatchAsync([Site("one"), Site("two")], Target);

        Assert.All(results, row =>
        {
            Assert.False(row.Success);
            Assert.False(row.DefinitiveEditRejection);
            Assert.Equal(400, row.ErrorCode);
        });
        Assert.Single(wire.Requests);
        Assert.Equal(0, wire.RestRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unsolicited_edit_receipts_invalidate_claimed_add_success(bool update)
    {
        using var wire = new EditWire((edit, _) =>
        {
            var receipt = new ApplyEditsResponse
            {
                AddResults = { new EditResult { Success = true, ObjectId = 203, GlobalId = edit.Adds[0].GlobalId } },
            };
            (update ? receipt.UpdateResults : receipt.DeleteResults).Add(new EditResult { Success = true, ObjectId = 204 });
            return Reply(receipt);
        });
        using var http = new HttpClient(wire);
        var result = await new GeoServicesFeatureSync(http).SubmitAsync(Site("one"), Target);

        Assert.False(result.Success);
        Assert.False(result.DefinitiveEditRejection);
        Assert.Single(wire.Requests);
        Assert.Equal(0, wire.RestRequests);
    }

    [Theory]
    [InlineData("""{"id":3,"spatialReference":{"wkid":3857}}""")]
    [InlineData("""{"id":3}""")]
    [InlineData("""{"id":3,"spatialReference":{"wkid":4326},"extent":{"spatialReference":{"wkid":3857}}}""")]
    [InlineData("invalid JSON")]
    public async Task Projected_and_unknown_crs_keep_a_mixed_batch_together_on_rest(string metadata)
    {
        using var wire = new EditWire((_, _) => throw new InvalidOperationException("Mixed batch was sent over gRPC."), metadata);
        using var http = new HttpClient(wire);
        var withoutLocation = new FieldRecord { RecordId = "no-location", FormId = "f" };

        var results = await new GeoServicesFeatureSync(http).SubmitBatchAsync([withoutLocation, Site("site")], Target);

        Assert.Equal(2, results.Count);
        Assert.Equal(1, wire.MetadataRequests);
        Assert.Empty(wire.Requests);
        Assert.Equal(1, wire.RestRequests);
        using var adds = JsonDocument.Parse(Uri.UnescapeDataString(wire.RestBodies.Single().Split('&')
            .Single(field => field.StartsWith("adds=", StringComparison.Ordinal))["adds=".Length..]));
        Assert.False(adds.RootElement[0].TryGetProperty("geometry", out _));
        Assert.Equal(4326, adds.RootElement[1].GetProperty("geometry").GetProperty("spatialReference").GetProperty("wkid").GetInt32());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3857, false)]
    [InlineData(4326, true)]
    public async Task Phone_mixed_batch_checks_native_metadata_before_dispatch(int wkid, bool dispatches)
    {
        using var wire = new EditWire((edit, _) => Reply(new ApplyEditsResponse
        {
            AddResults =
            {
                new EditResult { Success = true, ObjectId = 206, GlobalId = edit.Adds[0].GlobalId },
                new EditResult { Success = true, ObjectId = 207, GlobalId = edit.Adds[1].GlobalId },
            },
        }), nativeWkid: wkid);
        using var http = new HttpClient(wire);
        var withoutLocation = new FieldRecord { RecordId = "no-location", FormId = "f" };

        var results = await new GeoServicesFeatureSync(http, nativeOnly: true)
            .SubmitBatchAsync([withoutLocation, Site("site")], Target);

        Assert.Equal(2, results.Count);
        Assert.Equal(dispatches ? 1 : 0, wire.Requests.Count);
        Assert.Equal(1, wire.NativeMetadataRequests);
        Assert.Equal(0, wire.MetadataRequests);
        Assert.Equal(0, wire.RestRequests);
        Assert.All(results, result =>
        {
            Assert.Equal(dispatches, result.Success);
            Assert.Equal(!dispatches, result.AddNotDispatched);
        });
    }

    [Fact]
    public async Task Native_download_query_transmits_the_selected_Wgs84_envelope_in_longitude_latitude_order()
    {
        using var wire = new EditWire((_, _) => throw new InvalidOperationException("Unexpected edit."), query: request =>
        {
            Assert.Equal(17, request.ResultRecordCountLong);
            Assert.Equal(6, request.ResultOffsetLong);
            var filter = request.SpatialFilter;
            Assert.Equal(4326, filter.SpatialReference.Wkid);
            Assert.Equal(SpatialRelationship.Intersects, filter.SpatialRelationship);
            var ring = Assert.Single(filter.Geometry.Polygon.Rings).Coords;
            Assert.Contains(ring, p => p.X == -158 && p.Y == 20);
            Assert.Contains(ring, p => p.X == -157 && p.Y == 21);
            return new QueryFeaturesResponse { ObjectIdFieldName = "FID" };
        });
        using var http = new HttpClient(wire);
        using var sync = new GeoServicesFeatureSync(http, nativeOnly: true);
        var selection = new LayerSyncScope { LayerKey = "sites", Areas = [new SyncAreaBounds(20, -158, 21, -157)] };
        Assert.Empty((await sync.QueryDownloadPageAsync(Target, 6, 17, selection, default)).Records);
    }

    [Fact]
    public async Task Phone_pull_pages_with_the_layer_object_id_and_preserves_other_attributes()
    {
        var offsets = new List<long>();
        using var wire = new EditWire((_, _) => throw new InvalidOperationException("Unexpected edit."), query: request =>
        {
            offsets.Add(request.ResultOffsetLong);
            Assert.Equal("svc", request.ServiceId);
            Assert.Equal(3, request.LayerId);
            Assert.Equal("status = 'open'", request.Where);
            Assert.Equal("*", Assert.Single(request.OutFields));
            Assert.Empty(request.OrderBy);
            Assert.Equal(4326, request.OutSr.Wkid);
            Assert.True(request.ReturnGeometry);
            var id = 501 + request.ResultOffsetLong;
            return new QueryFeaturesResponse
            {
                ObjectIdFieldName = "FID",
                ExceededTransferLimit = request.ResultOffsetLong == 0,
                Features =
                {
                    new Feature
                    {
                        Id = id,
                        Attributes =
                        {
                            ["fid"] = new AttributeValue { Int64Value = id },
                            ["objectid"] = new AttributeValue { StringValue = "asset reference" },
                        },
                    },
                },
            };
        });
        using var http = new HttpClient(wire);
        var result = await new GeoServicesFeatureSync(http, nativeOnly: true).QueryAsync(Target, "status = 'open'");

        Assert.True(result.Success, result.Error);
        Assert.Equal(new long[] { 0, 1 }, offsets);
        Assert.Equal(new long[] { 501, 502 }, result.Records.Select(row => row.ObjectId));
        Assert.All(result.Records, row =>
        {
            Assert.False(row.Record.Values.ContainsKey("fid"));
            Assert.Equal("asset reference", row.Record.Values["objectid"]);
        });
        Assert.Equal(0, wire.RestRequests);
    }

    [Fact]
    public async Task Adds_without_locations_use_native_without_a_crs_lookup()
    {
        using var wire = new EditWire((edit, _) =>
            Reply(new EditResult { Success = true, ObjectId = 205, GlobalId = edit.Adds[0].GlobalId }), """{"id":3}""");
        using var http = new HttpClient(wire);
        var record = new FieldRecord { RecordId = "no-location", FormId = "f" };

        Assert.True((await new GeoServicesFeatureSync(http).SubmitAsync(record, Target)).Success);
        Assert.Equal(0, wire.MetadataRequests);
        Assert.Single(wire.Requests);
        Assert.Equal(0, wire.RestRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Invalid_location_is_rejected_before_any_request_including_metadata(bool preferGrpc)
    {
        using var wire = new EditWire((_, _) => throw new InvalidOperationException("Invalid point was sent."));
        using var http = new HttpClient(wire);
        var record = Site("invalid");
        record.Location = new FieldGeoPoint(21.30, double.PositiveInfinity);
        var result = await new GeoServicesFeatureSync(http, preferGrpc: preferGrpc).SubmitAsync(record, Target);

        Assert.True(result.AddNotDispatched);
        Assert.Equal(0, result.Attempts);
        Assert.Equal(0, wire.MetadataRequests);
        Assert.Empty(wire.Requests);
        Assert.Equal(0, wire.RestRequests);
    }

    [Fact]
    public async Task Exact_missing_global_id_schema_reissues_only_native_and_scopes_its_key()
    {
        using var wire = new EditWire((_, count) => count == 1
            ? GrpcFailure(StatusCode.FailedPrecondition, "The layer does not declare a global-ID field.")
            : Reply(new EditResult { Success = true, ObjectId = 301 }));
        using var http = new HttpClient(wire);
        var sync = new GeoServicesFeatureSync(http);

        var result = await sync.SubmitAsync(Site("one"), Target);

        Assert.Equal(301, result.ObjectId);
        Assert.Equal(2, wire.Requests.Count);
        Assert.True(wire.Requests[0].UseGlobalIds);
        Assert.False(wire.Requests[1].UseGlobalIds);
        Assert.Empty(wire.Requests[1].Adds[0].GlobalId);
        Assert.Equal(wire.Requests[0].IdempotencyKey + "-no-global-id", wire.Requests[1].IdempotencyKey);
        Assert.Equal(0, wire.RestRequests);
    }

    [Theory]
    [InlineData(StatusCode.Unimplemented, "Method is unimplemented.", 1)]
    [InlineData(StatusCode.Unimplemented, "upstream connection failed", 0)]
    [InlineData(StatusCode.Unimplemented, "", 0)]
    [InlineData(StatusCode.FailedPrecondition, "Global-ID selectors are unavailable.", 0)]
    [InlineData(StatusCode.Unavailable, "connection lost", 0)]
    public async Task Only_explicit_rpc_unavailability_allows_compatibility_dispatch(StatusCode status, string detail, int restRequests)
    {
        using var wire = new EditWire((_, _) => GrpcFailure(status, detail));
        using var http = new HttpClient(wire);
        var sync = new GeoServicesFeatureSync(http);

        var result = await sync.SubmitAsync(Site("one"), Target);

        Assert.Single(wire.Requests);
        Assert.Equal(restRequests, wire.RestRequests);
        Assert.Equal(restRequests == 1, result.Success);
        Assert.False(result.DefinitiveEditRejection);
    }

    [Fact]
    public async Task Previously_persisted_uploading_add_stays_held_after_reopen()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "field.db");
            const string key = "prior-ordinary-add-test-key";
            var store = await MobileRecordStore.OpenEncryptedAsync(path, key);
            var record = Site("prior");
            record.Status = RecordStatus.Submitted;
            var entry = new FieldRecordEntry(record);
            entry.MarkPending();
            entry.MarkUploading();
            await store.SaveAsync(entry);

            var reopened = await MobileRecordStore.OpenEncryptedAsync(path, key);
            var entries = await reopened.LoadAllAsync();
            Assert.True(Assert.Single(entries).RequiresServerVerification);
            using var wire = new EditWire((_, _) => throw new InvalidOperationException("Held add was sent."));
            using var http = new HttpClient(wire);
            var sync = new GeoServicesFeatureSync(http);
            var center = new SyncCenterViewModel(entries, (pending, ct) => sync.SubmitAsync(pending.Record, Target, ct),
                null, null, persist: pending => reopened.SaveAsync(pending));

            Assert.Equal(0, await center.SyncAsync());
            Assert.Empty(wire.Requests);
            Assert.Equal(0, wire.RestRequests);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Native_channel_is_reused_per_normalized_origin_across_rpcs_and_concurrent_calls()
    {
        using var wire = new EditWire(
            (request, index) => Reply(new ApplyEditsResponse
            {
                AddResults =
                {
                    request.Adds.Select((feature, i) => new EditResult
                    {
                        Success = true,
                        ObjectId = (index * 10) + i + 1,
                        GlobalId = feature.GlobalId,
                    }),
                },
                UpdateResults =
                {
                    request.Updates.Select(feature => new EditResult { Success = true, ObjectId = feature.Id }),
                },
            }),
            nativeWkid: 4326,
            query: _ => new QueryFeaturesResponse
            {
                ObjectIdFieldName = "objectid",
                SpatialReference = new SpatialReference { Wkid = 4326 },
                Features = { new Feature { Id = 77 } },
            });
        using var http = new HttpClient(wire);
        using var sync = new GeoServicesFeatureSync(http, nativeOnly: true);

        var canonical = new GeoServicesTarget("https://example.test", "svc", 3);
        var upperDefaultPort = new GeoServicesTarget("HTTPS://EXAMPLE.TEST:443/", "svc", 3);
        var secondOrigin = new GeoServicesTarget("https://other.test:8443", "svc", 3);

        var submitted = await sync.SubmitAsync(Site("reuse-1"), canonical);
        Assert.True(submitted.Success);
        var updated = await sync.UpdateAsync(submitted.ObjectId!.Value, Site("reuse-1"), upperDefaultPort);
        Assert.True(updated.Success);
        var pulled = await sync.QueryAsync(upperDefaultPort);
        Assert.True(pulled.Success);

        Assert.Equal(1, sync.NativeChannelCreations);
        Assert.Equal(1, sync.CachedNativeChannelCount);
        Assert.Same(
            sync.GetOrCreateNativeChannel(new Uri("https://example.test/")),
            sync.GetOrCreateNativeChannel(new Uri("HTTPS://EXAMPLE.TEST:443/")));

        var concurrent = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(i => sync.QueryPageAsync(canonical, i, 10)));
        Assert.All(concurrent, page => Assert.Single(page.Records));
        Assert.Equal(1, sync.NativeChannelCreations);
        Assert.Equal(1, sync.CachedNativeChannelCount);

        var otherPull = await sync.QueryAsync(secondOrigin);
        Assert.True(otherPull.Success);
        Assert.Equal(2, sync.NativeChannelCreations);
        Assert.Equal(2, sync.CachedNativeChannelCount);
        Assert.NotSame(
            sync.GetOrCreateNativeChannel(new Uri("https://example.test/")),
            sync.GetOrCreateNativeChannel(new Uri("https://other.test:8443/")));
    }

    [Fact]
    public async Task Dispose_releases_cached_native_channels_without_disposing_injected_http_client()
    {
        using var wire = new EditWire(
            (request, _) => Reply(new ApplyEditsResponse
            {
                AddResults =
                {
                    request.Adds.Select((feature, i) => new EditResult
                    {
                        Success = true,
                        ObjectId = 500 + i,
                        GlobalId = feature.GlobalId,
                    }),
                },
            }),
            nativeWkid: 4326,
            query: _ => new QueryFeaturesResponse
            {
                ObjectIdFieldName = "objectid",
                SpatialReference = new SpatialReference { Wkid = 4326 },
                Features = { new Feature { Id = 88 } },
            });
        using var http = new HttpClient(wire);
        var sync = new GeoServicesFeatureSync(http, nativeOnly: true);

        var query = await sync.QueryAsync(Target);
        Assert.True(query.Success);
        Assert.Equal(1, sync.CachedNativeChannelCount);

        sync.Dispose();
        sync.Dispose(); // idempotent

        Assert.Equal(0, sync.CachedNativeChannelCount);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => sync.QueryAsync(Target));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => sync.SubmitAsync(Site("after-dispose"), Target));

        // Injected HttpClient remains usable because GrpcChannel does not own it.
        using var probe = await http.GetAsync("https://example.test/rest/services/svc/FeatureServer/3");
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
    }

    private static FieldRecord Site(string id) =>
        new() { RecordId = id, FormId = "f", Location = new FieldGeoPoint(21.30, -157.82) };

    private static HttpResponseMessage Reply(EditResult result, ErrorDetail? error = null) =>
        Reply(new ApplyEditsResponse { AddResults = { result }, Error = error });

    private static HttpResponseMessage Reply(IMessage receipt)
    {
        var message = receipt.ToByteArray();
        var frame = new byte[5 + message.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), message.Length);
        message.CopyTo(frame, 5);
        var response = GrpcResponse(frame);
        response.TrailingHeaders.TryAddWithoutValidation("grpc-status", "0");
        return response;
    }

    private static HttpResponseMessage GrpcFailure(StatusCode status, string detail)
    {
        var response = GrpcResponse([]);
        response.Headers.TryAddWithoutValidation("grpc-status", ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture));
        response.Headers.TryAddWithoutValidation("grpc-message", Uri.EscapeDataString(detail));
        return response;
    }

    private static HttpResponseMessage GrpcResponse(byte[] frame) => new(HttpStatusCode.OK)
    {
        Version = HttpVersion.Version20,
        Content = new ByteArrayContent(frame) { Headers = { ContentType = new MediaTypeHeaderValue("application/grpc") } },
    };

    private sealed class AttachmentWire(Func<string, byte[], HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string service = "/geospatial.v1.FeatureService/";
            Assert.Equal(HttpVersion.Version20, request.Version);
            var path = request.RequestUri!.AbsolutePath;
            Assert.StartsWith(service, path, StringComparison.Ordinal);
            var data = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            return respond(path[service.Length..], data[5..]);
        }
    }

    private sealed class EditWire(Func<ApplyEditsRequest, int, HttpResponseMessage> respond,
        string metadata = """{"id":3,"spatialReference":{"wkid":4326}}""", int? nativeWkid = null,
        Func<QueryFeaturesRequest, QueryFeaturesResponse>? query = null,
        Func<BeginAttachmentUploadRequest, BeginAttachmentUploadResponse>? beginUpload = null) : HttpMessageHandler
    {
        public List<ApplyEditsRequest> Requests { get; } = [];
        public List<string?> EditAuthorization { get; } = [];
        public List<string> RestBodies { get; } = [];
        public int RestRequests { get; private set; }
        public int MetadataRequests { get; private set; }
        public int NativeMetadataRequests { get; private set; }
        public int NativeAttachmentRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.EndsWith("/FeatureServer/3", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
                MetadataRequests++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(metadata) };
            }

            if (request.RequestUri!.AbsolutePath == "/geospatial.v1.FeatureService/DescribeLayer"
                && nativeWkid is int wkid)
            {
                NativeMetadataRequests++;
                return Reply(new DescribeLayerResponse
                {
                    Layer = new LayerDescriptor
                    {
                        LayerId = 3,
                        SpatialReference = new SpatialReference { Wkid = wkid },
                    },
                });
            }

            if (request.RequestUri.AbsolutePath == "/geospatial.v1.FeatureService/QueryFeatures" && query is not null)
            {
                Assert.Equal(HttpVersion.Version20, request.Version);
                var data = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                return Reply(query(QueryFeaturesRequest.Parser.ParseFrom(data, 5, data.Length - 5)));
            }

            if (request.RequestUri.AbsolutePath == "/geospatial.v1.FeatureService/BeginAttachmentUpload"
                && beginUpload is not null)
            {
                NativeAttachmentRequests++;
                Assert.Equal(HttpVersion.Version20, request.Version);
                var data = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                return Reply(beginUpload(BeginAttachmentUploadRequest.Parser.ParseFrom(data, 5, data.Length - 5)));
            }

            if (request.RequestUri.AbsolutePath != "/geospatial.v1.FeatureService/ApplyEdits")
            {
                RestRequests++;
                RestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"addResults":[{"objectId":401,"success":true}]}"""),
                };
            }

            Assert.Equal(HttpVersion.Version20, request.Version);
            var frame = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var edit = ApplyEditsRequest.Parser.ParseFrom(frame, 5, frame.Length - 5);
            Requests.Add(edit);
            EditAuthorization.Add(request.Headers.Authorization?.Parameter);
            return respond(edit, Requests.Count);
        }
    }
}
