#!/usr/bin/env python3
"""Check adaptive geometry on an unlocked Android emulator with the candidate installed.

Run with the device serial and an artifact directory. The check uses screen
size/density overrides to exercise a phone and tablet, draws a polygon through
touch input, moves vertices, and compares captured GeoJSON after resizing,
rotation, and undo. It also checks offline polygon topology on both layouts.
Use a dedicated emulator. Existing app data is kept, but the geometry page is
reopened to begin with an empty canvas. ADB can override the adb executable.
"""

import argparse
import json
import math
import os
import re
import runpy
import struct
import subprocess
import time
from pathlib import Path

helper = runpy.run_path(str(Path(__file__).with_name("run-installed-android-upgrade.py")))
Android, PACKAGE = helper["Android"], helper["PACKAGE"]
PHONE = (540, 1080)
TABLET = (1200, 1920)


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def visible_node(root, *labels):
    for node in root.iter("node"):
        if node.get("package") != PACKAGE:
            continue
        resource = node.get("resource-id", "").rsplit("/", 1)[-1]
        if any(label in (node.get("text"), node.get("content-desc"), resource) for label in labels):
            bounds = Android.bounds(node)
            if len(bounds) == 4 and bounds[2] > bounds[0] and bounds[3] > bounds[1]:
                return node
    return None


def node_bounds(root, *labels):
    node = visible_node(root, *labels)
    return Android.bounds(node) if node is not None else None


def snapshot(device, directory, name):
    data = device.adb("exec-out", "screencap", "-p")
    check(data.startswith(b"\x89PNG\r\n\x1a\n"), "Expected PNG from Android")
    (directory / f"{name}.png").write_bytes(data)
    return struct.unpack_from(">II", data, 16)


def layout(device, directory, name, size, *, landscape, side_by_side, count):
    observed = {}
    expected_size = size[::-1] if landscape else size

    def read(root):
        observed.clear()
        observed["rotation"] = root.get("rotation")
        observed["map"] = node_bounds(root, "Geometry drawing area", "GeometryCanvas")
        observed["controls"] = {
            "geometryType": node_bounds(root, "GeometryType", "Polygon", "Point"),
            "zoomOut": node_bounds(root, "Zoom out", "−"),
            "zoomIn": node_bounds(root, "Zoom in", "+"),
            "offlineArea": node_bounds(root, "Check offline area", "Download area"),
            "snap": node_bounds(root, "GeometrySnap", "Enable snapping"),
            "undo": node_bounds(root, "Undo"),
            "clear": node_bounds(root, "Clear"),
            "done": node_bounds(root, "Done"),
        }
        status = f"Polygon: {count} vertex(es)" + (" ✓" if count >= 3 else "")
        observed["status"] = node_bounds(root, status)
        if (observed["rotation"] in (("1", "3") if landscape else ("0", "2"))
                and observed["map"] and all(observed["controls"].values())
                and (not count or observed["status"])):
            _, _, right, bottom = observed["map"]
            if all((left >= right if side_by_side else top >= bottom)
                   for left, top, _, _ in observed["controls"].values()):
                # WindowManager can report the new rotation before the display
                # compositor presents its first frame at the requested size.
                width, height = snapshot(device, directory, name)
                observed.update(width=width, height=height)
                if (width, height) == expected_size:
                    return dict(observed)
        return None

    try:
        result = device.screen(read, f"{name} map and controls")
    except RuntimeError as error:
        snapshot(device, directory, name + "-failed")
        raise RuntimeError(f"{error}. Observed {observed}") from error
    width, height = expected_size
    for left, top, right, bottom in (result["map"], *result["controls"].values()):
        check(0 <= left < right <= width and 0 <= top < bottom <= height,
              f"{name} has out-of-screen bounds {(left, top, right, bottom)}")
    return result


