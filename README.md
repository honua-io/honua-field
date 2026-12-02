# Honua Field

[![CI](https://github.com/honua-io/honua-field/actions/workflows/ci.yml/badge.svg?branch=trunk)](https://github.com/honua-io/honua-field/actions/workflows/ci.yml)
[![CodeQL](https://github.com/honua-io/honua-field/actions/workflows/codeql.yml/badge.svg?branch=trunk)](https://github.com/honua-io/honua-field/actions/workflows/codeql.yml)
[![OpenSSF Scorecard](https://api.securityscorecards.dev/projects/github.com/honua-io/honua-field/badge)](https://scorecard.dev/viewer/?uri=github.com/honua-io/honua-field)
[![License](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)

**Honua Field** is an open-source (Apache 2.0), offline-first mobile field
data collection app, built on the [Honua](https://github.com/honua-io) geospatial platform. Dynamic smart
forms (conditional visibility, calculations, validation, repeatable sections),
encrypted offline storage (SQLCipher), connectivity-aware bidirectional sync
with field-level conflict review, GPS/geometry capture, photo/signature/barcode
capture, bulk export (CSV, GeoJSON, KML, Excel, GeoPackage, Shapefile), and
optional AI-assisted capture. The phone app uses Honua Server’s Geo gRPC
service over HTTP/2 for ordinary feature edits, paged reads and attachments.
For writes that include a captured location, the app verifies EPSG:4326 through
native layer metadata. If it cannot confirm that CRS, it keeps the record
locally for resolution. Published XLSForm submissions use the versioned Forms
API. [Self-hosting guide](docs/self-hosting.md)

On the Geometry screen, drag a line or polygon vertex to move it. If a polygon
crosses itself, Field shows a warning and blocks GeoJSON export, even offline.
Drag a vertex or choose **Undo** to correct the outline, then choose **Done**
to view its GeoJSON. To capture a point or vertex from the device, choose
**Add GPS vertex** to average three fresh fixes with reported accuracy of
25 m or better.

On Android, pair a Bluetooth Classic serial (SPP) GNSS receiver in system
Settings. Enable NMEA GGA and GST output on the receiver and keep the phone
clock accurate. In **Geometry**, choose **Add receiver vertex**, allow
**Nearby devices** when prompted, and select the paired receiver. Field shows
the fix type, estimated horizontal accuracy and HDOP. It accepts one fixed RTK
position at the receiver's measured coordinates when the matching GST
horizontal accuracy is positive and at most 0.10 m and the fix is within five
seconds of the phone's UTC clock. The same capture works for points, lines and
polygons. Cancel, loss of connection or a 25-second timeout leaves the geometry
intact. **Add GPS vertex** remains available for phone GPS. Receiver model
qualification, USB and antenna-height/geoid corrections are tracked in
[Field #36](https://github.com/honua-io/honua-field/issues/36).

## Status

🚧 **Early stage, active development — not yet a GA field app.** The honest
picture, kept current in [ROADMAP.md](ROADMAP.md) and [BACKLOG.md](BACKLOG.md):

- **Solid today:** the platform-neutral `Honua.Field.Core` logic layer (form
  runtime, records, sync, conflicts, export, provenance, …) and the
  `Honua.Field.Presentation` MVVM layer are implemented and unit-tested, with
  coverage gates and mutation testing in CI.
- On the Android emulator, Field downloaded a published XLSForm and captured
  an inspection offline with validation and repeats. A separate feature-layer
  inspection survived a restart in airplane mode with its photo. After sync
  and another restart, Honua Server returned one feature and one byte-matched
  JPEG. The installed recovery scenario also resumes a 1.47 MB JPEG after a
  lost chunk reply and retries the same commit after restart. Server readback
  confirms one attachment, and Field retains the original local JPEG.
  [Android verification](docs/verification/e2e/README.md#published-xlsform-android-gate) · [Photo recovery](docs/verification/e2e/README.md#ordinary-feature-photos-on-android)
- Field places editing controls below the map in narrow windows and beside it
  in wide windows, including a phone turned sideways.
  Rotating or resizing the window preserves the captured vertices. Sign-in and
  inspection forms use a centered, width-limited column on larger displays.
  The Records screen keeps Drafts, Outbox and Sent in a single scrolling list.
  On Android, Undo restored the exact polygon coordinates after drags in
  both phone and tablet windows. [Android phone and tablet evidence](https://github.com/honua-io/honua-field/actions/runs/46236691364/artifacts/15300987020)
- On iPhone and iPad simulators, Field can draw a polygon, show its GeoJSON
  and undo the last vertex. The Apple workflow also builds Mac Catalyst.
  [Phone and tablet verification](docs/verification/e2e/README.md#iphone-and-ipad-geometry)
- In AWS Device Farm, physical iPhone 18 Pro and Pro Max devices running iOS
  27.0 retained an offline XLSForm draft and a queued submission, respectively,
  through an in-place upgrade. After a lost receipt and retry, Honua Server
  returned one feature and the original photo per scenario.
  [Physical iPhone results](https://github.com/honua-io/honua-field/pull/243)
- On a physical Pixel 8, Field captured a camera photo, signature and Android
  location offline. After Android ended the app process, WorkManager synced the
  inspection over Geo gRPC. The server returned one feature and both original
  files. The device's location provider could not be independently verified.
  [Physical Android readback](docs/verification/e2e/background-outbox-android-physical.json)
- The Today prototype simulates the current request contract, which sends the title and asset IDs to dispatch while notes and the sample photo reference stay in the browser.
  [Repeatable phone and tablet capability check](docs/verification/today/README.md#chromium-regression)
- Open device gates include a fresh-install offline draft check on the founder’s
  iPhone, satellite GNSS and external receiver accuracy, and delivery of a
  remote push to an installed app. Geometry work includes extending snapping to
  other capture screens. [iPhone preview steps](docs/mobile-offline-adoption.md#founder-phone-installation) · [Device integration](https://github.com/honua-io/honua-field/issues/35) · [Geometry](https://github.com/honua-io/honua-field/issues/2)
- Enterprise sign-in and Windows device verification remain open.

## Quick start

Install the .NET 11 SDK version pinned in `global.json`. Field restores its NuGet packages from NuGet.org.

The logic and presentation layers build and test with the standard SDK — no
Android toolchain needed:

```bash
dotnet test tests/Honua.Field.Core.Tests/Honua.Field.Core.Tests.csproj
dotnet test tests/Honua.Field.Presentation.Tests/Honua.Field.Presentation.Tests.csproj
```

The opt-in assigned-work pilot can queue a titled request against an asset and
retain local photo references with a versioned inspection completion. Both use
the signed-in worker's encrypted store for replay after reconnect. The Inbox
demo does not expose these commands. [Pilot build switch and API guide](docs/mobile-offline-adoption.md#assigned-work-pilot)

### Run the app on an Android emulator

Building and deploying the MAUI app needs Android SDK tooling and Temurin
JDK 21. Field runs on Android API 24 or newer. On a KVM-accelerated
emulator (`/dev/kvm` must be accessible to your user):

```bash
export JAVA_HOME=$HOME/jdk21 ANDROID_HOME=$HOME/android-sdk
export PATH=$JAVA_HOME/bin:$ANDROID_HOME/platform-tools:$ANDROID_HOME/emulator:$PATH

dotnet workload install maui-android
dotnet build src/Honua.Field.App/Honua.Field.App.csproj -f net11.0-android \
  -t:InstallAndroidDependencies -p:AcceptAndroidSDKLicenses=True \
  -p:AndroidSdkDirectory=$ANDROID_HOME -p:JavaSdkDirectory=$JAVA_HOME

emulator -avd honua -no-window -gpu swiftshader_indirect &
adb wait-for-device

# Debug deploy to the running emulator:
dotnet build src/Honua.Field.App/Honua.Field.App.csproj -f net11.0-android -t:Install \
  -p:AndroidSdkDirectory=$ANDROID_HOME -p:JavaSdkDirectory=$JAVA_HOME \
  -p:AdbTarget="-s emulator-5554"
adb shell monkey -p io.honua.collect -c android.intent.category.LAUNCHER 1
```

For the opt-in HonuaMapView capture build and the two-renderer offline device gate, see the [capture verification guide](docs/verification/mapview-capture.md).

### Local end-to-end server

[`scripts/e2e/up.sh`](scripts/e2e/up.sh) brings up an isolated Honua server +
PostGIS with an editable feature layer on host port `18080`. The bundled
`appsettings.json` contains no cleartext endpoint, and the app no longer permits
cleartext traffic to `10.0.2.2`. To reach the local server from a Debug build,
forward the ports with `adb reverse tcp:18080 tcp:18080` (and `tcp:18081` for
gRPC) and drop an `appsettings.local.json` with
`"server": {"baseUrl": "http://127.0.0.1:18080", "grpcDevelopmentBaseUrl": "http://127.0.0.1:18081"}`
into the app data directory, as the `scripts/e2e` harnesses do. Release builds
ignore the local override. See [`docs/verification/e2e/`](docs/verification/e2e/) and
[`docs/verification/followups/`](docs/verification/followups/) for captured
evidence.

## Every feature is free

Every capability in the app is available to everyone: there are no in-app
editions, license keys, or feature gates. Paid value lives on
[Honua Server](https://github.com/honua-io/honua-server), which is licensed
server-side, and in support.

## Fork and customize

You are welcome to fork Field and make it your own. Apache 2.0 permits
commercial use, modification and redistribution, including under your own brand,
as long as you keep the [LICENSE](LICENSE) and [NOTICE](NOTICE) files. The
"Honua" name and logo are trademarks, so a rebranded build should drop them.

### Rebrand

All branding lives in `src/Honua.Field.App`:

| What | Where |
| --- | --- |
| App name (launcher label) | `<ApplicationTitle>` in `Honua.Field.App.csproj` |
| In-app titles | `Title="Honua Field"` in `AppShell.xaml`, and the title and heading in `MainPage.xaml` |
| Application / bundle id | `<ApplicationId>` (currently `io.honua.collect`) in `Honua.Field.App.csproj`; keep this ID for upgrades of Honua Collect. Give independently branded forks their own reverse-DNS ID |
| Version | `<ApplicationDisplayVersion>` and `<ApplicationVersion>` in `Honua.Field.App.csproj` |
| App icon | `Resources/AppIcon/appicon.svg` (background) and `appiconfg.svg` (foreground); background colour is the `Color` on the `<MauiIcon>` item in the csproj |
| Splash screen | `Resources/Splash/splash.svg` and the `Color` on the `<MauiSplashScreen>` item in the csproj |
| UI colours | `Resources/Styles/Colors.xaml` (`Primary`, `Secondary`, `Tertiary`, …; used by `Styles.xaml` for light and dark themes) and, on Android, `Platforms/Android/Resources/values/colors.xml` |
| Fonts | `Resources/Fonts/` plus the `ConfigureFonts` call in `MauiProgram.cs` |

### Upgrade from Honua Collect

The launcher displays Honua Field. Install it over Honua Collect using the
same distribution signing identity to retain existing app data and credentials.
Run `python3 scripts/check-upgrade-identity.py` to check the source identity, or
pass `--apk Field.apk --previous-apk Collect.apk` with the Android build tools
on PATH to also compare APK identities, version codes and signing certificates.

To exercise an installed upgrade on a fresh Android emulator, supply signed
Debug APKs for Collect 1.0 and Field from the same signing key:

```bash
python3 scripts/e2e/run-installed-android-upgrade.py emulator-5554 Collect.apk Field.apk
```

The harness creates a queued inspection and a separate sketch in Collect,
upgrades in place, opens Field, and checks the app UID, record ID and sketch
hash. Field imports existing records into the Mobile SDK's GeoPackage store in
the same encrypted database file. Related records and history retain their own
tables. The [offline adoption journey](docs/mobile-offline-adoption.md) covers
upgrade checks for drafts, assignments, photos and sync history.

### Server connection

The server is set in configuration, not code:
[`Resources/Raw/appsettings.json`](src/Honua.Field.App/Resources/Raw/appsettings.json)
(`server.baseUrl`, `server.formId`, `server.serviceId`, `server.layerId` and optional
`server.pinnedCertificates`). Users sign in on the Account tab against the configured server. The
[self-hosting guide](docs/self-hosting.md) documents every key.

### Forms

Import the XLSForm workbook against a service layer and publish it on Honua Server.
Set `server.formId` to the published form ID. The
default is `field_site`. Sign in, then tap **Download Latest Form** on the Capture
screen and check the version shown. Tap **Start New Inspection** to collect a
record. Enable offline use when publishing the form so workers can open it after
disconnecting or restarting Field. **Save draft** keeps the inspection in
**Records** with its original form version. **Submit** queues it for upload.

**Sample Inspection Demo** opens the bundled feature-layer form. Sign in before
going offline so Field can associate the inspection with your account. To try
capture, enter a site name, choose a status, and use **Add photo**, **Sign**,
and **Capture current location**. Tap **Submit** to save the inspection to the
outbox. Android WorkManager attempts to send it once a network is available,
even while Field is closed. You can also open **Sync** and tap **Sync now**.
If Honua Server accepts the
feature first, the inspection stays in **Outbox** with the status **Feature
sent. Photos still need sync.** Tap **Sync now** again on the original layer.
If the server refuses the upload because the worker lacks access, restore
access and tap **Sync now** again. If the upload outcome is unknown, Field
checks the attachment name and SHA-256 on the original feature. The inspection
stays in **Outbox** until every photo is confirmed.

If you switch servers, layers or accounts, queued inspections stay in **Outbox**.
Restore the original destination and account to sync. For older inspections
whose original destination or account cannot be verified, use **Export** to
recover the record data as CSV or GeoJSON.
[Sample form](src/Honua.Field.App/SampleForms.cs) · [Photo sync verification](docs/verification/e2e/README.md#ordinary-feature-photos-on-android)

### Basemap

The embedded map defaults to the public OpenStreetMap XYZ raster source.
With the public OpenStreetMap source, **Check offline area** checks tiles already
cached at the current zoom. The public service's policy prohibits offline area
prefetch. For **Download area**, configure a source you operate or license for
offline use in the bundled app settings. Each configured URL template has its own
cache. The app reports ready when every planned tile is readable from disk.
[Basemap configuration and upgrade behavior](docs/mobile-offline-adoption.md) ·
[OpenStreetMap tile usage policy](https://operations.osmfoundation.org/policies/tiles/)

In **Geometry**, tap **Download snap features** while connected to save
points, lines, and polygon boundaries from the configured feature layer. The
download supports up to 5,000 features and 10,000 vertices per deployment,
layer, and account, and stores the snapshot in the SQLCipher database. Reopen Geometry offline and tap **Enable snapping** to use
that snapshot together with points from unassigned published inspections saved
for the active inspection form and account.

At close zoom, drawing or dragging a vertex within 5 meters of a target snaps
to the nearest vertex or edge. **Undo** restores the previous geometry, and GPS
capture uses measured fixes. Export includes the snapped coordinates. Download
again while connected to refresh the layer snapshot.

### Build and distribute your own build

Follow [Quick start](#quick-start) for the toolchain and package feed, then build
a signed, self-contained Android package:

```bash
dotnet publish src/Honua.Field.App/Honua.Field.App.csproj -f net11.0-android -c Release \
  -p:AndroidPackageFormats=apk \
  -p:AndroidKeyStore=true \
  -p:AndroidSigningKeyStore=/path/to/your.keystore \
  -p:AndroidSigningKeyAlias=your-alias \
  -p:AndroidSigningKeyPass=env:ANDROID_KEY_PASS \
  -p:AndroidSigningStorePass=env:ANDROID_STORE_PASS
```

Sideload the resulting `*-Signed.apk` from `bin/Release/net11.0-android/publish/`
with `adb install -r <file>`, distribute it through your MDM, or build an `.aab`
(`-p:AndroidPackageFormats=aab`) for an app store. Without the signing properties
the build signs with the local debug key, which is fine for testing only.
Platform verification is summarized under [Status](#status).

### Not yet configurable

These need a source change today; there is no setting for them yet:

- **Bundled inspection target:** the sample inspection uses the single service
  and layer in `appsettings.json`. Published inspections use the layer bound to the form on Honua Server.
- **Runtime or MDM configuration:** `ManagedAppConfig` exists in Core but is not
  wired into the app, so the server and branding cannot be changed after the build.
- **Tile request User-Agent:** hard-coded in `MauiProgram.cs`.

## Documentation

Hosted platform docs live at [honua.gitbook.io/honuaio](https://honua.gitbook.io/honuaio/).
Repo docs:

| Doc | What it covers |
| --- | --- |
| [Self-hosting guide](docs/self-hosting.md) | Point Field at a self-hosted Honua server (config surface, auth, quickstart). |
| [Android push pilot](docs/android-push.md) | Configure Firebase, enroll a pilot phone and verify notification delivery and tap routing. |
| [GeoServices compatibility matrix](docs/geoservices-compatibility.md) | Supported GeoServices REST behavior, marked honestly with evidence links. |
| [Capability ownership and offline adoption](docs/mobile-offline-adoption.md) | Where XLSForm, sync and capture changes belong, what still needs to move, and how to verify a device upgrade. |
| [Data residency & self-host posture](docs/data-residency-and-self-host.md) | Where records live and how the connection is secured. |
| [Migrating external forms](docs/migration-from-external-forms.md) | XLSForm import and protocol reuse for existing forms and data. |
| [Chain of custody & provenance](docs/chain-of-custody.md) | Ed25519-signed capture manifests: what they prove and current limits. |
| [Public NuGet package qualification](docs/verification/e2e/README.md#public-nuget-package-qualification) | Verify stock and assigned-work pilot restores against NuGet.org. |
| [Device and server verification](docs/verification/e2e/README.md) | Reproduce the Android, iOS and live Honua Server checks and inspect their artifacts. |
| [Mutation testing](docs/mutation-testing.md) | Stryker.NET setup and how the Core mutation score is measured. |

## Related Honua repos

| Repo | Role |
| --- | --- |
| [honua-server](https://github.com/honua-io/honua-server) | The multi-protocol geospatial server Field syncs to (Geo gRPC, FeatureServer and the Forms API). |
| [honua-mobile](https://github.com/honua-io/honua-mobile) | .NET MAUI mobile SDK foundation (transport, GeoPackage offline storage, location) — consumed as `Honua.Mobile.*` packages. |
| [honua-sdk-dotnet](https://github.com/honua-io/honua-sdk-dotnet) | Platform-neutral .NET SDK — consumed as `Honua.Sdk.*` packages. |
| [honua-console](https://github.com/honua-io/honua-console) | Web console for administering the server Field talks to. |
| [honua-helm](https://github.com/honua-io/honua-helm) | Helm chart — the Kubernetes deploy path for a self-hosted server. |

## Security

Please report vulnerabilities privately to **security@honua.io** — see the
[org security policy](https://github.com/honua-io/.github/blob/main/SECURITY.md).
CI runs secret scanning over full git history (gitleaks), a locked-mode
vulnerable-dependency gate, CodeQL, Trivy, and OpenSSF Scorecard. On-device
records are encrypted at rest with SQLCipher.

## License

Honua Field is licensed under the [Apache License, Version 2.0](LICENSE). You
can use, modify, fork and redistribute it, including commercially, provided you
keep the license and [NOTICE](NOTICE). Versions published before this change
remain under the license they were published with.

It is built **on top of** the Honua SDK packages, which are also Apache-2.0 and
are consumed as versioned NuGet packages, never vendored:

| Layer | Repo | License | Role |
| --- | --- | --- | --- |
| `Honua.Sdk.*` | [honua-io/honua-sdk-dotnet](https://github.com/honua-io/honua-sdk-dotnet) | Apache-2.0 | platform-neutral SDK |
| `Honua.Mobile.*` | [honua-io/honua-mobile](https://github.com/honua-io/honua-mobile) | Apache-2.0 | mobile SDK foundation |
| **Honua Field** | this repo | Apache-2.0 | the field app |
