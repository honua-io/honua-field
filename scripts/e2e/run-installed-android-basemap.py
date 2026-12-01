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
import sqlite3
import struct
import subprocess
import tarfile
import threading
import time
import zlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from PIL import Image

helpers = runpy.run_path(str(Path(__file__).with_name("run-installed-android-upgrade.py")))
Android, PACKAGE = helpers["Android"], helpers["PACKAGE"]
LEGACY_TEMPLATE = "https://tile.openstreetmap.org/{0}/{1}/{2}.png"
LEGACY_COLOR = (37, 102, 184)
DOWNLOAD_COLOR = (48, 145, 71)


def solid_png(color):
    def chunk(kind, data):
        return (struct.pack(">I", len(data)) + kind + data
                + struct.pack(">I", zlib.crc32(kind + data)))

    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", struct.pack(">IIBBBBB", 256, 256, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress((b"\x00" + bytes(color) * 256) * 256))
            + chunk(b"IEND", b""))


def write_private(device, command, data):
    subprocess.run([*device.command, "exec-in", f"run-as {PACKAGE} sh -c '{command}'"],
                   input=data, check=True, timeout=60)


def seed_legacy(device, tile):
    zoom = 12
    x = int((180 - 157.81) / 360 * 2**zoom)
    y = int((1 - math.asinh(math.tan(math.radians(21.31))) / math.pi) * 2**(zoom - 1))
    archive = io.BytesIO()
    with tarfile.open(fileobj=archive, mode="w") as files:
        for column in range(x - 5, x + 6):
            for row in range(y - 5, y + 6):
                entry = tarfile.TarInfo(f"{zoom}/{column}/{row}.png")
                entry.size = len(tile)
                entry.mode = 0o644
                files.addfile(entry, io.BytesIO(tile))
    write_private(device, "mkdir -p files/tiles && cd files/tiles && tar -xf -", archive.getvalue())
    return f"files/tiles/{zoom}/{x}/{y}.png"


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
        write_private(device, "cat > files/appsettings.local.json", json.dumps(settings).encode())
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
    finally:
        (args.report / "results.json").write_text(json.dumps(evidence, indent=2) + "\n")
        (args.report / "last-screen.png").write_bytes(device.adb("exec-out", "screencap", "-p"))
    print(json.dumps(evidence, indent=2))


if __name__ == "__main__":
    main()
