// Copyright (c) Honua Geo Inc.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Field.Core.Enterprise;
using Honua.Sdk.Field.Provenance;
using Honua.Sdk.Field.Records;

namespace Honua.Field.Core.Provenance;

/// <summary>
/// A media attachment SHA-256 digest bound inside a <see cref="SignedRecordProvenance"/> envelope.
/// </summary>
public sealed record ProvenanceMediaDigest
{
    /// <summary>Stable identifier of the media attachment.</summary>
    public required string AttachmentId { get; init; }

    /// <summary>Form field identifier that owns the attachment, when known.</summary>
    public string? FieldId { get; init; }

    /// <summary>Repeatable section identifier when the attachment belongs to a repeat row.</summary>
    public string? RepeatFieldId { get; init; }

    /// <summary>Stable repeat-row identifier when the attachment belongs to a repeat row.</summary>
    public string? RepeatRowId { get; init; }

    /// <summary>Lowercase 64-character hex SHA-256 digest of the media bytes, or empty if unhashed.</summary>
    public required string Sha256 { get; init; }
}

/// <summary>
/// Capture-time context supplied when signing a <see cref="FieldRecord"/> into a
/// <see cref="SignedRecordProvenance"/> envelope.
/// </summary>
public sealed record RecordProvenanceCaptureContext
{
    /// <summary>Identifier of the user capturing the record.</summary>
    public required string CapturingUserId { get; init; }

    /// <summary>Stable identifier of the capturing device.</summary>
    public required string DeviceId { get; init; }

    /// <summary>Optional form version identifier bound into the signed payload.</summary>
    public string? FormVersion { get; init; }

    /// <summary>
    /// Optional explicit UTC capture timestamp; falls back to <see cref="FieldRecord.CreatedAtUtc"/>.
    /// </summary>
    public DateTimeOffset? CapturedAtUtc { get; init; }

    /// <summary>
    /// Optional GPS fix override; falls back to <see cref="FieldRecord.Location"/> when omitted.
    /// </summary>
    public FieldGeoPoint? LocationOverride { get; init; }

    /// <summary>
    /// Optional raw media attachment bytes keyed by <see cref="FieldMediaAttachment.AttachmentId"/>.
    /// Used to compute or cross-check SHA-256 digests bound into the signed envelope.
    /// </summary>
    public IReadOnlyDictionary<string, byte[]>? MediaBytesByAttachmentId { get; init; }

    /// <summary>
    /// Preceding <see cref="AuditLog"/> / <see cref="AuditTrail"/> chain tip hash bound into the
    /// provenance envelope (empty string for a genesis audit entry).
    /// </summary>
    public string AuditChainTipHash { get; init; } = string.Empty;

    /// <summary>Optional <see cref="AuditEntry.Sequence"/> assigned when anchored to an audit log.</summary>
    public long? AuditSequence { get; init; }
}

/// <summary>
/// Signed capture provenance envelope binding a <see cref="FieldRecord"/>'s identity, form version,
/// actor, device, UTC timestamp, GPS coordinates, canonical field/repeat values, media attachment
/// SHA-256 digests, and preceding <see cref="AuditLog"/> chain tip hash using
/// <c>Honua.Sdk 7.0.0</c>'s <see cref="SignedProvenance"/>.
/// </summary>
public sealed record SignedRecordProvenance
{
    /// <summary>Current canonical schema version identifier for signed record provenance envelopes.</summary>
    public const string CurrentSchemaVersion = "HFRPV1";

    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    /// <summary>Envelope schema version identifier.</summary>
    public string SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>Captured record identifier.</summary>
    public required string RecordId { get; init; }

    /// <summary>Captured form identifier.</summary>
    public required string FormId { get; init; }

    /// <summary>Optional form version identifier captured at signing time.</summary>
    public string? FormVersion { get; init; }

    /// <summary>Preceding <see cref="AuditLog"/> chain tip hash bound at capture time.</summary>
    public required string AuditChainTipHash { get; init; }

    /// <summary>Optional <see cref="AuditEntry.Sequence"/> that anchored this provenance envelope.</summary>
    public long? AuditSequence { get; init; }

    /// <summary>Lowercase hex SHA-256 digest of the record's canonical field values and repeat rows.</summary>
    public required string FieldValuesSha256 { get; init; }

