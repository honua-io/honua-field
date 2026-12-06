// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Honua.Field.Core.Records;

namespace Honua.Field.Core.Storage;

/// <summary>Summary of an orphan media cleanup pass.</summary>
/// <param name="DeletedFiles">Number of unreferenced files removed.</param>
/// <param name="ReclaimedBytes">Total bytes freed by removing unreferenced files.</param>
public sealed record OrphanMediaCleanupResult(int DeletedFiles, long ReclaimedBytes);

/// <summary>
/// Bounded media-import copying and conservative orphan media cleanup helpers so
/// captured media cannot exhaust device storage while never deleting referenced evidence.
/// </summary>
public static class MediaStorageGuard
{
    /// <summary>Default maximum allowed file size for a single imported media file (100 MiB).</summary>
    public const long DefaultMaxImportBytes = 100L * 1024 * 1024;

    /// <summary>
    /// Default minimum age before an unreferenced file is eligible for orphan cleanup,
    /// protecting media captured in an active form session before the record is saved.
    /// </summary>
    public static readonly TimeSpan DefaultOrphanGracePeriod = TimeSpan.FromHours(1);

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="destinationPath"/> while enforcing
    /// <paramref name="maxBytes"/>. Deletes any partial file if the limit is exceeded or an error occurs.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the stream exceeds <paramref name="maxBytes"/>.</exception>
    public static async Task<long> CopyBoundedAsync(
        Stream source,
        string destinationPath,
        long maxBytes = DefaultMaxImportBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        if (source.CanSeek)
        {
            var remaining = source.Length - source.Position;
            if (remaining > maxBytes)
            {
                throw new InvalidOperationException(
                    $"Selected file exceeds the maximum allowed size of {maxBytes / (1024 * 1024)} MB.");
            }
        }

        var parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var completed = false;
        try
        {
            await using var output = new FileStream(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);

            var buffer = new byte[81920];
            long total = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > maxBytes)
                {
                    throw new InvalidOperationException(
                        $"Selected file exceeds the maximum allowed size of {maxBytes / (1024 * 1024)} MB.");
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            completed = true;
            return total;
        }
        finally
        {
            if (!completed)
            {
                TryDeleteQuietly(destinationPath);
            }
        }
    }

    /// <summary>
    /// Collects all media file names referenced by <paramref name="entries"/> (attachments,
    /// ordinary photos, published submissions, published drafts, and record values) plus any
    /// <paramref name="additionalReferencedPaths"/>.
    /// </summary>
    public static IReadOnlySet<string> CollectReferencedFileNames(
        IEnumerable<FieldRecordEntry> entries,
        IEnumerable<string>? additionalReferencedPaths = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddPath(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            var fileName = Path.GetFileName(candidate.Trim());
            if (!string.IsNullOrEmpty(fileName))
            {
                referenced.Add(fileName);
            }
        }

        void ScanJsonElement(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    AddPath(element.GetString());
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        ScanJsonElement(item);
                    }

                    break;
                case JsonValueKind.Object:
                    foreach (var prop in element.EnumerateObject())
                    {
                        ScanJsonElement(prop.Value);
                    }

                    break;
            }
        }

        foreach (var entry in entries)
        {
            if (entry is null)
            {
                continue;
            }

            foreach (var media in entry.Record.Media)
            {
                AddPath(media.LocalPath);
                AddPath(media.FileName);
            }

            foreach (var photo in entry.OrdinaryPhotos)
            {
                AddPath(photo.LocalPath);
                AddPath(photo.FileName);
            }

            if (entry.PublishedSubmission is { } submission)
            {
                foreach (var file in submission.Files)
                {
                    AddPath(file.LocalPath);
                    AddPath(file.FileName);
                }
            }

            if (entry.PublishedDraft is { } draft && !string.IsNullOrWhiteSpace(draft.StateJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(draft.StateJson);
                    ScanJsonElement(doc.RootElement);
                }
                catch (JsonException)
                {
                    // Ignore malformed draft JSON; fail-safe caller can supply additional paths if needed.
                }
            }

            foreach (var value in entry.Record.Values.Values)
            {
                switch (value)
                {
                    case string text:
                        AddPath(text);
                        break;
                    case JsonElement json:
                        ScanJsonElement(json);
                        break;
                }
            }
        }

        if (additionalReferencedPaths is not null)
        {
            foreach (var path in additionalReferencedPaths)
            {
                AddPath(path);
            }
        }

        return referenced;
    }

    /// <summary>
    /// Removes direct files inside <paramref name="mediaDirectory"/> that are not referenced by any
    /// entry in <paramref name="entries"/> (or <paramref name="additionalReferencedPaths"/>) and are
    /// older than <paramref name="minAge"/> (defaults to <see cref="DefaultOrphanGracePeriod"/>).
    /// Referenced files and files newer than the grace period are never deleted.
    /// </summary>
    public static OrphanMediaCleanupResult CleanupOrphans(
        string mediaDirectory,
        IEnumerable<FieldRecordEntry> entries,
        IEnumerable<string>? additionalReferencedPaths = null,
        TimeSpan? minAge = null,
        DateTimeOffset? nowUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaDirectory);
        ArgumentNullException.ThrowIfNull(entries);

        var gracePeriod = minAge ?? DefaultOrphanGracePeriod;
        if (gracePeriod < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(minAge), "Minimum age cannot be negative.");
        }

        if (!Directory.Exists(mediaDirectory))
        {
            return new OrphanMediaCleanupResult(0, 0);
        }

        var referenced = CollectReferencedFileNames(entries, additionalReferencedPaths);
        var cutoffUtc = (nowUtc ?? DateTimeOffset.UtcNow) - gracePeriod;
        var deletedFiles = 0;
        long reclaimedBytes = 0;

        foreach (var filePath in Directory.EnumerateFiles(mediaDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.LinkTarget is not null)
            {
                continue;
            }

            if (referenced.Contains(info.Name))
            {
                continue;
            }

            if (gracePeriod > TimeSpan.Zero && new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) > cutoffUtc)
            {
                continue;
            }

            try
            {
                var length = info.Length;
                info.Delete();
                deletedFiles++;
                reclaimedBytes += length;
            }
            catch (IOException)
            {
                // Skip files currently open by another component.
            }
            catch (UnauthorizedAccessException)
            {
                // Skip protected files.
            }
        }

        return new OrphanMediaCleanupResult(deletedFiles, reclaimedBytes);
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
