#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc.
# SPDX-License-Identifier: Apache-2.0
"""Prove baseline PNG coverage and downloaded SQLite coverage in installed Android APKs."""

import argparse
import hashlib
import io
import json
import math
import re
import runpy
import shlex
import sqlite3
import struct
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
import uuid
import zlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from PIL import Image

helpers = runpy.run_path(str(Path(__file__).with_name("run-installed-android-upgrade.py")))
Android, PACKAGE = helpers["Android"], helpers["PACKAGE"]
LEGACY_TEMPLATE = "https://tile.openstreetmap.org/{0}/{1}/{2}.png"
LEGACY_COLOR = (37, 102, 184)
DOWNLOAD_COLOR = (48, 145, 71)


def solid_png(color, marker=None):
    def chunk(kind, data):
        return (struct.pack(">I", len(data)) + kind + data
                + struct.pack(">I", zlib.crc32(kind + data)))

    row = b"\x00" + bytes(color) * 256
    pixels = row * 256
    if marker is not None:
        marked_row = b"\x00" + (bytes(color) * 24 + bytes(marker) * 16 + bytes(color) * 24) * 4
        pixels = (row * 24 + marked_row * 16 + row * 24) * 4
    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", struct.pack(">IIBBBBB", 256, 256, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(pixels))
            + chunk(b"IEND", b""))


def error_detail(error):
    detail = str(error)
    if isinstance(error, (subprocess.CalledProcessError, subprocess.TimeoutExpired)):
        for label, stream in (("stdout", error.stdout), ("stderr", error.stderr)):
            if stream:
                excerpt = stream[:4096]
                if isinstance(excerpt, bytes):
                    excerpt = excerpt.decode(errors="backslashreplace")
                detail += f" {label}={excerpt!r}"
    return detail


def write_private(device, command, data):
    # Device Farm can proxy adb. Stage the binary with the sync protocol and
    # stream it through a pipe from the shell user to the app identity.
    remote = f"/data/local/tmp/honua-field-{uuid.uuid4().hex}"
    try:
        with tempfile.NamedTemporaryFile() as source:
            source.write(data)
            source.flush()
            device.adb("push", source.name, remote)
        device.shell(f"set -o pipefail; cat {remote} | run-as {PACKAGE} sh -c {shlex.quote(command)}")
    except BaseException as staging_error:
        try:
            device.shell("rm", "-f", remote)
        except Exception as cleanup_error:
            raise RuntimeError(f"App-private staging failed: {error_detail(staging_error)}; "
                               f"remote cleanup failed: {error_detail(cleanup_error)}") from staging_error
        raise
    else:
        device.shell("rm", "-f", remote)


def fixture_markers():
    zoom = 12
    x = int((180 - 157.81) / 360 * 2**zoom)
    y = int((1 - math.asinh(math.tan(math.radians(21.31))) / math.pi) * 2**(zoom - 1))
    return {f"{zoom}/{x + dx}/{y + dy}.png": (173, 104 + 18 * dx, 104 + 18 * dy)
            for dx in range(-5, 6) for dy in range(-5, 6)}


def seed_legacy(device, tile=None, *, evidence=None):
    markers = fixture_markers()
    archive = io.BytesIO()
    expected = {}
    with tarfile.open(fileobj=archive, mode="w") as files:
        for directory in sorted({p for name in markers for p in Path(name).parents if str(p) != "."}):
            entry = tarfile.TarInfo(str(directory))
            entry.type, entry.mode = tarfile.DIRTYPE, 0o755
            files.addfile(entry)
        for name, marker in markers.items():
            data = tile if tile is not None else solid_png(LEGACY_COLOR, marker)
            entry = tarfile.TarInfo(name)
            entry.size, entry.mode = len(data), 0o644
            files.addfile(entry, io.BytesIO(data))
            expected[name] = hashlib.sha256(data).hexdigest()
    if evidence is not None:
        evidence["template"] = LEGACY_TEMPLATE
        evidence["initialCamera"] = {"longitude": -157.81, "latitude": 21.31, "zoom": 12}
        evidence["expectedSha256ByTile"] = expected
    write_private(device, "mkdir -p files/tiles && cd files/tiles && tar -xf -", archive.getvalue())
    command = "cd files/tiles && sha256sum " + " ".join(expected)
    listing = device.shell(f"run-as {PACKAGE} sh -c {shlex.quote(command)}")
    actual = {}
    for line in listing.splitlines():
        match = re.fullmatch(r"([0-9a-f]{64})\s+(\d+/\d+/\d+\.png)", line)
        if not match:
            if evidence is not None:
                evidence["invalidSha256Output"] = listing
            raise RuntimeError(f"Malformed sha256sum record: {line!r}")
        actual[match[2]] = match[1]
    if evidence is not None:
        evidence["onDeviceSha256ByTile"] = actual
    if actual != expected:
        raise RuntimeError("Private legacy fixture hashes differ from generated tiles")
    center = next(name for name, marker in markers.items() if marker == (173, 104, 104))
    return f"files/tiles/{center}"


