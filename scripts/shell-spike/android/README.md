# Android shell measurement

Use a dedicated emulator. The scripts force-stop the spike, clear logcat, forward the selected app's WebView to local port 9222 and enable Google TalkBack on the device. Start the camera once and finish any tutorial before measuring. Run the timed gates with TalkBack off. Keep the emulator's radios off throughout.

Install the Release spike APK and its passive focus observer. The observer logs the accessibility-focused editable node that TalkBack selected. The test advances focus with one-finger TalkBack gestures. An ordinary UI hierarchy dump cannot confirm this.

```bash
scripts/shell-spike/android/observer/build.sh /tmp/spike-focus.apk
adb -s "$ANDROID_SERIAL" install /tmp/spike-focus.apk
```

Install Python 3 and websocket-client 1.8.0 wherever adb can reach the emulator. Set ANDROID_SERIAL, HONUA_SPIKE_RUN_DIR for reports and ARCHIVE_PATH to the on-device PMTiles file. Read permission is required for the selected archive. Run the following from this directory.

```bash
python3 capture.py cold
python3 capture.py pan
python3 capture.py tile
python3 interaction.py photo
python3 interaction.py focus
```

Cold start runs five force-stop launches and waits for Today to report Ready with its pending count painted. Pan reloads 50,000 stored inspection assets and captures MapLibre render events alongside Android SurfaceFlinger presentation timestamps over five ten-second camera paths. Tile measures local file change through the first archive render with visible vector features and the subsequent animation frame. Each tile run opens a fresh map and selects the same on-device file. System filesystem caches remain in their normal state.

Photo uses Android's camera and native confirmation, then waits for the SQLite outbox write and the next pending count. The calibration capture discovers the confirmation control. The following five captures include the scripted pause before confirming. Focus saves real accessibility-focus events, service binding state, and the screen. Store resulting JSON, logs and images outside the checkout.
