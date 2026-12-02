# Shared offline runtime adoption

## Offline basemap coverage

In geometry capture, frame the work area before selecting **Download area**
on a tile source whose provider authorizes offline prefetch. To configure an
authorized source, add a `basemap` object to the bundled `appsettings.json`.
Debug builds also accept it in the app data directory's `appsettings.local.json`.

```json
{
  "basemap": {
    "template": "https://tiles.example.org/{0}/{1}/{2}.png",
    "attribution": "Example tile provider",
    "allowOfflinePrefetch": true
  }
}
```

The template takes zoom, column and row in that order. A download covers the
visible extent at the current zoom and up to two finer levels, within the tile
cap. With public OpenStreetMap, **Check offline area** checks the current zoom
using tiles cached through normal browsing. Public OpenStreetMap prefetch
remains disabled.

Field stores successfully downloaded tiles in the app-private
`tiles/basemap.sqlite` database using the published `Honua.Mobile.Offline`
package. Each URL template has separate coverage. After an in-place upgrade,
Field can still render and count valid legacy PNGs and copies them into SQLite
as it reads them. The legacy files stay in place, including when SQLite is
temporarily unavailable.

Readiness refers to the checked extent and zoom levels at the time of the
check. Cancelled or incomplete downloads keep usable tiles. Retry the same
area to reuse those tiles, then verify the intended view with connectivity
disabled.

