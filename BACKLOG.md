# Honua Field — feature backlog

Capability gaps in the Honua mobile stack. Each item is tagged with:

- **Status** — ❌ absent · ⚠️ partial (primitive/metadata exists, no shipped UX) · 🧩 framework only · 🧱 platform-neutral Core model implemented & unit-tested, device UX still pending · ✅ (suffix) verified working on a device/emulator
- **Owner** — where it's built:
  - `field` = Honua Field (this repository, Apache)
  - `mobile` = honua-mobile primitives (Apache, consumed)
  - `sdk` = honua-sdk-dotnet (Apache, consumed)

Use the [offline adoption journey](docs/mobile-offline-adoption.md) for the
release criteria and the [device verification guide](docs/verification/e2e/README.md)
for the platform, form and server versions exercised by each installed test.

## Delivery priorities

| Priority | Next acceptance check | Tracker |
| --- | --- | --- |
| P1 · Shell decision | Keep production screens in native MAUI. The Android WebView spike missed the three-second cold-start target in five runs; unused module pruning and published form API alignment (`#169`) is complete. Track remaining map, camera and accessibility measurements in the spike. | [Shell spike](https://github.com/honua-io/honua-field/issues/168) · [Decision (closed)](https://github.com/honua-io/honua-field/issues/169) |
| Platform dependency pin | Shipped stable `Honua.Sdk 7.0.0`, `Honua.Mobile 0.1.0`, and `Geospatial.Grpc 1.7.0` from nuget.org (`#31`, PR `#306`), unlocking post-quantum ML-DSA-65 / hybrid capture provenance and retiring local actor-session shims. | [SDK graduation (closed)](https://github.com/honua-io/honua-field/issues/31) · [PR #306](https://github.com/honua-io/honua-field/pull/306) |
| Release gate · founder device | Fresh-install Field on the founder’s iPhone. Save a disposable draft offline, close Field, reopen it offline and confirm the draft. Record the model, iOS version, build and result. | [iPhone preview](https://github.com/honua-io/honua-field/issues/173) |
| Device qualification | Receive a push from the approved Firebase sender on an enrolled device. Record a physical satellite fix for the location check. Photo, markup, audio and video already have physical iPhone evidence. | [Device checks](https://github.com/honua-io/honua-field/issues/35) · [Media evidence](https://github.com/honua-io/honua-field/issues/126#issuecomment-7236873292) |
| Partner validation | Walk through the Today, inspection and work-request flows with 3–5 partner staff before implementing the native screens. | [Today workflow](https://github.com/honua-io/honua-field/issues/165) · [Partner research](https://github.com/honua-io/honua-console/issues/671) |

The installed Android geopoint test covers snapping, free placement, draft reopening and server readback on phone and tablet. Selective-download acceptance covers both sync entry points and reads the saved features after restart. [Geopoint implementation](https://github.com/honua-io/honua-field/pull/260) · [Phone and tablet gate](https://github.com/honua-io/honua-field/actions/runs/46748043251/job/143003167711) · [Selective-download implementation and device gate](https://github.com/honua-io/honua-field/pull/262)

The Pixel 8 capture-map comparison covers editing after an offline restart. The installed Android emulator also exercised the packages published to NuGet.org. For Core cleanup, use the 69-file inventory to check production callers and compatibility before removing an API. [Pixel 8 comparison](https://github.com/honua-io/honua-field/pull/253#issuecomment-7323617532) · [Published package comparison](https://github.com/honua-io/honua-field/pull/261) · [Core disposition](docs/field-core-disposition.md)

## Implemented so far — `Honua.Field.Core` (platform-neutral, unit-tested)

The product "brain" the device UX binds to is landing first, since it is fully
testable without a device and unblocks every widget and screen above it:

- **`Field/Forms/FormSession`** — the stateful form runtime: live cascading
  visibility, live calculated fields, live per-field validation, submit
  readiness + SDK workflow transition, per-field media capture,
  default-from-previous seeding, and **repeatable sections** (`RepeatGroup` /
  `RepeatInstance` rows with per-row validation and record round-trip). Backs
  **C1–C6, F3, F5** plus repeats, and is the host every capture widget binds to.
- **`Records/`** — `RecordSyncState` (transport state, orthogonal to the SDK
  review workflow), `RecordBox` Drafts/Outbox/Sent classification,
  `FieldRecordEntry` upload lifecycle, and `SyncSummary`. Backs **S3, S4**.
- **`Export/RecordExporter`** — CSV + GeoJSON bulk export. Backs **R2**.
- **`Sync/RecordConflictDetector` + `RecordConflict`** — field-level diff and
  merge for the manual conflict-review screen. Backs **S1**.
- **`Sync/SelectiveSyncPlan` and `ScopedLayerDownload`** — per-layer download settings,
  WGS84 area filtering and an offline feature cache scoped to the worker and deployment. Backs **S2**.
- **`Assignments/FieldAssignment` + `AssignmentInbox` + `AssignmentService`** —
  dispatch → capture → submit task loop, the worker inbox, and the operator-scoped
  dispatch service (auth-session identity, assignee-only + role guards, SQLite
  persistence via `SqliteAssignmentStore`, and the `IAssignmentSyncClient` pull/push
  seam). Backs **E5** / epic #40. Live server binding deferred.
- **`Field/RecordLinkField`** — manages a parent record's related/child record
  links. Backs **F4**.
- **`Field/Forms/FormLocalizer` + `FormTranslations`** — produces a localized
  copy of a form (labels/help/choices) for a target language, with fallback to
  authored text. Backs **F2**.
- **Published XLSForm capture (F1).** The .NET SDK converts workbooks. Honua
  Server publishes form versions and Field downloads them for offline capture.
- **`Field/Capture/*`** — `ICaptureHost`, `MediaCaptureField` (policy-enforcing
  photo/video/audio/signature/sketch), `BarcodeCaptureField`, and the
  `CaptureWidget` kind map. Backs **C1–C6**.
- **`Field/Geometry/*`** — `GeometryCaptureSession` (point/line/polygon, undo,
  vertex edit, GeoJSON), `GpsAverager` (G3), and `GeoSnapping` (snap-to-feature).
  Backs **G1–G3, G7**.
- **`Field/Annotation/*`** — `PhotoAnnotationOverlay` markup stored as evidence
  metadata without altering the image. Backs **C7**.
- **`Ai/*`** — voice/photo-to-fields + redaction provider contracts and the
  confidence-gated `AiCaptureService`. Backs **A1–A3**.
- **`Reports/RecordReportRenderer`** — templated per-record Markdown reports.
  Backs **R1**.
- **`Sync/RecordConflictDetector` + `RecordConflict`**, **`Sync/SelectiveSyncPlan`**,
  **`Sync/ResumableUpload`** — manual conflict review, selective sync, and
  a standalone chunk-tracking model. Back **S1** and **S2**. The installed
  **C9** path uses Field's ordinary photo outbox and the public SDK upload API.
- **`Enterprise/*`** — `DevicePrincipal` RBAC, tamper-evident `AuditLog` / `AuditTrail` / `SqliteAuditStore` (now with backwards-compatible signed provenance manifest anchoring), `AuthSession` (SSO), `ManagedAppConfig` (MDM). Back **E1–E4**.
- **`Provenance/*`** — `RecordProvenanceSigner`, `RecordProvenanceVerifier`, `SignedRecordProvenance`, and fail-closed `ProvenanceSigningPolicy` consuming `Honua.Sdk 7.0.0`'s hybrid `Ed25519 + ML-DSA-65` (`ed25519+ml-dsa-65`), pure `ML-DSA-65`, and `Ed25519` primitives; binds record/form identity, actor/device, UTC timestamp, GPS, canonical field/repeat values, media SHA-256 digests, and `AuditLog` chain tip hash (`#41`, see [docs/chain-of-custody.md](docs/chain-of-custody.md)).
- **`Notifications/*`** — push payloads + deterministic `PushNotificationRouter`.
  Backs **E6**.

### Presentation layer — `Honua.Field.Presentation` (the screen logic, unit-tested)

The MVVM view-models the MAUI app binds to, built without any MAUI dependency so
the screen behaviour is testable headlessly:

- **`Forms/FormPageViewModel` + `FieldViewModel` + `RepeatGroupViewModel`** — the
  dynamic form-capture screen: live visibility/calculation/validation as fields
  change, repeat add/remove, save-draft/submit.
- **`Sync/SyncCenterViewModel`** — Drafts/Outbox/Sent + upload lifecycle.
- **`Sync/ConflictReviewViewModel`** — per-field local/server resolution.
- **`Assignments/InboxViewModel`** — assignment lifecycle.
- **`Geometry/MapCaptureViewModel`** — point/line/polygon capture.
- **`Provenance/RecordProvenanceViewModel`** — deterministic capture provenance verification badges and algorithm status (`Verified (Ed25519 + ML-DSA-65)`, `Tampered`, `Unsigned`) over envelopes, `AuditLog`, and `AuditTrail` (`#41`).

The MAUI app (`Honua.Field.App/Views/FormPage.xaml` + `FieldWidgetTemplateSelector`)
binds to these. The XAML is a thin surface; the logic is the view-models above.

These items are marked 🧱 below: runtime + screen logic done and tested.

### Published XLSForm repeats

Field stores repeat rows in the shared SDK's `FieldRecord.Repeats` and restores
them by section ID when a worker reopens an inspection. The published-form
gate captures two repeat rows offline and checks them on Honua Server after
sync. [Repeat storage](src/Honua.Field.Core/Field/Forms/RepeatGroup.cs) ·
[Installed XLSForm checks](docs/verification/e2e/README.md#published-xlsform-android-gate)

### Historical Android baseline for the Collect-to-Field upgrade

The Android toolchain was bootstrapped into `$HOME` (Temurin JDK 17 + Android
SDK: cmdline-tools, platform android-36, build-tools 36.0.0, platform-tools,
emulator, and an API-35 x86_64 system image). The MAUI app **builds in Debug and
Release (0/0)** and packages to a signed APK — `io.honua.collect` ("Honua
Collect"), minSdk 21 / targetSdk 36 — that `apksigner` verifies under the
v1/v2/v3 schemes.

It was then **installed and run end-to-end on a KVM-accelerated Android-35
emulator**, with screenshots captured in [`docs/verification/`](docs/verification/).
Verified on-device: the home screen, the **dynamic form** rendering from a
`FormDefinition`, **live required-field validation**, **conditional visibility**
(the Notes field appears when Serviceable → No), **repeatable sections** (Add
creates a Deficiency row with its own validated fields), the live error summary,
and Submit gated on validity. See `docs/verification/README.md` for the exact
build/run commands.

Since that emulator baseline, a physical Pixel 8 has captured a camera photo,
ink signature and Android location offline, then synchronized the feature and
both original files in the background. Physical iPhone tests also cover video,
audio and annotated photos. Satellite fix provenance and external GNSS
qualification remain open. [Android readback](docs/verification/e2e/background-outbox-android-physical.json) · [iPhone capture](https://github.com/honua-io/honua-field/issues/126#issuecomment-7236873292)

> Note: enabling the emulator required granting `/dev/kvm` access (done via the
> Docker daemon since the user isn't in the `kvm` group); this is a host
> permission change that reverts on reboot.

## 1. Data capture UX

| # | Item | Status | Owner |
|---|---|---|---|
| C1 | Camera/photo capture widget (capture, retake, gallery pick) | 🧱✅ | field |
| C2 | Audio recording widget | 🧱✅ | field |
| C3 | Video capture widget | 🧱✅ | field |
| C4 | Signature capture pad | 🧱✅ | field |
| C5 | Sketch / freehand drawing widget | 🧱✅ | field |
| C6 | Barcode / QR scanner (decode from image) | 🧱✅ | field |
| C7 | Photo annotation / markup | 🧱✅ | field |
| C8 | Image auto-resize/compression before upload | ✅ | field |
| C9 | Chunked/resumable large-media upload via the public `Honua.Sdk.Grpc` API ([installed Android recovery](docs/verification/e2e/README.md#ordinary-feature-photos-on-android)) | 🧱✅ | field (outbox and recovery), sdk (gRPC API) |

## 2. Geometry / GIS capture

| # | Item | Status | Owner |
|---|---|---|---|
| G1 | Point capture from map tap | 🧱✅ | field |
| G2 | Line/polygon drawing UI (vertex edit and undo, [Android phone and tablet](docs/verification/e2e/README.md#published-xlsform-android-gate)) | 🧱✅ | field |
| G3 | GPS streaming/averaging for vertices | ✅ Device GPS point verified on an Android emulator with injected fixes. Physical receiver accuracy remains open. [Test procedure](docs/verification/e2e/README.md#published-xlsform-android-gate) | field + mobile |
| G4 | Embedded 2D map rendering surface (OSM tiles, no API key) | 🧱✅ | field |
| G5 | External high-accuracy GNSS receivers (Bluetooth) | 🧱 Core assembles NMEA GGA, GST and RMC fixes. Bluetooth transport, capture UI and a surveyed control-point test remain open. [Receiver gate](https://github.com/honua-io/honua-field/issues/36) | mobile (transport), field (capture) |
| G6 | On-device AR scene anchoring (physical device) | 🧩 | field |
| G7 | Snap-to-feature / topology assist | The offline Geometry editor snaps to saved inspection points and downloaded vertices and edges. A self-crossing polygon stays editable and must be corrected before export. [Phone and tablet checks](docs/verification/e2e/README.md#published-xlsform-android-gate) · [Remaining capture entry points](https://github.com/honua-io/honua-field/issues/223) | field (capture UI and cache), sdk (shared geometry stack) |

## 3. Forms & authoring

| # | Item | Status | Owner |
|---|---|---|---|
| F1 | Form/survey builder (drag-drop or XLSForm import) | Console imports and exports XLSForm. Field verifies published workbook capture on Android. Drag-and-drop authoring and the full Studio-to-device check remain open. [Authoring acceptance](https://github.com/honua-io/honua-field/issues/124) | console (editor), sdk/server (workbook and publication), field (capture) |
| F2 | Multi-language / localized forms | 🧱 | sdk |
| F3 | Cascading/dependent selects beyond current visibility rules | 🧱 | sdk |
| F4 | Related tables / record links UX | 🧱 | field |
| F5 | Default-from-previous / "favorites" answer reuse | 🧱 | field |
| F6 | Offline Data Events automation engine (rules → set/compute/tag/notify/follow-up/HTTP/AI actions; #44) | 🧱 | field |

## 4. Sync & offline (advanced)

| # | Item | Status | Owner |
|---|---|---|---|
| S1 | Manual conflict-review UI | 🧱✅ Workers can compare fields and save their chosen values. The opt-in replica editor persists worker uploads and identifies held edits for an operator. The public SDK pin and two-installed-client receipt are tracked on Field #4. [Review screen](docs/verification/followups/README.md) · [Replica gate](https://github.com/honua-io/honua-field/issues/4) | field |
| S2 | Selective feature sync | ✅ In Sync Center, workers choose a layer and optional area. Both pull actions use that choice and save matching records for offline viewing. [Installed Android gate](scripts/e2e/check-download-scope.py) · [Acceptance](https://github.com/honua-io/honua-field/issues/258) | field |
| S3 | Per-record sync status | 🧱✅ Records and Sync show queued, sent and rejected items. [Installed Android checks](docs/verification/e2e/README.md) | field |
| S4 | Drafts / Outbox / Sent | 🧱✅ Workers can reopen drafts, recover queued inspections and inspect sent records. [Installed Android checks](docs/verification/e2e/README.md) | field |

## 5. Reporting & exports

| # | Item | Status | Owner |
|---|---|---|---|
| R1 | Per-record feature reports (templated Markdown/PDF/DOCX) | 🧱✅ | field |
| R2 | Bulk export (CSV/GeoJSON/KML/GeoPackage/Shapefile/Excel + field-mapped CSV) | 🧱✅ | field |
| R2b | Bulk report generation (N records → manifest of MD/PDF/DOCX, zip-bundled) | 🧱✅ | field |
| R3 | Report template designer (model + AI-narrative seam; UI deferred) | 🧱 | field |

## 6. AI-assisted capture (differentiator; framework exists, provider stubbed)

| # | Item | Status | Owner |
|---|---|---|---|
| A1 | Voice-to-fields | 🧱 | field |
| A2 | Photo-to-fields (Anthropic vision; needs API key) | 🧱 | field |
| A3 | Media redaction / face-blur execution | 🧱 | field |

## 7. Enterprise auth & admin

| # | Item | Status | Owner |
|---|---|---|---|
| E1 | SSO (OIDC/SAML) | 🧱 | field |
| E2 | Role enforcement on device | 🧱 | field |
| E3 | Audit logging & verifiable capture provenance (`#41`: `Honua.Sdk 7.0.0` hybrid `Ed25519 + ML-DSA-65` / `ML-DSA-65` signed envelopes anchored in `AuditLog` / `SqliteAuditStore`, deterministic verifier, and Presentation status view-model; C2PA embedding & hardware keystore binding remain open) | 🧱 | field + sdk |
| E4 | MDM / white-labeling / app config | 🧱 | field |
| E5 | Assignments / inbox & task dispatch | 🧱✅ | field |
| E6 | Push notifications (new assignment, sync done) | 🧱 | field |

## 8. Sensors / IoT (honua-mobile IoT module is interface-only today)

| # | Item | Status | Owner |
|---|---|---|---|
| I1 | Bluetooth sensor integration | ❌ | mobile |
| I2 | NFC read/write | ❌ | mobile |
| I3 | IoT sensor streaming into records | ❌ | mobile |

## Sequencing (proposed)

1. **Baseline** — C1–C6, G1–G4, S3–S4 (capture, maps, and sync a field worker can use out of the box).
2. **Wave 1** — R1–R2 (reports/export), S1–S2 (advanced sync), A1–A3 (AI capture).
3. **Enterprise wave** — E1–E4 (auth/admin), E5–E6 (assignments/push).
4. **Hardware/specialist** — G5 (external GNSS), I1–I3 (sensors), F1–F2 (authoring/i18n).
