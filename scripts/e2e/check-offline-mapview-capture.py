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
import subprocess
import uuid
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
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
    projected = x + pan[0], y + pan[1]
    check(math.dist(projected, end) <= 12*density,
          f"Exported vertex {actual[0]} projects to {projected}, expected release {end} after pan {pan}. "
          f"Canvas {rect}, density {density}")
    return moved


def frame_timings(timing):
    frames = {}
    blocks = timing.split("---PROFILEDATA---")
    check(len(blocks) > 1 and len(blocks) % 2 == 1, "Missing Android gfxinfo profile data")
    for block in blocks[1::2]:
        rows = csv.DictReader(block.strip().splitlines())
        check({"Flags", "IntendedVsync", "FrameCompleted"}.issubset(rows.fieldnames or []),
              "Malformed Android gfxinfo profile header")
        for row in rows:
            try:
                flags, start, end = (int(row[key]) for key in ("Flags", "IntendedVsync", "FrameCompleted"))
            except (TypeError, ValueError) as error:
                raise RuntimeError(f"Malformed Android gfxinfo row {rows.line_num}") from error
            if flags == 0 and 0 < start < end < 2**63-1:
                frames[start] = max(end, frames.get(start, end))
    return frames


def timed_swipe(device, start, end):
    # Place markers around the input command on the device. Logcat's monotonic
    # output uses the same clock as gfxinfo, including on a handset after sleep.
    token = uuid.uuid4().hex
    coordinates = " ".join(str(int(value)) for value in (*start, *end))
    device.shell(f"log -t FieldGesture {token}-start && input swipe {coordinates} 550 && log -t FieldGesture {token}-end")
    log = device.shell("logcat", "-d", "-b", "main", "-v", "threadtime", "-v", "monotonic", "-v", "usec",
                       "-s", "FieldGesture:I")
    stamps = {}
    for seconds, micros, phase in re.findall(r"(?m)^\s*(\d+)\.(\d{6})[^\n]* " + token + r"-(start|end)$", log):
        stamps[phase] = int(seconds) * 1_000_000_000 + int(micros) * 1000
    check(stamps.get("end", 0) > stamps.get("start", 0) > 0, "Missing Android monotonic swipe markers")
    return stamps["start"], stamps["end"]


def sample_gestures(device, directory, name, a, b):
    latencies, counts, windows = [], [], []
    for index, (start, end) in enumerate([(a, b), (b, a)] * 3, 1):
        device.shell("dumpsys", "gfxinfo", PACKAGE, "reset")
        begin_ns, end_ns = timed_swipe(device, start, end)
        timing = device.shell("dumpsys", "gfxinfo", PACKAGE, "framestats")
        (directory / f"{name}-{index}-framestats.txt").write_text(timing)
        frames = frame_timings(timing)
        active = [(start, end) for start, end in frames.items() if begin_ns <= start < end_ns]
        counts.append(len(active))
        windows.append([begin_ns, end_ns])
        latencies.extend((end - start) / 1e6 for start, end in active)
    latencies.sort()
    elapsed_ns = sum(end - start for start, end in windows)
    return {"gestureMonotonicNs": windows, "framesPerGesture": counts, "sampledWindowFrames": sum(counts),
            "windowFramesPerSecond": sum(counts) * 1e9 / elapsed_ns,
            "p95WindowFrameMs": latencies[math.ceil(len(latencies) * 0.95) - 1] if latencies else None}


def total_pss(memory):
    match = re.search(r"TOTAL PSS:\s*([\d,]+)", memory)
    return int(match[1].replace(",", "")) if match else None


