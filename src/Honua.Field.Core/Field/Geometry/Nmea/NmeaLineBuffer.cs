// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

namespace Honua.Field.Core.Field.Geometry.Nmea;

/// <summary>
/// Bounded, allocation-light NMEA 0183 sentence framer that accepts arbitrarily fragmented
/// byte chunks from Bluetooth RFCOMM, Android USB-serial bulk endpoints, or test streams.
/// Enforces a hard per-line cap so corrupt or hostile serial streams cannot cause unbounded
/// memory growth, discards non-printable garbage, and resynchronizes cleanly on <c>$</c>.
/// </summary>
public sealed class NmeaLineBuffer
{
    /// <summary>Default maximum buffered NMEA line length in characters (NMEA 0183 max is 82; proprietary up to ~200).</summary>
    public const int DefaultMaxLineLength = 256;

    /// <summary>Hard upper bound for <see cref="MaxLineLength"/> to prevent excessive per-stream buffering.</summary>
    public const int MaxAllowedLineLength = 1024;

    private readonly char[] _buffer;
    private int _length;
    private bool _discardingOverflow;

    /// <summary>Creates a bounded NMEA line framer.</summary>
    /// <param name="maxLineLength">Maximum permitted sentence length in characters (16..1024).</param>
    public NmeaLineBuffer(int maxLineLength = DefaultMaxLineLength)
    {
        if (maxLineLength is < 16 or > MaxAllowedLineLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxLineLength),
                maxLineLength,
                $"Max line length must be between 16 and {MaxAllowedLineLength} characters.");
        }

        _buffer = new char[maxLineLength];
    }

    /// <summary>Maximum number of characters accepted in a single NMEA sentence.</summary>
    public int MaxLineLength => _buffer.Length;

    /// <summary>Number of sentences dropped because they exceeded <see cref="MaxLineLength"/>.</summary>
    public long DroppedOverlongLines { get; private set; }

    /// <summary>Number of lines dropped because they contained non-printable/binary bytes.</summary>
    public long DroppedInvalidLines { get; private set; }

    /// <summary>
    /// Feeds raw bytes into the framer and invokes <paramref name="onSentence"/> for each
    /// complete candidate <c>$...</c> line terminated by CR or LF.
    /// </summary>
    /// <param name="chunk">Incoming bytes from the serial transport.</param>
    /// <param name="onSentence">Callback invoked for each complete framed sentence.</param>
    /// <returns>The number of complete candidate sentences emitted from this chunk.</returns>
    public int Append(ReadOnlySpan<byte> chunk, Action<string> onSentence)
    {
        ArgumentNullException.ThrowIfNull(onSentence);

        var emitted = 0;
        for (var i = 0; i < chunk.Length; i++)
        {
            var b = chunk[i];
            if (b is (byte)'\r' or (byte)'\n')
            {
                if (!_discardingOverflow && _length > 0)
                {
                    var sentence = new string(_buffer, 0, _length);
                    _length = 0;
                    emitted++;
                    onSentence(sentence);
                }
                else
                {
                    _length = 0;
                    _discardingOverflow = false;
                }

                continue;
            }

            if (b == (byte)'$')
            {
                _buffer[0] = '$';
                _length = 1;
                _discardingOverflow = false;
                continue;
            }

            if (_discardingOverflow || _length == 0)
            {
                continue;
            }

            if (b is < 0x20 or > 0x7E)
            {
                _length = 0;
                DroppedInvalidLines++;
                continue;
            }

            if (_length == _buffer.Length)
            {
                _length = 0;
                _discardingOverflow = true;
                DroppedOverlongLines++;
                continue;
            }

            _buffer[_length++] = (char)b;
        }

        return emitted;
    }

    /// <summary>Feeds raw bytes into the framer and returns any completed candidate sentences.</summary>
    /// <param name="chunk">Incoming bytes from the serial transport.</param>
    /// <returns>Framed sentences in arrival order.</returns>
    public IReadOnlyList<string> Append(ReadOnlySpan<byte> chunk)
    {
        List<string>? results = null;
        Append(chunk, sentence =>
        {
            results ??= [];
            results.Add(sentence);
        });

        return results is null ? [] : results;
    }

    /// <summary>Clears any partial buffered sentence state.</summary>
    public void Reset()
    {
        _length = 0;
        _discardingOverflow = false;
    }
}
