// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

namespace Honua.Field.Presentation.Platform;

/// <summary>Raw NFC tag bytes and optional hardware UID returned by a platform NFC reader.</summary>
/// <param name="NdefMessage">Raw NDEF message bytes (may be empty for UID-only tags).</param>
/// <param name="TagId">Optional hardware tag UID (hex string).</param>
public sealed record NfcRawTagRead(byte[] NdefMessage, string? TagId = null);

/// <summary>
/// Platform abstraction for reading a single NFC tag tap. Kept platform-neutral so
/// Presentation view-models and NFC asset/form binding workflows are unit-testable without hardware.
/// </summary>
public interface INfcTagReader
{
    /// <summary>Whether NFC hardware is available and enabled on this device.</summary>
    bool IsSupported { get; }

    /// <summary>
    /// Waits for a single NFC tag tap and returns its raw NDEF message bytes and UID,
    /// or <see langword="null"/> if scanning was dismissed or unavailable.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token aborting the scan.</param>
    /// <returns>The raw tag payload, or <see langword="null"/> when no tag was read.</returns>
    Task<NfcRawTagRead?> ReadTagAsync(CancellationToken cancellationToken = default);
}

/// <summary>Fallback <see cref="INfcTagReader"/> used on platforms without NFC support.</summary>
public sealed class UnsupportedNfcTagReader : INfcTagReader
{
    /// <summary>Shared singleton instance.</summary>
    public static UnsupportedNfcTagReader Instance { get; } = new();

    private UnsupportedNfcTagReader() { }

    /// <inheritdoc />
    public bool IsSupported => false;

    /// <inheritdoc />
    public Task<NfcRawTagRead?> ReadTagAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<NfcRawTagRead?>(null);
}
