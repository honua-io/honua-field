# End-to-end verification — emulator → server → database

Proof that a form filled in the Honua Field app on an Android emulator is
submitted over HTTP to a running Honua server and persisted as a row in
PostgreSQL — the full capture → sync → store loop.

## Public NuGet package qualification

Field consumes the `Honua.Sdk.*` 6.3.0 release and Honua Mobile
0.1.0-alpha.4 from NuGet.org. The direct Mobile packages are
`Honua.Mobile.Offline` and `Honua.Mobile.Offline.Tasks` (which brings in
`Honua.Mobile.Sdk` transitively) under a single locked dependency graph.

To check the locked dependency graph and run the platform-neutral suites,
use the .NET SDK version in `global.json`. Run from the repository root
with an empty package cache to verify the configured public source.

```bash
export NUGET_PACKAGES="$(mktemp -d)"
for suite in Core Presentation; do
  project="tests/Honua.Field.$suite.Tests/Honua.Field.$suite.Tests.csproj"
  dotnet restore "$project" --configfile NuGet.config --locked-mode
  dotnet test "$project" --no-restore --configuration Release
done
```

The [Field CI workflow](../../../.github/workflows/ci.yml) checks the app build
and unit test coverage. The device workflows below verify the installed
Android and iOS apps against Honua Server.

## County asset and resident workflows (#276 / #170)

The county evaluation dataset (`scripts/e2e/county/assets.json`, seed revision `98411a25`) publishes seven anonymous EPSG:4326 FeatureServer layers (`field_county`, layers `69101`–`69107`, 14 deterministic assets) paired with authenticated single-layer assignment targets (`scripts/e2e/fixtures/county-assigned-inspection.sql`), per-workflow verifiers, and headless Core/Presentation tests.

### Workflow qualification matrix

