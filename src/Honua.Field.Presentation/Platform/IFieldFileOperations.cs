// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

namespace Honua.Field.Presentation.Platform;

/// <summary>
/// Minimal file-system abstraction for capture coordinators (existence, size,
/// and best-effort cleanup) so temp-file cleanup and error paths are unit-testable.
/// </summary>
public interface IFieldFileOperations
{
    /// <summary>Whether a file exists at <paramref name="path"/>.</summary>
    bool Exists(string path);

    /// <summary>Returns the file size in bytes, or <see langword="null"/> if unavailable.</summary>
    long? TryGetFileSize(string path);

    /// <summary>Best-effort deletion of a temporary or discarded capture file.</summary>
    void TryDelete(string path);
}

/// <summary>Default local filesystem implementation of <see cref="IFieldFileOperations"/>.</summary>
public sealed class PhysicalFieldFileOperations : IFieldFileOperations
{
    /// <summary>Shared stateless instance.</summary>
    public static PhysicalFieldFileOperations Instance { get; } = new();

    /// <inheritdoc />
    public bool Exists(string path) => File.Exists(path);

    /// <inheritdoc />
    public long? TryGetFileSize(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void TryDelete(string path)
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
            // Best-effort cleanup of temporary/discarded capture files.
        }
    }
}
