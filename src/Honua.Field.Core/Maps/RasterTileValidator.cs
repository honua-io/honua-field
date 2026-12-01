// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using SkiaSharp;

namespace Honua.Field.Core.Maps;

/// <summary>Checks that Field can decode the static image used by both capture renderers.</summary>
/// <remarks>The provider supplies no expected hash. The local digest only memoizes successful decodes.</remarks>
public sealed class RasterTileValidator
{
    private const int MaxRemembered = 256;
    private const int MaxDimension = 2048;
    private const int MaxEncodedBytes = 16 * 1024 * 1024;
    private readonly Queue<string> _order = new();
    private readonly HashSet<string> _verified = new(StringComparer.Ordinal);

    /// <summary>Accepts decodable raster bytes, including previously verified copies read back from disk.</summary>
    public bool Accept(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxEncodedBytes)
        {
            return false;
        }

        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        // Disk reads and downloads share one validator. Bound concurrent native
        // allocations and decode a repeated tile only once.
        lock (_verified)
        {
            if (_verified.Contains(digest))
            {
                return true;
            }

            if (!CanDecode(bytes))
            {
                return false;
            }

            _verified.Add(digest);
            _order.Enqueue(digest);
            if (_order.Count > MaxRemembered)
            {
                _verified.Remove(_order.Dequeue());
            }

            return true;
        }
    }

    private static bool CanDecode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null || codec.Info.Width is <= 0 or > MaxDimension || codec.Info.Height is <= 0 or > MaxDimension)
        {
            return false;
        }

        // Progressive JPEG can report a complete preview after a single scan.
        if (codec.EncodedFormat == SKEncodedImageFormat.Jpeg && !HasJpegEndMarker(bytes))
        {
            return false;
        }

        // Capture displays the default frame, including its subframe at native size.
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var buffer = ArrayPool<byte>.Shared.Rent(info.BytesSize);
        try
        {
            return codec.GetPixels(info, buffer) == SKCodecResult.Success;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool HasJpegEndMarker(ReadOnlySpan<byte> data)
    {
        // Skip length-prefixed metadata (which can contain a separate thumbnail
        // JPEG), stuffed entropy bytes and restart markers. Honor trailing data.
        while (data.Length >= 2)
        {
            var offset = data.IndexOf((byte)0xff);
            if (offset < 0 || offset + 1 == data.Length)
            {
                return false;
            }

            var marker = data[offset + 1];
            data = data[(offset + 1)..];
            if (marker == 0xff)
            {
                continue;
            }

            data = data[1..];
            if (marker == 0xd9)
            {
                return true;
            }

            if (marker is 0 or 1 or >= 0xd0 and <= 0xd8)
            {
                continue;
            }

            if (data.Length < 2)
            {
                return false;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data);
            if (length < 2 || length > data.Length)
            {
                return false;
            }

            data = data[length..];
        }

        return false;
    }
}
