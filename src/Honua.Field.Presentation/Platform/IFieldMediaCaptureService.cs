// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Field.Annotation;

namespace Honua.Field.Presentation.Platform;

/// <summary>A media file imported into app-private storage.</summary>
/// <param name="LocalPath">Stable local path in app-private storage.</param>
/// <param name="ContentType">MIME content type, when known.</param>
public sealed record CapturedMediaFile(string LocalPath, string? ContentType);

/// <summary>Outcome of a photo markup session.</summary>
/// <param name="ImagePath">Flattened annotated JPEG path.</param>
/// <param name="Overlay">Structured markup overlay.</param>
public sealed record AnnotatedPhotoCapture(string ImagePath, PhotoAnnotationOverlay Overlay);

/// <summary>Outcome of an audio recording session.</summary>
/// <param name="AudioPath">Recorded audio file path.</param>
/// <param name="Duration">Recorded audio duration.</param>
public sealed record RecordedAudioCapture(string AudioPath, TimeSpan Duration);

/// <summary>
/// Platform abstraction over camera/gallery photo &amp; video capture, importing
/// results into stable app-private storage.
/// </summary>
public interface IFieldMediaCaptureService
{
    /// <summary>Whether live camera capture is supported on the current device.</summary>
    bool IsCaptureSupported { get; }

    /// <summary>Captures a photo from the camera and imports it into private storage, or returns <see langword="null"/> if cancelled.</summary>
    Task<CapturedMediaFile?> CapturePhotoAsync(CancellationToken cancellationToken = default);

    /// <summary>Picks an existing photo from the gallery and imports it into private storage, or returns <see langword="null"/> if cancelled.</summary>
    Task<CapturedMediaFile?> PickPhotoAsync(CancellationToken cancellationToken = default);

    /// <summary>Records a video with the camera and imports it into private storage, or returns <see langword="null"/> if cancelled.</summary>
    Task<CapturedMediaFile?> CaptureVideoAsync(CancellationToken cancellationToken = default);

    /// <summary>Picks an existing video from the gallery and imports it into private storage, or returns <see langword="null"/> if cancelled.</summary>
    Task<CapturedMediaFile?> PickVideoAsync(CancellationToken cancellationToken = default);
}