def set_network(device, enabled):
    operation = "enable" if enabled else "disable"
    device.shell("cmd", "connectivity", "airplane-mode", "disable" if enabled else "enable")
    device.shell("svc", "wifi", operation)
    device.shell("svc", "data", operation)
    if not enabled:
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            if (device.shell("settings", "get", "global", "airplane_mode_on") == "1"
                    and device.shell("settings", "get", "global", "wifi_on") == "0"
                    and re.search(r"^\s*Active default network:\s*none\s*$",
                                  device.shell("dumpsys", "connectivity"), re.I | re.M)):
                return
            time.sleep(1)
        raise RuntimeError("Android did not switch to offline mode")


def geometry(device):
    device.launch()
    device.tap("Geometry")


def ready(device, action):
    device.tap(action, kind="Button")

    def find(root):
        for node in root.iter("node"):
            label = node.get("text", "")
            if label.startswith(("Offline area ready:", "Offline area incomplete:",
                                 "Area too large.", "Could not check the offline area.")):
                return label
        return None

    result = device.screen(find, f"coverage result after {action}", timeout=120)
    assert result.startswith("Offline area ready:"), result
    return result


def capture_color(device, path, expected):
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        path.write_bytes(device.adb("exec-out", "screencap", "-p"))
        with Image.open(path) as image:
            count = image.convert("RGB").histogram()
            if all(count[256 * i + component] > 10_000 for i, component in enumerate(expected)):
                if sum(color == expected for color in image.convert("RGB").getdata()) > 10_000:
                    return
        time.sleep(1)
    raise RuntimeError(f"Expected tile color {expected} was not rendered in {path}")


def source_tiles(device, report_dir, template, expected):
    db = report_dir / "basemap.sqlite"
    remote = "files/tiles/basemap.sqlite"
    db.write_bytes(device.adb("exec-out", "run-as", PACKAGE, "cat", remote))
    if "basemap.sqlite-wal" in device.shell("run-as", PACKAGE, "ls", "files/tiles").splitlines():
        db.with_name(db.name + "-wal").write_bytes(
            device.adb("exec-out", "run-as", PACKAGE, "cat", remote + "-wal"))
    try:
        with sqlite3.connect(db) as connection:
            rows = connection.execute(
                "SELECT data FROM xyz_tiles WHERE source_id = ?",
                (hashlib.sha256(template.encode()).hexdigest().upper(),),
            ).fetchall()
        assert rows and all(data == expected for (data,) in rows)
        return len(rows)
    finally:
        for suffix in ("", "-wal", "-shm"):
            db.with_name(db.name + suffix).unlink(missing_ok=True)


def test_upgrade(device, args):
    legacy_tile = solid_png(LEGACY_COLOR)
    set_network(device, False)
    device.install(args.previous)
    uid = device.uid()
    legacy_path = seed_legacy(device, legacy_tile)
    geometry(device)
    before = ready(device, "Check offline area")
    capture_color(device, args.report / "legacy-before.png", LEGACY_COLOR)

    device.shell("am", "force-stop", PACKAGE)
    device.install(args.candidate, update=True)
    assert device.uid() == uid
    geometry(device)
    after = ready(device, "Check offline area")
    assert before == after, (before, after)
    capture_color(device, args.report / "legacy-after.png", LEGACY_COLOR)
    device.shell("am", "force-stop", PACKAGE)
    assert device.adb("exec-out", "run-as", PACKAGE, "cat", legacy_path) == legacy_tile
    tiles = source_tiles(device, args.report, LEGACY_TEMPLATE, legacy_tile)
    assert tiles >= int(after.split()[3])
    return {"before": before, "after": after, "sqliteTiles": tiles}