    /// <summary>Ordered media attachment SHA-256 digests bound into the signed payload.</summary>
    public required IReadOnlyList<ProvenanceMediaDigest> MediaDigests { get; init; }

    /// <summary>Underlying <c>Honua.Sdk 7.0.0</c> signed capture provenance manifest.</summary>
    public required SignedProvenance SignedManifest { get; init; }

    /// <summary>Base64-encoded signer public key corresponding to <see cref="SignedManifest"/>.</summary>
    public required string SignerPublicKeyBase64 { get; init; }

    /// <summary>Whether classical Ed25519 fallback was used under a fallback-permitting signing policy.</summary>
    public bool FallbackUsed { get; init; }

    /// <summary>Signature algorithm used to produce <see cref="SignedManifest"/>.</summary>
    [JsonIgnore]
    public ProvenanceSignatureAlgorithm Algorithm => SignedManifest.Algorithm;

    /// <summary>Canonical wire identifier for <see cref="Algorithm"/> (e.g. <c>ed25519+ml-dsa-65</c>).</summary>
    [JsonIgnore]
    public string AlgorithmWireId => SignedManifest.Algorithm.ToWireId();

    /// <summary>Whether this envelope carries a post-quantum signature algorithm.</summary>
    [JsonIgnore]
    public bool IsPostQuantum => SignedManifest.Algorithm.IsPostQuantum();

    /// <summary>Whether this envelope carries a hybrid classical + post-quantum signature.</summary>
    [JsonIgnore]
    public bool IsHybrid => SignedManifest.Algorithm.IsHybrid();

    /// <summary>UTC capture timestamp recorded in <see cref="SignedManifest"/>.</summary>
    [JsonIgnore]
    public DateTimeOffset CapturedAtUtc => SignedManifest.Manifest.CapturedAtUtc;

    /// <summary>Capturing user identifier recorded in <see cref="SignedManifest"/>.</summary>
    [JsonIgnore]
    public string CapturingUserId => SignedManifest.Manifest.CapturingUserId;

    /// <summary>Capturing device identifier recorded in <see cref="SignedManifest"/>.</summary>
    [JsonIgnore]
    public string DeviceId => SignedManifest.Manifest.DeviceId;

    /// <summary>Serializes this envelope to canonical JSON suitable for storage in <see cref="AuditEntry.ProvenanceManifestJson"/>.</summary>
    /// <returns>Serialized JSON string.</returns>
    public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

    /// <summary>Attempts to deserialize a <see cref="SignedRecordProvenance"/> envelope from JSON.</summary>
    /// <param name="json">Serialized JSON text.</param>
    /// <param name="envelope">Parsed envelope when successful.</param>
    /// <returns><see langword="true"/> when deserialization succeeded.</returns>
    public static bool TryFromJson(string? json, out SignedRecordProvenance? envelope)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            envelope = null;
            return false;
        }

        try
        {
            envelope = JsonSerializer.Deserialize<SignedRecordProvenance>(json, SerializerOptions);
            return envelope is not null;
        }
        catch (JsonException)
        {
            envelope = null;
            return false;
        }
    }

    /// <summary>Deserializes a <see cref="SignedRecordProvenance"/> envelope from JSON.</summary>
    /// <param name="json">Serialized JSON text.</param>
    /// <returns>The deserialized envelope.</returns>
    /// <exception cref="FormatException">Thrown when <paramref name="json"/> is invalid.</exception>
    public static SignedRecordProvenance FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return TryFromJson(json, out var envelope) && envelope is not null
            ? envelope
            : throw new FormatException("Invalid signed record provenance JSON.");
    }

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };
        options.Converters.Add(new ProvenanceSignatureAlgorithmJsonConverter());
        return options;
    }
}

/// <summary>Pairs a persisted <see cref="AuditEntry"/> with its anchored <see cref="SignedRecordProvenance"/>.</summary>
/// <param name="AuditEntry">The tamper-evident audit entry containing the provenance manifest.</param>
/// <param name="Provenance">The signed provenance envelope anchored to <paramref name="AuditEntry"/>.</param>
public sealed record AnchoredRecordProvenance(
    AuditEntry AuditEntry,
    SignedRecordProvenance Provenance);
