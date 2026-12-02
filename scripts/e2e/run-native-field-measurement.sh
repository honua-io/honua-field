#!/usr/bin/env bash
set -euo pipefail
args=(--serial emulator-5554 --apk "$RUNNER_TEMP/field-preview.apk" --output "$RUNNER_TEMP/capture-timing")
case "$MEASUREMENT" in
  camera)
    adb -s emulator-5554 emu geo fix -122.67 45.52
    exec python3 scripts/e2e/measure-native-capture.py "${args[@]}"
    ;;
  talkback|talkback-submit)
    if [[ "$MEASUREMENT" == talkback-submit ]]; then args+=(--exercise-submit); fi
    exec python3 scripts/e2e/measure-native-form-focus.py "${args[@]}" --input-apk "$RUNNER_TEMP/focus-input/input.apk"
    ;;
  *) exit 2 ;;
esac
