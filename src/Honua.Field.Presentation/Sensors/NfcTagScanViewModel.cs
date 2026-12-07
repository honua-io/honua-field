// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Windows.Input;
using Honua.Field.Core.Assignments;
using Honua.Field.Core.Field.Forms;
using Honua.Field.Core.Field.Sensors.Nfc;
using Honua.Field.Presentation.Mvvm;
using Honua.Field.Presentation.Platform;

namespace Honua.Field.Presentation.Sensors;

/// <summary>Result of scanning or decoding an NFC tag and resolving asset/form/assignment bindings.</summary>
/// <param name="Succeeded">Whether a valid NFC asset tag was decoded and resolved.</param>
/// <param name="Cancelled">Whether the scan was cancelled.</param>
/// <param name="Resolution">Resolved asset metadata when successful.</param>
/// <param name="PrefillResult">Form prefill summary when a <see cref="FormSession"/> was supplied.</param>
/// <param name="MatchedAssignment">Matching assignment when assignments were searched.</param>
/// <param name="StatusMessage">User-facing status or rejection message.</param>
public sealed record NfcTagScanOutcome(
    bool Succeeded,
    bool Cancelled,
    NfcAssetResolution? Resolution = null,
    NfcFormPrefillResult? PrefillResult = null,
    FieldAssignment? MatchedAssignment = null,
    string? StatusMessage = null);

/// <summary>
/// Platform-neutral presentation view-model for NFC asset tag scanning: triggers an
/// <see cref="INfcTagReader"/> scan, decodes raw NDEF bytes with strict size and framing
/// guards via <see cref="NfcTagDecoder"/>, resolves asset/form/assignment metadata via
/// <see cref="NfcAssetTagBinder"/>, and surfaces clean UI state.
/// </summary>
public sealed class NfcTagScanViewModel : ObservableObject
{
    private readonly INfcTagReader _reader;
    private bool _isScanning;
    private string? _statusMessage;
    private string? _lastError;
    private NfcAssetResolution? _lastResolution;
    private FieldAssignment? _matchedAssignment;
    private IReadOnlyList<string> _lastAppliedFieldIds = [];

    /// <summary>Creates an NFC scan view-model over a platform tag reader.</summary>
    /// <param name="reader">NFC tag reader (defaults to <see cref="UnsupportedNfcTagReader.Instance"/>).</param>
    public NfcTagScanViewModel(INfcTagReader? reader = null)
    {
        _reader = reader ?? UnsupportedNfcTagReader.Instance;
        ClearCommand = new RelayCommand(Clear, () => LastResolution is not null || LastError is not null || StatusMessage is not null);
    }

    /// <summary>Whether NFC tag scanning is supported on the current device.</summary>
    public bool IsSupported => _reader.IsSupported;

    /// <summary>Whether an NFC tag scan is currently waiting for a tap.</summary>
    public bool IsScanning
    {
        get => _isScanning;
        private set => SetProperty(ref _isScanning, value);
    }

