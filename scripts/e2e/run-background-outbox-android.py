#!/usr/bin/env python3
"""Verify Android replays an offline capture headlessly on reconnect."""
import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import subprocess
import tempfile
import threading
import time
from urllib.parse import urlencode
from urllib.request import Request, urlopen
import uuid

from native_upload_fault import prepare_capture

HERE = Path(__file__).resolve().parent
photo_gate = runpy.run_path(str(HERE / "run-ordinary-photo-android.py"))
Android, PACKAGE = photo_gate["Android"], photo_gate["PACKAGE"]
check, run_flow, stop = (photo_gate[name] for name in ("check", "run_flow", "stop"))
set_airplane_mode = photo_gate["set_airplane_mode"]
POINT = (-122.34, 47.61)


def wait_until(probe, description, timeout=90):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if result := probe():
            return result
        time.sleep(1)
    raise RuntimeError(f"Timed out waiting for {description}")


def fixture_readback(get, query, media):
    features = get(query)["features"]
    if not features:
        return None
    check(len(features) == 1, f"Expected one feature, found {len(features)}")
    feature = features[0]
    geometry = feature["geometry"]
    check(abs(geometry["x"] - POINT[0]) < 0.00001 and abs(geometry["y"] - POINT[1]) < 0.00001,
          "Stored feature geometry differs from the offline GPS fix")
    feature_id = int(feature["attributes"]["objectid"])
    path = f"/{feature_id}/attachments"
    attachments = get(path + "?f=json")["attachmentInfos"]
    if len(attachments) < len(media):
        return None
    check(len(attachments) == len(media), "Expected one photo and one signature")
    for attachment in attachments:
        content_type = attachment["contentType"]
        check(content_type in media and attachment["size"] == len(media[content_type]),
              "Attachment content type or size differs from the private capture")
        payload = get(f"{path}/{attachment['id']}", binary=True)
        check(payload == media[content_type], "Downloaded attachment differs from the private capture")
    check({attachment["contentType"] for attachment in attachments} == media.keys(),
          "The server did not store both the photo and signature")
    return {
        "featureId": feature_id,
        "geometry": geometry,
        "attachments": [{"id": attachment["id"], "contentType": attachment["contentType"],
                         "sha256": hashlib.sha256(media[attachment["contentType"]]).hexdigest()}
                        for attachment in attachments],
    }