def webview_processes(device, directory):
    processes = device.shell("ps", "-A", "-o", "PID,PPID,NAME,ARGS")
    services = device.shell("dumpsys", "activity", "services")
    memory = device.shell("dumpsys", "meminfo")
    (directory / "device-meminfo.txt").write_text(memory)
    # Isolated WebView processes can omit their per-PID App Summary on Android 13.
    pss_section = memory.partition("Total PSS by process:\n")[2].partition("\n\n")[0]
    pss_by_pid = {pid: (name, int(kib.replace(",", ""))) for kib, name, pid in re.findall(
        r"(?m)^\s*([\d,]+)K:\s+([^\n]+?) \(pid (\d+)(?: / [^)]*)?\)$", pss_section)}
    (directory / "processes.txt").write_text(processes)
    (directory / "activity-services.txt").write_text(services)
    rows = [parts for line in processes.splitlines() if len(parts := line.split(None, 3)) >= 3 and parts[0].isdigit()]
    app_pids = {pid for pid, _, name, *_ in rows if name == PACKAGE}
    # ActivityManager identifies the serving process and its client in each service record.
    bound_pids = set()
    for block in re.split(r"(?m)^\s*\* ServiceRecord\{", services)[1:]:
        if re.search(r"(?:client|Client).*?ProcessRecord\{[^}]*:\s*" + re.escape(PACKAGE) + r"/", block):
            serving = re.search(r"(?m)^\s*app=ProcessRecord\{\S+\s+(\d+):", block)
            if serving:
                bound_pids.add(serving[1])
    evidence = []
    for pid, parent, name, *args in rows:
        command = " ".join([name, *args]).lower()
        if not re.search(r"sandboxed_process|privileged_process|org\.chromium|--type=(renderer|gpu-process)", command):
            continue
        if pid in app_pids:
            continue
        reason = ("Field child process" if parent in app_pids else
                  "Field service binding" if pid in bound_pids else
                  "Field package process" if name.startswith(PACKAGE + ":") else None)
        role = ("gpu" if "--type=gpu-process" in command else "renderer" if "--type=renderer" in command else
                "sandboxed WebView process" if "sandboxed" in command else "WebView subprocess (role undisclosed)")
        entry = {"pid": int(pid), "name": name, "role": role, "attribution": reason, "pssKiB": None}
        if reason:
            try:
                summary = device.shell("dumpsys", "meminfo", "-s", pid)
                (directory / f"meminfo-{pid}.txt").write_text(summary)
                entry["pssKiB"] = total_pss(summary)
            except subprocess.CalledProcessError:
                pass  # A renderer can exit between process and memory snapshots.
            aggregate = pss_by_pid.get(pid)
            if entry["pssKiB"] is None and aggregate and aggregate[0].startswith(name):
                entry["pssKiB"] = aggregate[1]  # ps may truncate a long WebView process name.
        evidence.append(entry)
    notes = [f"No separately attributable {role} PSS exposed by Android."
             for role in ("renderer", "gpu") if not any(x["role"] == role and x["pssKiB"] is not None for x in evidence)]
    return {"processes": evidence, "attributionLimits": notes}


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
    pss = total_pss(memory)
    check(pss is not None, "Android did not report total app PSS")
    return {"pan": pan_frames, "vertexDrag": drag_frames, "appProcessPssKiB": pss,
            "webViewProcesses": webview_processes(device, directory)}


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
    except Exception as error:
        result["error"] = str(error)
        observations = result["failureObservationsUtc"] = {}
        try:
            geometry["snapshot"](device, directory, "failure")
            observations["screenshotCompleted"] = datetime.now(timezone.utc).isoformat()
            device.shell("rm", "-f", device.xml_path)
            # UIAutomator waits for idle and may capture a later window. Android
            # can also print the failure to stderr while returning a zero status.
            observations["hierarchyStarted"] = datetime.now(timezone.utc).isoformat()
            dump = device.shell("uiautomator", "dump", device.xml_path, "2>&1")
            observations["hierarchyCompleted"] = datetime.now(timezone.utc).isoformat()
            check("dumped to:" in dump.lower(), f"UIAutomator dump failed: {dump}")
            hierarchy = device.adb("exec-out", "cat", device.xml_path)
            check(ET.fromstring(hierarchy).tag == "hierarchy", "Failure dump did not contain an Android UI hierarchy")
            (directory / "failure.xml").write_bytes(hierarchy)
        except (OSError, RuntimeError, subprocess.SubprocessError, ET.ParseError) as diagnostic_error:
            result["diagnosticError"] = str(diagnostic_error)
        raise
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
