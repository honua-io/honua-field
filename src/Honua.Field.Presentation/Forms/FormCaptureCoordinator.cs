// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Ai;
using Honua.Field.Core.Field.Annotation;
using Honua.Field.Core.Field.Capture;
using Honua.Field.Presentation.Platform;
using Honua.Sdk.Field.Forms;
using Honua.Sdk.Field.Records;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Field.Presentation.Forms;

/// <summary>User-facing alert title and message returned by form capture workflows.</summary>
/// <param name="Title">Alert title.</param>
/// <param name="Message">Alert body message.</param>
public sealed record FormUserMessage(string Title, string Message);

/// <summary>How the user chose to supply a photo, video, or barcode image.</summary>
public enum MediaSourceChoice
{
    /// <summary>User dismissed the picker without choosing an action.</summary>
    Cancel,

    /// <summary>Capture a fresh photo or video with the device camera.</summary>
    CaptureNew,

    /// <summary>Pick an existing image or video from the device gallery.</summary>
    PickExisting,
}

/// <summary>
/// Platform-neutral orchestration for dynamic form capture workflows (location capture,
/// media geotagging, photo/video/file/ink/audio attachment, barcode scanning, AI
/// photo-to-fields extraction, and attachment management). Leaves <c>FormPage</c> as a
/// thin MAUI UI adapter and makes every workflow unit-testable.
/// </summary>
public sealed class FormCaptureCoordinator
{
    /// <summary>Maximum age of a cached location fix before it is discarded for geotagging.</summary>
    public static readonly TimeSpan MaxCachedFixAge = TimeSpan.FromSeconds(60);

    /// <summary>Maximum horizontal accuracy (metres) of a cached fix used for geotagging.</summary>
    public const double MaxCachedFixAccuracyMeters = 50;

    /// <summary>Timeout used when explicitly capturing a location field.</summary>
    public static readonly TimeSpan LocationFieldTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Timeout used for best-effort media geotagging.</summary>
    public static readonly TimeSpan MediaGeotagTimeout = TimeSpan.FromSeconds(5);

    private readonly IFieldLocationService _locationService;
    private readonly IFieldMediaCaptureService _mediaCaptureService;
    private readonly IFieldFilePickerService _filePickerService;
    private readonly IFieldFileOperations _files;
    private readonly TimeProvider _timeProvider;
    private readonly Action<string>? _timingMark;
    private readonly ILogger<FormCaptureCoordinator> _logger;

    /// <summary>Creates a form capture coordinator over platform service abstractions.</summary>
    public FormCaptureCoordinator(
        IFieldLocationService locationService,
        IFieldMediaCaptureService mediaCaptureService,
        IFieldFilePickerService filePickerService,
        IFieldFileOperations? fileOperations = null,
        TimeProvider? timeProvider = null,
        Action<string>? timingMark = null,
        ILogger<FormCaptureCoordinator>? logger = null)
    {
        _locationService = locationService ?? throw new ArgumentNullException(nameof(locationService));
        _mediaCaptureService = mediaCaptureService ?? throw new ArgumentNullException(nameof(mediaCaptureService));
        _filePickerService = filePickerService ?? throw new ArgumentNullException(nameof(filePickerService));
        _files = fileOperations ?? PhysicalFieldFileOperations.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _timingMark = timingMark;
        _logger = logger ?? NullLogger<FormCaptureCoordinator>.Instance;
    }

    /// <summary>
    /// Captures a high-accuracy GPS fix for a location field, propagating <paramref name="cancellationToken"/>.
    /// Returns <see langword="null"/> when the field was populated or the request was cancelled;
    /// otherwise returns the user-facing error alert.
    /// </summary>
    public async Task<FormUserMessage?> CaptureLocationAsync(
        FieldViewModel field,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);

        var result = await _locationService.GetCurrentLocationAsync(
            FieldLocationAccuracy.High,
            LocationFieldTimeout,
            cancellationToken).ConfigureAwait(false);

        if (result.Succeeded)
        {
            field.Value = ToGeotag(result.Reading!).Location;
            return null;
        }

