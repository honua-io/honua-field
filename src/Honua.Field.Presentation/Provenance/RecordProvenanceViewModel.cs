// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Windows.Input;
using Honua.Field.Core.Enterprise;
using Honua.Field.Core.Provenance;
using Honua.Field.Presentation.Mvvm;
using Honua.Sdk.Field.Provenance;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Presentation.Provenance;

/// <summary>High-level UI badge category for capture provenance verification.</summary>
public enum ProvenanceVerificationBadge
{
    /// <summary>No signed capture provenance was attached or found.</summary>
    Unsigned,

    /// <summary>Signature, trust policy, audit-chain anchor, and payload/GPS/media bindings verified.</summary>
    Verified,

    /// <summary>Signature checked out cryptographically, but the signer key is not in the trusted allowlist.</summary>
    Untrusted,

    /// <summary>Signature checked out cryptographically, but its algorithm does not meet policy (e.g. PQC required).</summary>
    PolicyViolation,

    /// <summary>Signature, audit chain, payload, GPS coordinates, or media digests failed verification.</summary>
    Tampered,
}

/// <summary>
/// Platform-neutral view-model surfacing capture provenance verification status, algorithm summary
/// (e.g. <c>Verified (Ed25519 + ML-DSA-65)</c>, <c>Tampered</c>, <c>Unsigned</c>), and audit-anchor
/// diagnostics for field inspection screens (BACKLOG #41).
/// </summary>
public sealed class RecordProvenanceViewModel : ObservableObject
{
    private RecordProvenanceStatus _status = RecordProvenanceStatus.Unsigned;
    private ProvenanceSignatureAlgorithm? _algorithm;
    private string? _capturingUserId;
    private string? _deviceId;
    private DateTimeOffset? _capturedAtUtc;
    private long? _auditSequence;
    private string _detailSummary = "No signed capture provenance verified yet.";
    private bool _isBusy;

    private Func<CancellationToken, Task<RecordProvenanceVerificationResult>>? _verifyCallback;

    /// <summary>Creates an empty provenance status view-model in the <see cref="RecordProvenanceStatus.Unsigned"/> state.</summary>
    public RecordProvenanceViewModel()
    {
        VerifyCommand = new RelayCommand(
            () => _ = RunVerifyCommandAsync(),
            () => !IsBusy && _verifyCallback is not null);
    }

