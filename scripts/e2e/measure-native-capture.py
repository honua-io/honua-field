#!/usr/bin/env python3
"""Measure offline camera-to-Outbox latency on a fresh Android emulator with a signed APK."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import runpy
import shlex
import statistics
import time
import uuid

here = Path(__file__).resolve().parent
base = runpy.run_path(str(here / "run-installed-android-upgrade.py"))
Android, PACKAGE = base["Android"], base["PACKAGE"]
set_airplane_mode = runpy.run_path(str(here / "run-ordinary-photo-android.py"))["set_airplane_mode"]
INPUT, APP = "FieldCaptureInput", "FieldCapturePerf"
SHUTTER = ["shutter_button", "photo_capture", "Take photo", "Take picture", "Shutter"]
STAGES = (
    (INPUT, "shutter"), (INPUT, "confirm"), (APP, "camera-returned"), (APP, "geotag-finished"),
    (APP, "jpeg-started"), (APP, "jpeg-ready"), (APP, "photo-attached"), (INPUT, "submit"),
    (APP, "submission-started"), (APP, "outbox-saved"), (INPUT, "end"),
)
INTERVALS = {
    "shutterToDurableOutboxMs": ("shutter", "outbox-saved"),
    "shutterToConfirmationMs": ("shutter", "confirm"),
    "confirmationToAppMs": ("confirm", "camera-returned"),
    "geotagMs": ("camera-returned", "geotag-finished"),
    "importAndCompressMs": ("jpeg-started", "jpeg-ready"),
    "jpegReadyToPhotoAttachedMs": ("jpeg-ready", "photo-attached"),
    "attachedToSubmitMs": ("photo-attached", "submit"),
    "submitToDurableOutboxMs": ("submit", "outbox-saved"),
    "submissionPersistenceMs": ("submission-started", "outbox-saved"),
}
LINE = re.compile(r"^\s*(\d+)\.(\d{6})\s+(\d+)\s+\d+\s+[VDIWEF]\s+(\w+)\s*:\s*(\S+)\s*$")


def measurements(trace, token, app_pid, *, allow_serial_trace=False):
    events = []
    recording = False
    for line in trace.splitlines():
        match = LINE.fullmatch(line)
        if not match:
            continue
        seconds, micros, pid, tag, message = match.groups()
        if tag == INPUT and message.startswith(token + "-"):
            stage = message[len(token) + 1:]
            if stage == "shutter":
                recording = True
        elif recording and tag == APP and pid == app_pid:
            stage = message
        else:
            continue
        events.append((tag, stage, int(seconds) * 1_000_000 + int(micros)))
        if stage == "end":
            recording = False
    sequence = [(tag, stage) for tag, stage, stamp in events]
    stamps = {stage: stamp for tag, stage, stamp in events}
    expected = list(STAGES)
    geotag = (APP, "geotag-finished")
    if (APP, "jpeg-started") in sequence:
        # GPS can finish before, during or after encoding. Both results must be
        # ready between camera return and attachment.
        expected.remove(geotag)
        first = expected.index((APP, "jpeg-started"))
        last = expected.index((APP, "photo-attached"))
        valid = any(sequence == expected[:i] + [geotag] + expected[i:]
                    for i in range(first, last + 1))
    else:
        # Earlier preview APKs performed these stages serially.
        expected.remove((APP, "jpeg-started"))
        valid = allow_serial_trace and sequence == expected
        stamps["jpeg-started"] = stamps.get("geotag-finished")
    if not valid:
        raise ValueError(f"Capture stages missing, duplicated or out of order: {[e[1] for e in events]}")
    recorded_times = [stamp for tag, stage, stamp in events]
    if recorded_times != sorted(recorded_times):
        raise ValueError("Device clock moved backwards")
    return {metric: (stamps[after] - stamps[before]) / 1000
            for metric, (before, after) in INTERVALS.items()}


def control(device, names, package, scroll=False):
    wanted = {name.casefold() for name in names}

    def locate(root):
        nodes = [node for node in root.iter("node") if node.get("package") == package]
        # Android pickers can share their visible field label's text. Prefer the
        # MAUI AutomationId over accessibility text and translated captions.
        for attribute in ("resource-id", "content-desc", "text"):
            for node in nodes:
                value = node.get(attribute, "")
                if attribute == "resource-id":
                    value = value.rsplit("/", 1)[-1]
                if value.casefold() in wanted:
                    return node
        if scroll:
            area = next((node for node in nodes if node.get("scrollable") == "true"), None)
            if area is not None:
                l, t, r, b = device.bounds(area)
                x = (l + r) // 2
                device.shell("input", "swipe", str(x), str((3*b+t)//4), str(x), str((b+3*t)//4), "320")
        return None

    return device.screen(locate, " or ".join(names), timeout=75)


def tap(device, names, *, package=PACKAGE, scroll=False, marker=None):
    left, top, right, bottom = device.bounds(control(device, names, package, scroll))
    # One device shell invocation timestamps the action immediately before dispatch.
    command = f"input tap {(left + right)//2} {(top + bottom)//2}"
    if marker:
        command = f"log -t {INPUT} {marker} && " + command
    device.shell(command)


def logcat(device):
    return device.shell("logcat", "-d", "-b", "main", "-v", "threadtime", "-v", "monotonic",
                        "-v", "usec", "-s", APP + ":D", INPUT + ":I", "FieldCaptureRetry:I")


def open_sample_form(device):
    tap(device, ["Sample Inspection Demo"], scroll=True)
    # A cold MAUI layout can move the home button between the dump and touch.
    # Retry only on a fresh home screen, outside the measured interaction.
    attempts = 1
    next_touch = time.monotonic() + 5

    def opened(root):
        nonlocal attempts, next_touch
        nodes = [node for node in root.iter("node") if node.get("package") == PACKAGE]
        if any(node.get("resource-id", "").rsplit("/", 1)[-1] == "site_name"
               or node.get("content-desc") == "site_name" for node in nodes):
            return True
        button = next((node for node in nodes if node.get("class") == "android.widget.Button"
                       and node.get("text") == "Sample Inspection Demo" and node.get("enabled") == "true"), None)
        if button is not None and attempts < 3 and time.monotonic() >= next_touch:
            left, top, right, bottom = device.bounds(button)
            device.shell("input", "tap", str((left + right) // 2), str((top + bottom) // 2))
            attempts += 1
            next_touch = time.monotonic() + 5
        return None

    device.screen(opened, "the sample inspection editor")


def mark_up_warmup_photo(device):
    tap(device, ["Markup"], scroll=True)
    left, top, right, bottom = device.bounds(control(device, ["PhotoAnnotationCanvas"], PACKAGE))
    width, height = right - left, bottom - top
    device.shell("input", "swipe", str(left + width // 4), str(top + height // 4),
                 str(right - width // 4), str(bottom - height // 4), "350")
    tap(device, ["Save"])

    def has_saved_overlay(root):
        for node in root.iter("node"):
            if node.get("package") == PACKAGE and "1 markup" in node.get("text", "").split(" · "):
                return node
        return None

    device.screen(has_saved_overlay, "photo with one saved markup")


def attached_photo_geotag(root):
    labels = [node.get("text", "") for node in root.iter("node") if node.get("package") == PACKAGE]
    if "1 attached" in labels:
        for label in labels:
            if label.startswith("Photo · "):
                for detail in label.split(" · "):
                    if re.fullmatch(r"GPS 45\.52000, -122\.67000(?: \([^)]*\))?", detail):
                        return detail
    return None


def attached_photo_without_location(root):
    if not any(node.get("package") == PACKAGE and node.get("text") == "1 attached" for node in root.iter("node")):
        return None
    for row in root.iter("node"):
        labels = [node.get("text", "") for node in row if node.get("package") == PACKAGE]
        if "Markup" in labels:
            for label in labels:
                details = label.split(" · ")
                if details[0] == "Photo" and not any(part.startswith("GPS ") for part in details):
                    return label
    return None


def deny_location_once(device):
    def find_deny(root):
        return next((node for node in root.iter("node")
                     if node.get("package") in {"com.android.permissioncontroller", "com.google.android.permissioncontroller"}
                     and node.get("resource-id", "").endswith(":id/permission_deny_button")), None)

    deny = device.screen(find_deny, "Android location permission denial")
    left, top, right, bottom = device.bounds(deny)
    device.shell("input", "tap", str((left + right) // 2), str((top + bottom) // 2))


def record_footer(device, directory, name, *, enabled):
    def footer_matches(root):
        nodes = [node for node in root.iter("node") if node.get("package") == PACKAGE]
        submit = next((node for node in nodes if node.get("class") == "android.widget.Button"
                       and node.get("text", "").casefold() == "submit"), None)
        if submit is None or submit.get("enabled") != str(enabled).lower():
            return None
        left, top, right, bottom = device.bounds(submit)
        if right <= left or bottom <= top:
            return None
        summaries = [n for n in nodes if n.get("text", "").endswith("field(s) need attention.")]
        if bool(summaries) == enabled:
            return None
        form = next((node for node in nodes
                     if node.get("resource-id", "").rsplit("/", 1)[-1] == "field_form_fields"
                     or node.get("content-desc") == "field_form_fields"), None)
        if form is None:
            return None
        if submit in form.iter("node"):
            raise RuntimeError("Submit is inside the scrolling form")
        field_left, field_top, field_right, field_bottom = device.bounds(form)
        if field_right <= field_left or field_bottom <= field_top or top < field_bottom:
            return None
        return True

    device.screen(footer_matches, f"visible {name} footer")
    (directory / f"footer-{name}.xml").write_bytes(device.adb("exec-out", "cat", device.xml_path))
    (directory / f"footer-{name}.png").write_bytes(device.adb("exec-out", "screencap", "-p"))


def visible_outbox_ids(root, header):
    texts = [node.get("text", "") for node in root.iter("node") if node.get("package") == PACKAGE]
    if header not in texts:
        return set()
    return {text for text in texts if base["OUTBOX_RECORD"].fullmatch(text)}


def native_camera_entry(device, camera, token):
    receipt = device.shell("am", "instrument", "-w", "-e", "camera", camera, "-e", "field", PACKAGE,
                           "-e", "token", token, "io.honua.fixtureinput/.CaptureInput")
    geotags = re.findall(r"^INSTRUMENTATION_RESULT: geotag=(GPS 45\.52000, -122\.67000(?: \([^()\n]*\))?)$",
                         receipt, re.MULTILINE)
    if len(geotags) != 1 or "INSTRUMENTATION_CODE: -1" not in receipt.splitlines():
        raise RuntimeError(f"Native camera interaction failed: {receipt}")
    return geotags[0]


def trial(device, directory, index, camera, prior_ids, *, native_input=False, deny_location=False):
    token = uuid.uuid4().hex
    open_sample_form(device)
    if index == 1:
        record_footer(device, directory, "empty", enabled=False)
    tap(device, ["site_name"])
    device.shell("input", "text", "Timing" + token[:8])
    device.element("Timing" + token[:8])
    if index == 1:
        record_footer(device, directory, "editing", enabled=False)
    device.shell("input", "keyevent", "4")
    tap(device, ["status"])
    tap(device, ["New"])
    tap(device, ["Add photo"], scroll=True)
    tap(device, ["Take photo"])
    pid = device.shell("pidof", PACKAGE)
    if not pid.isdigit():
        raise RuntimeError("Cannot identify the active Field process")
    if native_input:
        # Opening Camera2 exposes its button during the preview transition.
        # Wait for a settled camera window before starting the timed interaction.
        control(device, SHUTTER, camera)
        geotag = native_camera_entry(device, camera, token)
    else:
        tap(device, SHUTTER, package=camera, marker=token + "-shutter")
        tap(device, ["done_button", "btn_done", "review_done", "done", "Use photo", "Confirm"],
            package=camera, marker=token + "-confirm")
        if deny_location:
            deny_location_once(device)
            device.screen(attached_photo_without_location, "one untagged photo after a single permission denial")
            geotag = None
        else:
            geotag = device.screen(attached_photo_geotag, "one attached photo at the seeded GPS position")
        if index == 1:
            mark_up_warmup_photo(device)
            record_footer(device, directory, "ready", enabled=True)
        tap(device, ["Submit"], marker=token + "-submit")
    tap(device, ["Sync"])
    header = f"Outbox {index} · Conflicts 0 · Sent 0 · Failed 0"
    def new_record(root):
        unseen = visible_outbox_ids(root, header) - prior_ids
        return next(iter(unseen)) if len(unseen) == 1 else None

    record_id = device.screen(new_record, "the newly saved Outbox record")
    device.shell("log", "-t", INPUT, token + "-end")
    trace = logcat(device)
    (directory / f"trial-{index}.log").write_text(trace)
    metrics = measurements(trace, token, pid)
    device.shell("am", "force-stop", PACKAGE)
    if device.shell("pidof " + PACKAGE + " || true"):
        raise RuntimeError("Field still has a live process after force-stop")
    device.shell("am", "force-stop", "com.google.android.apps.nexuslauncher")
    start = time.monotonic_ns()
    device.launch()
    tap(device, ["Sync"])
    device.screen(lambda root: True if record_id in visible_outbox_ids(root, header) else None,
                  "the same saved record and Outbox count after cold launch")
    recovery_ms = (time.monotonic_ns() - start) / 1_000_000
    tap(device, ["Capture"])
    return {"trial": index, "warmup": index == 1, "verifiedOptionalMarkup": index == 1,
            "inputDriver": "native-touch" if native_input else "adb-ui-dump",
            "restoredOutboxCount": index, "restoredRecordId": record_id,
            "restartToObservedOutboxMs": recovery_ms, "geotag": geotag, "metrics": metrics}


def run(device, apk, directory, count, input_apk):
    if device.shell("getprop", "ro.kernel.qemu") != "1":
        raise RuntimeError("A dedicated emulator is required")
    if f"package:{PACKAGE}" in device.shell("pm", "list", "packages", "-u", PACKAGE).splitlines():
        raise RuntimeError("Field is already installed. Select a fresh emulator.")
    resolved = device.shell("cmd", "package", "resolve-activity", "--brief", "-a",
                            "android.media.action.IMAGE_CAPTURE").splitlines()
    component = resolved[-1] if resolved else ""
    if not re.fullmatch(r"[\w.]+/[\w.$]+", component) or component.startswith(("android/", PACKAGE + "/")):
        raise RuntimeError(f"No single external camera handles image capture: {component}")
    camera = component.split("/")[0]
    level = device.shell("getprop", "log.tag." + APP)
    airplane = device.shell("settings", "get", "global", "airplane_mode_on")
    directory.mkdir(parents=True, exist_ok=True)
    with apk.open("rb") as data:
        digest = hashlib.file_digest(data, "sha256").hexdigest()
    report = {"apkSha256": digest, "device": device.shell("getprop", "ro.build.fingerprint"),
              "camera": camera, "clock": "Android logcat monotonic microseconds",
              "recoveryClock": "Host monotonic, from launcher resolution through ADB navigation and Outbox verification",
              "includesAutomatedUiInteraction": True, "trials": []}
    def persist():
        (directory / "timing.json").write_text(json.dumps(report, indent=2) + "\n")
    persist()
    try:
        device.install(apk, verify_run_as=False)
        if input_apk:
            device.install(input_apk, verify_run_as=False)
        for permission in ["CAMERA", "ACCESS_COARSE_LOCATION", "ACCESS_FINE_LOCATION"]:
            device.shell("pm", "grant", PACKAGE, "android.permission." + permission)
        set_airplane_mode(device, True)
        device.shell("setprop", "log.tag." + APP, "DEBUG")
        device.shell("am", "force-stop", "com.google.android.apps.nexuslauncher")
        device.launch()
        prior_ids = set()
        for index in range(1, count + 2):
            print(f"Native capture {index}/{count + 1}", flush=True)
            result = trial(device, directory, index, camera, prior_ids, native_input=bool(input_apk) and index > 1)
            prior_ids.add(result["restoredRecordId"])
            report["trials"].append(result)
            persist()
        report["medianMs"] = {key: statistics.median(t["metrics"][key] for t in report["trials"][1:])
                              for key in INTERVALS}
        report["medianRestartToObservedOutboxMs"] = statistics.median(
            t["restartToObservedOutboxMs"] for t in report["trials"][1:])
        persist()
        # Keep the permission dialog outside the timed samples.
        for permission in ["ACCESS_FINE_LOCATION", "ACCESS_COARSE_LOCATION"]:
            name = "android.permission." + permission
            device.shell("pm", "revoke", PACKAGE, name)
            device.shell("pm", "clear-permission-flags", PACKAGE, name, "user-set", "user-fixed")
        device.shell("am", "force-stop", PACKAGE)
        device.launch()
        report["singleLocationDenial"] = trial(device, directory, count + 2, camera, prior_ids, deny_location=True)
        persist()
    except Exception as error:
        report["error"] = str(error)
        persist()
        (directory / "failure.log").write_text(logcat(device))
        (directory / "crash.log").write_text(device.shell("logcat", "-d", "-b", "crash", "-t", "120"))
        (directory / "failure.png").write_bytes(device.adb("exec-out", "screencap", "-p"))
        path = shlex.quote(device.xml_path)
        if device.shell(f"rm -f {path} && uiautomator dump {path} >/dev/null && test -s {path} && echo present || true") == "present":
            (directory / "failure.xml").write_bytes(device.adb("exec-out", "cat", device.xml_path))
        raise
    finally:
        device.shell("setprop log.tag." + APP + " " + shlex.quote(level))
        set_airplane_mode(device, airplane == "1")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apk", type=Path, required=True)
    parser.add_argument("--input-apk", type=Path, help="Native touch driver for measured trials")
    parser.add_argument("--serial", required=True)
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--trials", type=int, default=5)
    args = parser.parse_args()
    if args.trials < 1:
        parser.error("--trials must be positive")
    run(Android(args.adb, args.serial), args.apk, args.output, args.trials, args.input_apk)
