# Chain of custody & verifiable provenance

For legal, regulatory, insurance, and compliance submissions, the question is
*"can you prove this photo and record weren't faked, edited, or relocated?"*
Honua Field can answer it cryptographically using **Honua.Sdk 7.0.0**'s
classical and post-quantum provenance primitives (`Honua.Sdk.Field.Provenance`)
anchored directly into Field's tamper-evident audit log. This documents what the
shipped provenance pipeline proves, how to verify it, and its current limits.

## Signature algorithms & post-quantum policy

Capture manifests are signed directly via `Honua.Sdk.Field.Provenance`
(`ProvenanceSigner` / `ProvenanceVerifier`) with explicit wire algorithm labels:

| Algorithm | Wire ID | Security model |
| --- | --- | --- |
| `ProvenanceSignatureAlgorithm.CompositeEd25519MlDsa65` | `ed25519+ml-dsa-65` | **Hybrid post-quantum** (domain-separated Ed25519 + FIPS 204 ML-DSA-65; **both** signatures must verify) |
| `ProvenanceSignatureAlgorithm.MlDsa65` | `ml-dsa-65` | **Pure post-quantum** (FIPS 204 ML-DSA-65) |
| `ProvenanceSignatureAlgorithm.Ed25519` | `ed25519` | **Classical** Ed25519 compatibility |

`ProvenanceSigningPolicy` pairs algorithm selection with runtime capability
detection (`IProvenanceCapabilityProbe` / `SdkProvenanceCapabilityProbe`):

- `ProvenanceSigningPolicy.HybridPostQuantumRequired` (default) and
  `PureMlDsa65Required` **fail closed** with
  `ProvenanceAlgorithmUnavailableException` if the runtime lacks ML-DSA-65
  support or if a classical key is supplied.
- `ProvenanceSigningPolicy.HybridWithClassicalFallback` prefers
  `ed25519+ml-dsa-65` and falls back explicitly to `ed25519` only when ML-DSA-65
  is unavailable, marking `SignedRecordProvenance.FallbackUsed = true`. A
  verifier configured with `RequirePostQuantum = true` still rejects classical
  fallback envelopes with `AlgorithmNotAllowed`.

## What is signed

### 1. Media manifest (`Honua.Sdk.Field.Provenance.CaptureProvenance`)

At media capture, `CaptureProvenance` binds:

- a **SHA-256 hash of the content** (`ContentSha256`);
- the **capture time** (UTC);
- the **capturing user** and **device** identifier;
- the **GPS position** and horizontal accuracy, when available.

### 2. Full record provenance envelope (`Honua.Field.Core.Provenance.SignedRecordProvenance`)

`RecordProvenanceSigner.SignCapture` binds the complete captured `FieldRecord`
into a canonical `HFRPV1` payload hashed into `CaptureProvenance.ContentSha256`
and signed by `Honua.Sdk 7.0.0`'s `ProvenanceSigner`:

- **Record & form identity:** `RecordId`, `FormId`, and `FormVersion`;
- **Actor, device & time:** `CapturingUserId`, `DeviceId`, and `CapturedAtUtc`;
- **GPS coordinates & accuracy:** bound in both the canonical payload and `CaptureProvenance`;
- **Canonical field & repeat-row digest:** deterministic `FieldValuesSha256` over sorted `FieldRecord.Values` and `FieldRecord.Repeats`;
- **Media attachment SHA-256 digests:** sorted `MediaDigests` across record and repeat-row attachments (computed from raw bytes or cross-checked against `FieldMediaAttachment.Sha256`);
- **Audit chain anchor:** the preceding `AuditLog` / `AuditTrail` tip hash (`AuditChainTipHash`) and `AuditSequence`.

## Hash-chained audit log & provenance anchoring

On-device actions are recorded in an append-only, **hash-chained** audit log
(`Honua.Field.Core.Enterprise.AuditLog` in memory; `AuditTrail` +
`SqliteAuditStore` on disk):

- `AuditLog.AppendWithProvenance` and `AuditTrail.RecordAnchoredProvenanceAsync`
  atomically read the current audit head hash, sign a `SignedRecordProvenance`
  envelope binding `AuditChainTipHash = previousHash`, and store the serialized
  manifest JSON in `AuditEntry.ProvenanceManifestJson` (`collect_audit.provenance_manifest_json`
  in SQLite).
- When `ProvenanceManifestJson` is present, `AuditTrail.ComputeHash` domain-separates
  the entry with an `HFA2 <sha256(provenanceManifestJson)> ` prefix ahead of the
  canonical event fields so provenance JSON cannot be stripped or moved into
  `details` without breaking `AuditEntry.Hash`. Legacy rows where
  `ProvenanceManifestJson` is `null` keep the exact historical hash input, and
  `SqliteAuditStore` upgrades existing databases in-place via an idempotent
  `ALTER TABLE ... ADD COLUMN provenance_manifest_json TEXT NULL`.