        return result.FailureKind switch
        {
            FieldLocationFailureKind.Cancelled => null,
            FieldLocationFailureKind.PermissionDenied => new FormUserMessage(
                field.Label, "Allow location access in device settings to capture this field."),
            FieldLocationFailureKind.LocationDisabled => new FormUserMessage(
                field.Label, "Turn on device location services and try again."),
            FieldLocationFailureKind.NotSupported => new FormUserMessage(
                field.Label, "Location capture is unavailable on this device."),
            _ => new FormUserMessage(
                field.Label, "A location fix is unavailable. Try again with a clear view of the sky."),
        };
    }

    /// <summary>
    /// Captures or picks a photo, acquires a best-effort geotag while the camera is open,
    /// compresses the imported file (deleting the imported original in <c>finally</c>),
    /// optionally runs markup, and attaches it (deleting produced files if field policy rejects it).
    /// </summary>
    public async Task CapturePhotoAsync(
        FieldViewModel field,
        MediaSourceChoice choice,
        Func<string, CancellationToken, Task<string>> compressAsync,
        Func<string, Task<AnnotatedPhotoCapture?>>? promptAnnotateAsync = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(compressAsync);

        if (choice == MediaSourceChoice.Cancel)
        {
            return;
        }

        // Only a photo taken now is geotagged with the device position; a gallery
        // pick may have been taken elsewhere and earlier.
        var capturedNow = choice == MediaSourceChoice.CaptureNew && _mediaCaptureService.IsCaptureSupported;
        CapturedMediaFile? photo;
        FieldLocationReading? cameraFix = null;

        using (var camera = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            var pendingFix = capturedNow && field.CapturesLocation
                ? TryLocateWhileCameraOpenAsync(camera.Token)
                : null;
            try
            {
                photo = capturedNow
                    ? await _mediaCaptureService.CapturePhotoAsync(cancellationToken).ConfigureAwait(false)
                    : await _mediaCaptureService.PickPhotoAsync(cancellationToken).ConfigureAwait(false);
                if (photo is null)
                {
                    return;
                }

                if (capturedNow)
                {
                    _timingMark?.Invoke("camera-returned");
                }
            }
            finally
            {
                await camera.CancelAsync().ConfigureAwait(false);
            }

            if (pendingFix is not null)
            {
                cameraFix = await pendingFix.ConfigureAwait(false);
            }
        }

        var (geotag, geoMeta) = capturedNow
            ? await TryCaptureGeotagAsync(field, cameraFix, cancellationToken).ConfigureAwait(false)
            : (null, null);
        _timingMark?.Invoke("geotag-finished");

        // Land the original, downscale + re-encode, and always clean up the pre-compression copy.
        string compressed;
        try
        {
            compressed = await compressAsync(photo.LocalPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _files.TryDelete(photo.LocalPath);
        }

        _timingMark?.Invoke("jpeg-ready");

        var finalPath = compressed;
        const string contentType = "image/jpeg";
        PhotoAnnotationOverlay? overlay = null;
        var metadata = geoMeta ?? new MediaCaptureMetadata();

        if (!capturedNow && promptAnnotateAsync is not null)
        {
            AnnotatedPhotoCapture? annotated;
            try
            {
                annotated = await promptAnnotateAsync(compressed).ConfigureAwait(false);
            }
            catch
            {
                _files.TryDelete(compressed);
                throw;
            }

            if (annotated is not null)
            {
                finalPath = annotated.ImagePath;
                overlay = annotated.Overlay;
                metadata = metadata with { OriginalLocalPath = compressed };
            }
        }

        CaptureOrDiscard(
            () => field.CaptureMedia(
                finalPath,
                contentType: contentType,
                sizeBytes: _files.TryGetFileSize(finalPath),
                location: geotag,
                metadata: metadata,
                annotationOverlay: overlay),
            finalPath,
            compressed);
        _timingMark?.Invoke("photo-attached");
    }

    /// <summary>Captures or picks a video, geotagging only freshly recorded videos.</summary>
    public async Task CaptureVideoAsync(
        FieldViewModel field,
        MediaSourceChoice choice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (choice == MediaSourceChoice.Cancel)
        {
            return;
        }

        var video = choice == MediaSourceChoice.CaptureNew
            ? await _mediaCaptureService.CaptureVideoAsync(cancellationToken).ConfigureAwait(false)
            : await _mediaCaptureService.PickVideoAsync(cancellationToken).ConfigureAwait(false);
        if (video is null)
        {
            return;
        }

        var (geotag, geoMeta) = choice == MediaSourceChoice.CaptureNew
            ? await TryCaptureGeotagAsync(field, cancellationToken: cancellationToken).ConfigureAwait(false)
            : (null, null);

        CaptureOrDiscard(
            () => field.CaptureMedia(
                video.LocalPath,
                contentType: video.ContentType ?? "video/mp4",
                sizeBytes: _files.TryGetFileSize(video.LocalPath),
                location: geotag,
                metadata: geoMeta),
            video.LocalPath);
    }

    /// <summary>Picks an arbitrary file attachment and attaches it to <paramref name="field"/>.</summary>
    public async Task PickFileAsync(FieldViewModel field, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        var file = await _filePickerService.PickFileAsync(cancellationToken).ConfigureAwait(false);
        if (file is null)
        {
            return;
        }

        CaptureOrDiscard(
            () => field.CaptureMedia(
                file.LocalPath,
                contentType: file.ContentType ?? "application/octet-stream",
                sizeBytes: _files.TryGetFileSize(file.LocalPath)),
            file.LocalPath);
    }

    /// <summary>Attaches a signature or sketch PNG with best-effort geotagging.</summary>
    public async Task AttachInkAsync(FieldViewModel field, string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var (geotag, geoMeta) = await TryCaptureGeotagAsync(field, cancellationToken: cancellationToken).ConfigureAwait(false);
        CaptureOrDiscard(
            () => field.CaptureMedia(
                path,
                contentType: "image/png",
                sizeBytes: _files.TryGetFileSize(path),
                location: geotag,
                metadata: geoMeta),
            path);
    }

    /// <summary>Attaches a recorded WAV clip with duration metadata and best-effort geotagging.</summary>
    public async Task AttachAudioAsync(
        FieldViewModel field,
        RecordedAudioCapture recording,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(recording);

        var (geotag, geoMeta) = await TryCaptureGeotagAsync(field, cancellationToken: cancellationToken).ConfigureAwait(false);
        var metadata = (geoMeta ?? new MediaCaptureMetadata()) with
        {
            DurationSeconds = recording.Duration.TotalSeconds,
        };
        CaptureOrDiscard(
            () => field.CaptureMedia(
                recording.AudioPath,
                contentType: "audio/wav",
                sizeBytes: _files.TryGetFileSize(recording.AudioPath),
                location: geotag,
                metadata: metadata),
            recording.AudioPath);
    }

    /// <summary>
    /// Captures or picks an image, decodes a barcode from it, and always cleans up the
    /// temporary imported image in a <c>finally</c> block even when decoding throws.
    /// </summary>
    public async Task<FormUserMessage?> ScanBarcodeAsync(
        FieldViewModel field,
        MediaSourceChoice choice,
        Func<string, CancellationToken, Task<string?>> decodeBarcodeAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(decodeBarcodeAsync);

        if (choice == MediaSourceChoice.Cancel)
        {
            return null;
        }

        var image = choice == MediaSourceChoice.CaptureNew && _mediaCaptureService.IsCaptureSupported
            ? await _mediaCaptureService.CapturePhotoAsync(cancellationToken).ConfigureAwait(false)
            : await _mediaCaptureService.PickPhotoAsync(cancellationToken).ConfigureAwait(false);

        if (image is null)
        {
            return null;
        }

        string? code;
        try
        {
            code = await decodeBarcodeAsync(image.LocalPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _files.TryDelete(image.LocalPath);
        }

        if (code is null)
        {
            return new FormUserMessage(field.Label, "No barcode found in the image.");
        }

        field.Value = code;
        return null;
    }

    /// <summary>
    /// Captures or picks a photo, runs AI photo-to-fields extraction, always cleans up
    /// the temporary imported image in a <c>finally</c> block even when extraction throws,
    /// and applies extracted fields to <paramref name="viewModel"/>.
    /// </summary>
    public async Task<FormUserMessage?> FillFromPhotoAsync(
        FormPageViewModel viewModel,
        string? apiKey,
        Func<string, string, FormDefinition, CancellationToken, Task<FieldExtractionResult>> extractAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(extractAsync);

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new FormUserMessage("AI fill", "Set an Anthropic API key first (secure storage 'anthropic_api_key').");
        }

        var photo = _mediaCaptureService.IsCaptureSupported
            ? await _mediaCaptureService.CapturePhotoAsync(cancellationToken).ConfigureAwait(false)
            : await _mediaCaptureService.PickPhotoAsync(cancellationToken).ConfigureAwait(false);
        if (photo is null)
        {
            return null;
        }

        FieldExtractionResult result;
        try
        {
            result = await extractAsync(photo.LocalPath, apiKey, viewModel.Session.Form, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _files.TryDelete(photo.LocalPath);
        }

        var outcome = new AiCaptureService().Apply(viewModel.Session, result);
        viewModel.RefreshFields();
        return new FormUserMessage(
            "AI fill",
            outcome.Applied.Count > 0
                ? $"Filled {outcome.Applied.Count} field(s) from the photo."
                : $"No fields filled. {result.Unmapped}");
    }

    /// <summary>Finds the field (top-level or inside a repeat group) owning <paramref name="attachmentId"/>.</summary>
    public static FieldViewModel? FindFieldForAttachment(FormPageViewModel viewModel, string attachmentId)
    {
        ArgumentNullException.ThrowIfNull(viewModel);

        foreach (var field in viewModel.Fields)
        {
            if (field.HasAttachment(attachmentId))
            {
                return field;
            }
        }

        foreach (var group in viewModel.RepeatGroups)
        {
            foreach (var instance in group.Instances)
            {
                foreach (var field in instance.Fields)
                {
                    if (field.HasAttachment(attachmentId))
                    {
                        return field;
                    }
                }
            }
        }

        return null;
    }

    /// <summary>Applies photo markup to an existing attachment and cleans up replaced files safely.</summary>
    public FormUserMessage? ApplyMediaAnnotation(
        FormPageViewModel viewModel,
        FieldViewModel field,
        MediaAttachmentItemViewModel item,
        string sourcePath,
        AnnotatedPhotoCapture result)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(result);

        var previousPath = item.LocalPath;
        try
        {
            field.AnnotateMedia(
                item.AttachmentId,
                result.Overlay,
                annotatedLocalPath: result.ImagePath,
                annotatedContentType: "image/jpeg",
                annotatedSizeBytes: _files.TryGetFileSize(result.ImagePath));

            if (viewModel.CanDeleteRemovedEvidence
                && !string.Equals(previousPath, sourcePath, StringComparison.Ordinal)
                && !string.Equals(previousPath, result.ImagePath, StringComparison.Ordinal))
            {
                _files.TryDelete(previousPath);
            }

            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or IOException)
        {
            _files.TryDelete(result.ImagePath);
            return new FormUserMessage(field.Label, ex.Message);
        }
    }

    /// <summary>Updates the caption on an attachment, returning a message if the attachment changed concurrently.</summary>
    public static FormUserMessage? UpdateMediaCaption(FieldViewModel field, string attachmentId, string caption)
    {
        ArgumentNullException.ThrowIfNull(field);
        try
        {
            field.UpdateMediaCaption(attachmentId, caption);
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            return new FormUserMessage(field.Label, ex.Message);
        }
    }

    /// <summary>Removes an attachment and deletes unreferenced evidence files when permitted.</summary>
    public bool RemoveMediaItem(FormPageViewModel viewModel, FieldViewModel field, MediaAttachmentItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(item);

        if (!field.RemoveMedia(item.AttachmentId))
        {
            return false;
        }

        if (viewModel.CanDeleteRemovedEvidence)
        {
            _files.TryDelete(item.LocalPath);
            if (item.Metadata?.OriginalLocalPath is { } original)
            {
                _files.TryDelete(original);
            }
        }

        return true;
    }

    /// <summary>Whether a cached reading is recent and accurate enough to geotag media.</summary>
    public bool IsFreshFix(FieldLocationReading? reading)
    {
        if (reading is not { AccuracyMeters: >= 0 and <= MaxCachedFixAccuracyMeters })
        {
            return false;
        }

        var age = _timeProvider.GetUtcNow() - reading.Timestamp;
        return age >= TimeSpan.Zero && age <= MaxCachedFixAge;
    }

    /// <summary>Converts a platform location reading to Core geotag and metadata, dropping invalid values.</summary>
    public static (FieldGeoPoint Location, MediaCaptureMetadata Metadata) ToGeotag(FieldLocationReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        var accuracy = reading.AccuracyMeters is { } a && double.IsFinite(a) && a >= 0 ? a : (double?)null;
        var altitude = reading.AltitudeMeters is { } alt && double.IsFinite(alt) ? alt : (double?)null;
        var geoPoint = new FieldGeoPoint(reading.Latitude, reading.Longitude, accuracy);
        var metadata = new MediaCaptureMetadata
        {
            AltitudeMeters = altitude,
            AccuracyMeters = accuracy,
        };
        return (geoPoint, metadata);
    }

    /// <summary>Best-effort geotag capture for media attachments; never throws on missing GPS or denied permission.</summary>
    public async Task<(FieldGeoPoint? Location, MediaCaptureMetadata? Metadata)> TryCaptureGeotagAsync(
        FieldViewModel field,
        FieldLocationReading? cameraFix = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (!field.CapturesLocation)
        {
            return (null, null);
        }

        try
        {
            var location = await TryGetLastKnownFixAsync(cancellationToken).ConfigureAwait(false);
            if (IsFreshFix(cameraFix) && (!IsFreshFix(location) || cameraFix!.Timestamp > location!.Timestamp))
            {
                location = cameraFix;
            }

            if (!IsFreshFix(location))
            {
                var current = await _locationService.GetCurrentLocationAsync(
                    FieldLocationAccuracy.Medium,
                    MediaGeotagTimeout,
                    cancellationToken).ConfigureAwait(false);
                location = current.Reading;
            }

            return location is null ? (null, null) : ToGeotag(location);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Geotag unavailable ({ExceptionType}).", ex.GetType().Name);
            return (null, null);
        }
    }

    private async Task<FieldLocationReading?> TryLocateWhileCameraOpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Permission prompts belong to the foreground form after capture.
            if (await _locationService.CheckPermissionAsync(cancellationToken).ConfigureAwait(false)
                != FieldLocationPermissionStatus.Granted)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var lastFix = await TryGetLastKnownFixAsync(cancellationToken).ConfigureAwait(false);
            if (IsFreshFix(lastFix))
            {
                return lastFix;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var current = await _locationService.GetCurrentLocationAsync(
                FieldLocationAccuracy.Medium,
                MediaGeotagTimeout,
                cancellationToken).ConfigureAwait(false);
            return current.Reading;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Camera location unavailable ({ExceptionType}).", ex.GetType().Name);
            return null;
        }
    }

    private async Task<FieldLocationReading?> TryGetLastKnownFixAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _locationService.GetLastKnownLocationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Cached location unavailable ({ExceptionType}).", ex.GetType().Name);
            return null;
        }
    }

    private void CaptureOrDiscard(Action capture, params string[] producedFiles)
    {
        try
        {
            capture();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // The field's policy rejected the capture (count, content type, size or
            // metadata); clean up the files produced for it so they do not orphan.
            foreach (var path in producedFiles.Distinct(StringComparer.Ordinal))
            {
                _files.TryDelete(path);
            }

            throw;
        }
    }
}
