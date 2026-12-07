// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Honua.Mobile.Sdk.Sensors.Nfc;

namespace Honua.Field.Core.Field.Sensors.Nfc;

/// <summary>Structured failure reason when decoding a raw NFC NDEF tag payload.</summary>
public enum NfcDecodeError
{
    /// <summary>Decoding succeeded.</summary>
    None = 0,

    /// <summary>Neither NDEF message bytes nor a hardware tag UID was supplied.</summary>
    EmptyPayload = 1,

    /// <summary>Raw NDEF message exceeded the configured byte size limit.</summary>
    PayloadTooLarge = 2,

    /// <summary>Raw bytes violated NDEF record framing, flags, or text/URI encoding.</summary>
    MalformedNdef = 3,

    /// <summary>NDEF message contained more records than the configured safety cap.</summary>
    TooManyRecords = 4,

    /// <summary>Hardware tag UID contained illegal characters or exceeded the length cap.</summary>
    InvalidTagId = 5,

    /// <summary>Chunked NDEF records (CF flag) are rejected to avoid unbounded reassembly.</summary>
    UnsupportedChunkedRecord = 6,

    /// <summary>A decoded NDEF record value exceeded the per-record character limit.</summary>
    ValueTooLarge = 7,
}

/// <summary>Outcome of safely decoding raw NFC tag bytes into an <see cref="NfcTagPayload"/>.</summary>
/// <param name="Succeeded">Whether decoding succeeded.</param>
/// <param name="Payload">Decoded payload when <see cref="Succeeded"/> is <see langword="true"/>.</param>
/// <param name="Error">Failure reason, or <see cref="NfcDecodeError.None"/> on success.</param>
/// <param name="ErrorMessage">User-safe diagnostic message when decoding fails.</param>
public sealed record NfcDecodeResult(
    bool Succeeded,
    NfcTagPayload? Payload,
    NfcDecodeError Error,
    string? ErrorMessage)
{
    internal static NfcDecodeResult Success(NfcTagPayload payload)
        => new(true, payload, NfcDecodeError.None, null);

    internal static NfcDecodeResult Failure(NfcDecodeError error, string message)
        => new(false, null, error, message);
}

/// <summary>
/// Fail-closed, size-bounded NDEF decoder built over <see cref="NdefParser"/>.
/// Enforces hard payload size, record count, framing flag (MB/ME/CF/TNF), trailing-byte,
/// and value-length limits before returning an <see cref="NfcTagPayload"/>.
/// </summary>
public static class NfcTagDecoder
{
    /// <summary>Default maximum raw NDEF payload size in bytes (4 KiB covers NTAG/DESFire asset tags).</summary>
    public const int MaxNdefMessageBytes = 4096;

    /// <summary>Hard ceiling for caller-supplied byte size overrides.</summary>
    public const int HardMaxNdefMessageBytes = 16384;

    /// <summary>Maximum number of NDEF records permitted in a single tag message.</summary>
    public const int MaxRecordCount = 32;

    /// <summary>Maximum allowed character length for a hardware tag UID.</summary>
    public const int MaxTagIdLength = 64;

    /// <summary>Maximum allowed character length for any single decoded record value.</summary>
    public const int MaxDecodedValueLength = 1024;

    private const byte MessageBegin = 0x80;
    private const byte MessageEnd = 0x40;
    private const byte ChunkFlag = 0x20;
    private const byte ShortRecord = 0x10;
    private const byte IdLengthPresent = 0x08;
    private const byte TypeNameMask = 0x07;
    private const byte TnfReserved = 0x07;

