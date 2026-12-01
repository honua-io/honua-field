#!/usr/bin/env python3
"""Exercise selective full and paged downloads against the installed Android app and live fixture."""
import argparse
import json
import math
import os
from pathlib import Path
import re
import runpy
from urllib.request import Request, urlopen

ui = runpy.run_path(str(Path(__file__).with_name("check-adaptive-geometry.py")))
ordinary = runpy.run_path(str(Path(__file__).with_name("run-ordinary-scope-android.py")))
Android, PACKAGE, check = ui["Android"], ui["PACKAGE"], ui["check"]
visible_node, snapshot = ui["visible_node"], ui["snapshot"]
configure = ordinary["configure"]
airplane = ordinary["photo_gate"]["set_airplane_mode"]
BOUNDS = {"ScopeMinLatitude": "21.305", "ScopeMinLongitude": "-158.05",
          "ScopeMaxLatitude": "21.35", "ScopeMaxLongitude": "-157.95"}
SITES = {6891001: "Pump Station Alpha", 6891002: "Valve Vault Bravo", 6891003: "Generator Pad Charlie"}
SELECTED = {6891001, 6891002}


def read_fixture(port, key):
    url = (f"http://127.0.0.1:{port}/rest/services/mobile_offline_demo/FeatureServer/68910/query"
           "?where=1%3D1&outFields=objectid,site_name&returnGeometry=true&outSR=4326&f=json")
    with urlopen(Request(url, headers={"X-API-Key": key}), timeout=15) as response:
        features = json.load(response)["features"]
    sites = {f["attributes"]["objectid"]: (f["attributes"]["site_name"], f["geometry"]) for f in features}
    check(len(features) == len(SITES) and {i: v[0] for i, v in sites.items()} == SITES,
          f"Unexpected server inspection sites: {list(sites)}")
    south, west, north, east = map(float, BOUNDS.values())
    check((sites[6891001][1]["x"], sites[6891001][1]["y"]) == (west, south),
          "Expected the southwest boundary to intersect the first inspection site")
    check({i for i, (_, p) in sites.items() if west <= p["x"] <= east and south <= p["y"] <= north} == SELECTED,
          "The server geometries no longer exercise both the included and excluded sites")
    return sites


def texts(root):
    return [v for n in root.iter("node") if n.get("package") == PACKAGE
            for v in (n.get("text"), n.get("content-desc")) if v]