| Workflow | Target & neighbor assets | Verifier & runner | Headless PR gates | Installed Android qualification |
| --- | --- | --- | --- | --- |
| Sign inspection | `COUNTY-SIGN-001` (`6910101`), neighbor `COUNTY-SIGN-002` (`6910102`) | `fixtures/seed-assigned-work.py --county-sign`, `check-assigned-inspection.py` | `test_county_signs.py`, `CountyWorkflowsCoreTests`, `CountyWorkflowsPresentationTests` | Qualified ([run 46914885224](https://github.com/honua-io/honua-field/actions/runs/46914885224)) |
| Stormwater screening | `COUNTY-OUTFALL-001` (`6910501`) + `COUNTY-BASIN-001` (`6910401`), neighbors `6910502` / `6910402` | `county/stormwater.py`, `read-stormwater-inspection.sql`, `check-assigned-inspection.py` | `test_stormwater.py`, `CountyWorkflowsCoreTests`, `CountyWorkflowsPresentationTests` | Qualified ([run 46925032770](https://github.com/honua-io/honua-field/actions/runs/46925032770)) |
| Tree inventory | `COUNTY-TREE-001` (`6910201`), neighbor `COUNTY-TREE-002` (`6910202`) | `county/tree_inventory.py`, `check-county-tree.py` | `test_tree_inventory.py`, `CountyWorkflowsCoreTests`, `CountyWorkflowsPresentationTests` | Qualified ([run 46927786983](https://github.com/honua-io/honua-field/actions/runs/46927786983)) |
| Code enforcement re-inspection | `COUNTY-PARCEL-001` (`6910701`), neighbor `COUNTY-PARCEL-002` (`6910702`) | `county/parcel_reinspection.py`, `read-parcel-inspections.sql`, `check-assigned-inspection.py` | `test_parcel_reinspection.py`, `CountyWorkflowsCoreTests`, `CountyWorkflowsPresentationTests` | Qualified ([run 46922595640](https://github.com/honua-io/honua-field/actions/runs/46922595640)) |
| Asset condition (road segment) | `COUNTY-ROAD-001` (`6910601`), neighbor `COUNTY-ROAD-002` (`6910602`) | `county/road_inspection.py`, `check-assigned-inspection.py` | `test_road_inspection.py`, `CountyWorkflowsCoreTests`, `CountyWorkflowsPresentationTests` | Qualified ([run 46920258736](https://github.com/honua-io/honua-field/actions/runs/46920258736)) |
| Resident request follow-up | `COUNTY-311-001` -> `COUNTY-ROAD-001` (`6910601`) | `county/resident_request.py`, `county/check-resident-boundary.mjs` | `test_resident_request.py`, `CountyWorkflowsCoreTests`, `CountyWorkflowsPresentationTests` | Pending persistent intake + public status projection ([honua-server#7333](https://github.com/honua-io/honua-server/issues/7333)) |

### One-command county harness checks

```bash
# Offline fixture validation, all Python verifier tests, and six-workflow contract simulation
python3 -m unittest discover -s scripts/e2e/county -v
python3 scripts/e2e/county/run_scenarios.py --verify-fixtures --simulate --report /tmp/county-evidence.json

# Headless Core + Presentation workflow tests (gated on every PR)
MSBuildEnableWorkloadResolver=false dotnet test tests/Honua.Field.Core.Tests/Honua.Field.Core.Tests.csproj -c Release --filter FullyQualifiedName~CountyWorkflowsCoreTests
MSBuildEnableWorkloadResolver=false dotnet test tests/Honua.Field.Presentation.Tests/Honua.Field.Presentation.Tests.csproj -c Release --filter FullyQualifiedName~CountyWorkflowsPresentationTests

# Live disposable county FeatureServer stack + public readback
scripts/e2e/up.sh --county
python3 scripts/e2e/county/run_scenarios.py --verify-fixtures --simulate --base-url http://localhost:18080
scripts/e2e/down.sh
```

See [scripts/e2e/county/README.md](../../../scripts/e2e/county/README.md) for per-workflow details and the resident request boundary check.

## Published XLSForm Android gate

The [Published forms on Android workflow](../../../.github/workflows/published-android.yml) builds two signed Debug APKs, starts the pinned Honua Server revision with PostGIS and publishes the inspection workbook. Maestro drives the native Field screens on Android API 33 under a layer-scoped worker account.

The first scenario installs the .NET 11 Field APK (version code 4) from commit `6e3db0b`, downloads the workbook, disconnects the server and saves two inspections. One stays editable and one is queued. The gate installs the candidate APK (version code 5) over the older app and compares the Android UID, signing certificate, record IDs, queue state, cached form version and both attachment hashes. It then temporarily removes access to the device key, taps Retry, verifies that the local database files have identical hashes and restores the key. The saved draft must reopen. The final upgrade phase sends the queued inspection and verifies it against the original workbook version.

After clearing Field’s local data on the emulator, the gate disconnects Field from the server, cold-starts the app, captures multiple choices, a calculated value, two repeat rows, a GPS fix and a photo, and reopens the draft after process death. In CI the host publishes a newer revision while the draft is offline. The original version must still be used when the draft resumes and uploads. During upload a proxy withholds the first successful server response. Field must keep the item in its outbox across a restart, retry it and show it as sent. The test then reads the feature and photo through FeatureServer and checks PostGIS for exactly one accepted receipt at the downloaded form version.

The tablet scenario exercises correction after the server rejects an over-length answer. The worker reopens the inspection offline, shortens the answer and uploads again. The gate checks that the server recorded the rejection and then accepted a new submission identity at the original version, with the repeat rows and photo intact.

To rerun the dropped-response scenario on a dedicated emulator with the Debug APK already installed and the fixture published, run from the repository root. Supply a worker key file and a separate host-side readback key file. To exercise the version change locally, set `HONUA_E2E_PUBLISH_NEXT_VERSION=1` and pass the disposable fixture admin key as the third argument. The script removes its temporary settings and network forwarding on exit.

```bash
HONUA_E2E_REPORT_DIR=/tmp/field-android-results \
  scripts/e2e/run-published-android.sh emulator-5554 /path/to/worker-key /path/to/readback-key
```

The workflow pins Maestro and the emulator version. Its `published-android-results` artifact groups JUnit reports by scenario and capture phase. Compare `upgrade/before.json`, `upgrade/after.json` and `upgrade/recovered-key.json` for installed upgrade evidence. The replay and correction folders contain `server-readback.json` with the verified form version, feature and attachment IDs, attachment SHA-256, repeat count and accepted receipt count. The correction folder also contains the two submission identities in `correction-ledger.json`. A failed capture or sync run includes an emulator screenshot when available. Setting `HONUA_E2E_REPORT_DIR` retains the same evidence locally.

The installed upgrade and receipt replay use a phone window (411 × 891 dp). Rejection and correction use a tablet window (800 × 1280 dp). The receipt and correction scenarios each start with an empty local store.

The geometry check draws a three-vertex polygon on a 360 × 720 dp phone window and drags a vertex. It rotates the phone, resizes to an 800 × 1280 dp tablet window, drags a second vertex, rotates the tablet and returns to the original phone window. It checks that each drag moves only the intended vertex, the polygon ring stays closed, and the edited coordinates survive rotation and resizing. On the tablet, Undo restores the exact polygon from before the tablet drag. After returning to the phone window, a second Undo restores the original three-vertex polygon, and a third Undo removes the last added vertex. The check also verifies that editing controls remain visible and the home form column adapts to the window. The hosted gate passed with Field `14ec131` and Honua Server `ea127fc`. The artifact's `adaptive` folder contains screenshots, control bounds and exported GeoJSON. [Passing Android run](https://github.com/honua-io/honua-field/actions/runs/46236691364) · [Phone and tablet artifact](https://github.com/honua-io/honua-field/actions/runs/46236691364/artifacts/15300987020)

The adaptive geometry gate also exercises polygon validity on phone and tablet.
With the emulator offline, it exports a four-vertex polygon, drags one vertex
across the opposite edge, and checks that Field shows a warning and blocks
export. After Undo, the exported ring must match every coordinate of the
original, including its closing position.

On November 27, 2026, the local Android emulator passed the resize and Undo checks using the signed APK from the offline-basemap change. The **Check offline area** control remained accessible in both phone and tablet orientations. The test compared the polygon coordinates after each rotation and resize, then verified Undo on the phone. [Signed APK build](https://github.com/honua-io/honua-field/actions/runs/46039617686) · [Test revision and APK digest](https://github.com/honua-io/honua-field/pull/212)

The GPS geometry check uses a fresh local store on the installed candidate. It grants Android location permission, injects fresh location fixes through the emulator console, waits for the three-fix average, and verifies that Done returns a Point within 0.0001° of the injected coordinates. The `gps-geometry` artifact folder contains the screenshot and returned GeoJSON. This exercises the Android location and capture flow with mock fixes. Unit tests exercise stale and inaccurate fixes. In a local run with the signed candidate APK, the emulator supplied longitude −122.4194 and latitude 37.7749. Field returned `[-122.41939833333333, 37.7749]`. Physical receiver accuracy is tracked separately. [Hosted Android run](https://github.com/honua-io/honua-field/actions/runs/46036690515) · [GPS screenshot and coordinates](https://github.com/honua-io/honua-field/actions/runs/46036690515/artifacts/15218964014)

Run the same check after installing the signed candidate APK on an unlocked disposable emulator:

```bash
python3 scripts/e2e/check-gps-geometry.py emulator-5554 ./gps-geometry-report
```

A separate local Android check typed `field27` into the sample inspection’s Site name. The unsaved answer stayed visible through phone landscape, tablet portrait, tablet landscape and the return to phone portrait. At 240 dpi the entry was 492 pixels wide on the portrait phone and 1,032 pixels wide in both tablet orientations.

A local Records check loaded 175 drafts, five outbox records and five sent records. On a portrait phone and a landscape tablet, the tester scrolled through all three groups and opened the edit history for the last sent record.

The [hosted Android run](https://github.com/honua-io/honua-field/actions/runs/45895394432) passed the installed .NET 10 to .NET 11 upgrade (versionCode 3 to 4), encryption-key recovery, receipt replay, rejection correction and adaptive geometry checks. For each submission scenario, Honua Server returned exactly one feature, one accepted receipt, two repeat rows and the expected attachment checksum. The [run artifact](https://github.com/honua-io/honua-field/actions/runs/45895394432/artifacts/15155210669) contains the matching upgrade snapshots, device screenshots, both server readbacks and the correction ledger.

The offline snapping check reopens the persisted published-form draft with its server route disconnected and reads the GPS label. It submits the draft to the outbox and restarts Field before opening Geometry. Two taps at the same zoom and same offset from the canvas center produce exported points, first with snapping off and then with it enabled. The snapped point must match the saved GPS label at its displayed precision and the independently queried accepted feature after reconnection. The unsnapped point must differ from the saved position, and Undo must clear the snapped point. The `offline-saved-point-snap.json` report records both taps and exports, the draft position and the server readback. The adaptive check also verifies the snapping control’s bounds on phone and tablet.

The published geopoint editor offers **Capture current location** and **Pick location on map**. The map opens on the saved answer. **Apply location** writes the selected point into the form, and **Cancel** keeps the previous answer and GPS accuracy. The receipt-replay job reopens a saved draft offline on phone and tablet, applies snapped and unsnapped points, and compares the submitted position with the accepted feature at the five decimal places shown in Field. Its artifacts include the picker results and server coordinates.

The [installed Android run](https://github.com/honua-io/honua-field/actions/runs/46240736989) verified offline snapping on the phone emulator. The exported coordinate changed from `[-157.80997854232788, 21.310001249410263]` with snapping off to `[-157.81, 21.309998333333333]` with snapping enabled. The snapped point matched the persisted GPS location at the displayed precision, and the independent Honua Server query returned the exact snapped coordinate. The adaptive run passed on both form factors in portrait and landscape. The [run artifact](https://github.com/honua-io/honua-field/actions/runs/46240736989/artifacts/15302644220) contains the recorded taps, exports, server readback and adaptive control bounds.

The downloaded geometry check queries a seeded polygon directly from Honua
Server, then downloads it through the installed app on Android phone and tablet
layouts. On each layout the check removes the device’s server forwarding and
restarts the app before drawing a line. It compares the full exported coordinates
for a nearby tap, an edge drag and Undo against the server ring and the
corresponding gestures with snapping off. It also checks that the snapshot
does not appear after changing layers. The gate records the server ring and
both layouts’ exports in `downloaded-snap/downloaded-snap.json` alongside
screenshots of the snapped edge.


## Ordinary feature photos on Android

The installed app picks a fixture image from the Android gallery in airplane mode, submits the inspection to the outbox and restarts Field. Before reconnecting, the gate verifies the server has no matching feature. After sync, the gate compares the server attachment against the JPEG saved by Field. It restarts Field again, verifies the record is Sent and checks that the feature and attachment IDs stay the same.

All four Maestro phases passed with Field `eae4e68` and Honua Server `1c59eb2`. The layer-scoped worker synced one feature and one attachment. The downloaded JPEG matched all 952 bytes of Field’s private copy. The artifact contains the Field, Server and harness revisions, installed APK checksum and JUnit results. [Workflow run](https://github.com/honua-io/honua-field/actions/runs/46118802646) · [Hosted artifact](https://github.com/honua-io/honua-field/actions/runs/46118802646/artifacts/15252944002) · [Trunk server readback](ordinary-photo-android-trunk.json)

A locally installed Debug APK at Field `aae54ed` and Honua Server `ea127fc` passed the same four Maestro phases. The fixture returned one feature and one 952-byte attachment that matched Field’s saved JPEG. [Staged server readback](ordinary-photo-android.json)

The [published Android workflow](../../../.github/workflows/published-android.yml) builds the Debug APK, installs Maestro and runs the [gate](../../../.github/workflows/run-published-android-gate.sh). The gate starts the pinned Server with PostGIS and local attachment storage, seeds `mobile_offline_demo/Offline Field Sites` (layer `68910`) with attachments enabled, and creates the layer-scoped worker key. The Debug override uses Geo gRPC for feature edits and resumable photo uploads. The relay forwards those requests to the server's HTTP/2 listener on port `5190`. A separate HTTP/1 listener on port `5189` serves signed attachment downloads and the independent verification client.

The installed recovery scenario uses a deterministic image that Field saves as a 1,467,018-byte JPEG. The test relay withholds the accepted second chunk reply. After Field restarts, Begin returns offset 524,288 for the same session, and Field sends the remaining bytes. Field saves that session in its outbox before Commit. The relay withholds the first successful Commit reply, then Field restarts and retries Commit for the saved session. The server returns the same attachment ID, size, and SHA-256. The gate checks that the app made one feature edit and sent no Begin or chunk requests after the first Commit. Independent server readback confirms one feature and one attachment with bytes identical to the locally retained JPEG.

Field owns the encrypted outbox, local photo retention and restart recovery. It calls the public `HonuaGrpcClient` API in `Honua.Sdk.Grpc` for Begin, chunk writes and Commit. If the server reports that the saved session is missing or expired, Field looks for a unique attachment with the original filename, size and SHA-256. Core tests cover that lookup.

The `published-android-results` artifact contains the eight Maestro phase reports, sanitized request counts in `ordinary-photo/edit-transport.json`, the replay trace in `ordinary-photo/upload-resume.json` and the independent readback and revisions in `ordinary-photo/server-readback.json`. The full Android gate passed with Field `14ec131` and Honua Server `ea127fc`. The earlier candidate also passed all eight photo phases. [Passing Android run](https://github.com/honua-io/honua-field/actions/runs/46236691364) · [Passing artifact](https://github.com/honua-io/honua-field/actions/runs/46236691364/artifacts/15300987020) · [Earlier candidate artifact](https://github.com/honua-io/honua-field/actions/runs/46235420650/artifacts/15301020742)

### Android Outbox replay after reconnect

The [background Outbox gate](../../../scripts/e2e/run-background-outbox-android.py) uses the installed app to queue a GPS fix, a photo and a hand-drawn signature offline. It backgrounds Field, ends its process with Android's `am kill` and restores networking from outside the app. WorkManager can start the app process without opening its activity. The gate checks that the original Honua Server received one feature and both original media files before it opens Field to check Sent.

The `background-outbox/background-readback.json` artifact includes the recorded GPS point, media checksums and native Geo gRPC request counts. The gate checks for duplicate features and attachments after Field opens again.

On a physical Google Pixel 8 running Android 15 in AWS Device Farm, the trunk Release APK reported camera capture was unavailable. The signed arm64 Debug APK with the Android camera intent visibility query opened Google Camera and saved a JPEG. The same offline inspection included a drawn PNG signature and a location returned by Android's native location API. Device Farm's controller held mock-location permission and the device denied provider inspection. Genuine GNSS remains unverified. [Physical device readback](background-outbox-android-physical.json)

For the physical retest, install the Debug APK on a disposable device and configure the seeded Server and Android Outbox override as in the background Outbox gate. Use a unique site name, put the device in airplane mode, turn off Wi-Fi and check that `adb shell ip route` is empty. In Sample Inspection Demo, enter a site name and status, choose **Add photo → Take photo**, save a signature, capture location and submit. Check **Outbox 1** in Sync and query the fixture by site name to confirm zero matches. Extract Field's original JPEG and PNG from `files/media` with `adb exec-out run-as io.honua.collect cat <path>` for the byte comparison.

Keep Settings visible and end the Field process with `adb shell am kill io.honua.collect`. On this run, that command left the process alive, so the Debug APK allowed Android's same-UID process signal. Check that `pidof io.honua.collect` returns no PID before turning airplane mode off and enabling Wi-Fi.

```bash
adb shell input keyevent KEYCODE_HOME
adb shell am start -W -a android.settings.SETTINGS
adb shell 'pid=$(pidof io.honua.collect); if [ -n "$pid" ]; then run-as io.honua.collect kill -9 "$pid"; fi'
adb shell 'pidof io.honua.collect || true'
adb shell 'cmd connectivity airplane-mode disable; svc wifi enable'
```

With Settings still visible, reuse the gate's `fixture_readback` to compare the stored geometry with the location shown in Field and both downloaded attachments with the saved device files. Use `verify_transport` against the fixture log from the capture start to check the exact native edit and upload counts. Open Field only after those checks, verify **Sent 1**, and repeat readback to check that the feature and attachment IDs and bytes stay the same.

### Switching servers with ordinary inspections queued

The [Android replay scope gate](../../../scripts/e2e/run-ordinary-scope-android.py) captures a feature offline, restarts Field against a second reachable server address and attempts sync. It repeats the check with a photo inspection added to the queue. Both addresses serve the same fixture data and accept the same worker credential, so a misdirected write would succeed. The gate checks the server log for feature and attachment writes and independently queries the fixture for both captures.

After restoring the original address, the gate syncs, restarts Field and verifies two distinct features, one attachment and the downloaded JPEG bytes. The Android artifact records the two blocked attempts in `ordinary-scope/blocked-1.json` and `ordinary-scope/blocked-2.json`, and the resulting server objects in `ordinary-scope/server-readback.json`.

To run just the photo scenario against an equivalently seeded fixture, put Python 3.11+, Java, `adb`, `curl`, `jq` and Maestro 2.12.1 on PATH. Install the Debug APK on a disposable emulator, clear its Field sandbox and start with airplane mode off. Use the same display size and density as the gate (822×1782 at 320 dpi). Start a dedicated seeded server in Development with the following environment settings and append its console output to the log passed to the harness. Run the photo scenario without other edit traffic on the fixture. The harness toggles airplane mode and uses `adb reverse` for both ports. Only the worker key goes to the emulator.

```bash
export HONUA_E2E_HTTP_PORT=5189 HONUA_E2E_GRPC_PORT=5190
export ASPNETCORE_ENVIRONMENT=Development
export Kestrel__Endpoints__Http__Url="http://127.0.0.1:$HONUA_E2E_HTTP_PORT"
export Kestrel__Endpoints__Http__Protocols=Http1
export Kestrel__Endpoints__Grpc__Url="http://127.0.0.1:$HONUA_E2E_GRPC_PORT"
export Kestrel__Endpoints__Grpc__Protocols=Http2
export Logging__LogLevel__Default=Information HONUA_BENCHMARK_QUIET_LOGS=false
/path/to/Honua.Server >> /tmp/field-photo-server.log 2>&1 &

scripts/e2e/create-fixture-worker.sh "http://127.0.0.1:$HONUA_E2E_HTTP_PORT" /path/to/fixture-admin-key \
  "mobile_offline_demo/Offline Field Sites" /path/to/worker-key
python3 scripts/e2e/run-ordinary-photo-android.py emulator-5554 /tmp/field-photo-results \
  /path/to/worker-key --server-log /tmp/field-photo-server.log
```

For the lost-reply scenario, install the relay's pinned dependencies in a virtual environment and rerun the last command with that environment's Python and `--resumable`:

```bash
python3 -m venv /tmp/field-upload-venv
/tmp/field-upload-venv/bin/python -m pip install --require-hashes --only-binary=:all: \
  --requirement scripts/e2e/fixtures/native-upload-python-requirements.txt
/tmp/field-upload-venv/bin/python scripts/e2e/run-ordinary-photo-android.py emulator-5554 \
  /tmp/field-photo-resume-results /path/to/worker-key --server-log /tmp/field-photo-server.log --resumable
```

The [live GeoServices test](../../../tests/Honua.Field.Core.Tests/Sync/FeatureSyncE2ETests.cs) covers a dropped upload acknowledgment. After the server stores the photo and the reply is lost, the test reopens the encrypted store, verifies the remote attachment and confirms that the original feature lists one attachment and Field made only one upload request.

## iPhone and iPad geometry

The [Apple workflow](../../../.github/workflows/field-apple.yml) builds Field for the iOS simulator and Mac Catalyst. Separate iPhone and iPad jobs check the app bundle's camera, microphone, photo-library and location permission descriptions before running Maestro. On iOS 27.2, both simulators displayed the empty Drafts, Outbox and Sent groups, captured a polygon, showed its GeoJSON and undid the last vertex. The [iPhone 18 Pro artifact](https://github.com/honua-io/honua-field/actions/runs/45895399423/artifacts/15154032425) and [iPad Pro 13-inch (M5) artifact](https://github.com/honua-io/honua-field/actions/runs/45895399423/artifacts/15153613595) contain the JUnit reports and screenshots.

## Published XLSForm iPhone gate

The iPhone workflow runs on a GitHub-hosted Apple silicon Mac (`runs-on: xcode-27`). It creates a fresh iOS 27.2 simulator with Xcode, installs the Field app, and starts Honua Server and PostgreSQL with PostGIS on the same Mac. The simulator reaches the server through a local fault-injection proxy. The archived job log identifies the runner provider and region. [Runner details](https://github.com/honua-io/honua-field/actions/runs/45900913043/job/140186163715#step:1:1)

Both mobile workflows take their Server commit from `scripts/e2e/fixtures/server-revision.txt`. Each hosted `server-readback.json` records the Field and Server commits and verifies that the Server checkout matches that pin.

Maestro downloads the form as a layer-scoped worker, saves a draft offline with two repeat rows and a photo, and resumes it after a cold start. The host publishes the next form version while the draft is offline. During the first sync, a proxy forwards the submission and replaces the successful response with HTTP 503. The outbox must survive another restart. After retry, the gate queries FeatureServer and the receipt table for one feature, one matching attachment and one accepted receipt at the original form version. The `published-ios-results` artifact includes per-stage JUnit results and the readback evidence. [iOS workflow](../../../.github/workflows/published-ios.yml)

### Installed iOS upgrade on AWS

For a physical iPhone, run both the draft and outbox scenarios with the [Appium workbook upgrade runner](../../../scripts/e2e/aws-ios-live/README.md#physical-iphone-qualification). Each requires independent server readback after losing an accepted receipt.

AWS Device Farm also ran two iPhone simulator journeys against Honua Server and PostGIS. Each installed a previous Field build, preserved a draft or queued submission across an in-place update, then synchronized it after version 2 of the XLSForm became available. Each server readback contained one accepted version 1 receipt, two repeat rows and the original photo checksum. The runs used Field revisions `6e3db0b` and `c6551c2`. See the [Device Farm runs and readbacks](https://github.com/honua-io/honua-field/pull/208#issuecomment-7217287017) and the [upgrade harness](https://github.com/honua-io/honua-field/pull/208).

## Previous GeoServices capture run

- **App**: `io.honua.collect` (Release APK) on a KVM-accelerated Android-35 emulator.
- **Server**: prebuilt `honua-server` image, Development env, on `:18080`, backed by
  PostGIS. Editable layer `mobile_offline_demo` / `68910` ("Offline Field Sites")
  seeded from `tests/seed/mobile-offline-demo-v1.sql` and exposed via an activated
  Metadata-v2 snapshot.
- **Transport**: `GeoServicesFeatureSync` posts the captured `FieldRecord` to the
  GeoServices Feature Server `applyEdits` endpoint (record values → attributes,
  `Location` → point geometry). The emulator reaches the host at `10.0.2.2:18080`.

## Run (one captured submission)

1. App renders the dynamic **Field Site** form (`01-form.png`).
2. Entered Site name `EMU-3649-SITE`, picked Status `New` (`02-filled.png`); Submit enables.
3. Submit → `GeoServicesFeatureSync` POSTs `applyEdits`; the app shows
   **"Synced to server — objectId 6892005"** (`03-synced.png`).
4. The row is in Postgres:

   ```
   objectid   | 6892005
   layer_id   | 68910
   geom       | POINT(-157.81 21.31)
   attributes | {"status": "new", "site_name": "EMU-3649-SITE"}
   ```

   and reads back through the Feature Server query by `site_name`.

## Automated counterpart

`tests/Honua.Field.Core.Tests/Sync/FeatureSyncE2ETests.cs` performs the same
capture → `applyEdits` → read-back assertion against a running server (opt-in via
`HONUA_E2E_SERVER` / `HONUA_E2E_APIKEY`), so the path is regression-testable
without the emulator. `GeoServicesFeatureSync` itself has unit tests for the
request shape and response parsing.

## Comprehensive scenario coverage

The [live GeoServices tests](../../../tests/Honua.Field.Core.Tests/Sync/FeatureSyncE2ETests.cs) run against seeded layer `68910` when `HONUA_E2E_SERVER` is set.

| Operation | What the live test checks |
| --- | --- |
| Add, update and delete | Geometry and typed attributes survive an add and readback. Updates change the saved attributes and deletes remove the feature. |
| Missing feature or credentials | Updating a missing feature returns a rejection, deleting it again succeeds, and submitting without credentials leaves the server unchanged. |
| Batch and concurrent edits | Each batch result identifies its feature. Twelve concurrent adds get distinct IDs, and ten updates to one feature complete after retries. Two independent captures with identical answers produce distinct rows. |
| Lost feature acknowledgement | After the server commits an add and the reply is lost, reopening the store and recovering the receipt leaves one feature. |
| Photo upload | Listing and downloading the attachment returns the expected metadata and original photo bytes. |
| Lost photo acknowledgement | After the server stores the photo and the reply is lost, Field reopens the encrypted store and verifies the attachment. The test counts features and attachments to detect duplicates. |

The server can return error code 1000 for both transient write contention and a missing feature. Field uses the error message to decide whether to retry. The tests also account for integer attributes returned as strings from server JSONB storage.

The [live Geo gRPC tests](../../../tests/Honua.Field.Core.Tests/Sync/FeatureSyncE2ETests.Grpc.cs) use both fixture listeners and the seeded layer's GlobalID field. For a single add and a batch add, they inspect the HTTP/2 request, including the scoped idempotency key and client GlobalIDs, then drop a successful server receipt. They reopen the encrypted Outbox, verify the entries are held for server verification, and query the server independently to check the stored object IDs and GlobalIDs. The separate Web Mercator fixture (layer `68930`) verifies that a WGS84 capture takes the REST path for both single and batch writes (keeping Geo gRPC unused); against newer servers that project edits (`ConvertEditGeometryToLayerWkbAsync`) it reads back the persisted EPSG:3857 coordinates and cleans up the rows, while against older pinned servers it verifies the spatial reference rejection leaves the layer empty.

```bash
HONUA_E2E_SERVER="http://127.0.0.1:$HONUA_E2E_HTTP_PORT" \
HONUA_E2E_GRPC_SERVER="http://127.0.0.1:$HONUA_E2E_GRPC_PORT" \
HONUA_E2E_APIKEY="$(cat /path/to/fixture-admin-key)" \
  dotnet test tests/Honua.Field.Core.Tests --filter FullyQualifiedName~FeatureSyncE2ETests
```

Bring the stack up/down with `scripts/e2e/up.sh` / `scripts/e2e/down.sh`.

### AWS Device Farm native smoke

Run the Records and geometry journey on a Device Farm phone or tablet. Use a fresh device session and an installable Android APK or iOS IPA built for the selected device architecture. For a physical iPhone or iPad, supply a device-signed IPA. For an iOS simulator, use the simulator artifact from the Field on Apple platforms workflow. Use Python 3.11 or newer and an AWS profile with Device Farm project, device, upload and remote session permissions in us-west-2.

```sh
python3 -m venv .venv-devicefarm
.venv-devicefarm/bin/pip install boto3==1.44.12 Appium-Python-Client==6.5.0 requests==2.34.2
.venv-devicefarm/bin/python scripts/e2e/run-devicefarm-smoke.py \
  --project-arn "$DEVICEFARM_PROJECT_ARN" --device-arn "$DEVICEFARM_DEVICE_ARN" \
  --app "$FIELD_APP" --revision "$FIELD_COMMIT" --output "$NEW_EVIDENCE_DIR"
```

The runner uploads that binary, waits for a device, verifies the three empty record groups, captures a point, checks the GeoJSON and undoes the edit. It records the binary digest, device, OS, session ARN, outcome and screenshots, then stops the session. Device Farm accounts meter device minutes. For workbook publication, disconnected capture, in-place upgrades and server-side receipt verification, run the published Android and iOS gates above.

### AWS physical Android in-place update

Use two APKs for `io.honua.collect` signed with the same certificate. The previous build must include **Sample Inspection Demo** and the candidate must have a higher Android version code. Use the following commands from the Field repository to build the test bundle. The device must be able to launch both APKs.

```sh
bundle=$(mktemp -d)
mkdir -p "$bundle/tests"
cp "$CANDIDATE_APK" "$bundle/candidate.apk"
cp scripts/e2e/run-installed-android-upgrade.py "$bundle/"
cp scripts/e2e/devicefarm/test_android_upgrade.py "$bundle/tests/"
echo 'pytest==8.4.2' > "$bundle/requirements.txt"
python3 -m pip download --only-binary=:all: -r "$bundle/requirements.txt" -d "$bundle/wheelhouse"
(cd "$bundle" && zip -qr "$bundle/field-upgrade.zip" candidate.apk tests run-installed-android-upgrade.py requirements.txt wheelhouse)
```

Schedule a Device Farm Android custom-environment run in `us-west-2`. Select the previous APK as the app, `field-upgrade.zip` as the Appium Python package, and `scripts/e2e/devicefarm/android-upgrade.yml` as the test spec. Select a physical device and set `executionConfiguration.skipAppResign` to `true` so Android can verify the update against the original signer.

The test saves one inspection on the previous build, updates it with `adb install -r`, and reopens Records on the same device. Download the customer artifacts for both screenshots and `upgrade.json`, which includes the installed APK digests, version codes, Android app UID, Outbox record ID and run ARN. The published-workbook tests above cover attachment bytes and server receipts.

On November 27, 2026 UTC, a physical Pixel 8 running Android 15 passed the update from build 4 (`6e3db0b`) to build 5 (`3662201`). Both APKs used the same verification key. Android retained the app UID and the original 32-character Outbox record ID. AWS Device Farm run `cf27473e-0c2c-4740-a731-b26bc602126d` contains the screenshots and installed APK digests.
