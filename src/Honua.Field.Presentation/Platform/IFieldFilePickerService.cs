// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

namespace Honua.Field.Presentation.Platform;

/// <summary>
/// Platform abstraction over system file picking, importing the chosen file into
/// stable app-private storage.
/// </summary>
public interface IFieldFilePickerService
{
    /// <summary>Prompts the user to pick a file and imports it into private storage, or returns <see langword="null"/> if cancelled.</summary>
    Task<CapturedMediaFile?> PickFileAsync(CancellationToken cancellationToken = default);
}