def tap_id(device, name):
    node = device.screen(lambda root: visible_node(root, name), name)
    x1, y1, x2, y2 = device.bounds(node)
    device.shell("input", "tap", str((x1 + x2) // 2), str((y1 + y2) // 2))


def open_scope(device):
    tap_id(device, "SyncDownloadScopeButton")
    device.screen(lambda root: visible_node(root, "ScopeLayerEnabled"), "download scope editor")


def launched_sync(device):
    device.launch()
    device.tap("Sync")


def back_to_sync(device):
    device.shell("input", "keyevent", "KEYCODE_BACK")
    device.screen(lambda root: visible_node(root, "SyncDownloadScopeButton"), "sync center")


def read_plan(device, enabled, area=False):
    def read(root):
        switch = visible_node(root, "ScopeLayerEnabled")
        if switch is None or switch.get("checked") != str(enabled).lower():
            return None
        result = {"enabled": enabled, "bounds": {}}
        if enabled:
            for name, expected in BOUNDS.items():
                node = visible_node(root, name)
                if node is None:
                    return None
                value = node.get("text", "").strip()
                # Android accessibility can prefix the Entry value with its semantic label.
                label = node.get("content-desc", "")
                if label:
                    value = value.removeprefix(label).removeprefix(",").strip()
                try:
                    number = float(value) if value else None
                except ValueError:
                    return None
                if (area and (number is None or not math.isclose(number, float(expected), abs_tol=1e-9))) or (
                        not area and number is not None):
                    return None
                result["bounds"][name] = number
        return result

    return device.screen(read, f"persisted scope (enabled={enabled}, area={area})")


def shown_records(device, ids):
    expected_status = "Downloaded records" if ids else "No downloaded records."
    device.element(expected_status)
    if not ids:
        return {}

    def page(root):
        scroll = next((n for n in root.iter("node")
                       if n.get("package") == PACKAGE and n.get("scrollable") == "true"), None)
        return texts(root), device.bounds(scroll) if scroll is not None else None

    found, names = set(), set()
    previous = None
    for _ in range(12):  # Three fixture rows, at most a few viewports each.
        labels, viewport = device.screen(page, "downloaded rows")
        found.update(int(i) for label in labels for i in re.findall(r"\bObject ID (\d+)\b", label))
        names.update(i for i, name in SITES.items() if any(name in label for label in labels))
        if viewport is None or labels == previous:
            break
        previous = labels
        left, top, right, bottom = viewport
        x, height = str((left + right) // 2), bottom - top
        device.shell("input", "swipe", x, str(bottom - height // 6), x, str(top + height // 4), "450")
    else:
        raise RuntimeError("Could not reach the end of the downloaded record list")
    check(found == ids and names == ids, f"Expected {sorted(ids)}, found IDs {sorted(found)} and site names {sorted(names)}")
    return {i: SITES[i] for i in sorted(found)}


def pull(device, ids, *, paged=False):
    if paged:
        device.tap("Resilient paged inbox pull")
        device.tap("Pull from start")
    else:
        device.tap("Pull from server")

    def read(root):
        labels = texts(root)
        for label in labels:
            if paged:
                match = re.fullmatch(r"Complete: (\d+) pulled · (\d+) new · (\d+) conflict\(s\)\.", label)
                if match and int(match[1]) == len(ids) and int(match[3]) == 0:
                    rows = {int(i) for line in labels for i in re.findall(r"\bObject #(\d+)\b", line)}
                    if rows == ids:
                        return label
            else:
                match = re.fullmatch(r"Pulled: (\d+) new · (\d+) conflict\(s\) · (\d+) unchanged\.", label)
                if match and int(match[1]) + int(match[3]) == len(ids) and int(match[2]) == 0:
                    return label
        return None

    status = device.screen(read, f"{'paged' if paged else 'full'} pull of {sorted(ids)}")
    if paged:
        back_to_sync(device)
    return status


def run(device, directory, key, primary, alternate, report):
    def forward():
        for port in (*primary, *alternate):
            device.adb("reverse", f"tcp:{port}", f"tcp:{port}")

    def deployment(ports):
        configure(device, *(f"127.0.0.1:{p}" for p in ports), key)
        launched_sync(device)
        open_scope(device)

    def save():
        tap_id(device, "ScopeSaveButton")
        device.element("Download scope saved.")

    report["serverSites"] = read_fixture(primary[0], key)
    airplane(device, False)
    forward()
    print("Checking the default whole-layer download", flush=True)
    deployment(alternate)
    report["unset"] = read_plan(device, True)
    shown_records(device, set())
    back_to_sync(device)
    report["wholeLayerPull"] = pull(device, set(SITES))
    open_scope(device)
    shown_records(device, set(SITES))

    print("Saving the primary deployment's bounds and restarting the app", flush=True)
    deployment(primary)
    read_plan(device, True)
    shown_records(device, set())
    for name, coordinate in BOUNDS.items():
        tap_id(device, name)
        device.shell("input", "text", coordinate)
    if re.search(r"(mInputShown|isInputViewShown)=true", device.shell("dumpsys", "input_method")):
        device.shell("input", "keyevent", "KEYCODE_BACK")
    save()
    device.shell("am", "force-stop", PACKAGE)
    launched_sync(device)
    open_scope(device)
    report["boundedAfterRestart"] = read_plan(device, True, area=True)
    back_to_sync(device)
    report["boundedPaged"] = pull(device, SELECTED, paged=True)
    print("Checking downloaded records after an offline restart", flush=True)
    device.adb("reverse", "--remove-all")
    check(not device.adb("reverse", "--list").strip(), "Device still has a route to the fixture")
    airplane(device, True)
    device.shell("am", "force-stop", PACKAGE)
    launched_sync(device)
    open_scope(device)
    read_plan(device, True, area=True)
    report["offlineRecordsAfterRestart"] = shown_records(device, SELECTED)
    snapshot(device, directory, "offline-records")
    airplane(device, False)
    forward()
    back_to_sync(device)
    report["boundedFull"] = pull(device, SELECTED)
    open_scope(device)
    shown_records(device, SELECTED)
    back_to_sync(device)
    open_scope(device)
    print("Disabling the layer and checking both pull modes", flush=True)
    tap_id(device, "ScopeLayerEnabled")
    save()
    shown_records(device, set())
    device.shell("am", "force-stop", PACKAGE)
    launched_sync(device)
    open_scope(device)
    report["disabledAfterRestart"] = read_plan(device, False)
    shown_records(device, set())
    back_to_sync(device)
    report["disabledPaged"] = pull(device, set(), paged=True)
    report["disabledFull"] = pull(device, set())
    open_scope(device)
    shown_records(device, set())

    print("Reopening the alternate deployment's whole-layer cache", flush=True)
    deployment(alternate)
    read_plan(device, True)
    report["alternateDeploymentRecords"] = shown_records(device, set(SITES))
    report["passed"] = True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial")
    parser.add_argument("artifacts", type=Path)
    parser.add_argument("key_file", type=Path)
    args = parser.parse_args()
    device = Android(os.environ.get("ADB", "adb"), args.serial)
    ports = [int(os.environ[f"HONUA_E2E_{name}_PORT"]) for name in ("HTTP", "GRPC", "ALTERNATE_HTTP", "ALTERNATE_GRPC")]
    args.artifacts.mkdir(parents=True, exist_ok=True)
    report = {"passed": False}
    try:
        run(device, args.artifacts, args.key_file.read_text().strip(), ports[:2], ports[2:], report)
    except Exception as error:
        report["error"] = str(error)
        snapshot(device, args.artifacts, "failed-scope")
        raise
    finally:
        (args.artifacts / "download-scope.json").write_text(json.dumps(report, indent=2) + "\n")
        device.adb("reverse", "--remove-all")
        airplane(device, False)


if __name__ == "__main__":
    main()
