// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Field.Core.Records;
using Honua.Field.Core.Storage;

namespace Honua.Field.App.Capture;

/// <summary>
/// Helpers for landing captured media in the app's private data directory so the
/// files outlive the OS temp/cache locations that camera and picker results use,
/// and so the sync layer has a stable local path to upload.
/// </summary>
public static class CaptureFiles
{
    /// <summary>Maximum allowed size for a single imported media file (100 MiB).</summary>
    public const long MaxImportBytes = MediaStorageGuard.DefaultMaxImportBytes;

    /// <summary>The directory captured media is copied into.</summary>
    public static string MediaDirectory
    {
        get
        {
            var dir = Path.Combine(FileSystem.AppDataDirectory, "media");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>A fresh, unique path under <see cref="MediaDirectory"/> with the given extension.</summary>
    /// <param name="extension">File extension including the leading dot (e.g. <c>.jpg</c>).</param>
    /// <returns>The new absolute path.</returns>
    public static string NewPath(string extension)
        => Path.Combine(MediaDirectory, $"{Guid.NewGuid():n}{extension}");

    /// <summary>
    /// Copies a picker/camera result into <see cref="MediaDirectory"/> while enforcing
    /// <paramref name="maxBytes"/> (defaults to <see cref="MaxImportBytes"/>).
    /// </summary>
    /// <param name="file">The captured or picked file.</param>
    /// <param name="maxBytes">Maximum allowed file size in bytes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The stable local path of the imported copy.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the file exceeds <paramref name="maxBytes"/>.</exception>
    public static async Task<string> ImportAsync(
        FileResult file,
        long maxBytes = MaxImportBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);

        var extension = Path.GetExtension(file.FileName);
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".bin";
        }

        var destination = NewPath(extension);
        await using var source = await file.OpenReadAsync();
        await MediaStorageGuard.CopyBoundedAsync(source, destination, maxBytes, cancellationToken);
        return destination;
    }

    /// <summary>
    /// Removes orphaned files from <see cref="MediaDirectory"/> that are not referenced by any
    /// entry in <paramref name="entries"/> (or <paramref name="additionalReferencedPaths"/>).
    /// Referenced media and newly captured files within the grace period are never deleted.
    /// </summary>
    public static OrphanMediaCleanupResult CleanupOrphans(
        IEnumerable<FieldRecordEntry> entries,
        IEnumerable<string>? additionalReferencedPaths = null,
        TimeSpan? minAge = null) =>
        MediaStorageGuard.CleanupOrphans(MediaDirectory, entries, additionalReferencedPaths, minAge);
}