def captured_geometry(device, geometry_type):
    device.tap("Done")

    def read(root):
        for node in root.iter("node"):
            value = node.get("text", "")
            if value.startswith("{"):
                geometry = json.loads(value)
                if geometry.get("type") == geometry_type:
                    return geometry
        return None

    geometry = device.screen(read, f"captured {geometry_type} GeoJSON")
    device.tap("OK")
    # ADB returns from the tap before the native alert dismisses. A swipe sent
    # during that transition can be consumed by the outgoing dialog window.
    device.screen(lambda root: node_bounds(root, "Geometry drawing area", "GeometryCanvas")
                  if node_bounds(root, "OK") is None else None, "geometry canvas after closing the alert")
    return geometry


def captured_polygon(device, distinct=3):
    geometry = captured_geometry(device, "Polygon")
    rings = geometry["coordinates"]
    check(len(rings) == 1 and len(rings[0]) == distinct + 1 and rings[0][0] == rings[0][-1]
          and len({tuple(point) for point in rings[0]}) == distinct,
          f"Captured geometry did not contain {distinct} distinct vertices and a closing coordinate")
    return geometry


def polygon_screen_point(viewport, coordinate):
    # Match the initial map view without using screenshots or basemap tiles.
    # Neither adding a vertex nor resizing changes the geographic centre.
    world = 256 * 2**12

    def project(lon, lat):
        return ((lon + 180) / 360 * world,
                (1 - math.asinh(math.tan(math.radians(lat))) / math.pi) / 2 * world)

    center_x, center_y = project(-157.81, 21.31)
    left, top, right, bottom = viewport
    density = 240 / 160
    origin_x = (left + right) / 2 - center_x * density
    origin_y = (top + bottom) / 2 - center_y * density
    x, y = project(*coordinate)
    return round(x * density + origin_x), round(y * density + origin_y)


def move_polygon_vertex(device, viewport, polygon, index, offset):
    left, top, right, bottom = viewport
    ring = polygon["coordinates"][0]
    sx, sy = polygon_screen_point(viewport, ring[index])
    dx, dy = offset
    ex, ey = sx + dx, sy + dy
    check(left < sx < right and top < sy < bottom and left < ex < right and top < ey < bottom,
          "Vertex movement leaves the canvas")
    device.shell("input", "swipe", str(sx), str(sy), str(ex), str(ey), "550")
    result = captured_polygon(device)
    moved = result["coordinates"][0]
    check(all(moved[i] == ring[i] for i in range(len(ring) - 1) if i != index),
          "Dragging a polygon vertex changed a different vertex")
    # Android can report an ACTION_UP coordinate or the preceding move sample.
    actual = polygon_screen_point(viewport, moved[index])
    check(abs(actual[0] - ex) <= 8 and abs(actual[1] - ey) <= 8,
          f"Dragged polygon vertex {index} from {(sx, sy)} toward {(ex, ey)} reached {actual}. "
          f"Canvas {viewport}, original {ring[index]}, captured {moved[index]}")
    return result


def radio_settings(device):
    return {key: device.shell("settings", "get", "global", key)
            for key in ("airplane_mode_on", "wifi_on", "mobile_data")}


def wait_offline(device):
    deadline = time.monotonic() + 45
    while time.monotonic() < deadline:
        radios = radio_settings(device)
        connectivity = device.shell("dumpsys", "connectivity")
        # SIM-less Android can retain the mobile_data preference in airplane mode.
        # ConnectivityService reports whether apps actually have a default route.
        if (radios["airplane_mode_on"] == "1" and radios["wifi_on"] == "0"
                and re.search(r"^\s*Active default network:\s*none\s*$", connectivity, re.I | re.M)):
            return radios
        time.sleep(1)
    raise RuntimeError("Android still has a default network or an enabled radio")


def geometry_topology_state(device, *, invalid):
    warning = "Polygon edges cross. Move a vertex or undo the last edit."

    def read(root):
        if node_bounds(root, "Geometry captured"):
            raise RuntimeError("Done opened a preview for a crossing polygon")
        warning_node = visible_node(root, "GeometryTopologyWarning", warning)
        if invalid:
            if warning_node is None or warning not in (warning_node.get("text"), warning_node.get("content-desc")):
                return None
        elif warning_node is not None:
            return None
        done = visible_node(root, "GeometryDone", "Done")
        if done is not None and done.get("enabled") == ("false" if invalid else "true"):
            return Android.bounds(done)
        return None

    return device.screen(read, "crossing warning and disabled Done" if invalid else "enabled Done without a warning")


