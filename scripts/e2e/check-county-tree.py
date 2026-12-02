#!/usr/bin/env python3
"""Exercise a county tree condition and point update across two offline app restarts."""
import argparse
import json
import math
import os
from pathlib import Path
import re
import runpy
import time
from urllib.request import Request, urlopen

scope = runpy.run_path(str(Path(__file__).with_name("check-download-scope.py")))
Android, PACKAGE, check = (scope[k] for k in ("Android", "PACKAGE", "check"))
TREE, NEIGHBOR = 6910201, 6910202
LAT, LON = 20.89115, -156.47139


def trees(port, key):
    path = "/rest/services/field_county/FeatureServer/69102/query"
    params = "where=1%3D1&outFields=*&returnGeometry=true&outSR=4326&f=json"
    req = Request(f"http://127.0.0.1:{port}{path}?{params}", headers={"X-API-Key": key})
    with urlopen(req, timeout=15) as reply:
        features = json.load(reply)["features"]
    check(len(features) == 2, "Expected exactly two county trees")
    rows = {f["attributes"]["objectid"]: f for f in features}
    check(set(rows) == {TREE, NEIGHBOR}, "County tree IDs changed")
    return rows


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
        device.shell("input", "swipe", x, str(bottom-height//6), x, str(top+height//4), "450")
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
    check(before[TREE]["attributes"]["asset_code"] == "COUNTY-TREE-001"
          and before[TREE]["attributes"]["condition"] == "good"
          and before[NEIGHBOR]["attributes"]["asset_code"] == "COUNTY-TREE-002", "Unexpected seed")
    check((before[TREE]["geometry"]["x"], before[TREE]["geometry"]["y"]) != (LON, LAT),
          "Observation must change both location and condition")
    report["before"] = before
    scope["configure"](device, f"127.0.0.1:{http}", f"127.0.0.1:{grpc}", key,
                       service_id="field_county", layer_id=69102)
    scope["launched_sync"](device)
    report["pull"] = scope["pull"](device, {TREE, NEIGHBOR})
    device.adb("reverse", "--remove-all")
    check(not device.adb("reverse", "--list").strip(), "Fixture route still present")
    scope["airplane"](device, True)
    cold_sync()
    scope["open_scope"](device)
    scroll_to(device, f"EditObservation-{TREE}")
    replace_text(device, "ObservationCondition", "poor")
    replace_text(device, "ObservationLatitude", LAT)
    replace_text(device, "ObservationLongitude", LON)
    scope["tap_id"](device, "ObservationSave")
    device.element("Observation saved to Outbox.")
    scope["snapshot"](device, directory, "saved-offline")
    cold_sync()
    device.element("PendingUpdate")
    scope["snapshot"](device, directory, "queued-after-cold-start")
    check(trees(http, key) == before, "Server changed while the app was offline")
    connect()
    device.tap("Sync now")
    deadline = time.monotonic() + 65
    while True:
        after = trees(http, key)
        if after[TREE]["attributes"]["condition"] == "poor":
            break
        check(time.monotonic() < deadline, "Condition was not replayed")
        time.sleep(1)
    check(after[NEIGHBOR] == before[NEIGHBOR], "Neighboring tree changed")
    row = after[TREE]
    check(all(row["attributes"][field] == before[TREE]["attributes"][field]
              for field in ("objectid", "asset_code", "name")), "Selected tree identity changed")
    check(all(math.isclose(row["geometry"][k], v, rel_tol=0, abs_tol=1e-7)
              for k, v in (("x", LON), ("y", LAT))), "Selected point did not move to the observed coordinates")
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
