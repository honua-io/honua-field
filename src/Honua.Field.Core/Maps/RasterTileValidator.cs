// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Buffers;
using System.Security.Cryptography;
using SkiaSharp;

namespace Honua.Field.Core.Maps;

/// <summary>Verifies encoded tile contents without retaining decoded bitmaps.</summary>
public sealed class RasterTileValidator
{
    private const int MaxRemembered = 256;
    private readonly Queue<string> _order = new();
    private readonly HashSet<string> _verified = new(StringComparer.Ordinal);

    /// <summary>Accepts decodable raster bytes, including previously verified copies read back from disk.</summary>
    public bool Accept(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return false;
        }

        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        lock (_verified)
        {
            if (_verified.Contains(digest))
            {
                return true;
            }
        }

        using var stream = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
        {
            return false;
        }

        // Decode at the smallest size supported by this codec to detect damaged
        // image data beyond its header. Only a bounded temporary buffer is needed.
        var size = codec.GetScaledDimensions(1f / Math.Max(codec.Info.Width, codec.Info.Height));
        var preview = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        const int maxPreviewBytes = 4096 * 4096 * 4;
        if (preview.BytesSize64 is <= 0 or > maxPreviewBytes)
        {
            return false;
        }

        var buffer = ArrayPool<byte>.Shared.Rent((int)preview.BytesSize64);
        try
        {
            if (codec.GetPixels(preview, buffer) != SKCodecResult.Success)
            {
                return false;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        lock (_verified)
        {
            if (_verified.Add(digest))
            {
                _order.Enqueue(digest);
                if (_order.Count > MaxRemembered)
                {
                    _verified.Remove(_order.Dequeue());
                }
            }
        }

        return true;
    }
}