def check_polygon_topology(device, directory, report):
    device.tap("Clear")
    device.element("Polygon: 0 vertex(es)")
    for name, size, expanded in (("phone", PHONE, False), ("tablet", TABLET, True)):
        device.shell("wm", "size", f"{size[0]}x{size[1]}")
        result = report[name] = {"offlineAtStart": wait_offline(device)}
        viewport = layout(device, directory, f"{name}-topology-empty", size,
                          landscape=False, side_by_side=expanded, count=0)["map"]
        left, top, right, bottom = viewport

        def point(x, y):
            return round(left + x * (right - left)), round(top + y * (bottom - top))

        # A clockwise rectangle has an opposite edge the dragged corner can
        # cross. A triangle cannot produce a proper self-intersection.
        for count, fractions in enumerate(((0.30, 0.28), (0.70, 0.28), (0.70, 0.62), (0.30, 0.62)), start=1):
            device.shell("input", "tap", *map(str, point(*fractions)))
            device.element(f"Polygon: {count} vertex(es)" + (" ✓" if count >= 3 else ""))
        viewport = layout(device, directory, f"{name}-topology-valid", size,
                          landscape=False, side_by_side=expanded, count=4)["map"]
        geometry_topology_state(device, invalid=False)
        original = result["original"] = captured_polygon(device, distinct=4)
        left, top, right, bottom = viewport
        screen_ring = [polygon_screen_point(viewport, coordinate) for coordinate in original["coordinates"][0]]
        start = screen_ring[0]
        opposite_right, opposite_left = screen_ring[2:4]
        end = ((opposite_right[0] + opposite_left[0]) // 2,
               max(opposite_right[1], opposite_left[1]) + round((bottom - top) * 0.17))
        result["drag"] = {"start": start, "end": end, "map": viewport}
        check(all(left < x < right and top < y < bottom for x, y in (start, end)),
              f"{name}: topology drag leaves the canvas")
        device.shell("input", "swipe", *map(str, (*start, *end)), "550")
        done = geometry_topology_state(device, invalid=True)
        result["disabledDoneBounds"] = done
        snapshot(device, directory, f"{name}-topology-crossing")
        device.shell("input", "tap", str((done[0] + done[2]) // 2), str((done[1] + done[3]) // 2))
        geometry_topology_state(device, invalid=True)
        device.tap("Undo")
        geometry_topology_state(device, invalid=False)
        snapshot(device, directory, f"{name}-topology-undo")
        restored = result["restored"] = captured_polygon(device, distinct=4)
        check(restored == original, f"{name}: Undo did not restore the exact pre-drag GeoJSON")
        result["offlineAtEnd"] = wait_offline(device)
        device.tap("Clear")
        device.element("Polygon: 0 vertex(es)")


def read_override(device, command):
    return re.search(r"^Override \w+: (\S+)$", device.shell("wm", command), re.MULTILINE)


def check_home_width(device, directory, name, expected_width):
    observed = {}

    def read(root):
        button = node_bounds(root, "Start New Inspection")
        observed.update(rotation=root.get("rotation"), button=button)
        if root.get("rotation") == "0" and button and abs(button[2] - button[0] - expected_width) <= 12:
            return button
        return None

    try:
        left, top, right, bottom = device.screen(read, f"{name} centered home button", timeout=90)
    except RuntimeError as error:
        snapshot(device, directory, name + "-failed")
        raise RuntimeError(f"{error}. Observed {observed}") from error
    width, height = snapshot(device, directory, name)
    check(abs(left + right - width) <= 12 and 0 <= left < right <= width
          and 0 <= top < bottom <= height, f"{name} home button is off center or clipped")
    return {"width": width, "height": height, "button": (left, top, right, bottom)}


def run(device, directory, serial):
    size_override = read_override(device, "size")
    density_override = read_override(device, "density")
    rotation_settings = {key: device.shell("settings", "get", "system", key) for key in
                         ("accelerometer_rotation", "user_rotation")}
    report = {"serial": serial, "layouts": {}, "home": {}}
    prior_radios = None
    try:
        device.shell("settings", "put", "system", "accelerometer_rotation", "0")
        device.shell("settings", "put", "system", "user_rotation", "0")
        device.shell("wm", "size", "540x1080")
        device.shell("wm", "density", "240")
        device.shell("am", "force-stop", PACKAGE)
        device.launch()
        # At 240 dpi, 1 dip = 1.5px. The home column caps at 720 dip and has
        # 24 dip padding on each side. Phone content fills the available width.
        report["home"]["phone"] = check_home_width(device, directory, "phone-home", 468)
        device.shell("wm", "size", "1200x1920")
        report["home"]["tablet"] = check_home_width(device, directory, "tablet-home", 1008)
        device.shell("wm", "size", "540x1080")
        check_home_width(device, directory, "phone-home-return", 468)
        device.tap("Geometry")
        phone = layout(device, directory, "phone-empty", PHONE, landscape=False, side_by_side=False, count=0)
        l, t, r, b = phone["controls"]["geometryType"]
        device.shell("input", "tap", str((l + r) // 2), str((t + b) // 2))
        device.tap("Polygon")
        device.element("Polygon: 0 vertex(es)")
        phone = layout(device, directory, "phone-polygon-empty", PHONE, landscape=False, side_by_side=False, count=0)
        left, top, right, bottom = phone["map"]
        for count, (x, y) in enumerate(((0.3, 0.3), (0.7, 0.35), (0.5, 0.7)), start=1):
            device.shell("input", "tap", str(int(left + x * (right - left))),
                         str(int(top + y * (bottom - top))))
            device.element(f"Polygon: {count} vertex(es)" + (" ✓" if count == 3 else ""))
        report["layouts"]["phone-portrait"] = layout(
            device, directory, "phone-portrait", PHONE, landscape=False, side_by_side=False, count=3)
        original = captured_polygon(device)
        phone_moved = move_polygon_vertex(device, report["layouts"]["phone-portrait"]["map"], original, 0, (36, 38))
        expected = phone_moved
        report["polygon"] = {"original": original, "phoneMoved": phone_moved}

        for name, size, rotation, landscape, expanded in (
            ("phone-landscape", PHONE, "1", True, True),
            ("tablet-portrait", TABLET, "0", False, True),
            ("tablet-landscape", TABLET, "1", True, True),
            ("phone-portrait-return", PHONE, "0", False, False),
        ):
            device.shell("wm", "user-rotation", "lock", rotation)
            device.shell("wm", "size", f"{size[0]}x{size[1]}")
            report["layouts"][name] = layout(
                device, directory, name, size, landscape=landscape, side_by_side=expanded, count=3)
            check(captured_polygon(device) == expected, f"{name} changed the captured polygon")
            if name == "tablet-portrait":
                expected = move_polygon_vertex(device, report["layouts"][name]["map"], expected, 1, (-44, 32))
                report["polygon"]["tabletMoved"] = expected
            if name == "tablet-landscape":
                device.tap("Undo")
                report["layouts"]["tablet-undo-move"] = layout(
                    device, directory, "tablet-undo-move", TABLET, landscape=True, side_by_side=True, count=3)
                restored = captured_polygon(device)
                check(restored == phone_moved, "Undo on tablet did not restore the exact pre-drag polygon")
                report["polygon"]["tabletUndoMove"] = restored
                expected = phone_moved
        device.tap("Undo")
        report["layouts"]["phone-undo-move"] = layout(
            device, directory, "phone-undo-move", PHONE, landscape=False, side_by_side=False, count=3)
        restored = captured_polygon(device)
        check(restored == original, "Undo on phone did not restore the exact original polygon")
        report["polygon"]["phoneUndoMove"] = restored
        device.tap("Undo")
        report["layouts"]["phone-undo-add"] = layout(
            device, directory, "phone-undo-add", PHONE, landscape=False, side_by_side=False, count=2)
        prior_radios = radio_settings(device)
        device.shell("cmd", "connectivity", "airplane-mode", "enable")
        device.shell("svc", "wifi", "disable")
        device.shell("svc", "data", "disable")
        report["topology"] = {}
        check_polygon_topology(device, directory, report["topology"])
        report["passed"] = True
    except (RuntimeError, ValueError, subprocess.SubprocessError) as error:
        report["passed"] = False
        report["error"] = str(error)
        raise
    finally:
        failures = []
        commands = [("wm", key, override[1] if override else "reset")
                    for key, override in (("size", size_override), ("density", density_override))]
        for key in ("user_rotation", "accelerometer_rotation"):
            value = rotation_settings[key]
            commands.append(("settings", "delete", "system", key) if value == "null"
                            else ("settings", "put", "system", key, value))
        if prior_radios:
            commands.extend((
                ("cmd", "connectivity", "airplane-mode",
                 "enable" if prior_radios["airplane_mode_on"] == "1" else "disable"),
                ("svc", "wifi", "enable" if prior_radios["wifi_on"] in {"1", "2"} else "disable"),
                ("svc", "data", "enable" if prior_radios["mobile_data"] == "1" else "disable"),
            ))
        commands.append(("rm", "-f", device.xml_path))
        for command in commands:
            try:
                device.shell(*command)
            except subprocess.SubprocessError as error:
                failures.append(str(error))
        if failures:
            report["passed"] = False
            report["restorationErrors"] = failures
        (directory / "adaptive-geometry.json").write_text(json.dumps(report, indent=2) + "\n")
        check(not failures, "Could not restore Android settings. See adaptive-geometry.json")


def visible_location(root):
    for node in root.iter("node"):
        if node.get("package") != PACKAGE:
            continue
        match = re.match(r"^(-?\d+\.\d{5}),\s*(-?\d+\.\d{5})(?:\s|$)", node.get("text", ""))
        if match and Android.bounds(node):
            latitude, longitude = map(float, match.groups())
            return {"coordinates": [longitude, latitude], "label": node.get("text")}
    return None


def read_draft_location(device, directory):
    location = device.screen(visible_location, "persisted GPS point on the reopened offline draft")
    (directory / "draft-location.json").write_text(json.dumps(location) + "\n")


def check_saved_snap(device, directory, draft_location):
    """Use the published journey's persisted GPS point while its endpoint is offline."""
    report = {"target": draft_location["coordinates"], "persistedDraftLabel": draft_location["label"], "taps": []}

    def matches_draft(point):
        # Android displays the persisted draft location to five decimal places.
        return all(math.isclose(actual, expected, rel_tol=0, abs_tol=0.000005)
                   for actual, expected in zip(point, report["target"], strict=True))
    try:
        device.tap("Geometry")

        def zoom_button(root):
            return node_bounds(root, "Zoom in", "+")

        left, top, right, bottom = device.screen(zoom_button, "Zoom in")
        # Start at zoom 12 and zoom to 18. A small physical-pixel offset at
        # this zoom is within the 5 m snap radius at the fixture latitude.
        for _ in range(6):
            device.shell("input", "tap", str((left + right) // 2), str((top + bottom) // 2))

        def tap_near_center():
            left, top, right, bottom = device.screen(
                lambda root: node_bounds(root, "Geometry drawing area", "GeometryCanvas"), "Geometry canvas")
            center = ((left + right) / 2, (top + bottom) / 2)
            tap = (int(center[0]) + 8, int(center[1]))
            offset = tuple(pixel - origin for pixel, origin in zip(tap, center, strict=True))
            report["taps"].append({"point": tap, "canvas": (left, top, right, bottom), "centerOffset": offset})
            device.shell("input", "tap", *map(str, tap))

        tap_near_center()
        device.element("Point: 1 vertex(es) ✓")
        report["withoutSnapping"] = captured_geometry(device, "Point")["coordinates"]
        device.tap("Undo")
        device.element("Point: 0 vertex(es)")
        device.tap("Enable snapping")
        device.element("Disable snapping")
        tap_near_center()
        device.element("Snapped to a saved inspection point.")
        snapshot(device, directory, "offline-saved-point-snap")
        report["withSnapping"] = captured_geometry(device, "Point")["coordinates"]
        # The snapping controls can resize the canvas while its zoom stays fixed.
        first, second = (tap["centerOffset"] for tap in report["taps"])
        check(all(abs(before - after) <= 0.5 for before, after in zip(first, second, strict=True)),
              "Snapped and unsnapped taps used different offsets from the canvas center")
        check(not matches_draft(report["withoutSnapping"]), "Unsnapped tap did not resolve away from the saved point")
        check(matches_draft(report["withSnapping"]), "Snapped export did not match the reopened draft GPS label")
        device.tap("Undo")
        device.element("Point: 0 vertex(es)")
        device.tap("Sync")
        device.element("Sync now")
        report["passed"] = True
    except (RuntimeError, ValueError, subprocess.SubprocessError) as error:
        report.update(passed=False, error=str(error))
        print(json.dumps(report), flush=True)
        raise
    finally:
        (directory / "offline-saved-point-snap.json").write_text(json.dumps(report, indent=2) + "\n")


def check_published_picker(device, directory, mode, original):
    """Exercise the actual form editor on the installed app while its endpoint is disconnected."""
    sizes = {prop: read_override(device, prop) for prop in ("size", "density")}
    rotations = {key: device.shell("settings", "get", "system", key)
                 for key in ("accelerometer_rotation", "user_rotation")}
    prior_radios = radio_settings(device)
    report = {"original": original, "layouts": {}}

    def form_element(size, read, description):
        # MAUI can retain the form scroll offset or remeasure from its first
        # row when the display changes. Search the visible location section first.
        def visible():
            root = device.screen(
                lambda root: root if node_bounds(root, "GeometryCanvas", "Geometry drawing area") is None else None,
                "published form after leaving the map")
            return read(root)

        result = visible()
        if result is not None:
            return result
        width, height = size
        def scroll(top, bottom):
            device.shell("input", "swipe", str(width // 2), str(int(height * top)),
                         str(width // 2), str(int(height * bottom)), "250")
        for _ in range(5):
            scroll(.27, .80)
        for _ in range(12):
            result = visible()
            if result is not None:
                return result
            scroll(.75, .45)
        raise RuntimeError(f"Could not find {description} in the published form")

    def open_picker(size):
        bounds = form_element(size, lambda root: node_bounds(root, "Pick location on map"), "map picker")
        tap_center(bounds)
        device.screen(visible_location, "staged map location")
        return device.screen(lambda root: node_bounds(root, "Apply location"), "Apply location")

    def tap_center(bounds, offset=0):
        left, top, right, bottom = bounds
        device.shell("input", "tap", str((left + right) // 2 + offset), str((top + bottom) // 2))

    def canvas():
        return device.screen(lambda root: node_bounds(root, "GeometryCanvas", "Geometry drawing area"), "picker map")

    def zoom_in():
        bounds = device.screen(lambda root: node_bounds(root, "Zoom in", "+"), "Zoom in")
        for _ in range(6):
            tap_center(bounds)

    try:
        device.shell("cmd", "connectivity", "airplane-mode", "enable")
        device.shell("svc", "wifi", "disable")
        device.shell("svc", "data", "disable")
        report["offlineRadios"] = wait_offline(device)
        device.shell("settings", "put", "system", "accelerometer_rotation", "0")
        device.shell("settings", "put", "system", "user_rotation", "0")
        device.shell("wm", "density", "240")
        for name, size in (("phone", PHONE), ("tablet", TABLET)):
            device.shell("wm", "size", f"{size[0]}x{size[1]}")
            current = form_element(size, visible_location, "reopened location")
            check(current["coordinates"] == original["coordinates"], f"Wrong original point on {name}")
            if mode == "cancel" or name == "phone":
                check(current == original, f"Persisted GPS accuracy or location changed on {name}")
            apply_bounds = open_picker(size)
            bounds = canvas()
            check(apply_bounds[0] >= bounds[2] if name == "tablet" else apply_bounds[1] >= bounds[3],
                  f"{name} picker action overlaps its map: {apply_bounds}, {bounds}")
            evidence = report["layouts"][name] = {"map": bounds, "apply": apply_bounds}
            if mode == "cancel":
                device.tap("Clear")
                device.element("Tap the map to pick a location.")
                tap_center(canvas(), 45)
                device.screen(visible_location, "staged map location")
                device.tap("Cancel")
                evidence["cancelled"] = form_element(size, visible_location, "cancelled answer")
                check(evidence["cancelled"] == original, "Cancel changed the saved location or its accuracy")
                continue
            zoom_in()
            tap_center(canvas(), 8)
            device.tap("Apply location")
            unsnapped = evidence["unsnapped"] = form_element(size, visible_location, "applied unsnapped answer")
            check(unsnapped["coordinates"] != original["coordinates"], "Unsnapped map answer did not move")
            open_picker(size)
            zoom_in()
            device.tap("Enable snapping")
            device.element("Disable snapping")
            # This new picker is centered on the just-applied unsnapped location.
            tap_center(canvas())
            device.element("Snapped to a saved inspection point.")
            snapshot(device, directory, f"published-geopoint-{name}-snap")
            device.tap("Apply location")
            snapped = evidence["snapped"] = form_element(size, visible_location, "applied snapped answer")
            check(snapped["coordinates"] == original["coordinates"], "Snapped answer missed the saved inspection")

        if mode == "apply":
            open_picker(TABLET)
            tap_center(canvas(), 45)
            device.tap("Apply location")
            answer = report["acceptedAnswer"] = form_element(TABLET, visible_location, "answer for submission")
            check(answer["coordinates"] != original["coordinates"], "Submission still carries the GPS position")
        report["passed"] = True
    except Exception as error:
        report.update(passed=False, error=str(error))
        raise
    finally:
        (directory / f"published-geopoint-{mode}.json").write_text(json.dumps(report, indent=2) + "\n")
        for prop, match in sizes.items():
            device.shell("wm", prop, match[1] if match else "reset")
        for key, value in rotations.items():
            if value == "null":
                device.shell("settings", "delete", "system", key)
            else:
                device.shell("settings", "put", "system", key, value)
        device.shell("cmd", "connectivity", "airplane-mode",
                     "enable" if prior_radios["airplane_mode_on"] == "1" else "disable")
        device.shell("svc", "wifi", "enable" if prior_radios["wifi_on"] in {"1", "2"} else "disable")
        device.shell("svc", "data", "enable" if prior_radios["mobile_data"] == "1" else "disable")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial")
    parser.add_argument("artifacts", type=Path)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--saved-snap-target", type=Path, help="Check snapping against the offline draft location report")
    mode.add_argument("--read-draft-location", action="store_true", help="Read the currently displayed persisted GPS point")
    mode.add_argument("--published-picker", choices=("cancel", "apply"), help="Exercise the reopened published form")
    parser.add_argument("--original", type=Path, help="Original location saved on the draft")
    args = parser.parse_args()
    if args.published_picker and not args.original:
        parser.error("--published-picker requires --original")
    args.artifacts.mkdir(parents=True, exist_ok=True)
    device = Android(os.environ.get("ADB", "adb"), args.serial)
    if args.read_draft_location:
        read_draft_location(device, args.artifacts)
    elif args.published_picker:
        check_published_picker(device, args.artifacts, args.published_picker, json.loads(args.original.read_text()))
    elif args.saved_snap_target:
        check_saved_snap(device, args.artifacts, json.loads(args.saved_snap_target.read_text()))
    else:
        run(device, args.artifacts, args.serial)


if __name__ == "__main__":
    main()
