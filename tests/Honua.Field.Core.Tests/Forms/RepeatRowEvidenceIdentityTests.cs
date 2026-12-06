// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Field;
using Honua.Field.Core.Field.Annotation;
using Honua.Field.Core.Field.Capture;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Core.Forms;
using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;
using Honua.Field.Core.Sync;
using Honua.Mobile.Offline.Tasks;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;
using Honua.Sdk.Field.Tasks;
using PublishedFormSubmission = Honua.Field.Core.Forms.PublishedFormSubmission;

namespace Honua.Field.Core.Tests.Forms;

public sealed class RepeatRowEvidenceIdentityTests
{
    private static readonly Uri Server = new("https://field.example/");

    private const string PublishedRepeatPackageJson = """
        {
          "formId": "pole-inspection",
          "version": 4,
          "status": "published",
          "package": {
            "formId": "pole-inspection",
            "schemaVersion": "honua.form-package.v1",
            "expressionLanguage": "xlsform",
            "offlinePolicy": { "enabled": true },
            "submitPolicy": { "requiresGeometry": false },
            "fields": [
              { "fieldId": "siteName", "label": "Site", "type": "text", "required": true },
              { "fieldId": "heroPhoto", "label": "Overview photo", "type": "photo" },
              { "fieldId": "defectKind", "label": "Defect", "type": "text", "required": true },
              { "fieldId": "defectPhoto", "label": "Defect photo", "type": "photo" },
              { "fieldId": "defectLocation", "label": "Defect location", "type": "location" }
            ],
            "sections": [
              { "sectionId": "main", "label": "Main", "fieldIds": ["siteName", "heroPhoto"] },
              { "sectionId": "defects", "label": "Defects", "repeatable": true, "fieldIds": ["defectKind", "defectPhoto", "defectLocation"] }
            ]
          }
        }
        """;

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Fact]
    public void Repeat_rows_preserve_stable_uuid_and_evidence_ownership_across_reorder_delete_and_record_roundtrip()
    {
        var package = PublishedFormPackage.Parse("pole-inspection", PublishedRepeatPackageJson);
        var session = package.CreateSession("rec-100");
        session.SetValue("siteName", "North Substation");

        var defects = session.GetRepeat("defects");
        var rowA = defects.AddInstance();
        var rowB = defects.AddInstance();
        var rowC = defects.AddInstance();

        Assert.True(Guid.TryParse(rowA.RepeatRowId, out _));
        Assert.True(Guid.TryParse(rowB.RepeatRowId, out _));
        Assert.True(Guid.TryParse(rowC.RepeatRowId, out _));
        Assert.Equal(3, new[] { rowA.RepeatRowId, rowB.RepeatRowId, rowC.RepeatRowId }.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("defects", rowA.SectionId);
        Assert.Equal(rowA.RepeatRowId, rowA.InstanceId);

        rowA.SetValue("defectKind", "crack");
        rowB.SetValue("defectKind", "rust");
        rowC.SetValue("defectKind", "leak");

        var photoField = rowA.GetField("defectPhoto").Field;
        var widgetA = new MediaCaptureField(rowA, photoField);
        var widgetB = new MediaCaptureField(rowB, photoField);
        var widgetC = new MediaCaptureField(rowC, photoField);

        var photoA = widgetA.Capture("/tmp/a.jpg", "image/jpeg", 100, attachmentId: "att-a");
        var photoB = widgetB.Capture("/tmp/b.jpg", "image/jpeg", 200, attachmentId: "att-b");
        var photoC = widgetC.Capture("/tmp/c.jpg", "image/jpeg", 300, attachmentId: "att-c");

        Assert.Equal(new RepeatRowEvidenceKey("defects", rowA.RepeatRowId, "defectPhoto"), photoA.RepeatEvidenceKey);
        Assert.Equal(new RepeatRowEvidenceKey("defects", rowB.RepeatRowId, "defectPhoto"), photoB.RepeatEvidenceKey);
        Assert.Equal(new RepeatRowEvidenceKey("defects", rowC.RepeatRowId, "defectPhoto"), photoC.RepeatEvidenceKey);

        // Top-level media has no repeat correlation key.
        var topPhoto = new MediaCaptureField(session, session.GetField("heroPhoto").Field)
            .Capture("/tmp/hero.jpg", "image/jpeg", 50, attachmentId: "att-hero");
        Assert.Null(topPhoto.RepeatFieldId);
        Assert.Null(topPhoto.RepeatRowId);
        Assert.Null(topPhoto.RepeatEvidenceKey);

        // Annotating and updating metadata on a repeat-row attachment preserves its repeat-row identity.
        var overlay = new PhotoAnnotationOverlay([
            new PhotoAnnotation { Shape = AnnotationShape.Text, Points = [new(0.2, 0.2)], Text = "Hairline" },
        ]);
        var annotatedA = widgetA.Annotate(photoA.AttachmentId, overlay, "/tmp/a-ann.png", "image/png", 120);
        Assert.Equal(new RepeatRowEvidenceKey("defects", rowA.RepeatRowId, "defectPhoto"), annotatedA.RepeatEvidenceKey);

        var captionedA = widgetA.UpdateMetadata(photoA.AttachmentId, new MediaCaptureMetadata { Caption = "North face" });
        Assert.Equal(new RepeatRowEvidenceKey("defects", rowA.RepeatRowId, "defectPhoto"), captionedA.RepeatEvidenceKey);

        // Delete middle row B: surviving rows A and C keep their exact RepeatRowIds; new row D never collides.
        Assert.True(defects.RemoveInstance(rowB.RepeatRowId));
        Assert.Null(defects.FindInstance(rowB.RepeatRowId));
        Assert.Throws<KeyNotFoundException>(() => defects.GetInstance(rowB.RepeatRowId));
        Assert.Empty(session.GetRepeatMedia("defects", rowB.RepeatRowId));

        var rowD = defects.AddInstance();
        rowD.SetValue("defectKind", "loose-bolt");
        Assert.NotEqual(rowB.RepeatRowId, rowD.RepeatRowId);
        Assert.NotEqual(rowA.RepeatRowId, rowD.RepeatRowId);
        Assert.NotEqual(rowC.RepeatRowId, rowD.RepeatRowId);

        // Reorder C to index 0: IDs and evidence ownership remain bound to each row, never array index.
        Assert.False(defects.MoveInstance(rowC.RepeatRowId, 1)); // already at index 1
        Assert.False(defects.MoveInstance("nonexistent-row", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => defects.MoveInstance(rowC.RepeatRowId, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => defects.MoveInstance(rowC.RepeatRowId, 99));

        Assert.True(defects.MoveInstance(rowC.RepeatRowId, 0));
        Assert.Equal([rowC.RepeatRowId, rowA.RepeatRowId, rowD.RepeatRowId], defects.Instances.Select(r => r.RepeatRowId));
        Assert.Same(rowC, defects.GetInstance(rowC.RepeatRowId));

        var mediaForC = session.GetRepeatMedia("defects", rowC.RepeatRowId, "defectPhoto");
        Assert.Equal("att-c", Assert.Single(mediaForC).AttachmentId);
        var allMediaForA = session.GetRepeatMedia("defects", rowA.RepeatRowId);
        Assert.Equal("att-a", Assert.Single(allMediaForA).AttachmentId);

        // Persist into FieldRecord.Repeats and round-trip through JSON + FormSession.Open.
        Assert.True(session.Validate().IsValid);
        var persistedRepeats = session.Record.Repeats["defects"];
        Assert.Equal(3, persistedRepeats.Count);
        Assert.Equal("att-c", Assert.Single(persistedRepeats[0].Media).AttachmentId);
        Assert.Equal("att-a", Assert.Single(persistedRepeats[1].Media).AttachmentId);
        Assert.Empty(persistedRepeats[2].Media);

        // Simulate JSON deserialization where _repeatRowId arrives as a JsonElement string.
        persistedRepeats[0].Values[RepeatRowIdentity.RowIdValueKey] = JsonSerializer.SerializeToElement(rowC.RepeatRowId);
        var reopened = FormSession.Open(package.Definition, session.Record);
        var reopenedGroup = reopened.GetRepeat("defects");
        Assert.Equal([rowC.RepeatRowId, rowA.RepeatRowId, rowD.RepeatRowId], reopenedGroup.Instances.Select(r => r.RepeatRowId));
        Assert.Equal("leak", reopenedGroup.GetInstance(rowC.RepeatRowId).GetValue("defectKind"));
        Assert.Equal("crack", reopenedGroup.GetInstance(rowA.RepeatRowId).GetValue("defectKind"));

        // Persisted repeat-row media is restored on FormSession.Open and survives subsequent Validate().
        var restoredMediaC = Assert.Single(reopened.GetRepeatMedia("defects", rowC.RepeatRowId, "defectPhoto"));
        Assert.Equal("att-c", restoredMediaC.AttachmentId);
        Assert.Equal(new RepeatRowEvidenceKey("defects", rowC.RepeatRowId, "defectPhoto"), restoredMediaC.RepeatEvidenceKey);
        var restoredMediaA = Assert.Single(reopened.GetRepeatMedia("defects", rowA.RepeatRowId, "defectPhoto"));
        Assert.Equal("att-a", restoredMediaA.AttachmentId);
        Assert.True(reopened.Validate().IsValid);
        Assert.Equal("att-c", Assert.Single(reopened.Record.Repeats["defects"][0].Media).AttachmentId);
        Assert.Equal("att-a", Assert.Single(reopened.Record.Repeats["defects"][1].Media).AttachmentId);
    }

    [Fact]
    public async Task Two_repeat_rows_with_distinct_photos_survive_partial_failure_relocation_and_idempotent_retry_with_exact_hashes()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var application = Path.Combine(root.FullName, "Application");
            var oldContainer = Path.Combine(application, Guid.NewGuid().ToString("D"));
            var newContainer = Path.Combine(application, Guid.NewGuid().ToString("D"));
            var mediaDir = Directory.CreateDirectory(Path.Combine(oldContainer, "Library", "media"));

            var bytes1 = new byte[] { 0xFF, 0xD8, 0x10, 0x20, 0x30 };
            var bytes2 = new byte[] { 0xFF, 0xD8, 0xAA, 0xBB, 0xCC, 0xDD };
            var path1 = Path.Combine(mediaDir.FullName, $"{Guid.NewGuid():N}.jpg");
            var path2 = Path.Combine(mediaDir.FullName, $"{Guid.NewGuid():N}.jpg");
            await File.WriteAllBytesAsync(path1, bytes1);
            await File.WriteAllBytesAsync(path2, bytes2);

            var package = PublishedFormPackage.Parse("pole-inspection", PublishedRepeatPackageJson);
            var session = package.CreateSession("insp-retry-1");
            session.SetValue("siteName", "East Feeder");

            var row1 = session.AddRepeatInstance("defects");
            row1.SetValue("defectKind", "broken-insulator");
            var att1 = new MediaCaptureField(row1, row1.GetField("defectPhoto").Field)
                .Capture(path1, "image/jpeg", bytes1.Length, attachmentId: "photo-row-1");

            var row2 = session.AddRepeatInstance("defects");
            row2.SetValue("defectKind", "leaning-crossarm");
            var att2 = new MediaCaptureField(row2, row2.GetField("defectPhoto").Field)
                .Capture(path2, "image/jpeg", bytes2.Length, attachmentId: "photo-row-2");

            var submission = PublishedFormSubmission.Capture(package, session, Server);

            // Wire payload carries ordered repeatRowIds and correlated repeatFieldId/repeatRowId/sha256 on each attachment.
            var rowIds = submission.GetRepeatRowIds();
            Assert.Equal([row1.RepeatRowId, row2.RepeatRowId], rowIds["defects"]);

            var allAttachments = submission.GetAttachments();
            Assert.Equal(2, allAttachments.Count);
            Assert.True(submission.TryResolveAttachment(att1.AttachmentId, out var resolved1));
            Assert.NotNull(resolved1);
            Assert.Equal(new RepeatRowEvidenceKey("defects", row1.RepeatRowId, "defectPhoto"), resolved1!.RepeatEvidenceKey);
            Assert.Equal(Sha256Hex(bytes1), resolved1.Sha256);

            var row1Attachments = submission.GetRepeatRowAttachments("defects", row1.RepeatRowId, "defectPhoto");
            var row2Attachments = submission.GetRepeatRowAttachments("defects", row2.RepeatRowId);
            Assert.Equal("photo-row-1", Assert.Single(row1Attachments).ClientAttachmentId);
            Assert.Equal(Sha256Hex(bytes1), row1Attachments[0].Sha256);
            Assert.Equal("photo-row-2", Assert.Single(row2Attachments).ClientAttachmentId);
            Assert.Equal(Sha256Hex(bytes2), row2Attachments[0].Sha256);

            // Attempt 1: partial attachment failure (only 1 of 2 attachments confirmed) -> stays pending/retryable.
            const string partialReceiptJson = """
                {
                  "status": "accepted", "formId": "pole-inspection", "formVersion": 4,
                  "targetFeatureId": 42, "editOutcome": { "succeeded": true },
                  "attachmentOutcomes": [
                    { "clientAttachmentId": "photo-row-1", "fieldId": "defectPhoto", "status": "accepted", "attachmentId": 101 }
                  ]
                }
                """;
            using (var http1 = new HttpClient(new RecordingHandler(partialReceiptJson)) { BaseAddress = Server })
            {
                var partial = await submission.UploadAsync(http1);
                Assert.False(partial.Success);
                Assert.False(partial.CanCorrectSubmission);
            }

            // Attempt 2: server returns mismatched fieldId for an outcome -> rejected by client verification.
            const string mismatchedFieldReceiptJson = """
                {
                  "status": "accepted", "formId": "pole-inspection", "formVersion": 4,
                  "targetFeatureId": 42, "editOutcome": { "succeeded": true },
                  "attachmentOutcomes": [
                    { "clientAttachmentId": "photo-row-1", "fieldId": "wrongField", "status": "accepted", "attachmentId": 101 },
                    { "clientAttachmentId": "photo-row-2", "fieldId": "defectPhoto", "status": "accepted", "attachmentId": 102 }
                  ]
                }
                """;
            using (var http2 = new HttpClient(new RecordingHandler(mismatchedFieldReceiptJson)) { BaseAddress = Server })
            {
                var mismatch = await submission.UploadAsync(http2);
                Assert.False(mismatch.Success);
                Assert.False(mismatch.CanCorrectSubmission);
            }

            // Relocate media container before Attempt 3 (simulates iOS upgrade / restart before retry).
            Directory.Move(oldContainer, newContainer);
            var relocatedMediaDir = Path.Combine(newContainer, "Library", "media");
            var replay = submission.ResolveMediaPaths(relocatedMediaDir);
            Assert.Equal(submission.RequestJson, replay.RequestJson);

            // Attempt 3: server accepts idempotent replay and returns distinct server attachment IDs.
            const string acceptedReceiptJson = """
                {
                  "status": "accepted", "formId": "pole-inspection", "formVersion": 4,
                  "targetFeatureId": 42, "idempotentReplay": true,
                  "editOutcome": { "succeeded": true, "created": 1 },
                  "attachmentOutcomes": [
                    { "clientAttachmentId": "photo-row-1", "fieldId": "defectPhoto", "status": "accepted", "attachmentId": 101, "privacyApplied": true },
                    { "clientAttachmentId": "photo-row-2", "fieldId": "defectPhoto", "status": "accepted", "attachmentId": 102, "privacyApplied": false }
                  ]
                }
                """;
            var handler3 = new RecordingHandler(acceptedReceiptJson);
            using (var http3 = new HttpClient(handler3) { BaseAddress = Server })
            {
                var ok = await replay.UploadAsync(http3);
                Assert.True(ok.Success);
                Assert.Equal(42, ok.ObjectId);
            }

            // Verify exact multipart bytes uploaded on replay matched each row's photo.
            Assert.Equal(bytes1, handler3.CapturedParts["file0"]);
            Assert.Equal(bytes2, handler3.CapturedParts["file1"]);

            // Correlate receipt back to each repeat row and verify exact server attachment ID + content hash.
            var receipt = new PublishedFormSubmissionReceipt
            {
                Status = "accepted",
                FormId = "pole-inspection",
                FormVersion = 4,
                TargetFeatureId = 42,
                IdempotentReplay = true,
                AttachmentOutcomes =
                [
                    new PublishedFormAttachmentOutcome("photo-row-1", "defectPhoto", "accepted", 101, null, true),
                    new PublishedFormAttachmentOutcome("photo-row-2", "defectPhoto", "accepted", 102, null, false),
                ],
            };
            var correlated = replay.CorrelateReceiptAttachments(receipt);
            Assert.Equal(2, correlated.Count);

            var row1Binding = Assert.Single(correlated, item => item.Attachment.RepeatRowId == row1.RepeatRowId);
            var row2Binding = Assert.Single(correlated, item => item.Attachment.RepeatRowId == row2.RepeatRowId);
            Assert.Equal(101, row1Binding.ServerAttachmentId);
            Assert.True(row1Binding.PrivacyApplied);
            Assert.Equal(Sha256Hex(bytes1), row1Binding.Attachment.Sha256);
            Assert.Equal(bytes1, await File.ReadAllBytesAsync(row1Binding.Attachment.File.LocalPath));

            Assert.Equal(102, row2Binding.ServerAttachmentId);
            Assert.False(row2Binding.PrivacyApplied);
            Assert.Equal(Sha256Hex(bytes2), row2Binding.Attachment.Sha256);
            Assert.Equal(bytes2, await File.ReadAllBytesAsync(row2Binding.Attachment.File.LocalPath));

            // Negative correlation checks: rejected, mismatched, or incomplete receipts throw.
            Assert.Throws<InvalidOperationException>(() => replay.CorrelateReceiptAttachments(new PublishedFormSubmissionReceipt
            {
                Status = "rejected",
                FormId = "pole-inspection",
                FormVersion = 4,
                AttachmentOutcomes = receipt.AttachmentOutcomes,
            }));
            Assert.Throws<InvalidOperationException>(() => replay.CorrelateReceiptAttachments(new PublishedFormSubmissionReceipt
            {
                Status = "accepted",
                FormId = "pole-inspection",
                FormVersion = 4,
                TargetFeatureId = 42,
                AttachmentOutcomes = [new PublishedFormAttachmentOutcome("photo-row-1", "defectPhoto", "accepted", 101, null, false)],
            }));
            Assert.Throws<InvalidOperationException>(() => replay.CorrelateReceiptAttachments(new PublishedFormSubmissionReceipt
            {
                Status = "accepted",
                FormId = "pole-inspection",
                FormVersion = 4,
                TargetFeatureId = 42,
                AttachmentOutcomes =
                [
                    new PublishedFormAttachmentOutcome("photo-row-1", "otherField", "accepted", 101, null, false),
                    new PublishedFormAttachmentOutcome("photo-row-2", "defectPhoto", "accepted", 102, null, false),
                ],
            }));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Server_rejection_correction_reopens_repeat_row_ids_and_preserves_evidence_across_delete_and_reorder()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var dbPath = Path.Combine(dir.FullName, "records.db");
            var p1 = Path.Combine(dir.FullName, "p1.jpg");
            var p2 = Path.Combine(dir.FullName, "p2.jpg");
            var p3 = Path.Combine(dir.FullName, "p3.jpg");
            var p4 = Path.Combine(dir.FullName, "p4.jpg");
            byte[] b1 = [1, 1, 1], b2 = [2, 2, 2], b3 = [3, 3, 3], b4 = [4, 4, 4];
            await File.WriteAllBytesAsync(p1, b1);
            await File.WriteAllBytesAsync(p2, b2);
            await File.WriteAllBytesAsync(p3, b3);
            await File.WriteAllBytesAsync(p4, b4);

            var package = PublishedFormPackage.Parse("pole-inspection", PublishedRepeatPackageJson);
            var session = package.CreateSession("insp-correct-1");
            session.SetValue("siteName", "INVALID-SITE");

            var row1 = session.AddRepeatInstance("defects");
            row1.SetValue("defectKind", "one");
            new MediaCaptureField(row1, row1.GetField("defectPhoto").Field).Capture(p1, "image/jpeg", b1.Length, attachmentId: "a1");

            var row2 = session.AddRepeatInstance("defects");
            row2.SetValue("defectKind", "two");
            new MediaCaptureField(row2, row2.GetField("defectPhoto").Field).Capture(p2, "image/jpeg", b2.Length, attachmentId: "a2");

            var row3 = session.AddRepeatInstance("defects");
            row3.SetValue("defectKind", "three");
            new MediaCaptureField(row3, row3.GetField("defectPhoto").Field).Capture(p3, "image/jpeg", b3.Length, attachmentId: "a3");

            Assert.True(session.Submit().IsValid);
            var editorSnapshot = PublishedFormDraft.Capture(package, session, Server);
            var attempt1 = PublishedFormSubmission.Capture(package, session, Server);

            var store = await MobileRecordStore.OpenEncryptedAsync(dbPath, "test-passphrase");
            var book = new RecordBook(store);
            var queued = await book.AddSubmittedAsync(session.Record, attempt1, editorSnapshot);

            // Simulate definitive server rejection -> marks entry SubmissionRejected with editorSnapshot intact.
            Assert.False(await store.ReplayPublishedAsync(queued, (_, _) =>
                Task.FromResult(FeatureSyncResult.Fail("Invalid site name.", 422) with { CanCorrectSubmission = true })));

            var reopenedStore = await MobileRecordStore.OpenEncryptedAsync(dbPath, "test-passphrase");
            var rejected = Assert.Single(await reopenedStore.LoadAllAsync(), e => e.Record.RecordId == "insp-correct-1");
            Assert.Equal(RecordSyncState.SubmissionRejected, rejected.SyncState);

            // Reopen editor snapshot after restart: all 3 RepeatRowIds and attachments return verbatim.
            var (correctedPkg, correctedSession) = rejected.PublishedDraft!.Open("pole-inspection", "insp-correct-1", Server);
            var group = correctedSession.GetRepeat("defects");
            Assert.Equal([row1.RepeatRowId, row2.RepeatRowId, row3.RepeatRowId], group.Instances.Select(r => r.RepeatRowId));
            Assert.Equal("a1", Assert.Single(correctedSession.GetRepeatMedia("defects", row1.RepeatRowId)).AttachmentId);
            Assert.Equal("a2", Assert.Single(correctedSession.GetRepeatMedia("defects", row2.RepeatRowId)).AttachmentId);
            Assert.Equal("a3", Assert.Single(correctedSession.GetRepeatMedia("defects", row3.RepeatRowId)).AttachmentId);

            // Worker corrects siteName, deletes middle row2, reorders row3 ahead of row1, and adds new row4.
            correctedSession.SetValue("siteName", "Valid Substation");
            Assert.True(group.RemoveInstance(row2.RepeatRowId));
            Assert.True(group.MoveInstance(row3.RepeatRowId, 0));
            var row4 = group.AddInstance();
            row4.SetValue("defectKind", "four");
            new MediaCaptureField(row4, row4.GetField("defectPhoto").Field).Capture(p4, "image/jpeg", b4.Length, attachmentId: "a4");

            var attempt2 = PublishedFormSubmission.Capture(correctedPkg, correctedSession, Server, idempotencyKey: "insp-correct-2");
            Assert.Equal([row3.RepeatRowId, row1.RepeatRowId, row4.RepeatRowId], attempt2.GetRepeatRowIds()["defects"]);

            // Deleted row2's photo is absent; surviving row3 & row1 keep their exact original RepeatRowIds & hashes despite index shift.
            Assert.Empty(attempt2.GetRepeatRowAttachments("defects", row2.RepeatRowId));
            Assert.False(attempt2.TryResolveAttachment("a2", out _));

            var attForRow3 = Assert.Single(attempt2.GetRepeatRowAttachments("defects", row3.RepeatRowId, "defectPhoto"));
            Assert.Equal("a3", attForRow3.ClientAttachmentId);
            Assert.Equal(Sha256Hex(b3), attForRow3.Sha256);

            var attForRow1 = Assert.Single(attempt2.GetRepeatRowAttachments("defects", row1.RepeatRowId, "defectPhoto"));
            Assert.Equal("a1", attForRow1.ClientAttachmentId);
            Assert.Equal(Sha256Hex(b1), attForRow1.Sha256);

            var attForRow4 = Assert.Single(attempt2.GetRepeatRowAttachments("defects", row4.RepeatRowId, "defectPhoto"));
            Assert.Equal("a4", attForRow4.ClientAttachmentId);
            Assert.Equal(Sha256Hex(b4), attForRow4.Sha256);
            Assert.NotEqual(row2.RepeatRowId, row4.RepeatRowId);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Legacy_index_only_draft_record_and_submission_migrate_deterministically()
    {
        var package = PublishedFormPackage.Parse("pole-inspection", PublishedRepeatPackageJson);

        // 1. Legacy PublishedFormDraft JSON (old schema: "Repeats" array-of-arrays, no "RepeatRows", no RepeatRowId on attachments).
        const string legacyEditorJson = """
            {
              "CreatedAtUtc": "2026-11-01T00:00:00Z",
              "AssignedUserId": "worker-1",
              "Location": null,
              "Fields": [
                { "FieldId": "siteName", "Value": { "Kind": "value", "Data": "Legacy Site" }, "Media": [] }
              ],
              "Repeats": {
                "defects": [
                  [
                    { "FieldId": "defectKind", "Value": { "Kind": "value", "Data": "rust" }, "Media": [] },
                    {
                      "FieldId": "defectPhoto",
                      "Value": { "Kind": "value", "Data": null },
                      "Media": [
                        { "AttachmentId": "legacy-a1", "FieldId": "defectPhoto", "LocalPath": "/tmp/legacy1.jpg", "MediaType": 0 }
                      ]
                    }
                  ],
                  [
                    { "FieldId": "defectKind", "Value": { "Kind": "value", "Data": "crack" }, "Media": [] },
                    {
                      "FieldId": "defectPhoto",
                      "Value": { "Kind": "value", "Data": null },
                      "Media": [
                        { "AttachmentId": "legacy-a2", "FieldId": "defectPhoto", "LocalPath": "/tmp/legacy2.jpg", "MediaType": 0 }
                      ]
                    }
                  ]
                ]
              }
            }
            """;
        var legacyDraft = new PublishedFormDraft("pole-inspection", "legacy-rec-1", Server.AbsoluteUri, package.EnvelopeJson, legacyEditorJson);

        var expectedRow0 = RepeatRowIdentity.CreateLegacyRowId("legacy-rec-1", "defects", 0);
        var expectedRow1 = RepeatRowIdentity.CreateLegacyRowId("legacy-rec-1", "defects", 1);
        Assert.NotEqual(expectedRow0, expectedRow1);

        // Opening twice produces identical deterministic RepeatRowIds and stamps attachments with correlation metadata.
        var (_, openedFirst) = legacyDraft.Open("pole-inspection", "legacy-rec-1", Server);
        var (_, openedSecond) = legacyDraft.Open("pole-inspection", "legacy-rec-1", Server);

        Assert.Equal([expectedRow0, expectedRow1], openedFirst.GetRepeat("defects").Instances.Select(r => r.RepeatRowId));
        Assert.Equal([expectedRow0, expectedRow1], openedSecond.GetRepeat("defects").Instances.Select(r => r.RepeatRowId));

        var migratedPhoto0 = Assert.Single(openedFirst.GetRepeatMedia("defects", expectedRow0, "defectPhoto"));
        var migratedPhoto1 = Assert.Single(openedFirst.GetRepeatMedia("defects", expectedRow1, "defectPhoto"));
        Assert.Equal(new RepeatRowEvidenceKey("defects", expectedRow0, "defectPhoto"), migratedPhoto0.RepeatEvidenceKey);
        Assert.Equal(new RepeatRowEvidenceKey("defects", expectedRow1, "defectPhoto"), migratedPhoto1.RepeatEvidenceKey);

        // After re-saving, deleting row 0 preserves migrated row 1's identity even at index 0.
        Assert.True(openedFirst.GetRepeat("defects").RemoveInstance(expectedRow0));
        var upgradedDraft = PublishedFormDraft.Capture(package, openedFirst, Server);
        var (_, reopenedUpgraded) = upgradedDraft.Open("pole-inspection", "legacy-rec-1", Server);
        var survivingRow = Assert.Single(reopenedUpgraded.GetRepeat("defects").Instances);
        Assert.Equal(expectedRow1, survivingRow.RepeatRowId);
        Assert.Equal("legacy-a2", Assert.Single(survivingRow.GetMedia("defectPhoto")).AttachmentId);

        // 2. Legacy draft whose attachment already carries an embedded RepeatRowId recovers that ID;
        //    corrupted draft with blank/duplicate RowId recovers unique IDs.
        const string embeddedAndDuplicateJson = """
            {
              "CreatedAtUtc": "2026-11-01T00:00:00Z",
              "Fields": [],
              "RepeatRows": {
                "defects": [
                  {
                    "RowId": "   ",
                    "Fields": [
                      {
                        "FieldId": "defectPhoto",
                        "Value": { "Kind": "value", "Data": null },
                        "Media": [
                          { "AttachmentId": "emb-1", "FieldId": "defectPhoto", "RepeatRowId": "row-embedded-99", "LocalPath": "/tmp/e1.jpg" }
                        ]
                      }
                    ]
                  },
                  {
                    "RowId": "row-embedded-99",
                    "Fields": [
                      { "FieldId": "defectKind", "Value": { "Kind": "value", "Data": "dup" }, "Media": [] }
                    ]
                  }
                ]
              },
              "Repeats": {
                "defects": []
              }
            }
            """;
        var recoveredDraft = new PublishedFormDraft("pole-inspection", "rec-recover", Server.AbsoluteUri, package.EnvelopeJson, embeddedAndDuplicateJson);
        var (_, recovered) = recoveredDraft.Open("pole-inspection", "rec-recover", Server);
        var recoveredRows = recovered.GetRepeat("defects").Instances;
        Assert.Equal(2, recoveredRows.Count);
        Assert.Equal("row-embedded-99", recoveredRows[0].RepeatRowId);
        Assert.NotEqual("row-embedded-99", recoveredRows[1].RepeatRowId);
        Assert.True(Guid.TryParse(recoveredRows[1].RepeatRowId, out _));

        // 3. Legacy FieldRecord.Repeats without _repeatRowId derives deterministic IDs on FormSession.Open.
        var legacyRecord = new FieldRecord { RecordId = "rec-sdk-legacy", FormId = "pole-inspection" };
        legacyRecord.Repeats["defects"] =
        [
            new FieldRepeatInstance { Values = { ["defectKind"] = "a" } },
            new FieldRepeatInstance { Values = { ["defectKind"] = "b" } },
        ];
        var sdkSessionA = FormSession.Open(package.Definition, legacyRecord);
        var sdkSessionB = FormSession.Open(package.Definition, legacyRecord);
        Assert.Equal(
            [RepeatRowIdentity.CreateLegacyRowId("rec-sdk-legacy", "defects", 0), RepeatRowIdentity.CreateLegacyRowId("rec-sdk-legacy", "defects", 1)],
            sdkSessionA.GetRepeat("defects").Instances.Select(r => r.RepeatRowId));
        Assert.Equal(
            sdkSessionA.GetRepeat("defects").Instances.Select(r => r.RepeatRowId),
            sdkSessionB.GetRepeat("defects").Instances.Select(r => r.RepeatRowId));

        // 4. Legacy PublishedFormSubmission without repeatRowIds or repeatFieldId/repeatRowId falls back deterministically.
        var legacySubmission = new PublishedFormSubmission(
            "pole-inspection",
            """
            {
              "formVersion": 4,
              "idempotencyKey": "legacy-sub-1",
              "values": {
                "siteName": "Old",
                "defects": [ { "defectKind": "a" }, { "defectKind": "b" } ]
              },
              "attachments": [
                { "clientAttachmentId": "top-1", "fieldId": "heroPhoto", "partName": "file0", "filename": "hero.jpg", "contentType": "image/jpeg", "sizeBytes": 10 }
              ]
            }
            """,
            [new SubmissionFile("file0", "/tmp/hero.jpg", "image/jpeg", "hero.jpg")],
            Server.AbsoluteUri);
        var legacySubRowIds = legacySubmission.GetRepeatRowIds();
        Assert.Equal(
            [RepeatRowIdentity.CreateLegacyRowId("legacy-sub-1", "defects", 0), RepeatRowIdentity.CreateLegacyRowId("legacy-sub-1", "defects", 1)],
            legacySubRowIds["defects"]);
        var topAttachment = Assert.Single(legacySubmission.GetAttachments());
        Assert.Null(topAttachment.RepeatEvidenceKey);
        Assert.Equal(10, topAttachment.SizeBytes);

        // Submission without attachments property returns empty list cleanly.
        var minimalSubmission = new PublishedFormSubmission("pole-inspection", """{"formVersion":4}""", []);
        Assert.Empty(minimalSubmission.GetAttachments());
        Assert.Empty(minimalSubmission.GetRepeatRowIds());
    }

    [Fact]
    public void Repeat_row_location_still_throws_on_published_submission_capture()
    {
        var package = PublishedFormPackage.Parse("pole-inspection", PublishedRepeatPackageJson);
        var session = package.CreateSession("loc-reject-1");
        session.SetValue("siteName", "Test");
        var row = session.AddRepeatInstance("defects");
        row.SetValue("defectKind", "crack");
        row.SetValue("defectLocation", new FieldGeoPoint(21.31, -157.81));

        Assert.Throws<InvalidOperationException>(() => PublishedFormSubmission.Capture(package, session, Server));
    }

    [Fact]
    public async Task Assigned_inspection_capture_fails_closed_for_repeat_row_evidence_until_task_transport_supports_it()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var media = Directory.CreateDirectory(Path.Combine(dir.FullName, "media"));
            var fileName = $"{Guid.NewGuid():N}.jpg";
            var photoPath = Path.Combine(media.FullName, fileName);
            await File.WriteAllBytesAsync(photoPath, [0xFF, 0xD8, 0xD9]);

            var package = PublishedFormPackage.Parse("pole-inspection", PublishedRepeatPackageJson);
            var session = package.CreateSession("assigned-1");
            session.SetValue("siteName", "Hydrant 7");
            var row = session.AddRepeatInstance("defects");
            row.SetValue("defectKind", "corrosion");
            new MediaCaptureField(row, row.GetField("defectPhoto").Field)
                .Capture(photoPath, "image/jpeg", 3, attachmentId: "assigned-repeat-photo");

            var task = new WorkTask
            {
                TaskId = Guid.NewGuid(),
                ServiceId = "assets",
                Assignee = "canonical-worker",
                AssetId = "hydrant-7",
                Type = "inspection",
                Status = "in_progress",
                Version = 1,
                Title = "Inspect hydrant",
                Form = new WorkTaskFormReference { FormId = "pole-inspection", Version = 4 },
            };

            var submission = PublishedFormSubmission.Capture(package, session, new Uri("https://tasks.test"));
            var sessions = new AuthSessionStore();
            var manager = new AuthSessionManager(sessions, new InMemorySessionPersistence());
            var records = await MobileRecordStore.OpenEncryptedAsync(Path.Combine(dir.FullName, "field.db"), "assigned-key");
            var pilot = new AssignedWorkPilot(
                sessions,
                manager,
                _ => Task.FromResult(records),
                () => new HttpClient(new StubTaskHandler(task)),
                new Uri("https://tasks.test"),
                "assets")
            {
                MediaDirectory = media.FullName,
            };

            await manager.SignInAsync(new AuthSession
            {
                UserId = "worker",
                DisplayName = "Worker",
                AccessToken = "token-1",
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
            });
            await pilot.SynchronizeAsync(online: true);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AssignedInspectionCapture.QueueAsync(pilot, sessions.Current!, task, 9, 4, submission, Guid.NewGuid()));
            Assert.Contains("repeat rows", error.Message);
            Assert.Empty((await pilot.ReadAsync("worker")).Commands);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private sealed class RecordingHandler(string receiptJson) : HttpMessageHandler
    {
        public Dictionary<string, byte[]> CapturedParts { get; } = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            foreach (var part in multipart)
            {
                var name = part.Headers.ContentDisposition!.Name!.Trim('"');
                CapturedParts[name] = await part.ReadAsByteArrayAsync(cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(receiptJson, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class StubTaskHandler(WorkTask task) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent content = request.RequestUri!.AbsolutePath.EndsWith("/api/v1/auth/session", StringComparison.Ordinal)
                ? JsonContent.Create(new { actorId = "canonical-worker", personalActorId = "personal-worker" })
                : JsonContent.Create(new WorkTaskPage { Items = [task] });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class InMemorySessionPersistence : ISessionPersistence
    {
        private AuthSession? _saved;
        public Task SaveAsync(AuthSession session, CancellationToken ct = default) { _saved = session; return Task.CompletedTask; }
        public Task<AuthSession?> LoadAsync(CancellationToken ct = default) => Task.FromResult(_saved);
        public Task ClearAsync(CancellationToken ct = default) { _saved = null; return Task.CompletedTask; }
    }
}
