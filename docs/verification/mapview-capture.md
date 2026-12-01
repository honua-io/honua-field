# HonuaMapView capture verification

Field uses the existing raster renderer by default. Build with `-p:FieldMapViewCapture=true` to exercise HonuaMapView on the Geometry page. The candidate uses the same provider, disk cache, prefetch policy, account and encrypted Field database as the default build. **Done** saves the current vertices and camera for the active deployment, service, layer, form and signed-in principal. **Reopen saved geometry** restores the last capture in that scope after an app restart.

## Reproduce the installed comparison

The **Offline polygon capture with HonuaMapView** workflow builds the two Debug APKs from the same Field commit and runs both on one dedicated Android emulator. For artifact builds a manual run accepts the successful Mobile CI run ID and its full commit SHA. PR runs accept repository variables `FIELD_MAPVIEW_MOBILE_RUN_ID` and `FIELD_MAPVIEW_MOBILE_SHA`. The default pair pins Mobile CI run `46680753283` at commit `0e1684243d3777f064d622047ed3c299f2a41043`. Override the run and SHA together. The coordinated Mobile repository is public. If the Field workflow token cannot download cross-repository artifacts, configure `MOBILE_CANDIDATE_READ_TOKEN` with read-only Mobile Actions access. Only the artifact download step receives this credential, before the Field checkout. The workflow downloads the five `0.1.0-alpha.3` packages from `mobile-mapview-candidate`, records their hashes and restores from isolated package caches.

Once the exact train has been published, choose `nuget.org` as the manual package source or set the repository variable `FIELD_MAPVIEW_PACKAGE_SOURCE=nuget.org`. This downloads the five exact packages from the NuGet gallery, verifies their IDs, versions and the five Maps target assemblies, and records their hashes. For a local run from that source, replace the Mobile artifact retrieval and verification commands below with `python3 scripts/e2e/mapview-candidate-feed.py --published "$scratch/feed" "$scratch/mapview.config" > "$scratch/package-sha256.txt"`.

For a dedicated Android handset, install the Android MAUI workload for the SDK in `global.json`, Android SDK tools, ADB, Python 3 and Pillow. Start with Field absent from the handset. The harness switches radios off, seeds the app's private cache using Android's debug-only `run-as`, uninstalls each test APK and restores the original radio settings. Keep the USB connection and screen unlocked. From the Field repository, use the same verified artifact as the workflow and a new directory for the run.

```bash
scratch=$(mktemp -d)
repo=honua-io/honua-mobile
gh api "repos/$repo/actions/runs/$MOBILE_RUN_ID" > "$scratch/mobile-run.json"
jq -e --arg sha "$MOBILE_SHA" --arg repo "$repo" \
  '.head_sha == $sha and .head_repository.full_name == $repo and .path == ".github/workflows/ci.yml" and .conclusion == "success"' \
  "$scratch/mobile-run.json"
gh run download "$MOBILE_RUN_ID" --repo "$repo" --name mobile-mapview-candidate --dir "$scratch/feed"
python3 scripts/e2e/mapview-candidate-feed.py "$scratch/feed" "$scratch/mapview.config" > "$scratch/package-sha256.txt"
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

The gate requires visible seeded raster tiles and an editable three-vertex polygon with radios disabled. It drags one vertex, pans without moving the geometry, saves, force-stops Field and reopens the polygon. It checks closed GeoJSON rings, the unchanged vertices and the independently projected touch coordinates before and after restart. The final tile query verifies the source-specific SQLite cache. Screenshots, APK hashes, the Android build fingerprint and the WebView version accompany the results.

Each renderer gets the same six pan gestures and six vertex drags. `device/results.json` reports app-window frames per second, p95 frame duration and app-process proportional set size (KiB). Android’s frame history is sampled after each swipe. The reported throughput divides frame intervals by their combined duration and excludes the pauses between swipes. Raw per-swipe timings, app and device memory, the process listing and ActivityManager service bindings accompany the report. The harness reports PSS separately for WebView processes that descend from Field, carry its package name or have a Field service binding. It records missing renderer/GPU attribution and avoids charging unrelated processes to Field. Window frame throughput measures the app window, including the overlay. Compare at least three runs on the same physical model with the same display settings, thermal state, APKs and WebView version. Review any gap to the 60 fps drag target and renderer-process memory before enabling the flag in a shipping build. Physical Apple devices require a separate offline interaction and performance run before enabling that platform. Keep the fallback available until the maintainers accept the device evidence.
