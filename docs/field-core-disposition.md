# Field Core ownership and integration

The November 30 handoff flagged 69 Field Core files for an ownership decision. All 69 were present with the same contents at Field commit `24d082f` on December 1. The decisions below describe where future changes belong and which callers and tests a migration must preserve.

| Area | Ownership decision and first integration |
| --- | --- |
| Automation (26) | Field owns record events, rules and HTTP request semantics. Connect the record lifecycle to the Field router. Mobile Offline owns encrypted durable storage. Adapt the Field outbox to the published Mobile store only after duplicate enqueue, restart, encryption and migration of existing rows pass against the same Field contract. [Field router](../src/Honua.Field.Core/Automation/Webhooks/RecordAutomationRouter.cs) · [Field store](../src/Honua.Field.Core/Automation/Http/SqliteHttpOutboxStore.cs) · [Mobile store](https://github.com/honua-io/honua-mobile/blob/20733ee32296da08f11e53b7b028ed20784622fb/src/Honua.Mobile.Offline/GeoPackage/EncryptedDocumentOutboxStore.cs) |
| Selective sync (3) | The merge already accepts a filter. Load the active layer’s persisted scope for both the Sync Center and paged inbox. Scope the lookup to the active account and deployment. Preserve full pulls for existing users with no configured scope, and honor explicitly disabled layers. [Merge](../src/Honua.Field.Core/Sync/FeaturePullService.cs) · [Sync Center](../src/Honua.Field.Presentation/Sync/SyncCenterViewModel.cs) · [Paged inbox](../src/Honua.Field.Core/Sync/PagedInboxPull.cs) |
| Sensors (13) | Mobile owns the 11 reusable types behind sensor sources, transports, readings, replay and NFC decoding. Put the portable surface in Honua.Mobile.Sdk and platform adapters in Honua.Mobile.Maui. Field retains the two form bindings. Replay covers deterministic input. A hardware capture needs a platform transport. [Sensor epic](https://github.com/honua-io/honua-field/issues/8) |
| Provenance (10) | Put portable signature creation, verification and chain records in Honua.Sdk.Field. Mobile owns native key custody and Field owns capture and presentation. Keep the documented Field entry points available through the move. Verify existing signatures and chain failures against the published SDK before switching callers. [Field API](chain-of-custody.md) · [Provenance epic](https://github.com/honua-io/honua-field/issues/41) |
| Measurement (2) | Put the two pure image-scale calculations in Honua.Sdk.Field. Mobile supplies camera calibration and Field supplies the reference measurement. Preserve numeric units and the existing validation behavior. |
| Importers (6) | Put form conversion in Honua.Sdk.Field for use by the CLI and Field. Keep Field’s Survey123 and Fulcrum entry points as compatibility adapters when consumers switch packages. Exercise the documented imports and exported records against the same fixtures. [Migration guide](migration-from-external-forms.md) |
| Record merge (1) | Retain the deterministic merge and its tests in Field pending an actual second consumer. Its per-field timestamp and actor ordering apply only to inputs carrying both pieces of metadata. The existing manual conflict workflow remains the default. [Tests](../tests/Honua.Field.Core.Tests/Sync/CrdtRecordMergeTests.cs) |
| Vision (6) | Retain the projection and detection-to-form algorithms with their input types and tests. Keep the scripted detector for tests and replay while the vision epic lacks a physical model provider. [Projection tests](../tests/Honua.Field.Core.Tests/Vision/GroundProjectionTests.cs) · [Mapping tests](../tests/Honua.Field.Core.Tests/Vision/DetectionFieldMapperTests.cs) · [Vision epic](https://github.com/honua-io/honua-field/issues/43) |
| Resumable upload (2) | The installed photo path already uses native gRPC. Retire the standalone planner and driver as one compatibility change together with their public dependent `IChunkSink` and standalone tests. Verify the installed upload resumes from the server’s acknowledged offset before removing the public surface. [Native path](../src/Honua.Field.Core/Sync/GeoServicesFeatureSync.Native.cs) · [Dependent API](../src/Honua.Field.Core/Sync/ChunkSink.cs) · [Installed recovery](verification/e2e/README.md#ordinary-feature-photos-on-android) |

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
| [Provenance/CaptureProvenance.cs](../src/Honua.Field.Core/Provenance/CaptureProvenance.cs) | SDK provenance API |
| [Provenance/ContentHash.cs](../src/Honua.Field.Core/Provenance/ContentHash.cs) | SDK provenance API |
| [Provenance/Ed25519Signing.cs](../src/Honua.Field.Core/Provenance/Ed25519Signing.cs) | SDK provenance API |
| [Provenance/ProvenanceAssertion.cs](../src/Honua.Field.Core/Provenance/ProvenanceAssertion.cs) | SDK provenance API |
| [Provenance/ProvenanceChain.cs](../src/Honua.Field.Core/Provenance/ProvenanceChain.cs) | SDK provenance API |
| [Provenance/ProvenanceChainBuilder.cs](../src/Honua.Field.Core/Provenance/ProvenanceChainBuilder.cs) | SDK provenance API |
| [Provenance/ProvenanceChainVerifier.cs](../src/Honua.Field.Core/Provenance/ProvenanceChainVerifier.cs) | SDK provenance API |
| [Provenance/ProvenanceSigner.cs](../src/Honua.Field.Core/Provenance/ProvenanceSigner.cs) | SDK provenance API |
| [Provenance/ProvenanceVerifier.cs](../src/Honua.Field.Core/Provenance/ProvenanceVerifier.cs) | SDK provenance API |
| [Provenance/SignedProvenance.cs](../src/Honua.Field.Core/Provenance/SignedProvenance.cs) | SDK provenance API |
| [Field/Measurement/CameraScale.cs](../src/Honua.Field.Core/Field/Measurement/CameraScale.cs) | SDK measurement API |
| [Field/Measurement/ReferenceScale.cs](../src/Honua.Field.Core/Field/Measurement/ReferenceScale.cs) | SDK measurement API |
| [Migration/Csv.cs](../src/Honua.Field.Core/Migration/Csv.cs) | SDK form import |
| [Migration/FulcrumImporter.cs](../src/Honua.Field.Core/Migration/FulcrumImporter.cs) | SDK form import |
| [Migration/MigratedForm.cs](../src/Honua.Field.Core/Migration/MigratedForm.cs) | SDK form import |
| [Migration/MigrationImportException.cs](../src/Honua.Field.Core/Migration/MigrationImportException.cs) | SDK form import |
| [Migration/Slug.cs](../src/Honua.Field.Core/Migration/Slug.cs) | SDK form import |
| [Migration/Survey123LayerImporter.cs](../src/Honua.Field.Core/Migration/Survey123LayerImporter.cs) | SDK form import |
| [Sync/CrdtRecordMerge.cs](../src/Honua.Field.Core/Sync/CrdtRecordMerge.cs) | Field conflict resolution |
| [Vision/CapturePose.cs](../src/Honua.Field.Core/Vision/CapturePose.cs) | Field projection input |
| [Vision/DetectionFieldMapper.cs](../src/Honua.Field.Core/Vision/DetectionFieldMapper.cs) | Field detection-to-form mapping |
| [Vision/GroundProjection.cs](../src/Honua.Field.Core/Vision/GroundProjection.cs) | Field ground projection |
| [Vision/ISpatialDetector.cs](../src/Honua.Field.Core/Vision/ISpatialDetector.cs) | Field detector contract |
| [Vision/SpatialDetection.cs](../src/Honua.Field.Core/Vision/SpatialDetection.cs) | Field detection types |
| [Vision/StubSpatialDetector.cs](../src/Honua.Field.Core/Vision/StubSpatialDetector.cs) | Field scripted test and replay provider |
| [Sync/ResumableUpload.cs](../src/Honua.Field.Core/Sync/ResumableUpload.cs) | Retire standalone API together |
| [Sync/ResumableUploadDriver.cs](../src/Honua.Field.Core/Sync/ResumableUploadDriver.cs) | Retire standalone API together |
