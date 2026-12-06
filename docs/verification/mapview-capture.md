# HonuaMapView capture verification

Field uses the existing raster renderer by default. Build with `-p:FieldMapViewCapture=true` to exercise HonuaMapView on the Geometry page. Both builds use the same provider, disk cache, prefetch policy, account, encrypted Field database and geometry overlay. The raster build includes the raster painter and decoded-image cache. The HonuaMapView build omits those components and reads tile bytes through HonuaMapView. **Done** saves the current vertices and camera for the active deployment, service, layer, form and signed-in principal. **Reopen saved geometry** restores the last capture in that scope after an app restart.

## Reproduce the installed comparison

The **Offline polygon capture with HonuaMapView** workflow builds the two Debug APKs from the same Field commit and runs both on one dedicated Android emulator. By default the workflow downloads all five Mobile packages at the version pinned in `Directory.Packages.props` from NuGet.org, checks their IDs and versions, verifies that the Maps package contains all five target assemblies, and records the SHA-256 of each package. Each build restores into its own package cache.

To compare an upstream CI build, choose `artifact` on a manual run and supply the successful Mobile CI run ID and its full commit SHA together. For PR builds, set `FIELD_MAPVIEW_PACKAGE_SOURCE=artifact` and set `FIELD_MAPVIEW_MOBILE_RUN_ID` and `FIELD_MAPVIEW_MOBILE_SHA` together. Artifact mode uses a short-lived GitHub App token and verifies the build's source tree against the selected commit.

For a dedicated Android handset, install the Android MAUI workload for the SDK in `global.json`, Android SDK tools, ADB, Python 3 and Pillow. Start with Field absent from the handset. The harness switches radios off, seeds the app's private cache using Android's debug-only `run-as`, uninstalls each test APK and restores the original radio settings. Keep the USB connection and screen unlocked. From the Field repository, use a fresh directory for the gallery packages, APKs and results.

```bash
set -euo pipefail
scratch=$(mktemp -d)
python3 scripts/e2e/mapview-candidate-feed.py --published "$scratch/feed" "$scratch/mapview.config" > "$scratch/package-sha256.txt"
git worktree add --detach "$scratch/legacy" HEAD
git worktree add --detach "$scratch/mapview" HEAD
git rev-parse HEAD > "$scratch/field-sha.txt"
for renderer in legacy mapview; do
  (
    cd "$scratch/$renderer"
    extra=()
    if [[ "$renderer" == mapview ]]; then
      extra=(-p:FieldMapViewCapture=true "-p:RestoreConfigFile=$scratch/mapview.config")
    fi
    export NUGET_PACKAGES="$scratch/$renderer-packages"
    dotnet build src/Honua.Field.App/Honua.Field.App.csproj -f net11.0-android -c Debug -t:SignAndroidPackage \
      -p:AndroidPackageFormats=apk -p:AndroidKeyStore=false -p:EmbedAssembliesIntoApk=true \
      -p:RuntimeIdentifier=android-arm64 "${extra[@]}"
    cp src/Honua.Field.App/bin/Debug/net11.0-android/android-arm64/*-Signed.apk "$scratch/$renderer.apk"
  ) || exit 1
done
python3 scripts/e2e/check-offline-mapview-capture.py --serial "$ANDROID_SERIAL" \
  --legacy-apk "$scratch/legacy.apk" --mapview-apk "$scratch/mapview.apk" --report "$scratch/device"
```

Use the ABI reported by `adb -s "$ANDROID_SERIAL" shell getprop ro.product.cpu.abi` when building APKs. The example uses an arm64 handset. The hosted workflow uses `android-x64`.

## Interpret the evidence

The gate requires visible seeded raster tiles and an editable three-vertex polygon with radios disabled. It drags one vertex, pans without moving the geometry, saves, force-stops Field and reopens the polygon. It checks closed GeoJSON rings, the unchanged vertices and the independently projected touch coordinates before and after restart. The harness checks the source and SHA-256 of each visible tile in the SQLite cache, then moves the legacy PNG directory out of its lookup path before restarting Field. It checks the reopened tile markers against both SQLite snapshots. The report records each installed APK hash alongside the device build fingerprint and WebView version. Its `fixture.json` records the hashes of the coordinate-marked PNGs read back from the app’s private directory before launch. The `*-pixels.json` files identify which tile markers appeared inside the Geometry canvas from the first render through reopening. The report also includes observed legacy PNG opens and the coordinates and hashes of any migrated SQLite rows. The harness exercises each APK on a clean device, records setup or cleanup failures, and requires both variants to pass.

