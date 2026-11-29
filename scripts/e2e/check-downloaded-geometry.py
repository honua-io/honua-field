#!/usr/bin/env python3
"""Verify downloaded vertex and edge snapping on installed Android phone and tablet layouts."""

import argparse
import json
import math
import os
from pathlib import Path
import runpy
import subprocess
from urllib.request import Request, urlopen

adaptive = runpy.run_path(str(Path(__file__).with_name("check-adaptive-geometry.py")))
Android, PACKAGE = adaptive["Android"], adaptive["PACKAGE"]
check, node_bounds = adaptive["check"], adaptive["node_bounds"]
captured_geometry, snapshot = adaptive["captured_geometry"], adaptive["snapshot"]
ORACLE_PATH = ("/rest/services/mobile_offline_demo/FeatureServer/68920/query"
               "?objectIds=6892003&outFields=objectid&returnGeometry=true&outSR=4326&f=json")
VERTEX_STATUS = "Snapped to a downloaded feature vertex."
EDGE_STATUS = "Snapped to a downloaded feature edge."


def readback(port, key):
    request = Request(f"http://127.0.0.1:{port}{ORACLE_PATH}", headers={"X-API-Key": key})
    with urlopen(request, timeout=15) as response:
        features = json.load(response)["features"]
    check(len(features) == 1 and len(features[0]["geometry"]["rings"]) == 1, "Missing fixture ring")
    ring = [point[:2] for point in features[0]["geometry"]["rings"][0]]
    check(ring[0] == ring[-1] and len(ring) == 5, "Unexpected fixture ring")
    lower_edge = sorted(set(tuple(point) for point in ring if point[1] == min(p[1] for p in ring)))
    check(len(lower_edge) == 2, "Expected a horizontal edge")
    return ring, lower_edge


def configure(device, http, grpc, key, layer):
    device.shell("am", "force-stop", PACKAGE)
    settings = {"server": {"baseUrl": f"http://127.0.0.1:{http}",
                           "grpcDevelopmentBaseUrl": f"http://127.0.0.1:{grpc}", "layerId": layer},
                "demo": {"apiKey": key}}
    subprocess.run([*device.command, "shell",
                    f"run-as {PACKAGE} sh -c 'mkdir -p files && cat > files/appsettings.local.json'"],
                   input=json.dumps(settings), text=True, check=True, timeout=15)
    device.launch()
    device.tap("Geometry")


def canvas(device):
    return device.screen(lambda root: node_bounds(root, "Geometry drawing area", "GeometryCanvas"), "canvas")


def pixel(bounds, dx, dy):
    left, top, right, bottom = bounds
    return round((left + right) / 2 + dx), round((top + bottom) / 2 + dy)


def enter_line(device):
    node = device.screen(lambda root: node_bounds(root, "GeometryType", "Point"), "geometry type")
    device.shell("input", "tap", *map(str, pixel(node, 0, 0)))
    device.tap("Line")
    device.element("Line: 0 vertex(es)")
    zoom = device.screen(lambda root: node_bounds(root, "Zoom in", "+"), "Zoom in")
    for _ in range(6):
        device.shell("input", "tap", *map(str, pixel(zoom, 0, 0)))


def close_to(point, expected, tolerance=1e-9):
    return all(math.isclose(a, b, rel_tol=0, abs_tol=tolerance)
               for a, b in zip(point, expected, strict=True))


