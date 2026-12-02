#!/usr/bin/env python3
"""Exercise form controls on the installed Field preview using Google TalkBack gestures."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import re
import runpy
import shlex
import subprocess
import time

capture = runpy.run_path(str(Path(__file__).with_name("measure-native-capture.py")))
Android, PACKAGE, tap = (capture[key] for key in ("Android", "PACKAGE", "tap"))
TALKBACK = "com.google.android.marvin.talkback"
SERVICE = TALKBACK + "/.TalkBackService"
NOTIFICATIONS = "android.permission.POST_NOTIFICATIONS"
INPUT = "io.honua.fixtureinput"
TAG = "HonuaFormFocus"
REQUEST = "/data/local/tmp/honua-form-focus-request"
PHOTO_ACTIONS = tuple(f"{action} Photo {number}" for number in (1, 2)
                     for action in ("Mark up", "Edit note for", "Remove"))
MAIN = "android.intent.action.MAIN"
LAUNCHER = "android.intent.category.LAUNCHER"
OUTBOX = "Outbox 1 · Conflicts 0 · Sent 0 · Failed 0"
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


def send_touch(device, *events):
    output = device.adb("emu", "event", "send", *events, "0:0:0").decode().splitlines()
    if "OK" not in output:
        raise RuntimeError("Emulator rejected a touch frame: " + " ".join(output))


def swipe(device, axes, index, *, forward=True):
    (xmin, xmax), (ymin, ymax) = axes
    left = xmin + (xmax - xmin) // 4
    right = xmax - (xmax - xmin) // 4
    start, end = (left, right) if forward else (right, left)
    y = (ymin + ymax) // 2
    send_touch(device, "3:47:0", f"3:57:{index}", f"3:53:{start}", f"3:54:{y}", "3:58:80", "1:330:1")
    try:
        for step in range(1, 6):
            time.sleep(0.018)
            send_touch(device, f"3:53:{start + (end - start) * step // 5}")
    finally:
        send_touch(device, "3:57:-1", "1:330:0")


def activate_focus(device, axes):
    x, y = ((lo + hi) // 2 for lo, hi in axes)
    for track in (501, 502):
        send_touch(device, "3:47:0", f"3:57:{track}", f"3:53:{x}", f"3:54:{y}", "3:58:80", "1:330:1")
        time.sleep(0.035)
        send_touch(device, "3:57:-1", "1:330:0")
        if track == 501:
            time.sleep(0.08)


def events(device):
    return device.shell("logcat", "-d", "-v", "raw", "-s", TAG + ":I")


def mark(device, **value):
    device.shell("log", "-t", TAG, shlex.quote(json.dumps(value, separators=(",", ":"))))


def focus_after(lines, step):
    latest = None
    active = False
    for line in lines.splitlines():
        if not line.startswith("{"):
            continue
        row = json.loads(line)
        if "step" in row:
            active = row["step"] == step
            latest = None
        if active and row.get("type") == "TYPE_VIEW_ACCESSIBILITY_FOCUSED":
            latest = row
    return latest if latest and latest.get("package") == PACKAGE else {}


def pending_record_id(row):
    match = re.fullmatch(r"\[([0-9a-f]{32}), Pending\]", row.get("eventText", ""))
    return match.group(1) if match else None


def seek_focus(device, axes, sequence):
    count = 0

    def seek(step, matches, limit=40, *, forward=True):
        nonlocal count
        for attempt in range(limit + 1):
            node = focus_after(events(device), step)
            if node and matches(node):
                sequence.append({"step": step, "afterSwipe": count, "node": node})
                return node
            if attempt < limit:
                count += 1
                mark(device, swipe=count)
                swipe(device, axes, count, forward=forward)
                time.sleep(0.55)
        raise RuntimeError(f"TalkBack did not focus {step} after {limit} gestures")
    return seek


def named(name):
    return lambda row: any(name.casefold() == str(row.get(key, "")).casefold() for key in ("text", "description"))


def capture_setup_photo(device, camera):
    shutter = {name.casefold() for name in capture["SHUTTER"]}
    confirmation = {"done_button", "btn_done", "review_done", "done", "use photo", "confirm"}
    attempts = {"shutter": 0, "confirm": 0}
    next_tap = 0

    def advance(root):
        nonlocal next_tap
        nodes = list(root.iter("node"))
        if attempts["confirm"] and any(node.get("package") == PACKAGE for node in nodes):
            return True
        # On Camera2 the shutter can appear before the launch animation accepts input.
        # Retry only while the same camera still exposes that stage's enabled button.
        for stage, names in (("confirm", confirmation), ("shutter", shutter)):
            if stage == "shutter" and attempts["confirm"]:
                continue
            for node in nodes:
                if node.get("package") != camera or node.get("enabled") != "true":
                    continue
                labels = (node.get("resource-id", "").rsplit("/", 1)[-1],
                          node.get("content-desc", ""), node.get("text", ""))
                if not any(label.casefold() in names for label in labels):
                    continue
                now = time.monotonic()
                if attempts[stage] < 3 and (not attempts[stage] or now >= next_tap):
                    left, top, right, bottom = device.bounds(node)
                    device.shell("input", "tap", str((left + right) // 2), str((top + bottom) // 2))
                    attempts[stage] += 1
                    next_tap = now + 3
                return None
        return None

    device.screen(advance, "the camera review to accept the photo and return to Field", timeout=75)


def prepare_two_photos(device, directory):
    for permission in ("CAMERA", "ACCESS_COARSE_LOCATION", "ACCESS_FINE_LOCATION"):
        device.shell("pm", "grant", PACKAGE, "android.permission." + permission)
    camera_component = device.shell("cmd", "package", "resolve-activity", "--brief", "-a",
                                   "android.media.action.IMAGE_CAPTURE").splitlines()[-1]
    camera = camera_component.split("/")[0]
    if not re.fullmatch(r"[\w.]+/[\w.$]+", camera_component) or camera in ("android", PACKAGE):
        raise RuntimeError(f"No external camera handles capture: {camera_component}")
    for count in (1, 2):
        tap(device, ["Add photo"], scroll=True)
        tap(device, ["Take photo"])
        capture_setup_photo(device, camera)
        capture["control"](device, [f"{count} attached"], PACKAGE, scroll=True)
        if count == 1:
            capture["mark_up_warmup_photo"](device)
    (directory / "two-photos.xml").write_bytes(device.adb("exec-out", "cat", device.xml_path))


def observed_photo_actions(lines):
    actions = []
    active = False
    for line in lines.splitlines():
        if not line.startswith("{"):
            continue
        row = json.loads(line)
        if row.get("photoTraversal"):
            actions.clear()
            active = True
        if active and row.get("package") == PACKAGE and row.get("type") == "TYPE_VIEW_ACCESSIBILITY_FOCUSED":
            name = next((action for action in PHOTO_ACTIONS if named(action)(row)), None)
            if name and (actions or name == PHOTO_ACTIONS[0]):
                actions.append(name)
    if tuple(actions) != PHOTO_ACTIONS:
        raise RuntimeError(f"Unexpected photo action traversal: {actions}")
    return actions


def snapshot_matches(row, request):
    if row.get("package") != PACKAGE or row.get("snapshot") != request:
        return False
    if request == "remove-photo-2":
        return (row.get("dialogTitle") == "Remove attachment" and row.get("dialogMessage") == "Remove Photo 2?"
                and row.get("hasRemove") is True and row.get("hasCancel") is True)
    if request == "missing-status":
        return "statusValue" in row and row.get("statusValue") != "New" and row.get("requiredError") is True
    return request == "resolved-status" and row.get("statusValue") == "New" and row.get("requiredError") is False


def request_snapshot(device, request):
    device.shell("echo", request, ">", REQUEST)
    try:
        for _ in range(30):
            for line in reversed(events(device).splitlines()):
                if line.startswith("{"):
                    row = json.loads(line)
                    if snapshot_matches(row, request):
                        return row
            time.sleep(0.35)
        raise RuntimeError(f"Native accessibility window did not establish {request}")
    finally:
        device.shell("echo", "waiting", ">", REQUEST)


def remove_second_photo(device, axes, report):
    sequence = report["photoFocus"] = []
    seek = seek_focus(device, axes, sequence)
    mark(device, photoTraversal=True)
    for target in PHOTO_ACTIONS:
        mark(device, step=target)
        seek(target, named(target))
    report["orderedPhotoActions"] = observed_photo_actions(events(device))
    mark(device, step="confirm removal")
    activate_focus(device, axes)
    time.sleep(0.8)
    report["removalDialog"] = request_snapshot(device, "remove-photo-2")
    seek("confirm removal", lambda row: named("Remove")(row) and row.get("enabled") is True
         and row.get("id", "").endswith("/button1"), 12)
    activate_focus(device, axes)
    time.sleep(0.8)


def remaining_marked_photo(root):
    labels = [node.get("text", "") for node in root.iter("node") if node.get("package") == PACKAGE]
    if "1 attached" in labels:
        for label in labels:
            if label.startswith("Photo · ") and "1 markup" in label.split(" · "):
                return label
    return None


def submit_with_talkback(device, axes, report):
    sequence = report["submissionFocus"] = []
    seek = seek_focus(device, axes, sequence)

    def field(name):
        return lambda row: row.get("id", "").endswith("/" + name)

    mark(device, step="site name")
    seek("site name", field("site_name"))
    activate_focus(device, axes)
    value = "CrewTalkBack"
    time.sleep(0.7)
    device.shell("input", "text", value)
    for _ in range(12):
        rows = [json.loads(line) for line in events(device).splitlines() if line.startswith("{")]
        if any(row.get("type") == "TYPE_VIEW_TEXT_CHANGED" and row.get("package") == PACKAGE
               and field("site_name")(row) and row.get("text") == value for row in rows):
            break
        time.sleep(0.25)
    else:
        raise RuntimeError("No native text change on the focused Site name input")
    report["enteredSiteName"] = value
    if re.search(r"m(?:InputShown|IsInputViewShown)=true", device.shell("dumpsys", "input_method")):
        device.shell("input", "keyevent", "4")
        time.sleep(0.6)
    mark(device, step="missing status")
    seek("missing status", named("Status is required."))
    report["invalidStatus"] = request_snapshot(device, "missing-status")
    mark(device, step="status")
    seek("status", field("status"), 8, forward=False)
    mark(device, step="New option")
    activate_focus(device, axes)
    time.sleep(0.8)
    seek("New option", named("New"), 10)
    mark(device, step="Submit")
    activate_focus(device, axes)
    time.sleep(0.8)
    report["correctedStatus"] = request_snapshot(device, "resolved-status")
    seek("Submit", lambda row: named("Submit")(row) and row.get("enabled") is True)
    mark(device, step="Sync")
    activate_focus(device, axes)
    time.sleep(1)
    seek("Sync", named("Sync"))
    mark(device, step="saved Outbox")
    activate_focus(device, axes)
    time.sleep(1)
    pending = seek("saved Outbox", pending_record_id)
    report["focusedPendingRecordId"] = pending_record_id(pending)


def launch_from_home(device, component):
    device.shell("am", "start", "-W", "-a", MAIN, "-c", LAUNCHER, "-n", component)


def needs_notification_grant(package):
    return bool(re.search(r"^\s*" + re.escape(NOTIFICATIONS) + r": granted=false(?:,|$)", package, re.M))


def focus_prepared_form(device, launcher, receipt):
    consecutive = 0
    for index in range(20):
        state = device.shell("dumpsys", "window", "displays")
        receipt.write_text(state)
        current = re.search(r"^\s*mCurrentFocus=([^\n]*)", state, re.M)
        if current and re.search(r"\s" + re.escape(PACKAGE) + r"/", current[1]):
            consecutive += 1
            if consecutive == 2:
                return
        else:
            consecutive = 0
            if index % 4 == 0:
                device.shell("am", "start", "--activity-reorder-to-front", "-n", launcher)
        time.sleep(0.5)
    raise RuntimeError("The Field form did not regain window focus after enabling TalkBack")


def verify_restart(device, focused_id, launcher):
    def one_record(root):
        ids = capture["visible_outbox_ids"](root, OUTBOX)
        return next(iter(ids)) if len(ids) == 1 else None

    before = device.screen(one_record, "one submitted Outbox record")
    if before != focused_id:
        raise RuntimeError("TalkBack and the Outbox list identify different pending records")
    device.shell("am", "force-stop", PACKAGE)
    if device.shell("pidof " + PACKAGE + " || true"):
        raise RuntimeError("Field survived the process stop")
    launch_from_home(device, launcher)
    tap(device, ["Sync"])
    after = device.screen(one_record, "one Outbox record after relaunch")
    if after != before:
        raise RuntimeError("Submitted Outbox record changed after relaunch")
    return after


def observe_gestures(device, directory, exercise, report):
    state = device.shell("getevent", "-lp")
    (directory / "input-devices.txt").write_text(state)
    axes = touch_axes(state)
    device.shell("echo", "waiting", ">", REQUEST)
    observer_args = [*device.command, "shell", "am", "instrument", "-w", "-e", "field", PACKAGE, INPUT + "/.FormFocus"]
    with ThreadPoolExecutor(max_workers=1) as executor:
        observer = executor.submit(subprocess.check_output, observer_args, text=True, timeout=265)
        try:
            for _ in range(35):
                if observer.done():
                    raise RuntimeError("Focus observer exited before setup: " + observer.result())
                if '{"observerReady":true}' in events(device):
                    break
                time.sleep(0.4)
            else:
                raise RuntimeError("Timed out waiting for the focus observer")
            if exercise == "photos":
                remove_second_photo(device, axes, report)
            elif exercise == "submit":
                submit_with_talkback(device, axes, report)
            else:
                for index in range(1, 37):
                    mark(device, swipe=index)
                    swipe(device, axes, index)
                    time.sleep(0.5)
        finally:
            device.shell("echo", "done", ">", REQUEST)
        return observer.result()


def restore(device, key, previous):
    if previous == "null":
        device.shell("settings", "delete", "secure", key)
    else:
        device.shell("settings", "put", "secure", key, previous)


def run(device, apk, helper, directory, exercise=None):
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
    granted_notifications = False
    try:
        package = device.shell("dumpsys", "package", TALKBACK)
        version = re.search(r"^\s*versionName=(\S+)", package, re.M)
        if not version:
            raise RuntimeError("Google TalkBack is unavailable on this image")
        report["talkBackVersion"] = version[1]
        device.install(apk, verify_run_as=False)
        device.install(helper, verify_run_as=False)
        device.launch()
        capture["open_sample_form"](device)
        (directory / "before-talkback.xml").write_bytes(device.adb("exec-out", "cat", device.xml_path))
        if exercise == "photos":
            prepare_two_photos(device, directory)
        launcher = device.shell("cmd", "package", "resolve-activity", "--brief", "-a",
                                "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER",
                                PACKAGE).splitlines()[-1]
        if not re.fullmatch(re.escape(PACKAGE) + r"/[\w.$]+", launcher):
            raise RuntimeError("Cannot resolve the installed Field launcher")
        device.shell("logcat", "-c")
        if needs_notification_grant(package):
            device.shell("pm", "grant", TALKBACK, NOTIFICATIONS)
            granted_notifications = True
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
        if not re.search(r"touchExplorationEnabled\s*=\s*true", state, re.I):
            raise RuntimeError("TalkBack touch exploration did not become active")
        report["launcherIntent"] = {"action": MAIN, "category": LAUNCHER, "component": launcher}
        focus_prepared_form(device, launcher, directory / "window-before.txt")
        result = observe_gestures(device, directory, exercise, report)
        (directory / "instrument.txt").write_text(result)
        report.update(summarize(events(device)))
        if "INSTRUMENTATION_CODE: -1" not in result or (not exercise and report["observedSwipes"] != 36):
            raise RuntimeError("TalkBack focus observation did not complete: " + result)
        if exercise != "photos" and report["missingInputs"]:
            raise RuntimeError("No labelled TalkBack input focus for " + ", ".join(report["missingInputs"]))
        if exercise != "photos" and report["missingRequirement"]:
            raise RuntimeError("Required state is missing from TalkBack focus for " + ", ".join(report["missingRequirement"]))
        if exercise:
            for key, value in previous.items():
                restore(device, key, value)
            if exercise == "submit":
                report["restoredRecordId"] = verify_restart(device, report["focusedPendingRecordId"], launcher)
            else:
                report["retainedPhoto"] = device.screen(remaining_marked_photo, "one remaining photo with the original markup")
                (directory / "retained-photo.xml").write_bytes(device.adb("exec-out", "cat", device.xml_path))
    except Exception as error:
        report["error"] = str(error)
        current_xml = device.shell("cat " + shlex.quote(device.xml_path) + " 2>/dev/null || true")
        (directory / "last-hierarchy.xml").write_text(current_xml)
        raise
    finally:
        try:
            lines = events(device)
            (directory / "events.jsonl").write_text("\n".join(s for s in lines.splitlines() if s.startswith("{")) + "\n")
            report.update(summarize(lines))
            (directory / "focus.json").write_text(json.dumps(report, indent=2) + "\n")
            (directory / "focus.png").write_bytes(device.adb("exec-out", "screencap", "-p"))
            (directory / "window-after.txt").write_text(device.shell("dumpsys", "window", "displays"))
        finally:
            for key, value in previous.items():
                restore(device, key, value)
            if granted_notifications:
                device.shell("pm", "revoke", TALKBACK, NOTIFICATIONS)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--serial", required=True)
    parser.add_argument("--apk", type=Path, required=True)
    parser.add_argument("--input-apk", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    selection = parser.add_mutually_exclusive_group()
    selection.add_argument("--exercise-submit", action="store_const", const="submit", dest="exercise")
    selection.add_argument("--exercise-photos", action="store_const", const="photos", dest="exercise")
    args = parser.parse_args()
    run(Android(args.adb, args.serial), args.apk, args.input_apk, args.output, args.exercise)
