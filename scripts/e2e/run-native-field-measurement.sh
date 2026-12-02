#!/usr/bin/env bash
set -euo pipefail
args=(--serial emulator-5554 --apk "$RUNNER_TEMP/field-preview.apk" --output "$RUNNER_TEMP/capture-timing" --input-apk "$RUNNER_TEMP/capture-input/input.apk")
case "$MEASUREMENT" in
  camera)
    adb -s emulator-5554 emu geo fix -122.67 45.52
    exec python3 scripts/e2e/measure-native-capture.py "${args[@]}"
    ;;
  talkback|talkback-submit|talkback-photos)
    if [[ "$MEASUREMENT" == talkback-submit ]]; then args+=(--exercise-submit); fi
    if [[ "$MEASUREMENT" == talkback-photos ]]; then args+=(--exercise-photos); fi
    exec python3 scripts/e2e/measure-native-form-focus.py "${args[@]}"
    ;;
  *) exit 2 ;;
esac
