#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc.
# SPDX-License-Identifier: Apache-2.0
"""Compare installed Field renderers offline on one dedicated USB device or emulator."""

import argparse
import csv
import hashlib
import json
import math
import re
import runpy
from pathlib import Path

here = Path(__file__).parent
basemap = runpy.run_path(str(here / "run-installed-android-basemap.py"))
geometry = runpy.run_path(str(here / "check-adaptive-geometry.py"))
Android, PACKAGE = basemap["Android"], basemap["PACKAGE"]
check, bounds = geometry["check"], geometry["node_bounds"]


def canvas(device):
    return device.screen(lambda root: bounds(root, "Geometry drawing area", "GeometryCanvas"), "capture canvas")


def fraction(rect, x, y):
    left, top, right, bottom = rect
    return round(left + (right-left)*x), round(top + (bottom-top)*y)


def start(device, candidate):
    basemap["geometry"](device)
    if candidate:
        device.element("HonuaMapView ready")
    else:
        device.screen(lambda root: canvas_visible_without_renderer(root), "legacy renderer")


def canvas_visible_without_renderer(root):
    return bounds(root, "Geometry drawing area", "GeometryCanvas") if not bounds(root, "GeometryRenderer") else None


def screen_point(rect, coord, density):
    # Independent north-up Web Mercator projection for Field's initial zoom and center.
    def world(lon, lat):
        size = 256 * 2**12
        return ((lon + 180) / 360 * size, (1-math.asinh(math.tan(math.radians(lat)))/math.pi)/2 * size)
    center = world(-157.81, 21.31)
    point = world(*coord)
    ox, oy = fraction(rect, 0.5, 0.5)
    return round(ox+(point[0]-center[0])*density), round(oy+(point[1]-center[1])*density)


def swipe(device, start, end):
    device.shell("input", "swipe", *map(str, (*start, *end)), "550")


def move(device, before, density, pan=(0, 0)):
    rect = canvas(device)
    orig = before["coordinates"][0]
    sx, sy = screen_point(rect, orig[0], density)
    start = sx + pan[0], sy + pan[1]
    end = start[0] + round(24*density), start[1] + round(16*density)
    check(rect[0] < start[0] < end[0] < rect[2] and rect[1] < start[1] < end[1] < rect[3],
          f"Vertex would leave the canvas {rect}")
    swipe(device, start, end)
    moved = geometry["captured_polygon"](device)
    actual = moved["coordinates"][0]
    check(actual[1:3] == orig[1:3] and actual[0] != orig[0], "Drag did not move just the selected vertex")
    x, y = screen_point(rect, actual[0], density)
    check(math.dist((x + pan[0], y + pan[1]), end) <= 12*density, "Exported vertex drifted from touch position")
    return moved


def sample_gestures(device, directory, name, a, b):
    device.shell("dumpsys", "gfxinfo", PACKAGE, "reset")
    commands = [f"input swipe {p[0]} {p[1]} {q[0]} {q[1]} 550" for p, q in [(a, b), (b, a)]*3]
    device.shell(" && ".join(commands))
    timing = device.shell("dumpsys", "gfxinfo", PACKAGE, "framestats")
    (directory / f"{name}-framestats.txt").write_text(timing)
    frames = {}
    for block in timing.split("---PROFILEDATA---")[1::2]:
        for row in csv.DictReader(block.strip().splitlines()):
            if row.get("Flags") == "0":
                start, end = int(row["IntendedVsync"]), int(row["FrameCompleted"])
                if 0 < start < end < 2**63-1:
                    frames[start] = max(end, frames.get(start, end))
    check(len(frames) > 1, "Android did not report comparable window frame timings")
    latency = sorted((end-start)/1e6 for start, end in frames.items())
    return {"sampledWindowFrames": len(frames),
            "windowFramesPerSecond": (len(frames)-1)*1e9/(max(frames)-min(frames)),
            "p95WindowFrameMs": latency[math.ceil(len(latency)*0.95)-1]}


def performance(device, directory, vertex, density, pan):
    rect = canvas(device)
    a, b = fraction(rect, 0.12, 0.12), fraction(rect, 0.30, 0.12)
    pan_frames = sample_gestures(device, directory, "pan", a, b)
    x, y = screen_point(rect, vertex, density)
    a = x + pan[0], y + pan[1]
    b = a[0] + round(18*density), a[1] + round(12*density)
    check(rect[0] < a[0] < b[0] < rect[2] and rect[1] < a[1] < b[1] < rect[3],
          "Benchmark vertex outside the canvas")
    drag_frames = sample_gestures(device, directory, "vertex", a, b)
    memory = device.shell("dumpsys", "meminfo", "-s", PACKAGE)
    (directory / "app-meminfo.txt").write_text(memory)
    # Include all processes so the separate WebView renderer is visible on a dedicated device.
    (directory / "device-meminfo.txt").write_text(device.shell("dumpsys", "meminfo"))
    pss = re.search(r"TOTAL PSS:\s*([\d,]+)", memory)
    check(pss is not None, "Android did not report total app PSS")
    return {"pan": pan_frames, "vertexDrag": drag_frames, "appProcessPssKiB": int(pss[1].replace(",", ""))}


