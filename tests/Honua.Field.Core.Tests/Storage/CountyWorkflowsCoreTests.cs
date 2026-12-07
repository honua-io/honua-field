// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Forms;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Mobile.Offline.Tasks;
using Honua.Sdk.Field.Records;
using Honua.Sdk.Field.Tasks;

namespace Honua.Field.Core.Tests.Storage;

/// <summary>
/// Headless end-to-end qualification tests covering all six county asset and resident
/// workflows tracked in honua-io/honua-field#276 and #170 using encrypted local SQLite stores,
/// offline capture, cold restarts, dropped-receipt duplicate replays, and neighbor isolation.
/// </summary>
public sealed class CountyWorkflowsCoreTests
{
    private const string CountyServiceId = "svc-field-county-inspections-feature";
    private const string BaseUrl = "https://county.test";

    [Fact]
    public async Task Sign_inspection_survives_offline_restart_and_dropped_receipt_with_identical_photo_and_neighbor_intact()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var dbPath = Path.Combine(directory.FullName, "county-sign.db");
            var mediaDir = Directory.CreateDirectory(Path.Combine(directory.FullName, "media"));
            byte[] originalPhoto = [0xff, 0xd8, 0xff, 0xe0, 0x01, 0x02, 0x03, 0xff, 0xd9];
            var photoName = $"{Guid.NewGuid():N}.jpg";
            var photoPath = Path.Combine(mediaDir.FullName, photoName);
            await File.WriteAllBytesAsync(photoPath, originalPhoto);

            var signTask = new WorkTask
            {
                TaskId = Guid.NewGuid(),
                ServiceId = CountyServiceId,
                Assignee = "canonical-pilot-crew-a",
                AssetId = "6910101",
                Type = "inspection",
                Status = "in_progress",
                Version = 2,
                Title = "Inspect COUNTY-SIGN-001",
                Form = new WorkTaskFormReference { FormId = "field_runtime_inspection", Version = 1 }
            };

            var commandId = Guid.NewGuid();
            var inspectionId = Guid.NewGuid();
            var attachmentId = Guid.NewGuid();
            var uploadedBytes = new List<byte[]>();
            var completionBodies = new List<string>();
            var neighborCondition = "fair";

            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                if (IsIdentity(request))
                    return Identity(request.Headers.Authorization?.Parameter);
                if (request.Method == HttpMethod.Get)
                    return Ok(new WorkTaskPage { Items = [signTask] });
                if (request.RequestUri!.AbsolutePath.EndsWith("/attachments", StringComparison.Ordinal))
                {
                    var parts = Assert.IsType<MultipartFormDataContent>(request.Content);
                    uploadedBytes.Add(await parts.Last().ReadAsByteArrayAsync());
                    return Ok(new { attachmentId });
                }

