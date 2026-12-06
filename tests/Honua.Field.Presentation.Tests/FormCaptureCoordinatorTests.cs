// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Ai;
using Honua.Field.Core.Field.Annotation;
using Honua.Field.Core.Field.Capture;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Presentation.Forms;
using Honua.Field.Presentation.Platform;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Presentation.Tests;

public class FormCaptureCoordinatorTests
{
    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeLocationService : IFieldLocationService
    {
        public FieldLocationPermissionStatus Permission { get; set; } = FieldLocationPermissionStatus.Granted;
        public FieldLocationReading? LastKnown { get; set; }
        public bool ThrowOnLastKnown { get; set; }
        public Func<FieldLocationAccuracy, TimeSpan, CancellationToken, Task<FieldLocationCaptureResult>>? OnGetCurrent { get; set; }
        public CancellationToken LastCurrentToken { get; private set; }
        public int CurrentCalls { get; private set; }

        public Task<FieldLocationPermissionStatus> CheckPermissionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Permission);

        public Task<FieldLocationPermissionStatus> RequestPermissionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Permission);

        public Task<FieldLocationReading?> GetLastKnownLocationAsync(CancellationToken cancellationToken = default)
        {
            if (ThrowOnLastKnown)
            {
                throw new InvalidOperationException("cache error");
            }

            return Task.FromResult(LastKnown);
        }

        public Task<FieldLocationCaptureResult> GetCurrentLocationAsync(
            FieldLocationAccuracy accuracy,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            CurrentCalls++;
            LastCurrentToken = cancellationToken;
            if (OnGetCurrent is not null)
            {
                return OnGetCurrent(accuracy, timeout, cancellationToken);
            }

            return Task.FromResult(FieldLocationCaptureResult.Fail(FieldLocationFailureKind.Unavailable));
        }

        public Task<FieldLocationFailureKind> StartListeningAsync(
            FieldLocationAccuracy accuracy,
            TimeSpan minimumInterval,
            Action<FieldLocationReading> onReading,
            Action onFailed,
            CancellationToken cancellationToken = default)
            => Task.FromResult(FieldLocationFailureKind.NotSupported);

        public void StopListening() { }
    }

    private sealed class FakeMediaCaptureService : IFieldMediaCaptureService
    {
        public bool IsCaptureSupported { get; set; } = true;
        public CapturedMediaFile? NextCapturePhoto { get; set; }
        public CapturedMediaFile? NextPickPhoto { get; set; }
        public CapturedMediaFile? NextCaptureVideo { get; set; }
        public CapturedMediaFile? NextPickVideo { get; set; }

        public Task<CapturedMediaFile?> CapturePhotoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(NextCapturePhoto);

        public Task<CapturedMediaFile?> PickPhotoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(NextPickPhoto);

        public Task<CapturedMediaFile?> CaptureVideoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(NextCaptureVideo);

        public Task<CapturedMediaFile?> PickVideoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(NextPickVideo);
    }

    private sealed class FakeFilePickerService : IFieldFilePickerService
    {
        public CapturedMediaFile? NextFile { get; set; }

        public Task<CapturedMediaFile?> PickFileAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(NextFile);
    }

    private sealed class FakeFileOperations : IFieldFileOperations
    {
        public Dictionary<string, long> Files { get; } = new(StringComparer.Ordinal);
        public List<string> Deleted { get; } = [];

        public bool Exists(string path) => Files.ContainsKey(path);

        public long? TryGetFileSize(string path) => Files.TryGetValue(path, out var size) ? size : null;

        public void TryDelete(string path)
        {
            Deleted.Add(path);
            Files.Remove(path);
        }
    }

    private static FormPageViewModel BuildViewModel(bool canSaveDraft = false, int? maxPhotoCount = null, bool captureLocation = true)
    {
        var form = new FormDefinition
        {
            FormId = "site-inspection",
            Name = "Site Inspection",
            Sections =
            [
                new FormSection
                {
                    SectionId = "main",
                    Label = "Main",
                    Fields =
                    [
                        new FormField { FieldId = "site_name", Label = "Site name", Type = FormFieldType.Text },
                        new FormField { FieldId = "asset_tag", Label = "Asset tag", Type = FormFieldType.Barcode },
                        new FormField { FieldId = "site_loc", Label = "Site location", Type = FormFieldType.Location },
                        new FormField
                        {
                            FieldId = "photo",
                            Label = "Photo",
                            Type = FormFieldType.Photo,
                            Validation = new FieldValidationRule { MaxMediaCount = maxPhotoCount },
                            MediaPolicy = new FieldMediaCapturePolicy { CaptureLocation = captureLocation },
                        },
                        new FormField
                        {
                            FieldId = "video",
                            Label = "Video",
                            Type = FormFieldType.Video,
                            MediaPolicy = new FieldMediaCapturePolicy { CaptureLocation = captureLocation },
                        },
                        new FormField { FieldId = "doc", Label = "Attachment", Type = FormFieldType.File },
                        new FormField { FieldId = "sig", Label = "Signature", Type = FormFieldType.Signature },
                        new FormField { FieldId = "audio", Label = "Voice note", Type = FormFieldType.Audio },
                    ],
                },
                new FormSection
                {
                    SectionId = "notes_group",
                    Label = "Notes",
                    Repeatable = true,
                    Fields =
                    [
                        new FormField { FieldId = "repeat_photo", Label = "Repeat photo", Type = FormFieldType.Photo },
                    ],
                },
            ],
        };

        var session = FormSession.CreateForNewRecord(form, "rec-1");
        return new FormPageViewModel(session, canSaveDraft);
    }

    [Fact]
    public async Task CaptureLocation_populates_field_and_propagates_cancellation_token()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var loc = new FakeLocationService
        {
            OnGetCurrent = (_, _, _) => Task.FromResult(FieldLocationCaptureResult.Ok(
                new FieldLocationReading(21.3069, -157.8583, 4.2, 15.0, now))),
        };
        var coordinator = new FormCaptureCoordinator(loc, new FakeMediaCaptureService(), new FakeFilePickerService());
        var vm = BuildViewModel();
        var field = vm.Fields.Single(f => f.FieldId == "site_loc");

        using var cts = new CancellationTokenSource();
        var message = await coordinator.CaptureLocationAsync(field, cts.Token);

        Assert.Null(message);
        Assert.Equal(cts.Token, loc.LastCurrentToken);
        var point = Assert.IsType<FieldGeoPoint>(field.Value);
        Assert.Equal(21.3069, point.Latitude);
        Assert.Equal(-157.8583, point.Longitude);
        Assert.Equal(4.2, point.AccuracyMeters);
    }

    [Theory]
    [InlineData(FieldLocationFailureKind.Unavailable, "location fix is unavailable")]
    [InlineData(FieldLocationFailureKind.PermissionDenied, "Allow location access")]
    [InlineData(FieldLocationFailureKind.LocationDisabled, "Turn on device location services")]
    [InlineData(FieldLocationFailureKind.NotSupported, "unavailable on this device")]
    public async Task CaptureLocation_maps_failure_kinds_to_user_messages(
        FieldLocationFailureKind failureKind, string expectedFragment)
    {
        var loc = new FakeLocationService
        {
            OnGetCurrent = (_, _, _) => Task.FromResult(FieldLocationCaptureResult.Fail(failureKind)),
        };
        var coordinator = new FormCaptureCoordinator(loc, new FakeMediaCaptureService(), new FakeFilePickerService());
        var vm = BuildViewModel();
        var field = vm.Fields.Single(f => f.FieldId == "site_loc");

        var message = await coordinator.CaptureLocationAsync(field);

        Assert.NotNull(message);
        Assert.Equal("Site location", message.Title);
        Assert.Contains(expectedFragment, message.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(field.Value);
    }

    [Fact]
    public async Task CaptureLocation_returns_null_when_cancelled()
    {
        var loc = new FakeLocationService
        {
            OnGetCurrent = (_, _, _) => Task.FromResult(FieldLocationCaptureResult.Fail(FieldLocationFailureKind.Cancelled)),
        };
        var coordinator = new FormCaptureCoordinator(loc, new FakeMediaCaptureService(), new FakeFilePickerService());
        var field = BuildViewModel().Fields.Single(f => f.FieldId == "site_loc");

        Assert.Null(await coordinator.CaptureLocationAsync(field));
    }

    [Fact]
    public void ToGeotag_drops_negative_and_non_finite_accuracy_and_altitude()
    {
        var now = DateTimeOffset.UtcNow;
        var (point, meta) = FormCaptureCoordinator.ToGeotag(
            new FieldLocationReading(10, 20, -1, double.NaN, now));

        Assert.Null(point.AccuracyMeters);
        Assert.Null(meta.AccuracyMeters);
        Assert.Null(meta.AltitudeMeters);
    }

    [Fact]
    public void IsFreshFix_enforces_age_and_accuracy_bounds()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var coordinator = new FormCaptureCoordinator(
            new FakeLocationService(), new FakeMediaCaptureService(), new FakeFilePickerService(), timeProvider: clock);

        Assert.False(coordinator.IsFreshFix(null));
        Assert.True(coordinator.IsFreshFix(new FieldLocationReading(1, 2, 10, null, now.AddSeconds(-30))));
        Assert.False(coordinator.IsFreshFix(new FieldLocationReading(1, 2, 51, null, now.AddSeconds(-5))));
        Assert.False(coordinator.IsFreshFix(new FieldLocationReading(1, 2, 10, null, now.AddSeconds(-61))));
        Assert.False(coordinator.IsFreshFix(new FieldLocationReading(1, 2, 10, null, now.AddSeconds(5))));
    }

    [Fact]
    public async Task CapturePhoto_geotags_camera_photo_compresses_and_cleans_up_raw_import()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var loc = new FakeLocationService
        {
            LastKnown = new FieldLocationReading(21.3, -157.8, 8.0, 20.0, now.AddSeconds(-5)),
        };
        var media = new FakeMediaCaptureService
        {
            NextCapturePhoto = new CapturedMediaFile("/tmp/raw.jpg", "image/jpeg"),
        };
        var files = new FakeFileOperations();
        files.Files["/tmp/raw.jpg"] = 5000;
        files.Files["/tmp/compressed.jpg"] = 1200;
        List<string> marks = [];

        var coordinator = new FormCaptureCoordinator(
            loc, media, new FakeFilePickerService(), files, clock, marks.Add);
        var field = BuildViewModel().Fields.Single(f => f.FieldId == "photo");

        await coordinator.CapturePhotoAsync(field, MediaSourceChoice.CaptureNew, (_, _) => Task.FromResult("/tmp/compressed.jpg"));

        Assert.Equal(1, field.MediaCount);
        Assert.Equal("/tmp/compressed.jpg", field.MediaItems[0].LocalPath);
        Assert.NotNull(field.MediaItems[0].Attachment.CaptureLocation);
        Assert.Contains("/tmp/raw.jpg", files.Deleted);
        Assert.Equal(["camera-returned", "geotag-finished", "jpeg-ready", "photo-attached"], marks);
    }

    [Fact]
    public async Task CapturePhoto_deletes_imported_temp_file_when_compression_throws()
    {
        var media = new FakeMediaCaptureService
        {
            NextPickPhoto = new CapturedMediaFile("/tmp/raw-fail.jpg", "image/jpeg"),
        };
        var files = new FakeFileOperations();
        files.Files["/tmp/raw-fail.jpg"] = 4096;

        var coordinator = new FormCaptureCoordinator(
            new FakeLocationService(), media, new FakeFilePickerService(), files);
        var field = BuildViewModel().Fields.Single(f => f.FieldId == "photo");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.CapturePhotoAsync(field, MediaSourceChoice.PickExisting,
                (_, _) => throw new InvalidOperationException("decode failed")));

        Assert.Contains("/tmp/raw-fail.jpg", files.Deleted);
        Assert.Equal(0, field.MediaCount);
    }

    [Fact]
    public async Task CapturePhoto_gallery_with_annotation_preserves_original_and_cleans_up_on_policy_rejection()
    {
        var media = new FakeMediaCaptureService
        {
            NextPickPhoto = new CapturedMediaFile("/tmp/raw1.jpg", "image/jpeg"),
        };
        var files = new FakeFileOperations();
        files.Files["/tmp/raw1.jpg"] = 3000;
        files.Files["/tmp/comp1.jpg"] = 900;
        files.Files["/tmp/annot1.jpg"] = 950;

        var coordinator = new FormCaptureCoordinator(
            new FakeLocationService(), media, new FakeFilePickerService(), files);
        var field = BuildViewModel(maxPhotoCount: 1).Fields.Single(f => f.FieldId == "photo");

        var overlay = new PhotoAnnotationOverlay([new PhotoAnnotation
        {
            Shape = AnnotationShape.Freehand,
            Color = "#FF3B30",
            StrokeWidth = 0.01,
            Points = [new AnnotationPoint(0.1, 0.1), new AnnotationPoint(0.5, 0.5)],
        }]);
        await coordinator.CapturePhotoAsync(
            field,
            MediaSourceChoice.PickExisting,
            (_, _) => Task.FromResult("/tmp/comp1.jpg"),
            _ => Task.FromResult<AnnotatedPhotoCapture?>(new AnnotatedPhotoCapture("/tmp/annot1.jpg", overlay)));

        Assert.Equal(1, field.MediaCount);
        Assert.Equal("/tmp/annot1.jpg", field.MediaItems[0].LocalPath);
        Assert.Equal("/tmp/comp1.jpg", field.MediaItems[0].Metadata?.OriginalLocalPath);

        // Second photo exceeds MaxMediaCount = 1; produced files must be cleaned up.
        media.NextPickPhoto = new CapturedMediaFile("/tmp/raw2.jpg", "image/jpeg");
        files.Files["/tmp/raw2.jpg"] = 3000;
        files.Files["/tmp/comp2.jpg"] = 900;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.CapturePhotoAsync(field, MediaSourceChoice.PickExisting,
                (_, _) => Task.FromResult("/tmp/comp2.jpg")));

        Assert.Contains("/tmp/raw2.jpg", files.Deleted);
        Assert.Contains("/tmp/comp2.jpg", files.Deleted);
    }

    [Fact]
    public async Task CapturePhoto_cleans_up_compressed_file_if_annotation_prompt_throws()
    {
        var media = new FakeMediaCaptureService
        {
            NextPickPhoto = new CapturedMediaFile("/tmp/raw3.jpg", "image/jpeg"),
        };
        var files = new FakeFileOperations();
        files.Files["/tmp/raw3.jpg"] = 1000;
        files.Files["/tmp/comp3.jpg"] = 500;
        var coordinator = new FormCaptureCoordinator(new FakeLocationService(), media, new FakeFilePickerService(), files);
        var field = BuildViewModel().Fields.Single(f => f.FieldId == "photo");

        await Assert.ThrowsAsync<IOException>(() =>
            coordinator.CapturePhotoAsync(
                field,
                MediaSourceChoice.PickExisting,
                (_, _) => Task.FromResult("/tmp/comp3.jpg"),
                _ => throw new IOException("annotation crashed")));

        Assert.Contains("/tmp/raw3.jpg", files.Deleted);
        Assert.Contains("/tmp/comp3.jpg", files.Deleted);
    }

    [Fact]
    public async Task CaptureVideo_PickFile_AttachInk_and_AttachAudio_work_and_handle_cancel()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var loc = new FakeLocationService
        {
            LastKnown = new FieldLocationReading(21.3, -157.8, 5.0, null, now.AddSeconds(-3)),
        };
        var media = new FakeMediaCaptureService
        {
            NextCaptureVideo = new CapturedMediaFile("/tmp/clip.mp4", "video/mp4"),
            NextPickVideo = new CapturedMediaFile("/tmp/gallery.mp4", null),
        };
        var picker = new FakeFilePickerService { NextFile = new CapturedMediaFile("/tmp/report.pdf", "application/pdf") };
        var files = new FakeFileOperations();
        files.Files["/tmp/clip.mp4"] = 2000;
        files.Files["/tmp/gallery.mp4"] = 3000;
        files.Files["/tmp/report.pdf"] = 4000;
        files.Files["/tmp/sig.png"] = 800;
        files.Files["/tmp/note.wav"] = 1500;

        var coordinator = new FormCaptureCoordinator(loc, media, picker, files, clock);
        var vm = BuildViewModel();

        var videoField = vm.Fields.Single(f => f.FieldId == "video");
        await coordinator.CaptureVideoAsync(videoField, MediaSourceChoice.Cancel);
        Assert.Equal(0, videoField.MediaCount);
        await coordinator.CaptureVideoAsync(videoField, MediaSourceChoice.CaptureNew);
        await coordinator.CaptureVideoAsync(videoField, MediaSourceChoice.PickExisting);
        Assert.Equal(2, videoField.MediaCount);
        Assert.NotNull(videoField.MediaItems[0].Attachment.CaptureLocation);
        Assert.Null(videoField.MediaItems[1].Attachment.CaptureLocation);

        var fileField = vm.Fields.Single(f => f.FieldId == "doc");
        await coordinator.PickFileAsync(fileField);
        Assert.Equal(1, fileField.MediaCount);
        picker.NextFile = null;
        await coordinator.PickFileAsync(fileField);
        Assert.Equal(1, fileField.MediaCount);

        var sigField = vm.Fields.Single(f => f.FieldId == "sig");
        await coordinator.AttachInkAsync(sigField, "/tmp/sig.png");
        Assert.Equal(1, sigField.MediaCount);

        var audioField = vm.Fields.Single(f => f.FieldId == "audio");
        await coordinator.AttachAudioAsync(audioField, new RecordedAudioCapture("/tmp/note.wav", TimeSpan.FromSeconds(4.5)));
        Assert.Equal(1, audioField.MediaCount);
        Assert.Equal(4.5, audioField.MediaItems[0].Metadata?.DurationSeconds);
    }

    [Fact]
    public async Task ScanBarcode_populates_value_handles_miss_and_always_deletes_temp_file_on_throw()
    {
        var media = new FakeMediaCaptureService
        {
            NextCapturePhoto = new CapturedMediaFile("/tmp/barcode-1.jpg", "image/jpeg"),
        };
        var files = new FakeFileOperations();
        files.Files["/tmp/barcode-1.jpg"] = 512;
        var coordinator = new FormCaptureCoordinator(new FakeLocationService(), media, new FakeFilePickerService(), files);
        var field = BuildViewModel().Fields.Single(f => f.FieldId == "asset_tag");

        // Cancel is a no-op
        Assert.Null(await coordinator.ScanBarcodeAsync(field, MediaSourceChoice.Cancel, (_, _) => Task.FromResult<string?>("X")));

        // Success sets value and deletes temp file
        var okMsg = await coordinator.ScanBarcodeAsync(field, MediaSourceChoice.CaptureNew, (_, _) => Task.FromResult<string?>("TAG-42"));
        Assert.Null(okMsg);
        Assert.Equal("TAG-42", field.Value);
        Assert.Contains("/tmp/barcode-1.jpg", files.Deleted);

        // No barcode returns user message and deletes temp file
        media.NextPickPhoto = new CapturedMediaFile("/tmp/barcode-2.jpg", "image/jpeg");
        files.Files["/tmp/barcode-2.jpg"] = 512;
        var missMsg = await coordinator.ScanBarcodeAsync(field, MediaSourceChoice.PickExisting, (_, _) => Task.FromResult<string?>(null));
        Assert.NotNull(missMsg);
        Assert.Contains("No barcode found", missMsg.Message);
        Assert.Contains("/tmp/barcode-2.jpg", files.Deleted);

        // Decoder throwing STILL deletes temp file (try/finally fix!)
        media.NextCapturePhoto = new CapturedMediaFile("/tmp/barcode-throw.jpg", "image/jpeg");
        files.Files["/tmp/barcode-throw.jpg"] = 512;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.ScanBarcodeAsync(field, MediaSourceChoice.CaptureNew,
                (_, _) => throw new InvalidOperationException("zxing crashed")));
        Assert.Contains("/tmp/barcode-throw.jpg", files.Deleted);
    }

    [Fact]
    public async Task FillFromPhoto_handles_missing_key_applies_fields_and_always_deletes_temp_file_on_throw()
    {
        var media = new FakeMediaCaptureService
        {
            NextCapturePhoto = new CapturedMediaFile("/tmp/ai-1.jpg", "image/jpeg"),
        };
        var files = new FakeFileOperations();
        files.Files["/tmp/ai-1.jpg"] = 1024;
        var coordinator = new FormCaptureCoordinator(new FakeLocationService(), media, new FakeFilePickerService(), files);
        var vm = BuildViewModel();

        // Missing key
        var missingKey = await coordinator.FillFromPhotoAsync(vm, " ", (_, _, _, _) => throw new InvalidOperationException());
        Assert.NotNull(missingKey);
        Assert.Contains("anthropic_api_key", missingKey.Message);

        // Successful extraction
        var appliedMsg = await coordinator.FillFromPhotoAsync(vm, "sk-test", (_, _, _, _) => Task.FromResult(
            new FieldExtractionResult
            {
                Fields = [new ExtractedField("site_name", "North Pump", 0.95)],
                Unmapped = string.Empty,
            }));
        Assert.NotNull(appliedMsg);
        Assert.Contains("Filled 1 field(s)", appliedMsg.Message);
        Assert.Equal("North Pump", vm.Fields.Single(f => f.FieldId == "site_name").Value);
        Assert.Contains("/tmp/ai-1.jpg", files.Deleted);

        // Zero fields applied
        media.NextCapturePhoto = new CapturedMediaFile("/tmp/ai-2.jpg", "image/jpeg");
        files.Files["/tmp/ai-2.jpg"] = 1024;
        var emptyMsg = await coordinator.FillFromPhotoAsync(vm, "sk-test", (_, _, _, _) => Task.FromResult(
            new FieldExtractionResult
            {
                Fields = [],
                Unmapped = "Blurry photo.",
            }));
        Assert.NotNull(emptyMsg);
        Assert.Contains("No fields filled. Blurry photo.", emptyMsg.Message);
        Assert.Contains("/tmp/ai-2.jpg", files.Deleted);

        // Provider throws: temp file MUST still be deleted (try/finally fix!)
        media.NextCapturePhoto = new CapturedMediaFile("/tmp/ai-throw.jpg", "image/jpeg");
        files.Files["/tmp/ai-throw.jpg"] = 1024;
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            coordinator.FillFromPhotoAsync(vm, "sk-test", (_, _, _, _) => throw new HttpRequestException("503")));
        Assert.Contains("/tmp/ai-throw.jpg", files.Deleted);
    }

    [Fact]
    public void Attachment_lookup_annotation_caption_and_removal_handle_evidence_cleanup()
    {
        var files = new FakeFileOperations();
        files.Files["/tmp/orig.jpg"] = 1000;
        files.Files["/tmp/annot1.jpg"] = 1100;
        files.Files["/tmp/annot2.jpg"] = 1200;
        var coordinator = new FormCaptureCoordinator(
            new FakeLocationService(), new FakeMediaCaptureService(), new FakeFilePickerService(), files);

        var vm = BuildViewModel(canSaveDraft: false);
        var photoField = vm.Fields.Single(f => f.FieldId == "photo");
        photoField.CaptureMedia("/tmp/orig.jpg", "image/jpeg", 1000);
        var item = photoField.MediaItems[0];

        Assert.Same(photoField, FormCaptureCoordinator.FindFieldForAttachment(vm, item.AttachmentId));
        Assert.Null(FormCaptureCoordinator.FindFieldForAttachment(vm, "missing-id"));

        // Repeat group lookup
        var group = vm.RepeatGroups[0];
        group.AddCommand.Execute(null);
        var repeatField = group.Instances[0].Fields.Single(f => f.FieldId == "repeat_photo");
        var repeatAttachment = repeatField.CaptureMedia("/tmp/r.jpg", "image/jpeg", 100);
        Assert.Same(repeatField, FormCaptureCoordinator.FindFieldForAttachment(vm, repeatAttachment.AttachmentId));

        // Update caption
        Assert.Null(FormCaptureCoordinator.UpdateMediaCaption(photoField, item.AttachmentId, "Crack on north wall"));
        Assert.Equal("Crack on north wall", photoField.MediaItems[0].Caption);
        Assert.NotNull(FormCaptureCoordinator.UpdateMediaCaption(photoField, "missing-id", "x"));

        // First annotation keeps original; second annotation deletes first flattened file
        var overlay1 = new PhotoAnnotationOverlay([new PhotoAnnotation
        {
            Shape = AnnotationShape.Freehand,
            Color = "#FF3B30",
            StrokeWidth = 0.01,
            Points = [new AnnotationPoint(0.1, 0.1), new AnnotationPoint(0.2, 0.2)],
        }]);
        Assert.Null(coordinator.ApplyMediaAnnotation(vm, photoField, photoField.MediaItems[0], "/tmp/orig.jpg",
            new AnnotatedPhotoCapture("/tmp/annot1.jpg", overlay1)));
        Assert.DoesNotContain("/tmp/orig.jpg", files.Deleted);

        var overlay2 = new PhotoAnnotationOverlay([new PhotoAnnotation
        {
            Shape = AnnotationShape.Freehand,
            Color = "#FFCC00",
            StrokeWidth = 0.01,
            Points = [new AnnotationPoint(0.2, 0.2), new AnnotationPoint(0.4, 0.4)],
        }]);
        Assert.Null(coordinator.ApplyMediaAnnotation(vm, photoField, photoField.MediaItems[0], "/tmp/orig.jpg",
            new AnnotatedPhotoCapture("/tmp/annot2.jpg", overlay2)));
        Assert.Contains("/tmp/annot1.jpg", files.Deleted);

        // Removing deletes both active and original when CanDeleteRemovedEvidence == true
        Assert.True(coordinator.RemoveMediaItem(vm, photoField, photoField.MediaItems[0]));
        Assert.Contains("/tmp/annot2.jpg", files.Deleted);
        Assert.Contains("/tmp/orig.jpg", files.Deleted);

        // Annotation failure cleans up newly rendered file
        files.Files["/tmp/orphan.jpg"] = 500;
        var errMsg = coordinator.ApplyMediaAnnotation(vm, photoField, item, "/tmp/orig.jpg",
            new AnnotatedPhotoCapture("/tmp/orphan.jpg", overlay1));
        Assert.NotNull(errMsg);
        Assert.Contains("/tmp/orphan.jpg", files.Deleted);
    }

    [Fact]
    public async Task TryCaptureGeotag_respects_policy_and_swallows_location_errors()
    {
        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var loc = new FakeLocationService
        {
            ThrowOnLastKnown = true,
            OnGetCurrent = (_, _, _) => throw new InvalidOperationException("gps boom"),
        };
        var coordinator = new FormCaptureCoordinator(loc, new FakeMediaCaptureService(), new FakeFilePickerService(), timeProvider: clock);

        var disabledField = BuildViewModel(captureLocation: false).Fields.Single(f => f.FieldId == "photo");
        var (p1, m1) = await coordinator.TryCaptureGeotagAsync(disabledField);
        Assert.Null(p1);
        Assert.Null(m1);
        Assert.Equal(0, loc.CurrentCalls);

        var enabledField = BuildViewModel(captureLocation: true).Fields.Single(f => f.FieldId == "photo");
        var (p2, m2) = await coordinator.TryCaptureGeotagAsync(enabledField);
        Assert.Null(p2);
        Assert.Null(m2);
    }

    [Fact]
    public async Task CapturePhoto_preserves_caller_synchronization_context_for_annotation_prompt()
    {
        var media = new FakeMediaCaptureService
        {
            NextPickPhoto = new CapturedMediaFile("/tmp/ctx-raw.jpg", "image/jpeg"),
        };
        var files = new FakeFileOperations();
        files.Files["/tmp/ctx-raw.jpg"] = 1000;
        files.Files["/tmp/ctx-comp.jpg"] = 500;
        var coordinator = new FormCaptureCoordinator(new FakeLocationService(), media, new FakeFilePickerService(), files);
        var field = BuildViewModel().Fields.Single(f => f.FieldId == "photo");

        var previousContext = SynchronizationContext.Current;
        var trackingContext = new TrackingSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(trackingContext);
        try
        {
            SynchronizationContext? callbackContext = null;
            await coordinator.CapturePhotoAsync(
                field,
                MediaSourceChoice.PickExisting,
                (_, _) => Task.Run(() => "/tmp/ctx-comp.jpg"),
                _ =>
                {
                    callbackContext = SynchronizationContext.Current;
                    return Task.FromResult<AnnotatedPhotoCapture?>(null);
                });

            Assert.Same(trackingContext, callbackContext);
            Assert.Equal(1, field.MediaCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private sealed class TrackingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                d(state);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }
    }

    [Fact]
    public void PhysicalFieldFileOperations_handles_existing_and_missing_files()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"honua-fileops-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, "hello");
            Assert.True(PhysicalFieldFileOperations.Instance.Exists(temp));
            Assert.Equal(5, PhysicalFieldFileOperations.Instance.TryGetFileSize(temp));
            PhysicalFieldFileOperations.Instance.TryDelete(temp);
            Assert.False(PhysicalFieldFileOperations.Instance.Exists(temp));
            Assert.Null(PhysicalFieldFileOperations.Instance.TryGetFileSize(temp));
            PhysicalFieldFileOperations.Instance.TryDelete(temp); // no-op when absent
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}
