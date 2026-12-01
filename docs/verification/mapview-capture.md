# HonuaMapView capture verification

Field uses the existing raster renderer by default. Build with `-p:FieldMapViewCapture=true` to exercise HonuaMapView on the Geometry page. Both builds use the same provider, disk cache, prefetch policy, account, encrypted Field database and geometry overlay. The default Mobile alpha.2 build includes the raster painter and decoded-image cache. The alpha.3 build omits those components and reads tile bytes through HonuaMapView. **Done** saves the current vertices and camera for the active deployment, service, layer, form and signed-in principal. **Reopen saved geometry** restores the last capture in that scope after an app restart.

## Reproduce the installed comparison

The **Offline polygon capture with HonuaMapView** workflow builds the two Debug APKs from the same Field commit and runs both on one dedicated Android emulator. For artifact builds a manual run accepts the successful Mobile CI run ID and its full commit SHA. PR runs accept repository variables `FIELD_MAPVIEW_MOBILE_RUN_ID` and `FIELD_MAPVIEW_MOBILE_SHA`. The default pair pins Mobile CI run `46718455441` at commit `a72982183073b8bd14e8ddc8e90e1868322a6027`. Override the run and SHA together. The coordinated Mobile repository is public. The workflow mints a short-lived GitHub App token scoped to reading Actions artifacts from `honua-mobile`. The artifact records the commit actually checked out by Mobile CI. If CI built a synthetic PR merge, the workflow verifies that its Git source tree matches the pinned commit. The workflow downloads the five `0.1.0-alpha.3` packages from `mobile-mapview-candidate`, records their hashes and restores from isolated package caches.

Once the exact train has been published, choose `nuget.org` as the manual package source or set the repository variable `FIELD_MAPVIEW_PACKAGE_SOURCE=nuget.org`. This downloads the five exact packages from the NuGet gallery, verifies their IDs, versions and the five Maps target assemblies, and records their hashes. For a local run from that source, replace the Mobile artifact retrieval and verification commands below with `python3 scripts/e2e/mapview-candidate-feed.py --published "$scratch/feed" "$scratch/mapview.config" > "$scratch/package-sha256.txt"`.

For a dedicated Android handset, install the Android MAUI workload for the SDK in `global.json`, Android SDK tools, ADB, Python 3 and Pillow. Start with Field absent from the handset. The harness switches radios off, seeds the app's private cache using Android's debug-only `run-as`, uninstalls each test APK and restores the original radio settings. Keep the USB connection and screen unlocked. From the Field repository, use the same verified artifact as the workflow and a new directory for the run.

```bash
set -euo pipefail
scratch=$(mktemp -d)
repo=honua-io/honua-mobile
gh api "repos/$repo/actions/runs/$MOBILE_RUN_ID" > "$scratch/mobile-run.json"
jq -e --arg sha "$MOBILE_SHA" --arg repo "$repo" \
  '.head_sha == $sha and .head_repository.full_name == $repo and .path == ".github/workflows/ci.yml" and .conclusion == "success"' \
  "$scratch/mobile-run.json"
gh run download "$MOBILE_RUN_ID" --repo "$repo" --name mobile-mapview-candidate --dir "$scratch/feed"
python3 scripts/e2e/mapview-candidate-feed.py --mobile-head-sha "$MOBILE_SHA" "$scratch/feed" "$scratch/mapview.config" > "$scratch/package-sha256.txt"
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

Each renderer gets the same six pan gestures and six vertex drags. `device/results.json` reports app-window frames per second, p95 frame duration and app-process proportional set size (KiB). Android’s frame history is sampled after each swipe. Throughput counts unique window frames during each complete swipe and divides by the combined swipe duration. Android monotonic log markers bracket each input command, including stalls at its start and end. Raw per-swipe timings, app and device memory, the process listing and ActivityManager service bindings accompany the report. The harness reports PSS separately for WebView processes that descend from Field, carry its package name or have a Field service binding. It records missing renderer/GPU attribution and avoids charging unrelated processes to Field. Window frame throughput measures the app window, including the overlay. Compare the two APKs on the same device with the same display settings, thermal state and WebView version. Repeats can help distinguish a consistent gap to the 60 fps drag target from run-to-run variation. Record separate offline interaction and performance results for each platform before using its measurements to decide whether to enable the flag there.

## Android emulator results, December 1, 2026

Both signed Debug APKs displayed the cached raster, saved the edited polygon after panning, and reopened the identical closed ring after a force-stop with Wi-Fi off and no default network. A second vertex drag reached its independently projected position after restart. Each build retained six source-specific tiles. The comparison used the same Field app sources, with the compatibility painter excluded from the opt-in APK, on Android 13 x86_64 with a 1440 × 3040 display, 640 dpi and WebView 109.0.5414.123. On that emulator, `adb shell dumpsys SurfaceFlinger` reported ANGLE with the Vulkan SwiftShader Device (Subzero) backend.

| Measurement | Default alpha.2 | HonuaMapView alpha.3 |
| --- | ---: | ---: |
| Pan throughput (app-window fps) | 14.38 | 9.74 |
| Vertex drag throughput (app-window fps) | 12.05 | 9.85 |
| 95th-percentile window frame during pan (ms) | 301.60 | 685.59 |
| 95th-percentile window frame during vertex drag (ms) | 276.12 | 432.02 |
| Field process PSS (KiB) | 396,277 | 440,596 |
| Separately observed Field-bound WebView sandbox PSS (KiB) | No process observed | 50,967 |

Android did not expose a separately attributable GPU process. The local Maps package contained neutral and Android assemblies and had SHA-256 `3d1b0dd261f7494da7eb3b8b54e55b82e475fc87d2a449efeacf628ec7ffe557`. The CI comparison uses the five-target Maps package from the pinned upstream run. In an earlier local comparison the default and opt-in paths reached 5.21 and 9.47 vertex-drag fps respectively. Both comparisons missed the 60 fps target. The default stays on alpha.2 pending measurements on a target handset.

## Pixel 8 device run, December 1, 2026

The first run on Android 15 stopped during the default alpha.2 test. Its 1080 × 2400 screenshot showed the compatibility renderer’s gray placeholder across 1,288,613 of the 1,307,778 map-canvas pixels and zero seeded blue pixels. This run ended before alpha.3 launched or either renderer produced performance measurements. Its artifacts did not establish whether the fixture had reached the app’s cache. The updated harness verifies the fixture on the device before launch and captures evidence for each APK independently. [Device Farm run](https://us-west-2.console.aws.amazon.com/devicefarm/home?region=us-west-2#/mobile/projects/afe2be56-2a71-433e-8d74-1b0354523ff2/runs/925684ee-c45a-4582-8d24-250e0f9e7b44)