    /// <summary>Creates a provenance view-model bound to a <see cref="FieldRecord"/> and <see cref="AuditTrail"/>.</summary>
    /// <param name="record">Record to verify.</param>
    /// <param name="auditTrail">Durable audit trail holding anchored provenance manifests.</param>
    /// <param name="options">Optional verification options (trust allowlist, PQC policy, raw media bytes).</param>
    /// <param name="expectedEnvelope">Optional expected envelope to cross-check against the audit trail.</param>
    public RecordProvenanceViewModel(
        FieldRecord record,
        AuditTrail auditTrail,
        RecordProvenanceVerificationOptions? options = null,
        SignedRecordProvenance? expectedEnvelope = null)
        : this()
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(auditTrail);
        _verifyCallback = ct => RecordProvenanceVerifier.VerifyWithAuditTrailAsync(
            record,
            auditTrail,
            options,
            expectedEnvelope,
            ct);
    }

    /// <summary>Current deterministic verification status.</summary>
    public RecordProvenanceStatus Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    /// <summary>Coarse UI badge state derived from <see cref="Status"/>.</summary>
    public ProvenanceVerificationBadge Badge => MapBadge(Status);

    /// <summary>Whether the record's capture provenance verified cleanly.</summary>
    public bool IsVerified => Status == RecordProvenanceStatus.Valid;

    /// <summary>Whether verification detected tampering, corruption, or a broken audit chain.</summary>
    public bool IsTampered => Badge == ProvenanceVerificationBadge.Tampered;

    /// <summary>Whether the record has no signed capture provenance.</summary>
    public bool IsUnsigned => Status == RecordProvenanceStatus.Unsigned;

    /// <summary>Signature algorithm recorded in the verified envelope, when available.</summary>
    public ProvenanceSignatureAlgorithm? Algorithm
    {
        get => _algorithm;
        private set => SetProperty(ref _algorithm, value);
    }

    /// <summary>Whether the verified/inspected envelope uses a post-quantum algorithm.</summary>
    public bool IsPostQuantum => Algorithm?.IsPostQuantum() == true;

    /// <summary>Whether the verified/inspected envelope uses a hybrid classical + post-quantum algorithm.</summary>
    public bool IsHybridPostQuantum => Algorithm?.IsHybrid() == true;

    /// <summary>Human-readable algorithm name (e.g. <c>Ed25519 + ML-DSA-65</c>, <c>ML-DSA-65</c>, <c>Ed25519</c>, <c>None</c>).</summary>
    public string AlgorithmDisplayName => ProvenanceAlgorithmLabels.ToDisplayName(Algorithm);

    /// <summary>
    /// Primary badge label for UI binding (e.g. <c>Verified (Ed25519 + ML-DSA-65)</c>,
    /// <c>Tampered — GPS coordinates modified</c>, or <c>Unsigned</c>).
    /// </summary>
    public string StatusLabel => FormatStatusLabel(Status, Algorithm);

    /// <summary>Secondary diagnostic summary describing signer, capture time, audit sequence, or failure cause.</summary>
    public string DetailSummary
    {
        get => _detailSummary;
        private set => SetProperty(ref _detailSummary, value);
    }

    /// <summary>Capturing user ID from the provenance manifest, when available.</summary>
    public string? CapturingUserId
    {
        get => _capturingUserId;
        private set => SetProperty(ref _capturingUserId, value);
    }

    /// <summary>Capturing device ID from the provenance manifest, when available.</summary>
    public string? DeviceId
    {
        get => _deviceId;
        private set => SetProperty(ref _deviceId, value);
    }

    /// <summary>UTC capture timestamp from the provenance manifest, when available.</summary>
    public DateTimeOffset? CapturedAtUtc
    {
        get => _capturedAtUtc;
        private set => SetProperty(ref _capturedAtUtc, value);
    }

    /// <summary>Audit entry sequence anchoring this provenance manifest, when verified against an audit log.</summary>
    public long? AuditSequence
    {
        get => _auditSequence;
        private set => SetProperty(ref _auditSequence, value);
    }

    /// <summary>Whether an asynchronous verification pass is currently running.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                (VerifyCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Command that runs the configured async provenance verification.</summary>
    public ICommand VerifyCommand { get; }

    /// <summary>Applies a <see cref="RecordProvenanceVerificationResult"/> to all observable properties.</summary>
    /// <param name="result">Verification result to project.</param>
    public void Apply(RecordProvenanceVerificationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        Status = result.Status;
        Algorithm = result.Algorithm;
        CapturingUserId = result.CapturingUserId;
        DeviceId = result.DeviceId;
        CapturedAtUtc = result.CapturedAtUtc;
        AuditSequence = result.AuditSequence;
        DetailSummary = FormatDetailSummary(result);

        OnPropertyChanged(nameof(Badge));
        OnPropertyChanged(nameof(IsVerified));
        OnPropertyChanged(nameof(IsTampered));
        OnPropertyChanged(nameof(IsUnsigned));
        OnPropertyChanged(nameof(IsPostQuantum));
        OnPropertyChanged(nameof(IsHybridPostQuantum));
        OnPropertyChanged(nameof(AlgorithmDisplayName));
        OnPropertyChanged(nameof(StatusLabel));
    }

    /// <summary>Verifies a standalone provenance envelope against <paramref name="record"/> and updates this view-model.</summary>
    public RecordProvenanceVerificationResult VerifyEnvelope(
        FieldRecord record,
        SignedRecordProvenance? envelope,
        RecordProvenanceVerificationOptions? options = null)
    {
        var result = RecordProvenanceVerifier.VerifyEnvelope(record, envelope, options);
        Apply(result);
        return result;
    }

    /// <summary>Verifies <paramref name="record"/> against an in-memory <see cref="AuditLog"/> and updates this view-model.</summary>
    public RecordProvenanceVerificationResult VerifyAgainstAuditLog(
        FieldRecord record,
        AuditLog auditLog,
        RecordProvenanceVerificationOptions? options = null,
        SignedRecordProvenance? expectedEnvelope = null)
    {
        var result = RecordProvenanceVerifier.VerifyWithAuditLog(record, auditLog, options, expectedEnvelope);
        Apply(result);
        return result;
    }

    /// <summary>Verifies <paramref name="record"/> against a durable <see cref="AuditTrail"/> and updates this view-model.</summary>
    public async Task<RecordProvenanceVerificationResult> VerifyAgainstAuditTrailAsync(
        FieldRecord record,
        AuditTrail auditTrail,
        RecordProvenanceVerificationOptions? options = null,
        SignedRecordProvenance? expectedEnvelope = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(auditTrail);

        IsBusy = true;
        try
        {
            var result = await RecordProvenanceVerifier.VerifyWithAuditTrailAsync(
                record,
                auditTrail,
                options,
                expectedEnvelope,
                ct).ConfigureAwait(false);
            Apply(result);
            return result;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Runs the bound async verification callback, if configured via constructor.</summary>
    public async Task<RecordProvenanceVerificationResult?> VerifyAsync(CancellationToken ct = default)
    {
        if (_verifyCallback is null || IsBusy)
        {
            return null;
        }

        IsBusy = true;
        try
        {
            var result = await _verifyCallback(ct).ConfigureAwait(false);
            Apply(result);
            return result;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Formats a concise UI status label for any verification outcome and algorithm.</summary>
    public static string FormatStatusLabel(
        RecordProvenanceStatus status,
        ProvenanceSignatureAlgorithm? algorithm = null)
    {
        var algorithmName = ProvenanceAlgorithmLabels.ToDisplayName(algorithm);
        return status switch
        {
            RecordProvenanceStatus.Valid => $"Verified ({algorithmName})",
            RecordProvenanceStatus.Unsigned => "Unsigned",
            RecordProvenanceStatus.UntrustedSigner => $"Untrusted signer ({algorithmName})",
            RecordProvenanceStatus.AlgorithmNotAllowed => $"Algorithm disallowed ({algorithmName})",
            RecordProvenanceStatus.SignatureInvalid => "Tampered — signature invalid",
            RecordProvenanceStatus.PayloadMismatch => "Tampered — record values modified",
            RecordProvenanceStatus.LocationMismatch => "Tampered — GPS coordinates modified",
            RecordProvenanceStatus.MediaDigestMismatch => "Tampered — media attachment modified",
            RecordProvenanceStatus.AuditChainBroken => "Tampered — audit log chain broken",
            RecordProvenanceStatus.AuditAnchorMismatch => "Tampered — audit anchor mismatch",
            RecordProvenanceStatus.Malformed => "Tampered — malformed provenance",
            _ => "Tampered",
        };
    }

    /// <summary>Maps a detailed <see cref="RecordProvenanceStatus"/> into a coarse UI badge category.</summary>
    public static ProvenanceVerificationBadge MapBadge(RecordProvenanceStatus status) => status switch
    {
        RecordProvenanceStatus.Valid => ProvenanceVerificationBadge.Verified,
        RecordProvenanceStatus.Unsigned => ProvenanceVerificationBadge.Unsigned,
        RecordProvenanceStatus.UntrustedSigner => ProvenanceVerificationBadge.Untrusted,
        RecordProvenanceStatus.AlgorithmNotAllowed => ProvenanceVerificationBadge.PolicyViolation,
        _ => ProvenanceVerificationBadge.Tampered,
    };

    private static string FormatDetailSummary(RecordProvenanceVerificationResult result)
    {
        if (!result.IsValid)
        {
            return result.Reason;
        }

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.CapturingUserId))
        {
            parts.Add($"by {result.CapturingUserId}");
        }

        if (!string.IsNullOrWhiteSpace(result.DeviceId))
        {
            parts.Add($"on {result.DeviceId}");
        }

        if (result.CapturedAtUtc is { } capturedAt)
        {
            parts.Add($"at {capturedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC");
        }

        if (result.AuditSequence is { } seq)
        {
            parts.Add($"audit #{seq.ToString(CultureInfo.InvariantCulture)}");
        }

        return parts.Count > 0
            ? $"Signed {string.Join(" · ", parts)}"
            : result.Reason;
    }

    private async Task RunVerifyCommandAsync()
    {
        try
        {
            await VerifyAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Apply(new RecordProvenanceVerificationResult
            {
                Status = RecordProvenanceStatus.Malformed,
                Reason = $"Verification failed: {ex.Message}",
            });
        }
    }
}
