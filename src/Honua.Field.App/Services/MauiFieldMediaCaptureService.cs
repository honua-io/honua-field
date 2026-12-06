// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.App.Capture;
using Honua.Field.Presentation.Platform;

namespace Honua.Field.App.Services;

/// <summary>
/// Thin MAUI implementation of <see cref="IFieldMediaCaptureService"/> delegating to
/// <see cref="MediaPicker.Default"/> and importing captured results into
/// <see cref="CaptureFiles.MediaDirectory"/>.
/// </summary>
public sealed class MauiFieldMediaCaptureService : IFieldMediaCaptureService
{
    /// <inheritdoc />
    public bool IsCaptureSupported => MediaPicker.Default.IsCaptureSupported;

    /// <inheritdoc />
    public async Task<CapturedMediaFile?> CapturePhotoAsync(CancellationToken cancellationToken = default)
    {
        var photo = await MediaPicker.Default.CapturePhotoAsync();
        return await ImportResultAsync(photo, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CapturedMediaFile?> PickPhotoAsync(CancellationToken cancellationToken = default)
    {
        var photo = await MediaPicker.Default.PickPhotoAsync();
        return await ImportResultAsync(photo, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CapturedMediaFile?> CaptureVideoAsync(CancellationToken cancellationToken = default)
    {
        var video = await MediaPicker.Default.CaptureVideoAsync();
        return await ImportResultAsync(video, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CapturedMediaFile?> PickVideoAsync(CancellationToken cancellationToken = default)
    {
        var video = await MediaPicker.Default.PickVideoAsync();
        return await ImportResultAsync(video, cancellationToken);
    }

    private static async Task<CapturedMediaFile?> ImportResultAsync(
        FileResult? result,
        CancellationToken cancellationToken)
    {
        if (result is null)
        {
            return null;
        }

        var path = await CaptureFiles.ImportAsync(result, cancellationToken: cancellationToken);
        return new CapturedMediaFile(path, result.ContentType);
    }
}
