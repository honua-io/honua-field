# Field Core ownership and integration

The November 30 handoff flagged 69 Field Core files for an ownership decision. All 69 were present with the same contents at Field commit `24d082f` on December 1. The decisions below describe where future changes belong and which callers and tests a migration must preserve.

| Area | Ownership decision and first integration |
| --- | --- |
| Automation (26) | Field owns record events, rules and HTTP request semantics. Connect the record lifecycle to the Field router. Mobile Offline owns encrypted durable storage. Adapt the Field outbox to the published Mobile store only after duplicate enqueue, restart, encryption and migration of existing rows pass against the same Field contract. [Field router](../src/Honua.Field.Core/Automation/Webhooks/RecordAutomationRouter.cs) · [Field store](../src/Honua.Field.Core/Automation/Http/SqliteHttpOutboxStore.cs) · [Mobile store](https://github.com/honua-io/honua-mobile/blob/20733ee32296da08f11e53b7b028ed20784622fb/src/Honua.Mobile.Offline/GeoPackage/EncryptedDocumentOutboxStore.cs) |
| Selective sync (3) | The merge already accepts a filter. Load the active layer’s persisted scope for both the Sync Center and paged inbox. Scope the lookup to the active account and deployment. Preserve full pulls for existing users with no configured scope, and honor explicitly disabled layers. [Merge](../src/Honua.Field.Core/Sync/FeaturePullService.cs) · [Sync Center](../src/Honua.Field.Presentation/Sync/SyncCenterViewModel.cs) · [Paged inbox](../src/Honua.Field.Core/Sync/PagedInboxPull.cs) |
| Sensors (13) | Mobile owns the 11 reusable types behind sensor sources, transports, readings, replay and NFC decoding. Put the portable surface in Honua.Mobile.Sdk and platform adapters in Honua.Mobile.Maui. Field retains the two form bindings. Replay covers deterministic input. A hardware capture needs a platform transport. [Sensor epic](https://github.com/honua-io/honua-field/issues/8) |
| Provenance (10) | Done (adopted via `Honua.Sdk.Field` 6.4.0). Portable signature creation, verification, and hash-linked chain types now come from `Honua.Sdk.Field.Provenance`; the 10 duplicated local files under `Provenance/` and the direct `BouncyCastle.Cryptography` reference in `Honua.Field.Core` have been removed. Mobile owns native key custody and Field owns capture and presentation. [Field API](chain-of-custody.md) · [Provenance epic](https://github.com/honua-io/honua-field/issues/41) |
| Measurement (2) | Done (adopted via `Honua.Sdk.Field` 6.4.0). `CameraScale` (with `CameraSensorGeometry`), `ReferenceScale`, and `PixelPoint` now come from `Honua.Sdk.Field.Measurement`; the duplicated local `CameraScale.cs` and `ReferenceScale.cs` files have been removed. |
| Importers (6) | Done (adopted via `Honua.Sdk.Field` 6.4.0). `Survey123LayerImporter`, `FulcrumImporter`, `MigratedForm`, and `MigrationImportException` now come from `Honua.Sdk.Field.Migration`; the 6 duplicated local files under `Migration/` have been removed. [Migration guide](migration-from-external-forms.md) |
| Record merge (1) | Retain the deterministic merge and its tests in Field pending an actual second consumer. Its per-field timestamp and actor ordering apply only to inputs carrying both pieces of metadata. The existing manual conflict workflow remains the default. [Tests](../tests/Honua.Field.Core.Tests/Sync/CrdtRecordMergeTests.cs) |
| Vision (6) | Retain the projection and detection-to-form algorithms with their input types and tests. Keep the scripted detector for tests and replay while the vision epic lacks a physical model provider. [Projection tests](../tests/Honua.Field.Core.Tests/Vision/GroundProjectionTests.cs) · [Mapping tests](../tests/Honua.Field.Core.Tests/Vision/DetectionFieldMapperTests.cs) · [Vision epic](https://github.com/honua-io/honua-field/issues/43) |
| Resumable upload (2) | Retired. The installed photo path uses native gRPC offset-resuming uploads (`GeoServicesFeatureSync.Native.cs`, verified to resume from the server’s `NextOffsetBytes`). The obsolete standalone planner (`ResumableUpload.cs`), driver (`ResumableUploadDriver.cs`), `IChunkSink` (`ChunkSink.cs`), and their standalone tests have been removed. [Native path](../src/Honua.Field.Core/Sync/GeoServicesFeatureSync.Native.cs) · [Installed recovery](verification/e2e/README.md#ordinary-feature-photos-on-android) |

## Source inventory

Each path is relative to `src/Honua.Field.Core`. Field adopts each receiving project’s published package before removing its local implementation.

| File | Disposition |
| --- | --- |
| [Automation/AutomationAction.cs](../src/Honua.Field.Core/Automation/AutomationAction.cs) | Field record workflow |
| [Automation/AutomationModel.cs](../src/Honua.Field.Core/Automation/AutomationModel.cs) | Field record workflow |
| [Automation/AutomationResult.cs](../src/Honua.Field.Core/Automation/AutomationResult.cs) | Field record workflow |
| [Automation/AutomationRule.cs](../src/Honua.Field.Core/Automation/AutomationRule.cs) | Field record workflow |
| [Automation/AutomationRuntime.cs](../src/Honua.Field.Core/Automation/AutomationRuntime.cs) | Field record workflow |
| [Automation/AutomationSession.cs](../src/Honua.Field.Core/Automation/AutomationSession.cs) | Field record workflow |
| [Automation/AutomationTestRunner.cs](../src/Honua.Field.Core/Automation/AutomationTestRunner.cs) | Field record workflow |
| [Automation/AutomationValue.cs](../src/Honua.Field.Core/Automation/AutomationValue.cs) | Field record workflow |
| [Automation/ExpressionCondition.cs](../src/Honua.Field.Core/Automation/ExpressionCondition.cs) | Field record workflow |
| [Automation/Http/HttpClientRequestTransport.cs](../src/Honua.Field.Core/Automation/Http/HttpClientRequestTransport.cs) | Field record workflow |
| [Automation/Http/HttpOutboxEntry.cs](../src/Honua.Field.Core/Automation/Http/HttpOutboxEntry.cs) | Field record workflow |
| [Automation/Http/HttpOutboxRequest.cs](../src/Honua.Field.Core/Automation/Http/HttpOutboxRequest.cs) | Field record workflow |
| [Automation/Http/HttpRequestOutbox.cs](../src/Honua.Field.Core/Automation/Http/HttpRequestOutbox.cs) | Field record workflow |
| [Automation/Http/IHttpOutboxStore.cs](../src/Honua.Field.Core/Automation/Http/IHttpOutboxStore.cs) | Field record workflow |
| [Automation/Http/IHttpRequestTransport.cs](../src/Honua.Field.Core/Automation/Http/IHttpRequestTransport.cs) | Field record workflow |
| [Automation/Http/InMemoryHttpOutboxStore.cs](../src/Honua.Field.Core/Automation/Http/InMemoryHttpOutboxStore.cs) | Field record workflow |
| [Automation/Http/SqliteHttpOutboxStore.cs](../src/Honua.Field.Core/Automation/Http/SqliteHttpOutboxStore.cs) | Field adapter over Mobile Offline storage |
| [Automation/IAiActionProvider.cs](../src/Honua.Field.Core/Automation/IAiActionProvider.cs) | Field record workflow |
| [Automation/IRuleCondition.cs](../src/Honua.Field.Core/Automation/IRuleCondition.cs) | Field record workflow |
| [Automation/OpenUrlIntent.cs](../src/Honua.Field.Core/Automation/OpenUrlIntent.cs) | Field record workflow |
| [Automation/RuleCondition.cs](../src/Honua.Field.Core/Automation/RuleCondition.cs) | Field record workflow |
| [Automation/Webhooks/RecordAutomationRouter.cs](../src/Honua.Field.Core/Automation/Webhooks/RecordAutomationRouter.cs) | Field record workflow |
| [Automation/Webhooks/RecordLifecycleEvent.cs](../src/Honua.Field.Core/Automation/Webhooks/RecordLifecycleEvent.cs) | Field record workflow |
| [Automation/Webhooks/WebhookPayloadSerializer.cs](../src/Honua.Field.Core/Automation/Webhooks/WebhookPayloadSerializer.cs) | Field record workflow |
| [Automation/Webhooks/WebhookSigner.cs](../src/Honua.Field.Core/Automation/Webhooks/WebhookSigner.cs) | Field record workflow |
| [Automation/Webhooks/WebhookTarget.cs](../src/Honua.Field.Core/Automation/Webhooks/WebhookTarget.cs) | Field record workflow |
| [Sync/SelectiveSyncFilter.cs](../src/Honua.Field.Core/Sync/SelectiveSyncFilter.cs) | Field pull and merge |
| [Sync/SelectiveSyncPlan.cs](../src/Honua.Field.Core/Sync/SelectiveSyncPlan.cs) | Field pull and merge |
| [Sync/SelectiveSyncStore.cs](../src/Honua.Field.Core/Sync/SelectiveSyncStore.cs) | Field pull and merge |
| [Field/Sensors/ISensorSource.cs](../src/Honua.Field.Core/Field/Sensors/ISensorSource.cs) | Mobile sensor API |
| [Field/Sensors/ISensorTransport.cs](../src/Honua.Field.Core/Field/Sensors/ISensorTransport.cs) | Mobile sensor API |
| [Field/Sensors/Nfc/NdefParser.cs](../src/Honua.Field.Core/Field/Sensors/Nfc/NdefParser.cs) | Mobile sensor API |
| [Field/Sensors/Nfc/NfcFieldBinding.cs](../src/Honua.Field.Core/Field/Sensors/Nfc/NfcFieldBinding.cs) | Field form binding |
| [Field/Sensors/Nfc/NfcTagPayload.cs](../src/Honua.Field.Core/Field/Sensors/Nfc/NfcTagPayload.cs) | Mobile sensor API |
| [Field/Sensors/ReplaySensorTransport.cs](../src/Honua.Field.Core/Field/Sensors/ReplaySensorTransport.cs) | Mobile sensor API |
| [Field/Sensors/SensorAggregator.cs](../src/Honua.Field.Core/Field/Sensors/SensorAggregator.cs) | Mobile sensor API |
| [Field/Sensors/SensorEnums.cs](../src/Honua.Field.Core/Field/Sensors/SensorEnums.cs) | Mobile sensor API |
| [Field/Sensors/SensorFieldBinding.cs](../src/Honua.Field.Core/Field/Sensors/SensorFieldBinding.cs) | Field form binding |
| [Field/Sensors/SensorReading.cs](../src/Honua.Field.Core/Field/Sensors/SensorReading.cs) | Mobile sensor API |
| [Field/Sensors/SensorReadingBuffer.cs](../src/Honua.Field.Core/Field/Sensors/SensorReadingBuffer.cs) | Mobile sensor API |
| [Field/Sensors/SensorSource.cs](../src/Honua.Field.Core/Field/Sensors/SensorSource.cs) | Mobile sensor API |
| [Field/Sensors/SensorUnits.cs](../src/Honua.Field.Core/Field/Sensors/SensorUnits.cs) | Mobile sensor API |
| `Provenance/CaptureProvenance.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Provenance/ContentHash.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Provenance/Ed25519Signing.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Provenance/ProvenanceAssertion.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Provenance/ProvenanceChain.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Provenance/ProvenanceChainBuilder.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Provenance/ProvenanceChainVerifier.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Provenance/ProvenanceSigner.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Provenance/ProvenanceVerifier.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Provenance/SignedProvenance.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Field/Measurement/CameraScale.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Field/Measurement/ReferenceScale.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Migration/Csv.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Migration/FulcrumImporter.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Migration/MigratedForm.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Migration/MigrationImportException.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Migration/Slug.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| `Migration/Survey123LayerImporter.cs` | Done (adopted via `Honua.Sdk.Field` 6.4.0) |
| [Sync/CrdtRecordMerge.cs](../src/Honua.Field.Core/Sync/CrdtRecordMerge.cs) | Field conflict resolution |
| [Vision/CapturePose.cs](../src/Honua.Field.Core/Vision/CapturePose.cs) | Field projection input |
| [Vision/DetectionFieldMapper.cs](../src/Honua.Field.Core/Vision/DetectionFieldMapper.cs) | Field detection-to-form mapping |
| [Vision/GroundProjection.cs](../src/Honua.Field.Core/Vision/GroundProjection.cs) | Field ground projection |
| [Vision/ISpatialDetector.cs](../src/Honua.Field.Core/Vision/ISpatialDetector.cs) | Field detector contract |
| [Vision/SpatialDetection.cs](../src/Honua.Field.Core/Vision/SpatialDetection.cs) | Field detection types |
| [Vision/StubSpatialDetector.cs](../src/Honua.Field.Core/Vision/StubSpatialDetector.cs) | Field scripted test and replay provider |
| `Sync/ResumableUpload.cs` | Retired (replaced by native gRPC attachment upload) |
| `Sync/ResumableUploadDriver.cs` | Retired (replaced by native gRPC attachment upload) |
