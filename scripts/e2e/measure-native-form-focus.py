#!/usr/bin/env python3
"""Observe real TalkBack focus on the installed Field preview's two required sample inputs."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import re
import runpy
import shlex
import time

capture = runpy.run_path(str(Path(__file__).with_name("measure-native-capture.py")))
Android, PACKAGE, tap = (capture[key] for key in ("Android", "PACKAGE", "tap"))
TALKBACK = "com.google.android.marvin.talkback"
SERVICE = TALKBACK + "/.TalkBackService"
INPUT = "io.honua.fixtureinput"
FIELDS = {"site_name": "Site name", "status": "Status"}


def summarize(lines):
    swipe = 0
    focused = []
    labelled = set()
    required = set()
    for line in lines.splitlines():
        if not line.startswith("{"):
            continue
        event = json.loads(line)
        if "swipe" in event:
            swipe = event["swipe"]
            continue
        if not swipe or event.get("package") != PACKAGE or event.get("type") != "TYPE_VIEW_ACCESSIBILITY_FOCUSED":
            continue
        focused.append({"afterSwipe": swipe, **event})
        field = event.get("id", "").rsplit("/", 1)[-1]
        if field in FIELDS and event.get("class") in ("android.widget.EditText", "android.widget.Spinner"):
            label = FIELDS[field].casefold()
            prompts = " ".join(str(event.get(key, "")) for key in ("hint", "label", "description")).casefold()
            if re.search(r"\b" + re.escape(label) + r"\b", prompts):
                labelled.add(field)
                if re.search(r"\brequired\b", prompts):
                    required.add(field)
    return {"observedSwipes": swipe, "fieldFocusEvents": focused, "labelledInputs": sorted(labelled),
            "missingInputs": sorted(FIELDS.keys() - labelled),
            "missingRequirement": sorted(FIELDS.keys() - required)}


def touch_axes(state):
    virtual_panels = set()
    for block in re.split(r"(?=add device \d+:)", state):
        if "ABS_MT_TRACKING_ID" not in block:
            continue
        axes = [re.search(r"ABS_MT_POSITION_" + axis + r"\s*:\s*value -?\d+, min (-?\d+), max (-?\d+)", block)
                for axis in ("X", "Y")]
        if all(axes):
            bounds = tuple(tuple(map(int, match.groups())) for match in axes)
            if "INPUT_PROP_DIRECT" in block:
                return list(bounds)
            # Play Store images expose matching virtio touchscreen ranges without input properties.
            if re.search(r'name:\s*"virtio_input_multi_touch_\d+"', block):
                virtual_panels.add(bounds)
    if len(virtual_panels) == 1:
        return list(virtual_panels.pop())
    raise RuntimeError("Cannot determine the emulator touchscreen coordinate range")


def right_swipe(device, axes, index):
    def send(*events):
        output = device.adb("emu", "event", "send", *events, "0:0:0").decode().splitlines()
        if "OK" not in output:
            raise RuntimeError("Emulator rejected a touch frame: " + " ".join(output))

    (xmin, xmax), (ymin, ymax) = axes
    start = xmin + (xmax - xmin) // 4
    distance = (xmax - xmin) // 2
    y = (ymin + ymax) // 2
    send("3:47:0", f"3:57:{index}", f"3:53:{start}", f"3:54:{y}", "3:58:80", "1:330:1")
    try:
        for step in range(1, 6):
            time.sleep(0.018)
            send(f"3:53:{start + distance * step // 5}")
    finally:
        send("3:57:-1", "1:330:0")


def observe_gestures(device, directory):
    state = device.shell("getevent", "-lp")
    (directory / "input-devices.txt").write_text(state)
    axes = touch_axes(state)
    done = "/data/local/tmp/honua-form-focus-done"
    device.shell("rm", "-f", done)
    tag = "HonuaFormFocus"
    with ThreadPoolExecutor(max_workers=1) as executor:
        observer = executor.submit(device.shell, "am", "instrument", "-w", "-e", "field", PACKAGE, INPUT + "/.FormFocus")
        try:
            for _ in range(35):
                if observer.done():
                    raise RuntimeError("Focus observer exited before setup: " + observer.result())
                if '{"observerReady":true}' in device.shell("logcat", "-d", "-v", "raw", "-s", tag + ":I"):
                    break
                time.sleep(0.4)
            else:
                raise RuntimeError("Timed out waiting for the focus observer")
            for index in range(1, 37):
                marker = json.dumps({"swipe": index}, separators=(",", ":"))
                device.shell("log", "-t", tag, shlex.quote(marker))
                right_swipe(device, axes, index)
                time.sleep(0.5)
        finally:
            device.shell("touch", done)
        return observer.result()


def restore(device, key, previous):
    if previous == "null":
        device.shell("settings", "delete", "secure", key)
    else:
        device.shell("settings", "put", "secure", key, previous)


def run(device, apk, helper, directory):
    if device.shell("getprop", "ro.kernel.qemu") != "1":
        raise RuntimeError("Use a dedicated emulator")
    for package in (PACKAGE, INPUT):
        if "package:" + package in device.shell("pm", "list", "packages", "-u", package).splitlines():
            raise RuntimeError("Use a fresh emulator without " + package)
    directory.mkdir(parents=True, exist_ok=True)
    previous = {key: device.shell("settings", "get", "secure", key)
                for key in ("enabled_accessibility_services", "accessibility_enabled")}
    with apk.open("rb") as data:
        digest = hashlib.file_digest(data, "sha256").hexdigest()
    report = {"apkSha256": digest, "device": device.shell("getprop", "ro.build.fingerprint"),
              "expectedInputs": FIELDS}
    try:
        package = device.shell("dumpsys", "package", TALKBACK)
        version = re.search(r"^\s*versionName=(\S+)", package, re.M)
        if not version:
            raise RuntimeError("Google TalkBack is unavailable on this image")
        report["talkBackVersion"] = version[1]
        device.install(apk, verify_run_as=False)
        device.install(helper, verify_run_as=False)
        device.launch()
        tap(device, ["Sample Inspection Demo"], scroll=True)
        capture["control"](device, ["site_name"], PACKAGE)
        (directory / "before-talkback.xml").write_bytes(device.adb("exec-out", "cat", device.xml_path))
        launcher = device.shell("cmd", "package", "resolve-activity", "--brief", "-a",
                                "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER",
                                PACKAGE).splitlines()[-1]
        if not re.fullmatch(re.escape(PACKAGE) + r"/[\w.$]+", launcher):
            raise RuntimeError("Cannot resolve the installed Field launcher")
        device.shell("logcat", "-c")
        enabled = previous["enabled_accessibility_services"]
        services = [value for value in enabled.split(":") if value not in ("null", "", SERVICE)]
        device.shell("settings", "put", "secure", "enabled_accessibility_services", ":".join([*services, SERVICE]))
        device.shell("settings", "put", "secure", "accessibility_enabled", "1")
        for _ in range(30):
            state = device.shell("dumpsys", "accessibility")
            if re.search(r"touchExplorationEnabled\s*=\s*true", state, re.I):
                break
            time.sleep(1)
        (directory / "services.txt").write_text(state)
        device.shell("am", "start", "--activity-reorder-to-front", "-n", launcher)
        time.sleep(2)
        (directory / "window-before.txt").write_text(device.shell("dumpsys", "window", "displays"))
        result = observe_gestures(device, directory)
        (directory / "instrument.txt").write_text(result)
        lines = device.shell("logcat", "-d", "-v", "raw", "-s", "HonuaFormFocus:I")
        (directory / "events.jsonl").write_text("\n".join(s for s in lines.splitlines() if s.startswith("{")) + "\n")
        report.update(summarize(lines))
        if "INSTRUMENTATION_CODE: -1" not in result or report["observedSwipes"] != 36:
            raise RuntimeError("TalkBack focus observation did not complete: " + result)
        if report["missingInputs"]:
            raise RuntimeError("No labelled TalkBack input focus for " + ", ".join(report["missingInputs"]))
        if report["missingRequirement"]:
            raise RuntimeError("Required state is missing from TalkBack focus for " + ", ".join(report["missingRequirement"]))
    except Exception as error:
        report["error"] = str(error)
        raise
    finally:
        try:
            (directory / "focus.json").write_text(json.dumps(report, indent=2) + "\n")
            (directory / "focus.png").write_bytes(device.adb("exec-out", "screencap", "-p"))
            (directory / "window-after.txt").write_text(device.shell("dumpsys", "window", "displays"))
        finally:
            for key, value in previous.items():
                restore(device, key, value)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--serial", required=True)
    parser.add_argument("--apk", type=Path, required=True)
    parser.add_argument("--input-apk", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    run(Android(args.adb, args.serial), args.apk, args.input_apk, args.output)