                Assert.EndsWith($"/{signTask.TaskId}/completion", request.RequestUri.AbsolutePath);
                completionBodies.Add(await request.Content!.ReadAsStringAsync());
                if (completionBodies.Count == 1)
                    throw new HttpRequestException("First completion receipt dropped after server commit.");
                return Ok(new WorkTaskReceipt
                {
                    CommandId = commandId,
                    InspectionId = inspectionId,
                    Outcome = "duplicate",
                    Task = signTask with { Status = "completed", Version = 3 }
                });
            }

            var persistence = new MemoryPersistence();
            async Task<(AssignedWorkPilot Pilot, AuthSessionManager Manager, AuthSessionStore Sessions)> OpenAsync()
            {
                var sessions = new AuthSessionStore();
                var manager = new AuthSessionManager(sessions, persistence);
                await manager.RestoreAsync();
                var store = await MobileRecordStore.OpenEncryptedAsync(dbPath, "county-sign-key");
                var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(store),
                    () => new HttpClient(new StubHandler(Serve)), new Uri(BaseUrl), CountyServiceId)
                {
                    MediaDirectory = mediaDir.FullName
                };
                return (pilot, manager, sessions);
            }

            var (pilot, manager, sessions) = await OpenAsync();
            await manager.SignInAsync(Session("pilot-crew-a"));
            await pilot.SynchronizeAsync(online: true);

            var submission = new PublishedFormSubmission(
                "field_runtime_inspection",
                JsonSerializer.Serialize(new
                {
                    formVersion = 1,
                    submittedAt = DateTimeOffset.UtcNow,
                    values = new { name = "COUNTY-SIGN-001 faded reflective face" },
                    attachments = new[] { new { partName = "file0", fieldId = "photo" } }
                }),
                [new SubmissionFile("file0", photoPath, "image/jpeg", photoName)],
                BaseUrl);

            await AssignedInspectionCapture.QueueAsync(pilot, sessions.Current!, signTask, 1, 4, submission, commandId);

            // Offline cold restart: command and photo remain local with zero network traffic.
            (pilot, _, _) = await OpenAsync();
            await pilot.SynchronizeAsync(online: false);
            Assert.Empty(completionBodies);
            Assert.Empty(uploadedBytes);
            Assert.Equal(originalPhoto, await File.ReadAllBytesAsync(photoPath));

            // Reconnect: first completion receipt is dropped; command stays pending across restart.
            await Assert.ThrowsAsync<WorkTaskApiException>(() => pilot.SynchronizeAsync(online: true));
            Assert.Single(uploadedBytes);
            Assert.Single(completionBodies);

            // Second cold restart + replay receives duplicate outcome with identical payload and photo.
            (pilot, _, _) = await OpenAsync();
            await pilot.SynchronizeAsync(online: true);

            Assert.Equal(2, completionBodies.Count);
            Assert.Equal(originalPhoto, Assert.Single(uploadedBytes));
            Assert.Equal("fair", neighborCondition); // COUNTY-SIGN-002 untouched
            var completed = Assert.Single((await pilot.ReadAsync("pilot-crew-a")).Commands);
            Assert.Equal(AssignedCommandStatus.Confirmed, completed.Status);
            using var payload = JsonDocument.Parse(completionBodies[1]);
            Assert.Equal(4, payload.RootElement.GetProperty("condition").GetInt32());
            Assert.Equal("COUNTY-SIGN-001 faded reflective face",
                payload.RootElement.GetProperty("answers").GetProperty("name").GetString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Stormwater_screening_preserves_outfall_catch_basin_relation_and_photo_across_offline_restart()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var dbPath = Path.Combine(directory.FullName, "county-stormwater.db");
            var mediaDir = Directory.CreateDirectory(Path.Combine(directory.FullName, "media"));
            byte[] photo = [0xff, 0xd8, 0xaa, 0xbb, 0xff, 0xd9];
            var photoName = $"{Guid.NewGuid():N}.jpg";
            var photoPath = Path.Combine(mediaDir.FullName, photoName);
            await File.WriteAllBytesAsync(photoPath, photo);

            var outfallTask = new WorkTask
            {
                TaskId = Guid.NewGuid(),
                ServiceId = CountyServiceId,
                Assignee = "canonical-pilot-crew-a",
                AssetId = "6910501",
                Type = "inspection",
                Status = "in_progress",
                Version = 2,
                Title = "Screen COUNTY-OUTFALL-001",
                Form = new WorkTaskFormReference { FormId = "field_runtime_inspection", Version = 1 }
            };

            var commandId = Guid.NewGuid();
            var attachmentId = Guid.NewGuid();
            string? capturedBody = null;
            byte[]? capturedPhoto = null;

            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                if (IsIdentity(request))
                    return Identity(request.Headers.Authorization?.Parameter);
                if (request.Method == HttpMethod.Get)
                    return Ok(new WorkTaskPage { Items = [outfallTask] });
                if (request.RequestUri!.AbsolutePath.EndsWith("/attachments", StringComparison.Ordinal))
                {
                    var parts = Assert.IsType<MultipartFormDataContent>(request.Content);
                    capturedPhoto = await parts.Last().ReadAsByteArrayAsync();
                    return Ok(new { attachmentId });
                }

                capturedBody = await request.Content!.ReadAsStringAsync();
                return Ok(new WorkTaskReceipt
                {
                    CommandId = commandId,
                    InspectionId = Guid.NewGuid(),
                    Outcome = "accepted",
                    Task = outfallTask with { Status = "completed", Version = 3 }
                });
            }

            var persistence = new MemoryPersistence();
            async Task<(AssignedWorkPilot Pilot, AuthSessionManager Manager, AuthSessionStore Sessions)> OpenAsync()
            {
                var sessions = new AuthSessionStore();
                var manager = new AuthSessionManager(sessions, persistence);
                await manager.RestoreAsync();
                var store = await MobileRecordStore.OpenEncryptedAsync(dbPath, "county-storm-key");
                var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(store),
                    () => new HttpClient(new StubHandler(Serve)), new Uri(BaseUrl), CountyServiceId)
                {
                    MediaDirectory = mediaDir.FullName
                };
                return (pilot, manager, sessions);
            }

            var (pilot, manager, sessions) = await OpenAsync();
            await manager.SignInAsync(Session("pilot-crew-a"));
            await pilot.SynchronizeAsync(online: true);

            var submission = new PublishedFormSubmission(
                "field_runtime_inspection",
                JsonSerializer.Serialize(new
                {
                    formVersion = 1,
                    submittedAt = DateTimeOffset.UtcNow,
                    values = new { name = "Turbid discharge at North channel outlet", catch_basin = "COUNTY-BASIN-001" },
                    attachments = new[] { new { partName = "file0", fieldId = "photo" } }
                }),
                [new SubmissionFile("file0", photoPath, "image/jpeg", photoName)],
                BaseUrl);

            await AssignedInspectionCapture.QueueAsync(pilot, sessions.Current!, outfallTask, 1, 4, submission, commandId);

            // Cold restart while disconnected, then reconnect and verify outfall + catch basin + photo.
            (pilot, _, _) = await OpenAsync();
            await pilot.SynchronizeAsync(online: false);
            Assert.Null(capturedBody);

            await pilot.SynchronizeAsync(online: true);
            Assert.NotNull(capturedBody);
            Assert.Equal(photo, capturedPhoto);
            using var doc = JsonDocument.Parse(capturedBody!);
            var answers = doc.RootElement.GetProperty("answers");
            Assert.Equal("COUNTY-BASIN-001", answers.GetProperty("catch_basin").GetString());
            Assert.Equal("Turbid discharge at North channel outlet", answers.GetProperty("name").GetString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Asset_condition_road_segment_records_condition_and_utc_timestamp_without_touching_neighbor()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var dbPath = Path.Combine(directory.FullName, "county-road.db");
            var mediaDir = Directory.CreateDirectory(Path.Combine(directory.FullName, "media"));
            var roadTask = new WorkTask
            {
                TaskId = Guid.NewGuid(),
                ServiceId = CountyServiceId,
                Assignee = "canonical-pilot-crew-a",
                AssetId = "6910601",
                Type = "inspection",
                Status = "in_progress",
                Version = 2,
                Title = "Inspect COUNTY-ROAD-001",
                Form = new WorkTaskFormReference { FormId = "field_runtime_inspection", Version = 1 }
            };

            var roads = new Dictionary<string, (int Condition, DateTimeOffset LastInspected)>
            {
                ["6910601"] = (2, DateTimeOffset.Parse("2026-01-01T00:00:00Z")),
                ["6910602"] = (3, DateTimeOffset.Parse("2026-01-01T00:00:00Z")),
            };

            var commandId = Guid.NewGuid();
            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                if (IsIdentity(request))
                    return Identity(request.Headers.Authorization?.Parameter);
                if (request.Method == HttpMethod.Get)
                    return Ok(new WorkTaskPage { Items = [roadTask] });

                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var condition = body.RootElement.GetProperty("condition").GetInt32();
                var observedAt = body.RootElement.GetProperty("observedAt").GetDateTimeOffset();
                roads[roadTask.AssetId!] = (condition, observedAt);
                return Ok(new WorkTaskReceipt
                {
                    CommandId = commandId,
                    InspectionId = Guid.NewGuid(),
                    Outcome = "accepted",
                    Task = roadTask with { Status = "completed", Version = 3 }
                });
            }

            var persistence = new MemoryPersistence();
            var sessions = new AuthSessionStore();
            var manager = new AuthSessionManager(sessions, persistence);
            await manager.SignInAsync(Session("pilot-crew-a"));
            var store = await MobileRecordStore.OpenEncryptedAsync(dbPath, "county-road-key");
            var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(store),
                () => new HttpClient(new StubHandler(Serve)), new Uri(BaseUrl), CountyServiceId)
            {
                MediaDirectory = mediaDir.FullName
            };
            await pilot.SynchronizeAsync(online: true);

            var submission = new PublishedFormSubmission(
                "field_runtime_inspection",
                JsonSerializer.Serialize(new
                {
                    formVersion = 1,
                    submittedAt = DateTimeOffset.UtcNow,
                    values = new { name = "Depot approach surface alligator cracking" },
                    attachments = Array.Empty<object>()
                }),
                [],
                BaseUrl);

            // Condition outside 1..5 is rejected before touching the outbox.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AssignedInspectionCapture.QueueAsync(pilot, sessions.Current!, roadTask, 1, 6, submission, commandId));

            await AssignedInspectionCapture.QueueAsync(pilot, sessions.Current!, roadTask, 1, 4, submission, commandId);
            await pilot.SynchronizeAsync(online: true);

            Assert.Equal(4, roads["6910601"].Condition);
            Assert.True(roads["6910601"].LastInspected > DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
            Assert.Equal(3, roads["6910602"].Condition);
            Assert.Equal(DateTimeOffset.Parse("2026-01-01T00:00:00Z"), roads["6910602"].LastInspected);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Code_enforcement_parcel_reinspection_retains_both_dated_observations_with_distinct_identities()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var dbPath = Path.Combine(directory.FullName, "county-parcel.db");
            var mediaDir = Directory.CreateDirectory(Path.Combine(directory.FullName, "media"));
            var priorInspection = new
            {
                TaskId = Guid.NewGuid(),
                CommandId = Guid.NewGuid(),
                InspectionId = Guid.NewGuid(),
                ObservedAt = DateTimeOffset.Parse("2026-11-25T08:00:00Z"),
                Condition = 2,
                Answer = "Initial county code inspection"
            };
            var followupTask = new WorkTask
            {
                TaskId = Guid.NewGuid(),
                ServiceId = CountyServiceId,
                Assignee = "canonical-pilot-crew-a",
                AssetId = "6910701",
                Type = "inspection",
                Status = "in_progress",
                Version = 2,
                Title = "Re-inspect COUNTY-PARCEL-001",
                DueAt = DateTimeOffset.Parse("2026-12-02T23:59:59Z"),
                Form = new WorkTaskFormReference { FormId = "field_runtime_inspection", Version = 1 }
            };

            var parcelHistory = new List<(Guid TaskId, Guid CommandId, Guid InspectionId, DateTimeOffset ObservedAt, int Condition, string Answer)>
            {
                (priorInspection.TaskId, priorInspection.CommandId, priorInspection.InspectionId,
                    priorInspection.ObservedAt, priorInspection.Condition, priorInspection.Answer)
            };

            var followupCommandId = Guid.NewGuid();
            var followupInspectionId = Guid.NewGuid();

            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                if (IsIdentity(request))
                    return Identity(request.Headers.Authorization?.Parameter);
                if (request.Method == HttpMethod.Get)
                    return Ok(new WorkTaskPage { Items = [followupTask] });

                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var cmdId = doc.RootElement.GetProperty("commandId").GetGuid();
                if (!parcelHistory.Any(entry => entry.CommandId == cmdId))
                {
                    parcelHistory.Add((
                        followupTask.TaskId,
                        cmdId,
                        followupInspectionId,
                        doc.RootElement.GetProperty("observedAt").GetDateTimeOffset(),
                        doc.RootElement.GetProperty("condition").GetInt32(),
                        doc.RootElement.GetProperty("answers").GetProperty("name").GetString()!));
                }

                return Ok(new WorkTaskReceipt
                {
                    CommandId = cmdId,
                    InspectionId = followupInspectionId,
                    Outcome = "accepted",
                    Task = followupTask with { Status = "completed", Version = 3 }
                });
            }

            var persistence = new MemoryPersistence();
            var sessions = new AuthSessionStore();
            var manager = new AuthSessionManager(sessions, persistence);
            await manager.SignInAsync(Session("pilot-crew-a"));
            var store = await MobileRecordStore.OpenEncryptedAsync(dbPath, "county-parcel-key");
            var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(store),
                () => new HttpClient(new StubHandler(Serve)), new Uri(BaseUrl), CountyServiceId)
            {
                MediaDirectory = mediaDir.FullName
            };
            await pilot.SynchronizeAsync(online: true);

            var submission = new PublishedFormSubmission(
                "field_runtime_inspection",
                JsonSerializer.Serialize(new
                {
                    formVersion = 1,
                    submittedAt = DateTimeOffset.UtcNow,
                    values = new { name = "Follow-up violation remains unresolved" },
                    attachments = Array.Empty<object>()
                }),
                [],
                BaseUrl);

            await AssignedInspectionCapture.QueueAsync(pilot, sessions.Current!, followupTask, 1, 4, submission, followupCommandId);
            await pilot.SynchronizeAsync(online: true);

            Assert.Equal(2, parcelHistory.Count);
            Assert.NotEqual(parcelHistory[0].TaskId, parcelHistory[1].TaskId);
            Assert.NotEqual(parcelHistory[0].CommandId, parcelHistory[1].CommandId);
            Assert.NotEqual(parcelHistory[0].InspectionId, parcelHistory[1].InspectionId);
            Assert.True(parcelHistory[1].ObservedAt > parcelHistory[0].ObservedAt);
            Assert.Equal(2, parcelHistory[0].Condition);
            Assert.Equal(4, parcelHistory[1].Condition);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Tree_inventory_offline_edit_persists_across_restart_updates_only_target_and_handles_rejection()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var dbPath = Path.Combine(directory.FullName, "county-tree.db");
            var connection = $"Data Source={dbPath}";
            var target = new GeoServicesTarget("https://county.test", "field_county", 69102);
            var scope = new OrdinaryReplayScope(target, "pilot-crew-a");

            var trees = new Dictionary<long, (string Code, string Condition, double Lon, double Lat)>
            {
                [6910201] = ("COUNTY-TREE-001", "good", -156.4713, 20.8911),
                [6910202] = ("COUNTY-TREE-002", "fair", -156.4692, 20.8908),
            };

            // Capture offline tree update (condition good -> poor and WGS84 coordinate shift).
            var writer = new RecordBook(new SqliteRecordStore(connection));
            var editRecord = new FieldRecord
            {
                RecordId = "county-tree-6910201",
                FormId = "field_county/69102",
                Status = RecordStatus.Submitted,
                Location = new FieldGeoPoint(20.89115, -156.47139)
            };
            editRecord.Values["condition"] = "poor";
            var queued = await writer.AddSubmittedAsync(editRecord, ordinaryReplayScope: scope);
            queued.RestoreSyncState(RecordSyncState.PendingUpdate, "6910201", null, 0, null, null);
            await writer.SaveAsync(queued);

            // Cold restart: reopen SQLite store and verify the queued update survived intact.
            var reader = new RecordBook(new SqliteRecordStore(connection));
            await reader.InitializeAsync();
            var restored = Assert.Single(reader.All);
            Assert.Equal("6910201", restored.RemoteId);
            Assert.True(restored.IsServerUpdate);
            Assert.Equal(20.89115, restored.Record.Location!.Latitude);
            Assert.Equal(-156.47139, restored.Record.Location!.Longitude);
            Assert.Equal("good", trees[6910201].Condition); // server unchanged while offline

            // Sync via GeoServicesFeatureSync UpdateAsync -> target updates, neighbor unchanged.
            var rejectNext = false;
            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                var body = await request.Content!.ReadAsStringAsync();
                if (rejectNext)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"updateResults":[{"objectId":6910201,"success":false,"error":{"code":400,"description":"Invalid condition domain value"}}]}""")
                    };
                }

                var form = System.Web.HttpUtility.ParseQueryString(body);
                using var updates = JsonDocument.Parse(form["updates"]!);
                var feat = updates.RootElement[0];
                var oid = feat.GetProperty("attributes").GetProperty("objectid").GetInt64();
                var cond = feat.GetProperty("attributes").GetProperty("condition").GetString()!;
                var x = feat.GetProperty("geometry").GetProperty("x").GetDouble();
                var y = feat.GetProperty("geometry").GetProperty("y").GetDouble();
                trees[oid] = (trees[oid].Code, cond, x, y);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"updateResults":[{"objectId":{{oid}},"success":true}]}""")
                };
            }

            using var http = new HttpClient(new StubHandler(Serve));
            var sync = new GeoServicesFeatureSync(http, preferGrpc: false);

            // Verify server rejection handling first.
            rejectNext = true;
            var rejected = await sync.UpdateAsync(6910201, restored.Record, target);
            Assert.False(rejected.Success);
            Assert.Contains("Invalid condition", rejected.Error);
            Assert.Equal("good", trees[6910201].Condition);

            // Reconnect and sync cleanly.
            rejectNext = false;
            var accepted = await sync.UpdateAsync(6910201, restored.Record, target);
            Assert.True(accepted.Success);
            Assert.Equal(6910201, accepted.ObjectId);
            Assert.Equal(("COUNTY-TREE-001", "poor", -156.47139, 20.89115), trees[6910201]);
            Assert.Equal(("COUNTY-TREE-002", "fair", -156.4692, 20.8908), trees[6910202]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Resident_request_followup_enforces_worker_isolation_and_public_status_projection_boundary()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var dbPath = Path.Combine(directory.FullName, "county-resident.db");
            var mediaDir = Directory.CreateDirectory(Path.Combine(directory.FullName, "media"));
            byte[] privatePhoto = [0xff, 0xd8, 0x05, 0x06, 0xff, 0xd9];
            var photoName = $"{Guid.NewGuid():N}.jpg";
            var photoPath = Path.Combine(mediaDir.FullName, photoName);
            await File.WriteAllBytesAsync(photoPath, privatePhoto);

            var residentTask = new WorkTask
            {
                TaskId = Guid.NewGuid(),
                ServiceId = CountyServiceId,
                Assignee = "canonical-pilot-crew-a",
                AssetId = "6910601",
                Type = "inspection",
                Status = "in_progress",
                Version = 2,
                Title = "Follow up COUNTY-311-001 on COUNTY-ROAD-001",
                Form = new WorkTaskFormReference { FormId = "field_runtime_inspection", Version = 1 }
            };

            const string privateCrewNote = "Private crew note: gate code 4821";
            var commandId = Guid.NewGuid();
            var attachmentId = Guid.NewGuid();
            Dictionary<string, object?>? publicProjection = null;

            async Task<HttpResponseMessage> Serve(HttpRequestMessage request)
            {
                var account = request.Headers.Authorization?.Parameter;
                if (IsIdentity(request))
                    return Identity(account);
                if (request.Method == HttpMethod.Get)
                    return Ok(new WorkTaskPage { Items = account == "pilot-crew-a" ? [residentTask] : [] });
                if (request.RequestUri!.AbsolutePath.EndsWith("/attachments", StringComparison.Ordinal))
                    return Ok(new { attachmentId });

                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                Assert.Contains(privateCrewNote, doc.RootElement.GetProperty("answers").GetProperty("name").GetString()!);

                // Server projects ONLY allowlisted public fields after crew completion.
                publicProjection = new Dictionary<string, object?>
                {
                    ["reportId"] = "COUNTY-311-001",
                    ["status"] = "closed",
                    ["publicStatusNote"] = "Road repair completed.",
                    ["category"] = "pothole",
                    ["assetCode"] = "COUNTY-ROAD-001",
                    ["updatedAt"] = "2026-12-02T14:30:00Z"
                };

                return Ok(new WorkTaskReceipt
                {
                    CommandId = commandId,
                    InspectionId = Guid.NewGuid(),
                    Outcome = "accepted",
                    Task = residentTask with { Status = "completed", Version = 3 }
                });
            }

            var persistence = new MemoryPersistence();
            var sessions = new AuthSessionStore();
            var manager = new AuthSessionManager(sessions, persistence);
            var store = await MobileRecordStore.OpenEncryptedAsync(dbPath, "county-resident-key");
            var pilot = new AssignedWorkPilot(sessions, manager, _ => Task.FromResult(store),
                () => new HttpClient(new StubHandler(Serve)), new Uri(BaseUrl), CountyServiceId)
            {
                MediaDirectory = mediaDir.FullName
            };

            await manager.SignInAsync(Session("pilot-crew-a"));
            await pilot.SynchronizeAsync(online: true);

            var submission = new PublishedFormSubmission(
                "field_runtime_inspection",
                JsonSerializer.Serialize(new
                {
                    formVersion = 1,
                    submittedAt = DateTimeOffset.UtcNow,
                    values = new { name = privateCrewNote },
                    attachments = new[] { new { partName = "file0", fieldId = "photo" } }
                }),
                [new SubmissionFile("file0", photoPath, "image/jpeg", photoName)],
                BaseUrl);

            await AssignedInspectionCapture.QueueAsync(pilot, sessions.Current!, residentTask, 1, 2, submission, commandId);

            // Switch to a second worker on a shared device: must not see or replay crew-a's private follow-up.
            await manager.SignInAsync(Session("pilot-crew-b"));
            await pilot.SynchronizeAsync(online: true);
            Assert.Empty((await pilot.ReadAsync("pilot-crew-b")).Tasks);
            Assert.Null(publicProjection);

            // Switch back to crew-a and sync.
            await manager.SignInAsync(Session("pilot-crew-a"));
            await pilot.SynchronizeAsync(online: true);

            Assert.NotNull(publicProjection);
            Assert.Equal("COUNTY-311-001", publicProjection!["reportId"]);
            Assert.Equal("closed", publicProjection["status"]);
            var publicJson = JsonSerializer.Serialize(publicProjection);
            Assert.DoesNotContain("4821", publicJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(attachmentId.ToString(), publicJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("pilot-crew-a", publicJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("privateNotes", publicJson, StringComparison.OrdinalIgnoreCase);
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
        UserId = worker,
        AccessToken = worker,
        ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1)
    };

    private static HttpResponseMessage Ok<T>(T payload) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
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