def verify_transport(log, offset, oracle_agent, grpc_port):
    native = Counter()
    for method, path, status, properties in photo_gate["fixture_requests"](log, offset):
        if properties["UserAgent"] == oracle_agent:
            check(method == "GET", "The server readback oracle made a write")
            continue
        check(not photo_gate["GEO_SERVICES_PATH"].search(path),
              f"Field unexpectedly used GeoServices during native replay: {method} {path}")
        if operation := photo_gate["NATIVE_PATHS"].get(path):
            check((method, status, properties["Protocol"]) == ("POST", "200", "HTTP/2")
                  and properties["RequestHost"].endswith(f":{grpc_port}"),
                  f"Invalid native transport for {operation}")
            native[operation] += 1
    check(native["ApplyEdits"] == 1 and native["BeginAttachmentUpload"] == 2
          and native["UploadAttachmentChunk"] >= 2 and native["CommitAttachmentUpload"] == 2,
          f"Unexpected native edit and attachment requests: {dict(native)}")
    return native


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial")
    parser.add_argument("report", type=Path)
    parser.add_argument("key_file", type=Path)
    parser.add_argument("--server-log", type=Path, required=True)
    args = parser.parse_args()
    args.report.mkdir(parents=True, exist_ok=True)
    device = Android(os.environ.get("ADB", "adb"), args.serial)
    check(device.shell("getprop", "ro.kernel.qemu") == "1", "Use a disposable emulator")
    port = int(os.environ.get("HONUA_E2E_HTTP_PORT", "5189"))
    grpc_port = int(os.environ.get("HONUA_E2E_GRPC_PORT", "5190"))
    check(port != grpc_port, "The fixture needs separate HTTP/1 and HTTP/2 ports")
    endpoint = f"http://127.0.0.1:{port}"
    layer = endpoint + photo_gate["LAYER_PATH"]
    key = args.key_file.read_text().strip()
    check(key, "The fixture key file is empty")
    oracle_agent = "HonuaFieldBackgroundOracle/" + uuid.uuid4().hex
    marker = "fieldbackground" + uuid.uuid4().hex[:16]
    query = "/query?" + urlencode({"where": f"site_name='{marker}'", "outFields": "*", "outSR": "4326",
                                    "returnGeometry": "true", "f": "json"})

    def get(path, *, binary=False):
        request = Request(layer + path, headers={"X-API-Key": key, "User-Agent": oracle_agent})
        with urlopen(request, timeout=20) as response:
            return response.read() if binary else json.load(response)

    def pid():
        return device.shell(f"pidof {PACKAGE} || true")

    override = "files/appsettings.local.json"
    settings = {"server": {"baseUrl": endpoint, "grpcDevelopmentBaseUrl": f"http://127.0.0.1:{grpc_port}",
                           "androidOutboxSync": True}, "demo": {"apiKey": key}}
    offset = args.server_log.stat().st_size
    try:
        args.phase = "capture offline"
        check(device.shell(f"run-as {PACKAGE} sh -c 'test -e {override} && echo exists || true'") != "exists",
              "Start with a freshly cleared app sandbox")
        subprocess.run([*device.command, "shell", f"run-as {PACKAGE} sh -c 'mkdir -p files && cat > {override}'"],
                       input=json.dumps(settings), text=True, check=True, timeout=15)
        for permission in ("ACCESS_COARSE_LOCATION", "ACCESS_FINE_LOCATION"):
            device.shell("pm", "grant", PACKAGE, f"android.permission.{permission}")
        set_airplane_mode(device, True)
        stopped = threading.Event()

        def inject_gps():
            while not stopped.is_set():
                device.adb("emu", "geo", "fix", *(str(value) for value in POINT))
                stopped.wait(2)

        gps = threading.Thread(target=inject_gps)
        gps.start()
        try:
            with tempfile.TemporaryDirectory() as capture_dir:
                capture = Path(capture_dir)
                prepare_capture(capture)
                shutil.copyfile(HERE / "maestro/capture-background-outbox.yaml",
                                capture / "capture-background-outbox.yaml")
                run_flow(args, 1, "capture-background-outbox", flow_dir=capture,
                         INSPECTION_NAME=marker, OUTBOX_COUNT="1")
        finally:
            stopped.set()
            gps.join()

        paths = device.shell("run-as", PACKAGE, "find", "files/media", "-type", "f").splitlines()
        media = {}
        for path in paths:
            contents = device.adb("exec-out", "run-as", PACKAGE, "cat", path)
            if contents.startswith(b"\xff\xd8"):
                media["image/jpeg"] = contents
            elif contents.startswith(b"\x89PNG\r\n\x1a\n"):
                media["image/png"] = contents
        check(len(paths) == 2 and len(media) == 2, "Expected a private JPEG photo and a PNG signature")
        check(not get(query)["features"], "The offline inspection already exists on the server")

        args.phase = "end the backgrounded app process while offline"
        capture_pid = pid()
        check(capture_pid, "Field process ended before the test could kill it")
        device.shell("input", "keyevent", "KEYCODE_HOME")
        device.shell("am", "start", "-W", "-a", "android.settings.SETTINGS")

        def process_ended():
            device.shell("am", "kill", PACKAGE)
            return not pid()

        wait_until(process_ended, "Android to end the process without force-stopping the app", timeout=20)
        device.adb("reverse", f"tcp:{port}", f"tcp:{port}")
        device.adb("reverse", f"tcp:{grpc_port}", f"tcp:{grpc_port}")
        check(not pid(), "Field started again before reconnect")

        args.phase = "replay headlessly after reconnect"
        set_airplane_mode(device, False)
        readback = wait_until(lambda: fixture_readback(get, query, media), "GPS and attachments on Honua Server",
                              timeout=180)
        activities = device.shell("dumpsys", "activity", "activities")
        resumed = re.findall(r"(?:topResumedActivity|mResumedActivity)[:=].*", activities)
        check(resumed and not any(PACKAGE in activity for activity in resumed),
              "Field activity opened before the server confirmed WorkManager replay")
        args.phase = "verify Sent after replay"
        run_flow(args, 2, "verify-ordinary-photo-sent")
        check(fixture_readback(get, query, media) == readback, "Readback changed after foreground launch")
        transport = verify_transport(args.server_log, offset, oracle_agent, grpc_port)
        readback.update(apkSha256=photo_gate["helpers"]["installed_digest"](device),
                        fieldRevision=os.environ.get("GITHUB_SHA"),
                        serverRevision=os.environ.get("HONUA_E2E_SERVER_REVISION"),
                        originalProcessId=capture_pid, nativeRequests=transport)
        (args.report / "background-readback.json").write_text(json.dumps(readback, indent=2) + "\n")
    except Exception:
        photo_gate["helpers"]["capture_failure"](args, device)
        raise
    finally:
        stop(device)
        device.shell("run-as", PACKAGE, "rm", "-f", override)
        device.shell("cmd", "connectivity", "airplane-mode", "disable")
        reversed_ports = device.adb("reverse", "--list").decode()
        for forwarded_port in (port, grpc_port):
            if f"tcp:{forwarded_port} " in reversed_ports:
                device.adb("reverse", "--remove", f"tcp:{forwarded_port}")


if __name__ == "__main__":
    main()
