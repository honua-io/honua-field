#!/usr/bin/env python3
"""Exercise a county tree condition and point update across two offline app restarts."""
import argparse
import json
import os
from pathlib import Path
import re
import runpy
import time
from urllib.request import Request, urlopen

HERE = Path(__file__).resolve().parent
scope = runpy.run_path(str(HERE / "check-download-scope.py"))
tree_mod = runpy.run_path(str(HERE / "county/tree_inventory.py"))
Android, PACKAGE, check = (scope[k] for k in ("Android", "PACKAGE", "check"))
TREE, NEIGHBOR = tree_mod["TARGET_ID"], tree_mod["NEIGHBOR_ID"]
LAT, LON = tree_mod["UPDATED_LAT"], tree_mod["UPDATED_LON"]


def trees(port, key):
    def get(route):
        req = Request(f"http://127.0.0.1:{port}{route}", headers={"X-API-Key": key})
        with urlopen(req, timeout=15) as reply:
            return json.load(reply)
    return tree_mod["read_trees"](get)


def scroll_to(device, ident):
    def lookup(root):
        scroll = next((n for n in root.iter("node") if n.get("package") == PACKAGE
                       and n.get("scrollable") == "true"), None)
        return scope["visible_node"](root, ident), device.bounds(scroll) if scroll is not None else None

    for _ in range(10):
        target, viewport = device.screen(lookup, "downloaded county trees")
        if target is not None:
            scope["tap_id"](device, ident)
            return
        check(viewport, f"{ident} missing from downloaded trees")
        left, top, right, bottom = viewport
        x, height = str((left + right) // 2), bottom - top
        device.shell("input", "swipe", x, str(bottom - height // 6), x, str(top + height // 4), "450")
    raise RuntimeError(f"Could not reach {ident}")


def replace_text(device, ident, value):
    scope["tap_id"](device, ident)
    device.shell("input", "keyevent", "KEYCODE_MOVE_END", *(["KEYCODE_DEL"] * 24))
    device.shell("input", "text", str(value))
    if re.search(r"(mInputShown|isInputViewShown)=true", device.shell("dumpsys", "input_method")):
        device.shell("input", "keyevent", "KEYCODE_BACK")


def run(device, directory, key, report):
    http, grpc = (int(os.environ[f"HONUA_E2E_{protocol}_PORT"]) for protocol in ("HTTP", "GRPC"))

    def connect():
        scope["airplane"](device, False)
        for port in (http, grpc):
            device.adb("reverse", f"tcp:{port}", f"tcp:{port}")

    def cold_sync():
        device.shell("am", "force-stop", PACKAGE)
        scope["launched_sync"](device)

    connect()
    before = trees(http, key)
    tree_mod["check_seed"](before)
    report["before"] = before
    scope["configure"](device, f"127.0.0.1:{http}", f"127.0.0.1:{grpc}", key,
                       service_id="field_county", layer_id=tree_mod["LAYER_ID"])
    scope["launched_sync"](device)
    report["pull"] = scope["pull"](device, {TREE, NEIGHBOR})
    device.adb("reverse", "--remove-all")
    check(not device.adb("reverse", "--list").strip(), "Fixture route still present")
    scope["airplane"](device, True)
    cold_sync()
    scope["open_scope"](device)
    scroll_to(device, f"EditObservation-{TREE}")
    replace_text(device, "ObservationCondition", tree_mod["UPDATED_CONDITION"])
    replace_text(device, "ObservationLatitude", LAT)
    replace_text(device, "ObservationLongitude", LON)
    scope["tap_id"](device, "ObservationSave")
    device.element("Observation saved to Outbox.")
    scope["snapshot"](device, directory, "saved-offline")
    cold_sync()
    device.element("PendingUpdate")
    scope["snapshot"](device, directory, "queued-after-cold-start")
    tree_mod["check_offline_unchanged"](before, trees(http, key))
    connect()
    device.tap("Sync now")
    deadline = time.monotonic() + 65
    while True:
        after = trees(http, key)
        if after[TREE]["attributes"]["condition"] == tree_mod["UPDATED_CONDITION"]:
            break
        check(time.monotonic() < deadline, "Condition was not replayed")
        time.sleep(1)
    report["verification"] = tree_mod["check_update"](before, after)
    device.element("Nothing waiting to upload.")
    report.update(after=after, passed=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial")
    parser.add_argument("artifacts", type=Path)
    parser.add_argument("key_file", type=Path)
    args = parser.parse_args()
    args.artifacts.mkdir(parents=True, exist_ok=True)
    device = Android(os.environ.get("ADB", "adb"), args.serial)
    report = {"passed": False}
    try:
        run(device, args.artifacts, args.key_file.read_text().strip(), report)
    except Exception as exc:
        report["error"] = str(exc)
        scope["snapshot"](device, args.artifacts, "failed")
        raise
    finally:
        (args.artifacts / "tree-observation.json").write_text(json.dumps(report, indent=2) + "\n")
        device.adb("reverse", "--remove-all")
        scope["airplane"](device, False)


if __name__ == "__main__":
    main()