Each renderer gets the same six pan gestures and six vertex drags. `device/results.json` reports app-window frames per second, p95 frame duration, window jank percentage (>16.67 ms 60 Hz budget), `gfxinfo` jank summary when present, and app-process proportional set size (KiB). Android’s frame history is sampled after each swipe. Throughput counts unique window frames during each complete swipe and divides by the combined swipe duration. Android monotonic log markers bracket each input command, including stalls at its start and end. Raw per-swipe timings, app and device memory, the process listing and ActivityManager service bindings accompany the report. The harness reports PSS separately for WebView processes that descend from Field, carry its package name or have a Field service binding. It records missing renderer/GPU attribution and avoids charging unrelated processes to Field. Window frame throughput measures the app window, including the overlay. Compare the two APKs on the same device with the same display settings, thermal state and WebView version. Repeats can help distinguish a consistent gap to the 60 fps drag target from run-to-run variation. Record separate offline interaction and performance results for each platform before using its measurements to decide whether to enable the flag there.

## Android emulator results, December 6, 2026 (`Honua.Mobile 0.1.0-alpha.5` + `#287`/`#296`/`#299`/`#303`)

Hosted Android 13 x86_64 (`sdk_gphone64_x86_64`, `1440 × 3040` at 640 dpi, ANGLE/Vulkan SwiftShader) runs after landing ref-counted tile leases, viewport-culled snap rendering, 30 Hz coalesced tile invalidations (`#287`), bounded SQLite LRU (`#296`), `Honua.Mobile 0.1.0-alpha.5` pooled SQLCipher/tile-store/router catalog caching (`#299`), and zero-write hot tile reads + zero-alloc `ref struct TileLease` + `HonuaMapView` double-invalidation removal (`#303`):

