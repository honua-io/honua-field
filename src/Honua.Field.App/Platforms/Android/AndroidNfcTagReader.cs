// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using Android.Nfc;
using Android.Nfc.Tech;
using Honua.Field.Core.Field.Sensors.Nfc;
using Honua.Field.Presentation.Platform;

namespace Honua.Field.App.Platforms.Android;

/// <summary>
/// Android NFC foreground reader-mode adapter implementing <see cref="INfcTagReader"/>.
/// Reads a single NDEF/UID tag tap with bounded payload checks and always disables reader mode
/// in <c>finally</c> on completion or cancellation.
/// </summary>
internal sealed class AndroidNfcTagReader : INfcTagReader
{
    private const NfcReaderFlags ReaderFlags =
        NfcReaderFlags.NfcA | NfcReaderFlags.NfcB | NfcReaderFlags.NfcF | NfcReaderFlags.NfcV;

    public bool IsSupported =>
        NfcAdapter.GetDefaultAdapter(global::Android.App.Application.Context) is { IsEnabled: true };

    public async Task<NfcRawTagRead?> ReadTagAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity
            ?? throw new InvalidOperationException("No active Android activity is available for NFC scanning.");
        var adapter = NfcAdapter.GetDefaultAdapter(activity);
        if (adapter is null)
        {
            throw new InvalidOperationException("NFC hardware is not available on this device.");
        }

        if (!adapter.IsEnabled)
        {
            throw new InvalidOperationException("Turn on NFC in Android Settings to scan asset tags.");
        }

        var tcs = new TaskCompletionSource<NfcRawTagRead?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callback = new ReaderCallback(tcs);

        await MainThread.InvokeOnMainThreadAsync(() =>
            adapter.EnableReaderMode(activity, callback, ReaderFlags, null)).ConfigureAwait(false);

        try
        {
            using var cancel = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await MainThread.InvokeOnMainThreadAsync(() => adapter.DisableReaderMode(activity)).ConfigureAwait(false);
            }
            catch
            {
                // Activity may have already been destroyed during shutdown.
            }
        }
    }

    private sealed class ReaderCallback(TaskCompletionSource<NfcRawTagRead?> tcs)
        : Java.Lang.Object, NfcAdapter.IReaderCallback
    {
        public void OnTagDiscovered(Tag? tag)
        {
            if (tag is null)
            {
                return;
            }

            try
            {
                var idBytes = tag.GetId();
                var tagId = idBytes is { Length: > 0 } ? Convert.ToHexString(idBytes) : null;
                byte[] ndefBytes = [];

                using var ndef = Ndef.Get(tag);
                if (ndef is not null)
                {
                    var message = ndef.CachedNdefMessage;
                    if (message is null)
                    {
                        ndef.Connect();
                        try
                        {
                            message = ndef.NdefMessage;
                        }
                        finally
                        {
                            try { ndef.Close(); } catch { }
                        }
                    }

                    if (message is not null)
                    {
                        ndefBytes = message.ToByteArray() ?? [];
                    }
                }

                if (ndefBytes.Length > NfcTagDecoder.HardMaxNdefMessageBytes)
                {
                    // Pass an oversized marker slice so NfcTagDecoder reports PayloadTooLarge cleanly.
                    ndefBytes = ndefBytes[..(NfcTagDecoder.MaxNdefMessageBytes + 1)];
                }

                tcs.TrySetResult(new NfcRawTagRead(ndefBytes, tagId));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(new IOException($"Could not read NFC tag: {ex.Message}", ex));
            }
        }
    }
}