The **Offline basemap on Android** workflow installs the pre-upgrade app,
checks a seeded legacy area, then installs the candidate over it and verifies
the same coverage. It also downloads an area from a controlled tile endpoint,
removes the endpoint, disables network access and verifies both rendering and
coverage after a process restart. It runs on Android phone and tablet emulator
profiles and uploads screenshots and a JSON report for each. [Field #35](https://github.com/honua-io/honua-field/issues/35) ·
[Mobile SQLite store](https://github.com/honua-io/honua-mobile/pull/472)

## Capability ownership

| Capability | Owner | Verification |
| --- | --- | --- |
| Portable XLSForm conversion, field schemas, validation and expression semantics | `honua-sdk-dotnet` provides the shared form model and evaluator. Honua Server owns publication and submission acceptance. Field renders the published version and preserves it with each draft. | Run the same fixtures through workbook conversion and published-form evaluation. Cover repeat scope, multi-select `selected()`, empty answers, division and modulo. |
| Feature queries, edits, attachment requests, sync contracts and the reconciliation algorithm | `honua-sdk-dotnet` owns the protocol clients, per-edit results, and sync engine. | Against Honua Server, distinguish an explicit rejection from acceptance followed by a lost response. Verify remote feature and attachment counts after retry. |
| Encrypted GeoPackage storage and device lifecycle | `honua-mobile` implements the journal, checkpoints and local transactions, integrates with platform key storage, and schedules sync on connectivity changes. | Reopen after process death, reject a wrong key without replacing the database, and interrupt replay between server acceptance and durable local acknowledgement. |
| Phone and tablet capture, record identity and operator decisions | Field owns the draft's pinned form, local UUID to remote object ID association, outbox presentation, conflict choices, and map editor interactions. | Exercise the installed app at phone and tablet sizes. Save offline, restart, reconnect, and verify one server record and one copy of each photo. Record the device type and server version with the result. |
| Offline assigned work | The [SDK task client](https://github.com/honua-io/honua-sdk-dotnet/pull/596) sends scoped commands and reads typed receipts. The [Mobile adapter](https://github.com/honua-io/honua-mobile/pull/456) caches assignments and persists command IDs and expected versions. The [Field pilot](https://github.com/honua-io/honua-field/pull/203) connects the active worker's session to that adapter and presents their assignments. | With two workers, drop the first successful response, reopen the store, and check that retry produces one server receipt. Switch accounts while a refresh is in flight and verify the previous worker's pending command stays with that account. |

### Migration order

1. **Protect pending records during storage migration.** The app registers
   [MobileRecordStore](../src/Honua.Field.Core/Storage/MobileRecordStore.cs)
   for drafts, queued records and sent records. It opens the existing encrypted
   database, reads legacy records through
   [SqliteRecordStore](../src/Honua.Field.Core/Storage/SqliteRecordStore.cs)
   and imports them once into the Mobile GeoPackage document collection in the
   same file. Field still reads related records and history from their own tables.
   Verify upgrades and interrupted replay with a populated database.
   [Field #173](https://github.com/honua-io/honua-field/issues/173)
2. **Use native ordinary feature requests on the phone.**
   [GeoServicesFeatureSync](../src/Honua.Field.Core/Sync/GeoServicesFeatureSync.Native.cs)
   uses the published `Honua.Sdk.Grpc` client for phone feature metadata,
   paged reads, edits, photo uploads and reconciliation. Field owns the outbox,
   including per-record receipts and verification after an unknown outcome.
   Each newly queued ordinary inspection stores its server, service, layer and
   account identifier together with its photo manifest. Sync checks them again
   when authenticating each native request. Downloaded records are matched by
   this scope and the server object ID.
   The core compatibility adapter remains available to external callers.
   [Field #209](https://github.com/honua-io/honua-field/issues/209) and
   [Field #214](https://github.com/honua-io/honua-field/issues/214) ·
   [Field #235](https://github.com/honua-io/honua-field/issues/235)
3. **Share published XLSForm semantics.** XLSForm authoring uses the
   [SDK workbook converter](https://github.com/honua-io/honua-sdk-dotnet/blob/trunk/src/Honua.Sdk.Field/Forms/Authoring/XlsFormConverter.cs).
   Field already evaluates rules through the SDK. Its
   [published-expression adapter](../src/Honua.Field.Core/Forms/PublishedXlsFormExpressions.cs)
   still normalizes expressions and prepares answers for multi-select fields and
   repeat rows. Before moving those rules into the SDK, check restored drafts
   and parent and child answers against the same fixtures. Field keeps widget
   selection and draft display.
   [SDK expression support](https://github.com/honua-io/honua-sdk-dotnet/pull/603) and
   [Field #169](https://github.com/honua-io/honua-field/issues/169)
4. **Reuse geometry primitives.** When snapping is enabled, the capture session
   calls [GeoSnapping](../src/Honua.Field.Core/Field/Geometry/GeoSnapping.cs).
   It projects geographic coordinates into metres for the published SDK’s nearest-vertex
   and nearest-edge operations. Field’s parity tests cover equidistant targets and the date line. The separate
   [PlanarTopology](../src/Honua.Field.Core/Field/Geometry/PlanarTopology.cs)
   has only test callers in this repository. Retain its public helpers until their external
   callers have been inventoried. Mobile supplies device positions.
   Field chooses the candidate targets and tolerance for the active tool and owns undo.
   [Field #223](https://github.com/honua-io/honua-field/issues/223)

Field retains native MAUI for production screens. The Android WebView shell missed
the startup target. The opt-in native HonuaMapView capture comparison tracks location
capture separately. [Android shell measurements](verification/shell-map-android.md) ·
[HonuaMapView capture comparison](verification/mapview-capture.md)
The reusable browser embed has a separate
[transfer to the JavaScript SDK](https://github.com/honua-io/honua-mobile/issues/425).

## Adapter boundary

Preserve the app’s record lifecycle and presentation contracts when adopting
published `Honua.Mobile.Offline` packages behind its storage interfaces. Do not introduce another HTTP upload loop, retry scheduler or store.
The app supplies the native SQLite provider and obtains its encryption key from
platform secure storage before opening the SDK database. A missing or incorrect
key must fail closed without replacing the existing database.

| App state | Migration requirement |
| --- | --- |
| Record UUID and remote object ID | Preserve both; store an explicit association. Never truncate or hash a UUID into the SDK's numeric feature ID. |
| Draft values, form version and geometry | Reopen unchanged without creating an upload operation. |
| Pending edits and attachment outbox | Import stable operation identifiers and persist data plus queue changes atomically. |
| In-progress uploads | Recover through the SDK lease mechanism after process death. |
| Sent records | Preserve remote identity; editing creates an update rather than another insert. |
| Failed and conflicted records | Preserve failure details and the local/server comparison needed for explicit resolution. |
| Assignments, history, related records and preferences | Inventory and preserve these app-owned records in the shared store; do not delete their source tables while they are still read. |

Qualify each dependency update against the encrypted store with one native
provider. Verify atomic record and queue writes and durable acknowledgement of
server-assigned identifiers. A successful upload cannot remove the sole queued
copy before its receipt and identity association are durable. An interrupted
migration must resume without duplicate operations or records. Keep the source
database intact until the destination has been reopened and every identifier,
state and attachment reference has been checked. Use an explicit migration
version and transaction boundaries; do not infer completion from file existence.

## Weekly installation and scripted journey

Run each phase on an Android emulator and a hosted iOS simulator. Field #173 tracks the [fresh-install iPhone preview](#founder-phone-installation) separately. Record the emulator image, API level and host, or the simulator device, OS and hosted runner. Use an installable build for the selected shell, a dedicated test account and
layer, and a form with a required field, a conditional field, a repeat section,
a geometry field and an attachment field. Record the app commit, build number,
published SDK versions, OS/device, server version, form version and start time.
Keep credentials and private field data out of published evidence.

1. Install the phase build. For a migration phase, upgrade a populated previous
   build without uninstalling it. Record baseline UUIDs, remote IDs, record
   states, assignment IDs and attachment counts before upgrading.
2. Sign in, download the form and the intended offline map area. Open an
   assignment and confirm its scope. Disable network access on the device or simulator.
3. Create a draft with the required field, conditional values, one repeat row,
   geometry and a photo. Save, close the app completely and reopen it offline.
   Confirm every value and the photo survive and the draft is not queued.
4. Submit that draft offline. Create and submit a second record; record both
   UUIDs as this run's cohort. Close and
   reopen the app again. Confirm both cohort records remain pending, with the
   same UUIDs, values and attachment counts; reconcile other records separately.
5. Reconnect and sync. Confirm exactly one remote record exists for each cohort
   UUID and capture their remote IDs. Confirm the app reports both as sent and their attachments
   can be opened. Repeat sync twice: cohort record and attachment counts must not grow.
6. Edit one sent record offline. Change that record independently on the server.
   Reconnect and pull/sync. Review the conflict, make an explicit resolution and
   sync again. Confirm the chosen values on both sides and unchanged identity.
7. Submit another record while the network is unavailable, close the app during
   the pending operation, then reopen and reconnect. Confirm eventual delivery
   without a duplicate record and a visible recoverable failure until delivery.
8. Reopen the assignment and record history. Compare them with the baseline.
   Confirm local settings, related records and previously sent records survive
   the upgrade. Repeat the journey after a cold device or simulator restart.

Pass only when Android and iOS finish every applicable step, zero records
or attachments are lost or duplicated, identities remain stable, all migrated
baseline counts match, and no unexpected crash occurs. A phase that cannot yet
exercise a step records it as **blocked**, with the issue and missing capability;
it must not record that step as passed. Identify whether each result came from
an emulator, simulator or physical phone.

Encryption and interruption checks additionally run in an isolated test harness:
open the migrated database with the correct key, reject a wrong or missing key
without replacement, interrupt migration before and after destination commit,
and verify idempotent recovery. Interrupt active uploads at two controlled
checkpoints: after lease acquisition, and after server acceptance but before
local acknowledgement persistence. Use a disposable database and a controlled
server/proxy that can pause responses; record checkpoint logs and terminate the
app process. Reopen and sync until the lease is recovered. Confirm each UUID has
exactly one remote record, the remote ID persists and the queue drains without
attachment duplication. If checkpoint instrumentation is unavailable, record
these cases as blocked rather than substituting an offline restart. Never alter the secure-storage key on a real
phone holding the only copy of field data to simulate these failures.

### Ordinary inspection photos

The [installed Android photo gate](verification/e2e/README.md#ordinary-feature-photos-on-android)
exercises offline submission and replay for one ordinary feature-layer inspection.
It submits a photo offline, reopens the outbox after process death, then checks the feature and
attachment on the seeded server after reconnecting. The report records their IDs,
counts and the SHA-256 of the downloaded bytes. The live Core test
`Offline_photo_survives_reopen_and_lost_upload_acknowledgment_without_duplicates`
exercises the case where the server accepts the upload and its reply is lost.
On the next sync, Field looks up the generated file name on the original
feature and downloads the attachment to verify its SHA-256. An explicit
rejection such as HTTP 403 leaves the photo ready to retry after access is
restored. A timeout, an ambiguous reply or a process stop between recording
the upload attempt and sending the request leaves the photo awaiting
verification. If the server has no matching attachment, repeated syncs can
leave the inspection in Outbox indefinitely. Keep the on-device record and
private photo while checking the original feature on the server.

If the account or destination changes, the worker can still see the queued
inspection in Records. Restoring the original context makes it eligible for sync
again. An upgrade preserves ordinary rows that predate scope capture. Those rows
stay on the device and their record data can be exported as CSV or GeoJSON.

## Founder phone installation

Use the founder’s iPhone and a fresh installation of Honua Field
(`io.honua.collect`). Previous preview data is disposable.

1. On a paired Mac with Xcode, select the iPhone and use an Apple development
   team and provisioning profile authorized for this device and bundle ID.
   If an earlier preview is installed, delete it. Install and launch the signed
   Field candidate. Record the Field build, phone model and iOS version.
2. While online, use the configured test deployment and a published form that
   allows offline collection. In **Capture**, tap **Download Latest Form** and
   wait for the loaded version to appear. Sign in to the deployment if required.
3. Turn on Airplane Mode and turn off Wi-Fi. In **Capture**, tap **Start New
   Inspection**, enter a recognizable test value, then tap **Save draft**.
   Find the record in **Records → Drafts** and note its ID.
4. Close Field from the app switcher. Relaunch it while still offline, open
   **Records → Drafts**, and reopen the same ID. Check the value you entered.
   Record the result or first failing step with the Field build and commit,
   phone model, and iOS version in [Field #173](https://github.com/honua-io/honua-field/issues/173).
   Keep the device identifier and signing details private.

A fresh install also supports a serverless Outbox check. With Airplane Mode
on and Wi-Fi off, choose **Capture → Sample Inspection Demo**. Enter a
recognizable **Site name**, select **New** for **Status**, leave **Priority**
at **Normal**, and tap **Submit**. Note the ID under **Records → Outbox**. Close
and relaunch Field while still offline and verify the same ID is listed.
Record this as an Outbox result separately from the published-form draft.

## Testing an in-place upgrade

For a migration test, use a lab phone with a signed previous build and
disposable records. Record the build and the step 1 inventory from the
[scripted journey](#weekly-installation-and-scripted-journey), then close the
app. Obtain a higher build from the same distributor and keep the installed
app and its secure-storage keys in place during this test.

**Android.** For a standalone APK, use Python 3.11 or later with `adb`,
`aapt2` and `apksigner` on your path. Connect the phone, select its serial,
and run the preflight with the trusted candidate APK built for that phone.
It reads the installed base APK, verifies both signatures, and checks that the
application ID and signers match and that the candidate version code increases.
The JSON records both APK hashes and version codes and their signing certificate
digests. For split APK installations, use the original distribution channel
to deliver and verify the upgrade.

```bash
python3 scripts/check-upgrade-identity.py \
  --android-serial "$ANDROID_SERIAL" --apk "$CANDIDATE_APK" \
  --android-report android-apk-preflight.json
```

After the preflight passes, install that same APK in place with
`adb -s "$ANDROID_SERIAL" install -r "$CANDIDATE_APK"`.

**iPhone.** On a paired Mac with Python 3.11 or later, obtain the trusted
developer-signed or ad hoc IPA for the installed baseline and a higher build
signed for the same app and team. Both profiles must authorize this iPhone.
Match the previous IPA to the installed build using the test build's distribution
record. Set `IPHONE_UDID` to the provisioning UDID from Xcode’s Devices and
Simulators window. Keep it private. The JSON records bundle and signing
identities, versions and IPA hashes.

```bash
python3 scripts/check-upgrade-identity.py \
  --previous-ipa "$PREVIOUS_IPA" --candidate-ipa "$CANDIDATE_IPA" \
  --iphone-udid "$IPHONE_UDID" --iphone-report iphone-ipa-preflight.json
```

After the preflight passes, extract that candidate IPA with
`ditto -x -k "$CANDIDATE_IPA" "$EXTRACT_DIR"` into a new directory. Install
the extracted app with `xcrun devicectl device install app --device "$DEVICE" "$EXTRACT_DIR"/Payload/*.app`.

On the test phone, confirm the installed candidate version and complete steps 2–8 of the scripted journey.
Attach its preflight and journey receipts, including the previous and candidate
versions, artifact digests, device model, OS, date and redacted record IDs.
Keep device serials, account credentials and private records out of the report.
The [Device Farm smoke](verification/e2e/README.md#aws-device-farm-native-smoke) verifies Records and geometry on the chosen model. The [physical Android upgrade](verification/e2e/README.md#aws-physical-android-in-place-update) checks the installed version, app UID and queued record on one phone before and after updating.

## Result record

For each device record installation outcome, each numbered step's pass/fail or
blocked status, the observed local and remote counts, elapsed sync time,
redacted screenshots or logs and any follow-up issue. Include the installable
build's access location and retain the written journey with that build. A build
artifact without a completed installation and journey record does not satisfy
acceptance.

## Assigned-work pilot

Assigned-work lifecycle integration is wired via runtime DI (`AssignedWorkPilot`)
in all builds using the single locked dependency graph. Field restores the
published Mobile 0.1.0-alpha.4 packages, including `Honua.Mobile.Offline.Tasks`,
and `Honua.Sdk.Field` 6.3.0 from nuget.org. The hosted Assigned work pilot job
verifies authenticated assignment reads across a cold restart of the installed
Android app. The Android published-form upgrade gate tests the candidate against
the unchanged historical APK.

The pilot restores the saved authenticated session after encrypted storage opens.
Use the canonical service ID from server metadata. For each new or refreshed
credential, Field reads `GET api/v1/auth/session` on the configured deployment
with the bearer token. The server's `actorId` selects the assignee for task
queries. Its `personalActorId` identifies the individual owner of cached tasks
and pending commands. Field requires both before it opens a partition. An
expired, shared, or unverified credential cannot open another worker's queue.

The verified binding is saved with the credential in secure storage. A cold
offline restart restores that worker's tasks and commands for the same server,
service and assignee. Older versions stored work under the assignee alone, which
two identity providers can share. Field retains those encrypted rows untouched.
Their originating owner cannot be inferred from the active session, so they
remain unavailable for display and replay.

Startup, resume, connectivity and identity changes trigger replay and a fresh
paginated download when online. An account switch cancels the previous sync.
Replays retain the original command IDs and expected versions, and persist
receipts or terminal conflict evidence in the account's encrypted store.

Call `QueueCompletionWithAttachmentsAsync` with the inspection's task ID,
expected version and local evidence references. A reassignment conflict keeps
the original notes and references available for review. To report another problem
at the same asset, call `QueueAssetRequestAsync` with a new task ID and command
ID, the service and profile IDs, the asset ID and a title. The server uses the
asset's location. Retrying uses the original request IDs. The request receipt
confirms the asset-linked title. Inspection attachment references identify local
evidence. A caller that queues either command while online can call
`SynchronizeAsync(online: true)` to submit it immediately.

The assigned-work job runs two additional checks. A controlled HTTP test
reassigns an inspection while a separate request for its asset is pending and
checks that switching workers keeps their queues separate. A host test runs
the pilot against Honua Server, drops an accepted inspection receipt, reopens
the encrypted store and compares the replayed receipt with the server's task.
The job saves those receipts separately from the installed Android assignment
readback. Worker-facing completion and asset-request controls still await the
crew sessions specified in [Field #165](https://github.com/honua-io/honua-field/issues/165).