def verify_offline(device, artifacts, name, edge, density):
    enter_line(device)

    def tap_offset(x, y):
        device.shell("input", "tap", *map(str, pixel(canvas(device), x * density, y * density)))

    def drag_raw():
        bounds = canvas(device)
        start = pixel(bounds, 0, 0)
        end = pixel(bounds, 30 * density, 4 * density)
        device.shell("input", "swipe", *map(str, (*start, *end)), "550")

    tap_offset(-90, -60)
    device.element("Line: 1 vertex(es)")
    tap_offset(-4, 3)
    device.element("Line: 2 vertex(es) ✓")
    without = captured_geometry(device, "LineString")["coordinates"]
    check(not close_to(without[1], edge[0]), "Unsnapped tap landed on the server vertex")
    drag_raw()
    raw = captured_geometry(device, "LineString")["coordinates"]
    check(raw[0] == without[0] and raw[1] != without[1], "Unsnapped drag did not move the chosen vertex")
    device.tap("Undo")
    check(captured_geometry(device, "LineString")["coordinates"] == without, "Undo lost the original tap")
    device.tap("Undo")
    device.element("Line: 1 vertex(es)")
    device.tap("Enable snapping")
    device.element("Disable snapping")
    tap_offset(-4, 3)
    device.element(VERTEX_STATUS)
    vertex = captured_geometry(device, "LineString")["coordinates"]
    check(vertex[0] == without[0] and close_to(vertex[1], edge[0]), "Export did not contain the server vertex")
    drag_raw()
    device.element(EDGE_STATUS)
    snapshot(device, artifacts, name + "-offline-edge")
    snapped = captured_geometry(device, "LineString")["coordinates"]
    # On the known horizontal server edge, the projection retains longitude.
    # The raw and snapped drops can differ by up to a device pixel because
    # showing the snap label can shift the center by a fractional pixel.
    check(edge[0][0] < snapped[1][0] < edge[1][0], "Drag did not snap to the interior of the server edge")
    tolerance = 360 / (256 * 2**18 * density)
    expected = [raw[1][0], edge[0][1]]
    check(snapped[0] == without[0] and abs(snapped[1][0] - expected[0]) <= tolerance
          and abs(snapped[1][1] - expected[1]) < 1e-9, "Drag export did not match the server edge projection")
    check(not close_to(raw[1], expected), "Unsnapped drag already lay on the server edge")
    device.tap("Undo")
    undo = captured_geometry(device, "LineString")["coordinates"]
    check(undo == vertex, "Undo did not restore the snapped vertex")
    return dict(unsnappedTap=without, unsnappedDrag=raw, snappedVertex=vertex,
                expectedEdge=expected, snappedEdge=snapped, afterUndo=undo)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial")
    parser.add_argument("artifacts", type=Path)
    parser.add_argument("key_file", type=Path)
    args = parser.parse_args()
    args.artifacts.mkdir(parents=True, exist_ok=True)
    device = Android(os.environ.get("ADB", "adb"), args.serial)
    http, grpc = [int(os.environ[f"HONUA_E2E_{name}_PORT"]) for name in ("HTTP", "GRPC")]
    key = args.key_file.read_text().strip()
    report = {"layouts": {}}
    try:
        ring, edge = readback(http, key)
        report["serverReadback"] = ring
        for name, size, dpi in (("phone", "822x1782", 320), ("tablet", "1200x1920", 240)):
            device.shell("wm", "size", size)
            device.shell("wm", "density", str(dpi))
            for port in (http, grpc):
                device.adb("reverse", f"tcp:{port}", f"tcp:{port}")
            configure(device, http, grpc, key, 68920)
            device.tap("Download snap features")
            device.element("Snap features downloaded. Enable snapping to use them offline.")
            device.adb("reverse", "--remove-all")
            check(not device.adb("reverse", "--list").strip(), "Server forwarding remained connected")
            device.shell("am", "force-stop", PACKAGE)
            device.launch()
            device.tap("Geometry")
            report["layouts"][name] = verify_offline(device, args.artifacts, name, edge, dpi / 160)
        configure(device, http, grpc, key, 68910)
        device.tap("Enable snapping")
        device.element("Save an inspection with a location or download snap features first.")
        report.update(passed=True, differentLayerIsolated=True)
    finally:
        device.adb("reverse", "--remove-all")
        (args.artifacts / "downloaded-snap.json").write_text(json.dumps(report, indent=2) + "\n")
        print(json.dumps(report))


if __name__ == "__main__":
    main()