    /// <summary>Most recent user-facing status line.</summary>
    public string? StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (SetProperty(ref _statusMessage, value))
            {
                (ClearCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Most recent rejection or read error message, or <see langword="null"/> on success.</summary>
    public string? LastError
    {
        get => _lastError;
        private set
        {
            if (SetProperty(ref _lastError, value))
            {
                (ClearCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Last resolved NFC asset metadata, if any.</summary>
    public NfcAssetResolution? LastResolution
    {
        get => _lastResolution;
        private set
        {
            if (SetProperty(ref _lastResolution, value))
            {
                OnPropertyChanged(nameof(ResolvedAssetId));
                OnPropertyChanged(nameof(ResolvedFormId));
                (ClearCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Asset ID resolved from the last scanned NFC tag.</summary>
    public string? ResolvedAssetId => LastResolution?.AssetId;

    /// <summary>Optional form ID resolved from the last scanned NFC tag.</summary>
    public string? ResolvedFormId => LastResolution?.FormId;

    /// <summary>Assignment matched by the last scanned NFC tag, if any.</summary>
    public FieldAssignment? MatchedAssignment
    {
        get => _matchedAssignment;
        private set => SetProperty(ref _matchedAssignment, value);
    }

    /// <summary>Form field IDs populated by the last scanned NFC tag.</summary>
    public IReadOnlyList<string> LastAppliedFieldIds
    {
        get => _lastAppliedFieldIds;
        private set => SetProperty(ref _lastAppliedFieldIds, value);
    }

    /// <summary>Clears the last NFC scan result and status.</summary>
    public ICommand ClearCommand { get; }

    /// <summary>
    /// Waits for an NFC tap via <see cref="INfcTagReader"/>, safely decodes the NDEF payload,
    /// optionally prefills <paramref name="session"/>, and optionally matches an assignment.
    /// </summary>
    /// <param name="session">Optional form session to prefill.</param>
    /// <param name="fieldBindings">Optional explicit field bindings.</param>
    /// <param name="assignments">Optional assignments to match against the tag.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured scan outcome.</returns>
    public async Task<NfcTagScanOutcome> ScanAsync(
        FormSession? session = null,
        IReadOnlyList<NfcFieldBinding>? fieldBindings = null,
        IEnumerable<FieldAssignment>? assignments = null,
        CancellationToken cancellationToken = default)
    {
        if (!_reader.IsSupported)
        {
            const string unsupported = "NFC scanning is not available on this device.";
            LastError = unsupported;
            StatusMessage = unsupported;
            return new NfcTagScanOutcome(false, false, StatusMessage: unsupported);
        }

        IsScanning = true;
        LastError = null;
        StatusMessage = "Hold an NFC asset tag near the device...";

        try
        {
            var raw = await _reader.ReadTagAsync(cancellationToken).ConfigureAwait(false);
            if (raw is null)
            {
                const string none = "No NFC tag was read.";
                StatusMessage = none;
                return new NfcTagScanOutcome(false, false, StatusMessage: none);
            }

            return ProcessRawTag(raw.NdefMessage, raw.TagId, session, fieldBindings, assignments);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            const string cancelled = "NFC scan cancelled.";
            StatusMessage = cancelled;
            return new NfcTagScanOutcome(false, Cancelled: true, StatusMessage: cancelled);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            LastError = ex.Message;
            StatusMessage = ex.Message;
            return new NfcTagScanOutcome(false, false, StatusMessage: ex.Message);
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>
    /// Decodes raw NFC tag bytes with bounded NDEF validation, resolves asset metadata,
    /// applies form prefill when <paramref name="session"/> is provided, and looks up any
    /// matching assignment when <paramref name="assignments"/> is provided.
    /// </summary>
    /// <param name="ndefMessage">Raw NDEF bytes (may be empty for UID-only tags).</param>
    /// <param name="tagId">Optional hardware tag UID.</param>
    /// <param name="session">Optional form session to prefill.</param>
    /// <param name="fieldBindings">Optional explicit field bindings.</param>
    /// <param name="assignments">Optional assignments to search.</param>
    /// <returns>Structured scan outcome.</returns>
    public NfcTagScanOutcome ProcessRawTag(
        ReadOnlySpan<byte> ndefMessage,
        string? tagId = null,
        FormSession? session = null,
        IReadOnlyList<NfcFieldBinding>? fieldBindings = null,
        IEnumerable<FieldAssignment>? assignments = null)
    {
        var decoded = NfcTagDecoder.Decode(ndefMessage, tagId);
        if (!decoded.Succeeded || decoded.Payload is null)
        {
            LastError = decoded.ErrorMessage;
            StatusMessage = decoded.ErrorMessage;
            LastResolution = null;
            MatchedAssignment = null;
            LastAppliedFieldIds = [];
            return new NfcTagScanOutcome(false, false, StatusMessage: decoded.ErrorMessage);
        }

        if (!NfcAssetTagBinder.TryResolve(decoded.Payload, out var resolution, out var resolveError)
            || resolution is null)
        {
            LastError = resolveError;
            StatusMessage = resolveError;
            LastResolution = null;
            MatchedAssignment = null;
            LastAppliedFieldIds = [];
            return new NfcTagScanOutcome(false, false, StatusMessage: resolveError);
        }

        NfcFormPrefillResult? prefill = null;
        if (session is not null)
        {
            prefill = NfcAssetTagBinder.ApplyToForm(resolution, session, fieldBindings);
        }

        FieldAssignment? matched = null;
        if (assignments is not null)
        {
            matched = NfcAssetTagBinder.FindMatchingAssignment(resolution, assignments);
        }

        LastError = null;
        LastResolution = resolution;
        MatchedAssignment = matched;
        LastAppliedFieldIds = prefill?.AppliedFieldIds ?? [];

        var statusParts = new List<string>(3) { $"NFC asset {resolution.AssetId}" };
        if (prefill is { AppliedAny: true })
        {
            statusParts.Add($"{prefill.AppliedFieldIds.Count} field(s) filled");
        }

        if (matched is not null)
        {
            statusParts.Add($"matched assignment {matched.AssignmentId}");
        }

        StatusMessage = string.Join(" · ", statusParts);
        return new NfcTagScanOutcome(true, false, resolution, prefill, matched, StatusMessage);
    }

    /// <summary>Clears the last NFC scan state.</summary>
    public void Clear()
    {
        LastError = null;
        StatusMessage = null;
        LastResolution = null;
        MatchedAssignment = null;
        LastAppliedFieldIds = [];
    }
}
