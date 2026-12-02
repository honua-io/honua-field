# Field shell decision

Keep the native .NET MAUI screens and the map control hosted by Field. The hybrid
Today, Map and Inspection screens remain a throwaway spike. Its fastest cold
start to usable Today was 7.093 s on the required Android emulator. The
adoption threshold was under 3 s. This decision leaves the capture map
renderer on its own rollout and verification path. [Shell decision](https://github.com/honua-io/honua-field/issues/168) · [Core rollout record](https://github.com/honua-io/honua-field/issues/169) · [Capture map comparison](mapview-capture.md)

## Installed Android evidence

The signed Release APK ran in airplane mode on December 1, 2026. Each cold
trial force-stopped the app and measured from the device log marker immediately
before Android's launch request until Today displayed its locally read pending
count and reached two animation-frame callbacks. All five showed
`0 pending inspections`. Android's activity timings are included so callers
can distinguish an activity launch from a usable screen. [Machine-readable results](e2e/shell-spike-android-api33.json)

| Trial | Cold start to usable Today | Android activity total |
| --- | ---: | ---: |
| 1 | 11.067 s | 6.793 s |
| 2 | 12.157 s | 6.368 s |
| 3 | 11.194 s | 5.497 s |
| 4 | 8.236 s | 3.384 s |
| 5 | 7.093 s | 3.488 s |

The median was **11.067 s**. The shared WSL2 host had concurrent builds, with a
one-minute load average of approximately 20–33 around these trials on 18
logical CPUs. The two other Android emulators were paused. These observations
support the hybrid shell decision on this emulator.

| Other adoption gate | Installed result |
| --- | --- |
| Pan at ≥30 fps with 50,000 local points | The SQLite fixture reached 50,000. The map timed out waiting for its initial style before installing the points layer. No qualifying FPS sample. |
| Visible offline vector tile in <300 ms | One selection of the 2.03 GB archive reached its first MapLibre render event with archive features in **1,425.7 ms** (754 features in the viewport). The next animation-frame callback occurred at 1,437.1 ms. |
| Native shutter to persisted outbox in <2 s | Five installed camera captures took 9.251, 8.138, 10.163, 8.700 and 10.030 s. Median **9.251 s**. Each added one pending inspection. |
| Reachable, labelled fields using TalkBack focus | TalkBack 14.2.0.618048417 and a passive focus observer were bound, and touch exploration was enabled. Thirty injected gestures yielded no app field-focus events. Android recorded a 5,033 ms input-dispatch timeout in the app. Field reachability and labels remain unverified. |
| Browser inspection and hosted iOS build | The same Razor screens passed the browser inspection journey and the iOS simulator build. [Throwaway spike](https://github.com/honua-io/honua-field/pull/171) · [iOS build](https://github.com/honua-io/honua-field/actions/runs/43545399915/job/132295431767) |

After an initial input timeout, the emulator was restarted for the camera
trials. Timing began at the native camera shutter input and ended at the app
marker after the awaited outbox write. The first confirmation tap followed
the shutter by 0.546–0.870 s. The interval includes camera confirmation,
dispatch and persistence on the shared host.

The map started on a local, background-only style. During diagnosis it had a
1,248 × 1,672 canvas, a live WebGL2 context, a request for the bundled worker,
and no loaded style or sources. The app reported
`Asset setup failed: Map style readiness timed out`. The first failed prerequisite was initial style readiness. The underlying
worker or rendering cause remains undetermined.

## Native MAUI cold start through the Outbox

The native app opens on Capture. On December 2, 2026, a hosted API 33 Pixel 2
emulator launched the signed Release APK in airplane mode from a stopped
process. After Capture appeared, the driver tapped Sync and verified that the
Outbox showed one pending inspection with the same saved ID on each launch.
The final timestamp is the second completed MainActivity HWUI frame whose
intended start followed that observation. All ten measured frames started
before the optional probe input.

| Trial | Launcher to Capture | Launcher to verified Outbox | Launcher to second completed frame |
| --- | ---: | ---: | ---: |
| 1 | 6.471 s | 7.587 s | 7.676 s |
| 2 | 4.486 s | 5.359 s | 5.423 s |
| 3 | 4.058 s | 4.935 s | 5.020 s |
| 4 | 3.798 s | 4.723 s | 4.764 s |
| 5 | 3.779 s | 4.602 s | 4.673 s |

The median was **4.058 s to Capture**, **0.876 s from Capture to the verified
Outbox**, and **5.020 s from launch through both frames**. Android's system
caches persisted between trials. The end marker measures renderer completion
on x86-64 with SwiftShader. This run did not measure physical display scanout.
The hybrid spike above uses a different screen, host and frame observer.

The installed APK SHA-256 was
`a49d8f1af83ef283003b2f2be7d44f47c216f598113787c47a78c5994224358b`
from revision `3a9044e391e803ee367321ffc00add2cd6c944c2`.
[Per-trial results and signer](e2e/native-startup-android-api33.json) · [Hosted run](https://github.com/honua-io/honua-field/actions/runs/46907409152) · [Raw probe and frame logs](https://github.com/honua-io/honua-field/actions/runs/46907409152/artifacts/15620912670)

### Overlapping Android store initialization and first layout

A second run compared two start points for opening the encrypted record store
on one signed APK and one API 33 emulator. Each process started offline with
the same pending inspection. After one warm-up per mode, the driver repeated
the sequence *window creation, page loaded, page loaded, window creation*
three times. These twelve launches form six adjacent pairs.

| Median interval | Open after page load | Open during window creation |
| --- | ---: | ---: |
| Window creation to startup page load | 242 ms | 290 ms |
| Encrypted store open | 1,727 ms | 1,746 ms |
| Startup page load to start of shell construction | 1,785 ms | 1,488 ms |
| Launcher to verified Outbox count | 4,607 ms | 4,363 ms |
| Launcher to second completed frame after count | 4,676 ms | 4,454 ms |

Starting the store earlier reduced the median time through both frames by
**222 ms (4.7%)** and finished sooner in five of six pairs. The startup page
itself loaded 49 ms later at the median. The store still took about 1.7 s to
open, and overlapping it with layout shortened the subsequent wait for the
shell in all six pairs. The 4.454 s end-to-end median exceeds the 3 s target.
The measurements cover process restarts with warm OS caches on a SwiftShader
emulator. Physical handset timing remains open.

Experiment APK SHA-256 was
`140e0e9922c3182422d0718e1d77d72b3e8cf8750c2e0afc5a49561f8c79da01`,
built from `56afc8b18672a1206219a73569e10956aeff9a8b`.
[Comparison source](https://github.com/honua-io/honua-field/tree/56afc8b18672a1206219a73569e10956aeff9a8b) · [Raw trials, frame timestamps and stage logs](https://github.com/honua-io/honua-field/actions/runs/46913320769/artifacts/15622699846)

A separate five-launch validation of the production change recorded 7.238,
4.637, 4.623, 4.464 and 4.319 s from launcher dispatch through both frames.
The median was 3.704 s to Capture, 4.548 s to the verified pending item and
4.623 s through both frames. Each second frame preceded the optional input.
The installed APK SHA-256 was
`bfb220c8d0c070600ad78dceb92bc9fb7a56cd550818828c86e02b589f8f7b1a`
at revision `32f4aabaaa9c28902ab359ed293aaa0ae04f3ff5`.
[Production run](https://github.com/honua-io/honua-field/actions/runs/46917869537) · [Raw probe and frame logs](https://github.com/honua-io/honua-field/actions/runs/46917869537/artifacts/15629812002)

## Native MAUI camera baseline

On December 2, 2026, the signed Field preview submitted six Sample Inspections
in airplane mode on a hosted API 33 emulator. After each submission, the driver
force-stopped and relaunched Field offline. The Outbox displayed the expected
count each time, from one through six. The APK SHA-256 was
`99e179a9dd45d36291c0193dd2bf53c868c0a92d7953f684ea24767855156ed1`
at tested merge `a14b88bacf24f2b52e5ba9ad8ebecc94d9e26316`.
[Per-trial measurements](e2e/native-capture-android-api33.json) · [Hosted run and device logs](https://github.com/honua-io/honua-field/actions/runs/46841799535)

The warm-up took 21.913 s. The five measured shutter-to-durable-save trials
took 14.845, 19.543, 14.808, 18.964 and 14.451 s. The **14.845 s median**
exceeded the 2 s target. From the tap on Submit to the completed encrypted
write, the median was **0.930 s**.

| Interval | Median across five trials |
| --- | ---: |
| Shutter tap to native camera confirmation tap | 3.324 s |
| Confirmation tap to photo returned to Field | 0.569 s |
| Geotag lookup | 0.122 s |
| File import and JPEG compression | 0.226 s |
| JPEG ready to Skip markup tap | 2.187 s |
| Skip tap to photo attached | 0.097 s |
| Photo attached to Submit tap | 7.305 s |
| Submit tap to durable Outbox write | 0.930 s |

The automation finds visible controls, waits for the attachment count and
scrolls to Submit. Those interactions contribute to the measured intervals.
Two timed geotag lookups took over four seconds. The APK used the stock
`com.android.camera2` on a Google x86-64 emulator with fixed test coordinates.
The hybrid spike above used a different host and capture interaction sequence,
so the elapsed times do not establish a relative speedup for either shell.

## Reproduction

For the native cold-start measurement, use a dedicated Android emulator with
Field and its fixture helper uninstalled. Build the helper with
`bash scripts/e2e/assigned-work-input/build.sh /tmp/field-startup-helper`.
Then run `python3 scripts/e2e/measure-native-startup.py --apk field-preview.apk --helper /tmp/field-startup-helper/input.apk --serial emulator-5554 --output startup`.
The driver saves one Sample Inspection in airplane mode, force-stops Field
before each of five trials, and checks the same saved ID and pending count on
each launch. It records installed APK and signer digests, device monotonic
timestamps and the main activity's HWUI frame statistics. The driver restores
airplane mode and uninstalls its two packages on exit. The [Android timing
workflow](../../.github/workflows/native-capture-timing.yml) archives
`startup/startup.json` and the raw probe and frame logs.

To measure the shipping MAUI capture flow, install its signed Release APK on a
fresh Android emulator with a working camera through the [native camera timing
driver](../../scripts/e2e/measure-native-capture.py). For example, run
`python3 scripts/e2e/measure-native-capture.py --apk field-preview.apk --serial emulator-5554 --output timing`.
The driver submits a Sample Inspection in airplane mode, force-stops Field and
checks the Outbox count after each restart. `timing.json` contains the APK hash,
emulator fingerprint, one warm-up, five measured trials and medians. The total
includes camera confirmation and tapping Submit. The driver marks up the
warm-up photo and verifies its saved overlay. The five measured trials attach
the camera photo directly. Timings include geotagging, JPEG processing and
the encrypted Outbox write. The [Android timing workflow](../../.github/workflows/native-capture-timing.yml)
archives the report and device timing logs.

The Android 13 / API 33 `sdk_gphone64_x86_64` emulator used KVM on an Intel Core
Ultra 7 165H running WSL2 (`6.18.58.1-microsoft-standard-WSL2`). Its screen
was 1440 × 3040 at 640 dpi. It used stock WebView 109.0.5414.123 and
ANGLE/SwiftShader graphics. The device reported no active network. The
throwaway Release package ID is `io.honua.collect.spike`. [Android fixture and drivers](https://github.com/honua-io/honua-field/tree/033f8261b33c8d4d0409a144844b3982bbcd6460/scripts/shell-spike/android) · [Signed APK build](https://github.com/honua-io/honua-field/actions/runs/46768483883/job/143075455789)

The local PMTiles v3 vector archive contains 2,191,093 addressed tiles at
zooms 0–15. `go-pmtiles` 1.31.2 extracted the 2026-11-30 Protomaps build within
longitude/latitude bounds `-125,37,-113,49`. The archive header selects
Portland, Oregon (−122.67°, 45.52°, zoom 11). The host and device copies had
the same SHA-256 and length recorded in the results file. For the archive
trial, the WebView file input selected an app-private copy while the device
was offline. Timing began at file selection and ended at the first render
event with a completed tile read and a rendered archive feature in the
viewport. The probe observes MapLibre and does not measure display scanout. The basemap includes
OpenStreetMap data under ODbL and public-domain Natural Earth data.
[Protomaps downloads](https://docs.protomaps.com/basemaps/downloads) · [OpenStreetMap licence](https://www.openstreetmap.org/copyright) · [Natural Earth terms](https://www.naturalearthdata.com/about/terms-of-use/)