- `AuditTrail.ExportJsonlAsync` includes the `"provenance"` field on anchored
  entries for off-device SIEM/auditor verification while leaving non-provenance
  rows unchanged.

## Deterministic verification flow

`Honua.Field.Core.Provenance.RecordProvenanceVerifier` validates a record and
its audit history in four ordered stages:

1. **Audit-log hash-chain continuity** (`VerifyWithAuditLog` / `VerifyWithAuditTrailAsync`):
   walks sequence `0..N-1` and recomputes every entry hash (including stored
   `ProvenanceManifestJson`). Any modified, deleted, or reordered entry returns
   `AuditChainBroken` with `AuditChainBreakIndex`.
2. **Audit-anchor continuity:** confirms the anchored manifest's
   `AuditChainTipHash` matches `entry.PreviousHash`, its `AuditSequence` matches
   `entry.Sequence`, and its `RecordId` matches the audit event. Mismatches
   return `AuditAnchorMismatch`.
3. **Cryptographic signature, algorithm policy & signer trust:** delegates to
   `Honua.Sdk 7.0.0`'s `ProvenanceVerifier.VerifySignature` (requiring both
   Ed25519 and ML-DSA-65 components in `ed25519+ml-dsa-65` mode), enforces
   `AllowedAlgorithms` / `RequirePostQuantum`, and checks `TrustedSignerKeys`
   when trust anchoring is configured.
4. **Payload, GPS, timestamp & media-digest binding:** recomputes the canonical
   `HFRPV1` payload from the live `FieldRecord` (and any supplied raw media
   bytes) and verifies it via `ProvenanceVerifier.Verify`. Any post-capture
   mutation fails with a specific status:

| `RecordProvenanceStatus` | Meaning |
| --- | --- |
| `Valid` | Audit chain, signature(s), policy, signer trust, and all bindings are intact. |
| `Unsigned` | No provenance envelope was attached or anchored for the record. |
| `AuditChainBroken` | Hash-chain continuity across `AuditLog` / `AuditTrail` failed. |
| `AuditAnchorMismatch` | Anchored manifest is missing or disagrees with the audit entry's tip/sequence. |
| `AlgorithmNotAllowed` | Signature algorithm violates `AllowedAlgorithms` or `RequirePostQuantum`. |
| `UntrustedSigner` | Signer public key is not in `TrustedSignerKeys`. |
| `SignatureInvalid` | Manifest metadata or signature bytes (Ed25519 or ML-DSA-65 component) failed verification. |
| `PayloadMismatch` | Record field values, repeat rows, record/form ID, or form version changed after signing. |
| `LocationMismatch` | Record GPS latitude, longitude, or accuracy changed after signing. |
| `MediaDigestMismatch` | Media attachment SHA-256 digests or raw attachment bytes changed after signing. |
| `Malformed` | Envelope JSON, manifest, public key, or Base64 signature is structurally invalid. |

In `Honua.Field.Presentation`, `RecordProvenanceViewModel` projects verification
results into UI-ready badges and labels — e.g. `Verified (Ed25519 + ML-DSA-65)`,
`Verified (ML-DSA-65)`, `Algorithm disallowed (Ed25519)`, `Untrusted signer (...)`,
`Tampered — GPS coordinates modified`, or `Unsigned`.

## Verifying multi-step media chains

For multi-step asset histories (capture → edit/redaction → sync),
`Honua.Sdk.Field.Provenance.ProvenanceChainVerifier` walks the hash-linked
`ProvenanceChain` and checks every step's signature, sequence, prior-hash link,
and optional content bytes.

> **The chain must be anchored to a trusted signer key.** Parameterless
> `VerifyChain(chain)` / `Verify(chain, bytes)` overloads prove internal
> consistency only. For an identity-bound verdict, pass `ProvenanceTrustOptions`
> (`TrustedSignerKeys`, `ProvenanceTrustPolicy.EveryStep`, and optionally
> `RequirePostQuantum = true` / `AllowedAlgorithms`).

## Current limits (tracked in #41)

Documented for honesty — these remain open under `#41`:

- **C2PA content-credential embedding.** Provenance here is a signed
  `SignedRecordProvenance` / `CaptureProvenance` manifest anchored in the audit
  log, not yet a C2PA JUMBF manifest embedded inside JPEG/PNG image files.
- **Hardware-key binding.** The managed signing/verification pipeline
  (Ed25519, ML-DSA-65, and composite hybrid) is implemented and unit-tested;
  binding private keys to platform Keystore / Secure Enclave hardware remains
  the device-side step.
- **Provenance-preserving redaction** (blurring faces without invalidating a
  C2PA credential) builds on C2PA embedding and is pending the above.