    /// <summary>
    /// Safely decodes raw NDEF bytes and/or a hardware tag UID into an <see cref="NfcTagPayload"/>
    /// without throwing on untrusted tag data.
    /// </summary>
    /// <param name="ndefMessage">Raw NDEF message bytes (may be empty for UID-only tags).</param>
    /// <param name="tagId">Optional hardware tag UID.</param>
    /// <param name="maxMessageBytes">Maximum permitted NDEF message size in bytes (1..16384).</param>
    /// <returns>Structured decode outcome.</returns>
    public static NfcDecodeResult Decode(
        ReadOnlySpan<byte> ndefMessage,
        string? tagId = null,
        int maxMessageBytes = MaxNdefMessageBytes)
    {
        if (maxMessageBytes is < 1 or > HardMaxNdefMessageBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxMessageBytes),
                maxMessageBytes,
                $"Maximum NDEF message size must be between 1 and {HardMaxNdefMessageBytes} bytes.");
        }

        string? normalizedTagId = null;
        if (tagId is not null)
        {
            var trimmed = tagId.Trim();
            if (trimmed.Length > 0)
            {
                if (!IsValidTagId(trimmed))
                {
                    return NfcDecodeResult.Failure(
                        NfcDecodeError.InvalidTagId,
                        "NFC tag UID is invalid or exceeds the maximum length.");
                }

                normalizedTagId = trimmed;
            }
        }

        if (ndefMessage.IsEmpty)
        {
            return normalizedTagId is not null
                ? NfcDecodeResult.Success(NfcTagPayload.FromId(normalizedTagId))
                : NfcDecodeResult.Failure(NfcDecodeError.EmptyPayload, "NFC tag contained no NDEF payload or tag ID.");
        }

        if (ndefMessage.Length > maxMessageBytes)
        {
            return NfcDecodeResult.Failure(
                NfcDecodeError.PayloadTooLarge,
                $"NFC tag payload ({ndefMessage.Length} bytes) exceeds the {maxMessageBytes}-byte safety limit.");
        }

        var framingError = ValidateFraming(ndefMessage);
        if (framingError is not null)
        {
            return framingError;
        }

        NfcTagPayload payload;
        try
        {
            payload = NdefParser.Parse(ndefMessage, normalizedTagId);
        }
        catch (FormatException ex)
        {
            return NfcDecodeResult.Failure(NfcDecodeError.MalformedNdef, $"Malformed NDEF message: {ex.Message}");
        }

        if (payload.Records.Count > MaxRecordCount)
        {
            return NfcDecodeResult.Failure(
                NfcDecodeError.TooManyRecords,
                $"NFC tag contains more than {MaxRecordCount} NDEF records.");
        }

        foreach (var record in payload.Records)
        {
            if (record.Value.Length > MaxDecodedValueLength)
            {
                return NfcDecodeResult.Failure(
                    NfcDecodeError.ValueTooLarge,
                    $"NFC record value exceeds the {MaxDecodedValueLength}-character safety limit.");
            }
        }

        return NfcDecodeResult.Success(payload);
    }

    private static NfcDecodeResult? ValidateFraming(ReadOnlySpan<byte> message)
    {
        var offset = 0;
        var recordCount = 0;
        var sawMessageEnd = false;

        while (offset < message.Length)
        {
            recordCount++;
            if (recordCount > MaxRecordCount)
            {
                return NfcDecodeResult.Failure(
                    NfcDecodeError.TooManyRecords,
                    $"NFC tag exceeds the {MaxRecordCount}-record safety limit.");
            }

            var header = message[offset++];
            var messageBegin = (header & MessageBegin) != 0;
            var messageEnd = (header & MessageEnd) != 0;
            var chunked = (header & ChunkFlag) != 0;
            var shortRecord = (header & ShortRecord) != 0;
            var idLengthPresent = (header & IdLengthPresent) != 0;
            var tnf = (byte)(header & TypeNameMask);

            if (recordCount == 1 && !messageBegin)
            {
                return NfcDecodeResult.Failure(
                    NfcDecodeError.MalformedNdef,
                    "Malformed NDEF message: first record is missing the Message Begin (MB) flag.");
            }

            if (recordCount > 1 && messageBegin)
            {
                return NfcDecodeResult.Failure(
                    NfcDecodeError.MalformedNdef,
                    "Malformed NDEF message: unexpected Message Begin (MB) flag on subsequent record.");
            }

            if (chunked)
            {
                return NfcDecodeResult.Failure(
                    NfcDecodeError.UnsupportedChunkedRecord,
                    "Chunked NDEF records are not supported.");
            }

            if (tnf == TnfReserved)
            {
                return NfcDecodeResult.Failure(
                    NfcDecodeError.MalformedNdef,
                    "Malformed NDEF record: reserved TNF value (0x07).");
            }

            if (offset >= message.Length)
            {
                return NfcDecodeResult.Failure(NfcDecodeError.MalformedNdef, "Truncated NDEF record header.");
            }

            var typeLength = message[offset++];
            long payloadLength;
            if (shortRecord)
            {
                if (offset >= message.Length)
                {
                    return NfcDecodeResult.Failure(NfcDecodeError.MalformedNdef, "Truncated NDEF short-record length.");
                }

                payloadLength = message[offset++];
            }
            else
            {
                if (offset + 4 > message.Length)
                {
                    return NfcDecodeResult.Failure(NfcDecodeError.MalformedNdef, "Truncated NDEF record length.");
                }

                payloadLength = (uint)((message[offset] << 24)
                    | (message[offset + 1] << 16)
                    | (message[offset + 2] << 8)
                    | message[offset + 3]);
                offset += 4;
            }

            var idLength = 0;
            if (idLengthPresent)
            {
                if (offset >= message.Length)
                {
                    return NfcDecodeResult.Failure(NfcDecodeError.MalformedNdef, "Truncated NDEF record ID length.");
                }

                idLength = message[offset++];
            }

            var remaining = message.Length - offset;
            if (typeLength + idLength + payloadLength > remaining)
            {
                return NfcDecodeResult.Failure(NfcDecodeError.MalformedNdef, "Truncated NDEF record body.");
            }

            offset += typeLength + idLength + (int)payloadLength;

            if (messageEnd)
            {
                sawMessageEnd = true;
                break;
            }
        }

        if (!sawMessageEnd)
        {
            return NfcDecodeResult.Failure(
                NfcDecodeError.MalformedNdef,
                "Malformed NDEF message: final record is missing the Message End (ME) flag.");
        }

        if (offset != message.Length)
        {
            return NfcDecodeResult.Failure(
                NfcDecodeError.MalformedNdef,
                "Malformed NDEF message: unexpected trailing bytes after Message End (ME).");
        }

        return null;
    }

    private static bool IsValidTagId(string tagId)
    {
        if (tagId.Length > MaxTagIdLength)
        {
            return false;
        }

        foreach (var ch in tagId)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is ':' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