| Measurement (SwiftShader emulator) | Dec 1 baseline (default / MapView) | Trunk `02e4ac70` ([run 47709107473](https://github.com/honua-io/honua-field/actions/runs/47709107473)) | PR `#303` ([run 47710577693](https://github.com/honua-io/honua-field/actions/runs/47710577693)) |
| --- | ---: | ---: | ---: |
| Pan throughput (app-window fps) | 14.38 / 9.74 | 33.31 / 28.66 | 23.58 / 20.85 |
| Pan p95 window frame (ms) | 301.60 / 685.59 | 107.54 / 166.84 | 183.47 / 200.26 |
| Pan `gfxinfo` janky frames (%) | 100% / — | 68.2% / 88.9% | 86.6% / 98.9% |
| Vertex drag throughput (app-window fps) | 12.05 / 9.85 | 24.74 / 27.86 | 18.56 / 18.96 |
| Vertex drag p95 window frame (ms) | 276.12 / 432.02 | 100.10 / 85.54 | 120.48 / 133.50 |
| Field process PSS (KiB) | 396,277 / 440,596 | 383,072 / 491,338 | 315,186 / 498,076 |
| UI `DrawStart → SyncQueued` p50 (ms) | — | 1.19 / 1.04 | 1.57 / 1.35 |

Phase-level `framestats` analysis confirms the emulator ceiling is software GPU rasterization rather than managed UI code: `DrawStart → SyncQueued` completes in 1.04–1.57 ms p50, whereas `IssueDrawCommandsStart → SwapBuffers` (15–38 ms p50), `SwapBuffers → FrameCompleted` (15–25 ms p50), and resulting `RenderThread`/vsync backpressure account for >85% of total frame duration on SwiftShader. The Pixel 8 hardware measurements below show sub-22 ms p95 on a real GPU.

## Android emulator baseline, December 1, 2026

Both signed Debug APKs displayed the cached raster, saved the edited polygon after panning, and reopened the identical closed ring after a force-stop with Wi-Fi off and no default network. A second vertex drag reached its independently projected position after restart. Each build retained six source-specific tiles. The comparison used the same Field app sources, with the compatibility painter excluded from the opt-in APK, on Android 13 x86_64 with a 1440 × 3040 display, 640 dpi and WebView 109.0.5414.123. On that emulator, `adb shell dumpsys SurfaceFlinger` reported ANGLE with the Vulkan SwiftShader Device (Subzero) backend.

| Measurement | Default alpha.2 | HonuaMapView alpha.3 |
| --- | ---: | ---: |
| Pan throughput (app-window fps) | 14.38 | 9.74 |
| Vertex drag throughput (app-window fps) | 12.05 | 9.85 |
| 95th-percentile window frame during pan (ms) | 301.60 | 685.59 |
| 95th-percentile window frame during vertex drag (ms) | 276.12 | 432.02 |
| Field process PSS (KiB) | 396,277 | 440,596 |
| Separately observed Field-bound WebView sandbox PSS (KiB) | No process observed | 50,967 |

Android did not expose a separately attributable GPU process. The local Maps package contained neutral and Android assemblies and had SHA-256 `3d1b0dd261f7494da7eb3b8b54e55b82e475fc87d2a449efeacf628ec7ffe557`. The initial hosted CI comparison used the five-target Maps package from the pinned upstream run. In an earlier local comparison the default and opt-in paths reached 5.21 and 9.47 vertex-drag fps respectively. Both comparisons missed the 60 fps target. The subsequent handset measurements appear below.

## Pixel 8 device run, December 1, 2026

The first run on Android 15 stopped during the default alpha.2 test. Its 1080 × 2400 screenshot showed the compatibility renderer’s gray placeholder across 1,288,613 of the 1,307,778 map-canvas pixels and zero seeded blue pixels. This run ended before alpha.3 launched or either renderer produced performance measurements. Its artifacts did not establish whether the fixture had reached the app’s cache. The updated harness verifies the fixture on the device before launch and captures evidence for each APK independently. [Device Farm run](https://us-west-2.console.aws.amazon.com/devicefarm/home?region=us-west-2#/mobile/projects/afe2be56-2a71-433e-8d74-1b0354523ff2/runs/925684ee-c45a-4582-8d24-250e0f9e7b44)

The repeat ran both signed APKs on the same physical Pixel 8 (Android 15, arm64). The candidate used the five-target Maps package from upstream Mobile CI. Each APK verified all 121 fixture tiles on the device, migrated nine into SQLite, and reopened the saved polygon with the legacy PNG directory removed, airplane mode on, Wi-Fi off and no default network. Each APK also accepted a second vertex edit after restart. The run consumed 5.2 metered device-minutes. [Physical comparison and artifacts](https://github.com/honua-io/honua-field/pull/253#issuecomment-7323617532)

| Measurement | Default alpha.2 | HonuaMapView alpha.3 |
| --- | ---: | ---: |
| Pan throughput over the full gesture (app-window fps) | 55.39 | 55.84 |
| Vertex drag throughput over the full gesture (app-window fps) | 36.49 | 36.04 |
| 95th-percentile window frame during pan (ms) | 21.21 | 12.53 |
| 95th-percentile window frame during vertex drag (ms) | 16.86 | 18.92 |
| Field process PSS (KiB) | 513,037 | 636,054 |
| Separately observed Field-bound WebView sandbox PSS (KiB) | No process observed | 106,299 |

All twelve vertex drags had a 216–233 ms gap between the first two app-window frames. The scripted swipe takes about 220 ms to cross the editor's shared 12 DIP movement threshold. After that initial gap the window frames arrived at 60.09 Hz for alpha.2 and 60.10 Hz for alpha.3. The frame timestamps measure app-window activity. They do not establish when the display presented the vertex. Whole-gesture throughput remains below the 60 fps target on this handset, and the candidate used more memory. Field keeps HonuaMapView opt-in. [Physical comparison and artifacts](https://github.com/honua-io/honua-field/pull/253#issuecomment-7323617532)
