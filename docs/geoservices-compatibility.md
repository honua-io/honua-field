# GeoServices REST compatibility matrix

The phone app uses native Honua Server feature and attachment operations.
The GeoServices rows below describe compatibility APIs available to callers
of `Honua.Field.Core`.

> Legend: ✅ shipped & tested · 🟡 partial / core-done, device-binding or UI
> pending · 🔭 planned · — not applicable / not offered.
>
> The MAUI app has installed-device coverage for the map, camera, ink and
> Android background outbox. External receiver transport and remote push
> delivery have separate device gates. [Android verification](./verification/e2e/README.md) · [Receiver gate](https://github.com/honua-io/honua-field/issues/36)

## GeoServices REST feature services

Headless callers can use the core compatibility adapter for existing
GeoServices integrations. The phone uses native metadata and keeps captures
for projected or unknown layer CRS in the outbox. After a write with an
unknown outcome, the outbox holds the record for verification.
[Server configuration](./self-hosting.md)

| Capability | Honua Field | Evidence |
| --- | :---: | --- |
| FeatureServer `query` (read/pull, paged) | ✅ | [`GeoServicesFeatureSync.QueryAsync`](../src/Honua.Field.Core/Sync/GeoServicesFeatureSync.cs) — follows `resultOffset`/`resultRecordCount` + `exceededTransferLimit` |
| `applyEdits` — adds | ✅ | `SubmitAsync` |
| `applyEdits` — updates | ✅ | `UpdateAsync` |
| `applyEdits` — deletes | ✅ | `DeleteAsync` |
| `addAttachment` (upload) | ✅ | `AddAttachmentAsync` (multipart/form-data) |
| List and read one feature’s attachments | ✅ | Photo replay checks `/{objectId}/attachments` and reads a candidate attachment by ID to verify the captured bytes. |
| Layer-wide `queryAttachments` | 🔭 | Bulk attachment queries are planned. |
| Token auth (`generateToken`) | ✅ | [`ServerCredentialVerifier`](../src/Honua.Field.Presentation/Auth/ServerCredentialVerifier.cs) |
| Transient-failure retry with backoff | ✅ | [`FeatureSyncRetryPolicy`](../src/Honua.Field.Core/Sync/GeoServicesFeatureSync.cs) (exponential + jitter) |
| Reads and writes GeoServices REST feature services | ✅ | Protocol interoperability ([#37](https://github.com/honua-io/honua-field/issues/37)) |



## Forms

| Capability | Honua Field | Evidence |
| --- | :---: | --- |
| Dynamic field types (text, number, choice, date, …) | ✅ | [`FormSession`](../src/Honua.Field.Core/Field/Forms/FormSession.cs) |
| Live conditional visibility / relevance | ✅ | `FormSession` (cascading dependencies) |
| Calculated fields | ✅ | `FormSession` |
| Per-field validation + submit gating | ✅ | `FormSession` |
| Repeating groups (with min/max bounds) | ✅ | [`RepeatGroup`](../src/Honua.Field.Core/Field/Forms/RepeatGroup.cs) |
| Single/multi-select choice lists | ✅ | form model |
| Cascading selects | ✅ | [`ChoiceCascade`](../src/Honua.Field.Core/Field/Forms/Cascade/ChoiceCascade.cs) |
| Default-from-previous / favorites | ✅ | `FormSession` |
| Capture from a published XLSForm | ✅ | Import and publish the workbook on Honua Server, then download the version in Field. See the [migration guide](./migration-from-external-forms.md). |

## Capture

| Capability | Honua Field | Evidence |
| --- | :---: | --- |
| Point / line / polygon geometry capture | ✅ | The installed Geometry editor supports vertex edits and Undo. Phone and tablet checks compare offline snapped vertices and edges with the server geometry. [Android checks](https://github.com/honua-io/honua-field/pull/237) |
| RFC 7946 GeoJSON geometry output | ✅ | `GeometryCaptureSession` |
| GPS averaging for higher-accuracy vertices | ✅ | [`GpsAverager`](../src/Honua.Field.Core/Field/Geometry/GpsAverager.cs) |
| Live device GPS binding (real fixes) | ✅ | The MAUI geometry screen averages three fresh fixes with reported accuracy of 25 m or better. An installed Android emulator produced the expected GeoJSON point from an injected location. [Device check](./verification/e2e/README.md#published-xlsform-android-gate) |
| High-accuracy external GNSS / RTK | 🟡 | Core tests assemble NMEA fixes and check vertex accuracy. Transport, capture UI and a surveyed physical receiver test remain open. [Receiver gate](https://github.com/honua-io/honua-field/issues/36) |
| Photo / signature capture | ✅ | A physical Pixel 8 captured a camera JPEG and an ink signature offline. The server returned both files byte for byte. [Physical readback](./verification/e2e/background-outbox-android-physical.json) |
| Photo annotation/markup (non-destructive) | ✅ | [`PhotoAnnotationOverlay`](../src/Honua.Field.Core/Field/Annotation/PhotoAnnotationOverlay.cs) — original image never mutated |
| Barcode / QR decode | ✅ | see [`docs/verification/followups/`](./verification/followups/) (`08-barcode-decoded.png`) |

## Offline & sync

| Capability | Honua Field | Evidence |
| --- | :---: | --- |
| Offline-first capture (no signal) | ✅ | local store + `FormSession` run fully offline |
| Encrypted at-rest local store | ✅ (SQLCipher) | [`SqliteRecordStore`](../src/Honua.Field.Core/Storage/SqliteRecordStore.cs); 256-bit key in platform secure store |
| Drafts / Outbox / Sent / Conflicts boxes | ✅ | [`RecordBox`](../src/Honua.Field.Core/Records/RecordBox.cs) |
| Bidirectional sync (push + pull) | ✅ | `GeoServicesFeatureSync` (`SubmitAsync` + `QueryAsync`) |
| Field-level conflict **detection** | ✅ | [`RecordConflictDetector`](../src/Honua.Field.Core/Sync/RecordConflictDetector.cs) — per-field diffs |
| Field-level conflict **resolution** (merge) | ✅ | [`RecordConflict.Resolve`](../src/Honua.Field.Core/Sync/RecordConflict.cs) (per-field keep-local/keep-server) |
| Conflict-review **UI** | ✅ | The [review screen](../src/Honua.Field.App/Views/ConflictReviewPage.xaml.cs) persists the chosen local and server fields. [Installed conflict example](./verification/followups/README.md) |
| Post-sync editability (never lose an edit) | 🔭 | tracked in [#38](https://github.com/honua-io/honua-field/issues/38) |
| Selective / partial sync | 🟡 | Core supports layer, extent, attribute, age and ID filters. The device feature download still needs to apply the selected plan. [SelectiveSyncPlan](../src/Honua.Field.Core/Sync/SelectiveSyncPlan.cs) |
| Android background outbox | ✅ | WorkManager synchronized the inspection and original media after process death on a physical Pixel 8. [Device readback](./verification/e2e/background-outbox-android-physical.json) |
| Remote push delivery | 🟡 | Delivery to an installed Field app remains an open device gate. [Acceptance criteria](https://github.com/honua-io/honua-field/issues/35) |

## Attachments & media upload

| Capability | Honua Field | Evidence |
| --- | :---: | --- |
| Queue ordinary feature photos offline and resume upload | ✅ | The outbox preserves the original layer, local photo identity and upload state across restarts. After a lost acknowledgement, Field checks the remote attachment before marking the record sent. [Live and installed-device checks](./verification/e2e/README.md#ordinary-feature-photos-on-android) |
| Capture metadata (location, time, redaction flag) | ✅ | [`MediaCaptureField`](../src/Honua.Field.Core/Field/Capture/MediaCaptureField.cs) |
| Browse attachments across multiple features | 🔭 | Planned layer-wide `queryAttachments` support. |

## Export & reporting

| Capability | Honua Field | Evidence |
| --- | :---: | --- |
| CSV export | ✅ | [`RecordExporter.ToCsv`](../src/Honua.Field.Core/Export/RecordExporter.cs) |
| GeoJSON export (RFC 7946) | ✅ | `RecordExporter.ToGeoJson` |
| KML export (OGC 2.2) | ✅ | `RecordExporter.ToKml` |
| GeoPackage export (OGC) | ✅ | [`GeoPackageExporter`](../src/Honua.Field.Core/Export/GeoPackageExporter.cs) |
| Shapefile export | ✅ | [`ShapefileExporter`](../src/Honua.Field.Core/Export/ShapefileExporter.cs) |
| Per-record templated PDF/Word report | 🟡 | [`RecordReportRenderer`](../src/Honua.Field.Core/Reports/RecordReportRenderer.cs); finished templating tracked in [#39](https://github.com/honua-io/honua-field/issues/39) |
| Bulk export / reporting | 🟡 | bulk UX tracked in [#39](https://github.com/honua-io/honua-field/issues/39) |

## Authentication & enterprise

| Capability | Honua Field | Evidence |
| --- | :---: | --- |
| Server token sign-in (`generateToken`) | ✅ | `ServerCredentialVerifier` — password never stored |
| Bearer-token transport, session resume | ✅ | [`AuthHeaderHandler`](../src/Honua.Field.Core/Enterprise/AuthHeaderHandler.cs) + secure-store persistence |
| Proactive token refresh | 🟡 | lifecycle supports it ([`AuthSessionManager`](../src/Honua.Field.Core/Enterprise/AuthSessionManager.cs)) but current `generateToken` issues no refresh token |
| Role-based on-device authorization | ✅ | [`DeviceAuthorization`](../src/Honua.Field.Core/Enterprise/DeviceAuthorization.cs) + capability map |
| Tamper-evident audit trail | ✅ | [`SqliteAuditStore`](../src/Honua.Field.Core/Enterprise/SqliteAuditStore.cs) — encrypted, exportable |
| SSO (OIDC / SAML) | 🔭 | `AuthSession` carries the model; interactive flow planned ([#7](https://github.com/honua-io/honua-field/issues/7)) |
| Certificate pinning (SPKI) | ✅ | [`CertificatePinning`](../src/Honua.Field.Core/Sync/CertificatePinning.cs) — opt-in |

## Deployment posture

Field runs entirely on infrastructure the customer operates
([#37](https://github.com/honua-io/honua-field/issues/37)).

| Capability | Honua Field | Evidence |
| --- | :---: | --- |
| Open source | ✅ (Apache-2.0) | [LICENSE](../LICENSE) |
| Self-hostable / on-prem | ✅ | [self-hosting guide](./self-hosting.md) |
| Air-gapped capable | ✅ | offline capture; no license activation |
| All app features available to every signed-in user | ✅ | no in-app licence check |
| Authenticates against your own server | ✅ | uses your server's token endpoint |

## Migration & data portability

For import and export workflows, see the full
[migration guide](./migration-from-external-forms.md):

- Import the XLSForm workbook on Honua Server and download the published form in Field.
  Pull existing feature-layer records over GeoServices.
- **From CSV/GeoJSON:** re-express the app's fields onto the same form model; import
  records from CSV/GeoJSON exports.
- **Out of Field:** export to CSV, GeoJSON, KML, GeoPackage, or Shapefile — no
  lock-in.

## What is deliberately marked partial / planned (honesty ledger)

To avoid overstating:

- **External GNSS / RTK (🟡)** requires receiver transport, a capture screen and surveyed control-point evidence. [Receiver gate](https://github.com/honua-io/honua-field/issues/36)
- **Layer-wide attachment search (🔭)** remains planned. Recovery reads the attachments belonging to the queued feature.
- **Concurrent replica edits (🟡)** have an opt-in worker screen under **Sync → Edit a replica site**. Each signed-in worker opens the same site's object ID on the configured layer, saves a local name, then uploads the edit. Field persists the replica ID, acknowledged generation, retry identity and applied or held receipt in its encrypted database. A held receipt identifies the conflict for an authorized operator. Two independently installed clients, an operator resolution and a separate server readback are required for acceptance. [Acceptance criteria](https://github.com/honua-io/honua-field/issues/4)
- To exercise this screen before the SDK release, restore and build with `-p:FieldReplicaSdkVersion=<candidate-version>` and a NuGet source containing the matching `Honua.Sdk.Offline` and `Honua.Sdk.Abstractions` packages. The default Field build keeps its published dependency lock and enables the editor only when the replica upload SDK is selected. [SDK upload contract](https://github.com/honua-io/honua-sdk-dotnet/issues/664)
- **Post-sync editability (🔭):** targeted ([#38](https://github.com/honua-io/honua-field/issues/38)) precisely
  because it is a planned capability — not yet shipped.
- **Token refresh (🟡):** the lifecycle supports proactive refresh, but the
  current `generateToken` endpoint issues no refresh token, so renewal is
  re-sign-in on expiry today.
- **SSO / OIDC / SAML (🔭):** the session model exists; the interactive sign-in
  flow is planned ([#7](https://github.com/honua-io/honua-field/issues/7)).
- **Bulk + templated PDF/Word reporting (🟡):** exporters and a per-record
  renderer exist; the finished bulk/report UX is tracked in
  [#39](https://github.com/honua-io/honua-field/issues/39).
- **Remote push delivery (🟡)** requires an installed-device notification and tap-through check. [Device gate](https://github.com/honua-io/honua-field/issues/35)