def test_download(device, args):
    tile = solid_png(DOWNLOAD_COLOR)
    requests = []

    class Tiles(BaseHTTPRequestHandler):
        def do_GET(self):
            requests.append(self.path)
            self.send_response(200)
            self.send_header("Content-Type", "image/png")
            self.send_header("Content-Length", str(len(tile)))
            self.end_headers()
            self.wfile.write(tile)

        def log_message(self, *args):
            pass

    with ThreadingHTTPServer(("127.0.0.1", 0), Tiles) as server:
        port = server.server_port
        template = f"http://127.0.0.1:{port}/{{0}}/{{1}}/{{2}}.png"
        settings = {"basemap": {"template": template, "attribution": "Test source",
                                "allowOfflinePrefetch": True}}
        settings_bytes = json.dumps(settings).encode()
        write_private(device, "cat > files/appsettings.local.json", settings_bytes)
        if device.adb("exec-out", "run-as", PACKAGE, "cat", "files/appsettings.local.json") != settings_bytes:
            raise RuntimeError("Installed basemap settings differ from the test configuration")
        device.adb("reverse", f"tcp:{port}", f"tcp:{port}")
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            set_network(device, True)
            geometry(device)
            downloaded = ready(device, "Download area")
            capture_color(device, args.report / "downloaded-online.png", DOWNLOAD_COLOR)
        finally:
            device.shell("am", "force-stop", PACKAGE)
            device.adb("reverse", "--remove", f"tcp:{port}")
            server.shutdown()
            thread.join()

    assert requests
    set_network(device, False)
    geometry(device)
    capture_color(device, args.report / "downloaded-offline-restart.png", DOWNLOAD_COLOR)
    reopened = ready(device, "Download area")
    assert downloaded == reopened, (downloaded, reopened)
    device.shell("am", "force-stop", PACKAGE)
    tiles = source_tiles(device, args.report, template, tile)
    assert tiles >= int(reopened.split()[3])
    return {"downloaded": downloaded, "offlineRestart": reopened,
            "networkRequests": len(requests), "sqliteTiles": tiles}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--previous", required=True, type=Path)
    parser.add_argument("--candidate", required=True, type=Path)
    parser.add_argument("--report", required=True, type=Path)
    parser.add_argument("--profile", required=True)
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--serial", default="emulator-5554")
    args = parser.parse_args()
    args.report.mkdir(parents=True, exist_ok=True)
    device = Android(args.adb, args.serial)
    if device.shell("getprop", "ro.kernel.qemu") != "1":
        raise RuntimeError("Use a disposable Android emulator")
    if device.shell("pm", "list", "packages", PACKAGE):
        raise RuntimeError("Use a fresh Android emulator without Field installed")
    device.shell("input", "keyevent", "KEYCODE_WAKEUP")
    device.shell("wm", "dismiss-keyguard")
    # The fixture starts activities directly, so Launcher need not remain active.
    device.shell("am", "force-stop", "com.google.android.apps.nexuslauncher")
    evidence = {
        "profile": args.profile,
        "model": device.shell("getprop", "ro.product.model"),
        "screen": device.shell("wm", "size"),
        "apiLevel": device.shell("getprop", "ro.build.version.sdk"),
        "apkSha256": {apk.stem: hashlib.sha256(apk.read_bytes()).hexdigest()
                      for apk in (args.previous, args.candidate)},
    }
    try:
        evidence["legacyUpgrade"] = test_upgrade(device, args)
        evidence["download"] = test_download(device, args)
    except Exception as error:
        evidence["error"] = error_detail(error)
        raise
    finally:
        try:
            (args.report / "last-screen.png").write_bytes(device.adb("exec-out", "screencap", "-p"))
        except (subprocess.SubprocessError, OSError) as error:
            evidence["screenshotError"] = error_detail(error)
            if "error" not in evidence:
                raise
            print(f"Final screenshot failed: {evidence['screenshotError']}", file=sys.stderr)
        finally:
            (args.report / "results.json").write_text(json.dumps(evidence, indent=2) + "\n")
    print(json.dumps(evidence, indent=2))


if __name__ == "__main__":
    try:
        main()
    except (subprocess.CalledProcessError, subprocess.TimeoutExpired) as error:
        raise SystemExit(error_detail(error)) from error
