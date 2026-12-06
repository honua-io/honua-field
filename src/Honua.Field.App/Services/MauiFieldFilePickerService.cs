// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.App.Capture;
using Honua.Field.Presentation.Platform;

namespace Honua.Field.App.Services;

/// <summary>
/// Thin MAUI implementation of <see cref="IFieldFilePickerService"/> delegating to
/// <see cref="FilePicker.Default"/> and importing picked files into
/// <see cref="CaptureFiles.MediaDirectory"/>.
/// </summary>
public sealed class MauiFieldFilePickerService : IFieldFilePickerService
{
    /// <inheritdoc />
    public async Task<CapturedMediaFile?> PickFileAsync(CancellationToken cancellationToken = default)
    {
        var file = await FilePicker.Default.PickAsync();
        if (file is null)
        {
            return null;
        }

        var path = await CaptureFiles.ImportAsync(file, cancellationToken: cancellationToken);
        return new CapturedMediaFile(path, file.ContentType);
    }
}