def exercise(device, apk, directory, candidate, result):
    directory.mkdir()
    tile = basemap["solid_png"](basemap["LEGACY_COLOR"])
    result["apkSha256"] = hashlib.sha256(apk.read_bytes()).hexdigest()
    device.install(apk)
    try:
        basemap["seed_legacy"](device, tile)
        start(device, candidate)
        basemap["capture_color"](device, directory / "offline-start.png", basemap["LEGACY_COLOR"])
        picker = device.screen(lambda root: bounds(root, "GeometryType", "Point"), "geometry type picker")
        device.shell("input", "tap", *map(str, fraction(picker, 0.5, 0.5)))
        device.tap("Polygon")
        device.element("Polygon: 0 vertex(es)")
        for n, pos in enumerate([(0.25, 0.32), (0.67, 0.38), (0.47, 0.72)], 1):
            device.shell("input", "tap", *map(str, fraction(canvas(device), *pos)))
            device.element(f"Polygon: {n} vertex(es)" + (" ✓" if n == 3 else ""))
        original = result["original"] = geometry["captured_polygon"](device)
        density = int(re.findall(r"density: (\d+)", device.shell("wm", "density"))[-1])/160
        edited = result["edited"] = move(device, original, density)
        rect = canvas(device)
        a, b = fraction(rect, 0.12, 0.12), fraction(rect, 0.30, 0.12)
        swipe(device, a, b)
        check(geometry["captured_polygon"](device) == edited, "Pan changed saved polygon")
        device.shell("am", "force-stop", PACKAGE)
        start(device, candidate)
        device.tap("Reopen saved geometry")
        device.element("Polygon: 3 vertex(es) ✓")
        result["reopened"] = geometry["captured_polygon"](device)
        check(result["reopened"] == edited, "Restart changed saved polygon")
        # The old vertex must be hit at its panned position after restart.
        pan = b[0]-a[0], b[1]-a[1]
        result["editedAfterRestart"] = move(device, edited, density, pan)
        basemap["capture_color"](device, directory / "offline-reopened.png", basemap["LEGACY_COLOR"])
        result["performance"] = performance(device, directory, result["editedAfterRestart"]["coordinates"][0][0],
                                            density, pan)
        result["offlineAtEnd"] = geometry["wait_offline"](device)
        device.shell("am", "force-stop", PACKAGE)
        result["sqliteTiles"] = basemap["source_tiles"](device, directory, basemap["LEGACY_TEMPLATE"], tile)
    finally:
        device.adb("uninstall", PACKAGE)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--serial", required=True)
    parser.add_argument("--legacy-apk", type=Path, required=True)
    parser.add_argument("--mapview-apk", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    check(args.legacy_apk.is_file() and args.mapview_apk.is_file(), "Supply both APKs")
    args.report.mkdir(parents=True, exist_ok=False)
    device = Android(args.adb, args.serial)
    check(not device.shell("pm", "list", "packages", PACKAGE), "Dedicated device must start without Field installed")
    original = geometry["radio_settings"](device)
    report = {"device": device.shell("getprop", "ro.product.model"),
              "build": device.shell("getprop", "ro.build.fingerprint"),
              "webview": device.shell("dumpsys", "webviewupdate"),
              "size": device.shell("wm", "size"), "density": device.shell("wm", "density"),
              "emulated": device.shell("getprop", "ro.kernel.qemu") == "1", "passed": False}
    try:
        device.shell("input", "keyevent", "KEYCODE_WAKEUP")
        device.shell("wm", "dismiss-keyguard")
        basemap["set_network"](device, False)
        report["offlineAtStart"] = geometry["wait_offline"](device)
        for name, apk in [("legacy", args.legacy_apk), ("mapview", args.mapview_apk)]:
            report[name] = {}
            exercise(device, apk, args.report / name, name == "mapview", report[name])
        report["passed"] = True
    finally:
        (args.report / "results.json").write_text(json.dumps(report, indent=2) + "\n")
        device.shell("cmd", "connectivity", "airplane-mode", "enable" if original["airplane_mode_on"] == "1" else "disable")
        for key, radio in [("wifi_on", "wifi"), ("mobile_data", "data")]:
            device.shell("svc", radio, "enable" if original[key] == "1" else "disable")


if __name__ == "__main__":
    main()
