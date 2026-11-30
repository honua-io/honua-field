#!/usr/bin/env python3
"""Capture an offline photo on a disposable, freshly cleared Android emulator."""
import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import tempfile
import time
from urllib.parse import unquote, urlencode
from urllib.request import Request, urlopen
import uuid

from native_upload_fault import NativeUploadFault, prepare_capture, verify_resume

helpers = runpy.run_path(str(Path(__file__).with_name("run-installed-published-android-upgrade.py")))
Android, PACKAGE = helpers["Android"], helpers["PACKAGE"]
check, run_flow, stop = helpers["check"], helpers["run_flow"], helpers["stop"]


def set_airplane_mode(device, enabled):
    device.shell("cmd", "connectivity", "airplane-mode", "enable" if enabled else "disable")
    # Wait for ConnectivityManager to observe the radio transition before Field uses it.
    deadline = time.monotonic() + 45
    while time.monotonic() < deadline:
        state = device.shell("dumpsys", "connectivity")
        active = re.search(r"^\s*Active default network:\s*(none|\d+)\s*$", state, re.I | re.M)
        if active and (active[1].lower() == "none") == enabled:
            return
        time.sleep(1)
    raise RuntimeError(f"Timed out waiting for the default network (airplane mode {enabled})")


def readback(layer_url, key, marker, oracle_agent, photo=None, *, feature_only=False):
    def get(path):
        request = Request(layer_url + path, headers={"X-API-Key": key, "User-Agent": oracle_agent})
        with urlopen(request, timeout=20) as response:
            return response.read()

    query = urlencode({"where": f"site_name='{marker}'", "outFields": "*", "f": "json"})
    features = json.loads(get("/query?" + query))["features"]
    if photo is None and not feature_only:
        check(not features, "The offline inspection already exists on the server")
        return
    check(len(features) == 1, f"Expected one feature, found {len(features)}")
    attributes = features[0]["attributes"]
    check(attributes["site_name"] == marker, "The returned feature has a different inspection name")
    check(attributes["status"] == "open" and attributes["priority"] == "normal",
          "The inspection did not preserve its coded status and default priority")
    check(attributes["inspection_date"] and int(attributes["sync_version"]) == 1
          and attributes["offline_action"] == "field-capture", "Missing field-site capture metadata")
    object_id = int(attributes["objectid"])
    path = f"/{object_id}/attachments"
    attachments = json.loads(get(path + "?f=json"))["attachmentInfos"]
    if feature_only:
        check(not attachments, "The feature-only capture has an attachment")
        return {"featureId": object_id, "featureCount": len(features), "attachmentCount": 0}
    check(len(attachments) == 1, f"Expected one attachment, found {len(attachments)}")
    attachment = attachments[0]
    check(attachment["contentType"] == "image/jpeg", "Uploaded photo is not a JPEG")
    check(attachment["size"] == len(photo), "Attachment size differs from private capture")
    attachment_id = int(attachment["id"])
    downloaded = get(f"{path}/{attachment_id}")
    check(downloaded == photo, "Downloaded photo differs from the capture on the device")
    return {"featureId": object_id, "featureCount": len(features), "attachmentId": attachment_id,
            "attachmentCount": len(attachments), "bytes": len(photo),
            "sha256": hashlib.sha256(downloaded).hexdigest()}


LAYER_PATH = "/rest/services/mobile_offline_demo/FeatureServer/68910"
NATIVE_OPERATIONS = ("ApplyEdits", "BeginAttachmentUpload", "UploadAttachmentChunk", "CommitAttachmentUpload")
NATIVE_PATHS = {f"/geospatial.v1.FeatureService/{operation}": operation for operation in NATIVE_OPERATIONS}
REQUEST_LOG_PREFIX = re.compile(r"^\[\d{2}:\d{2}:\d{2} [A-Z]{3}\] HTTP ")
REQUEST_LOG = re.compile(
    r"^\[\d{2}:\d{2}:\d{2} [A-Z]{3}\] HTTP (\S+) (\S+) responded (\d{3}) in [\d.]+ ms (\{.*\})$"
)
GEO_SERVICES_PATH = re.compile(r"(?:^|/)(?:rest/services|sharing/rest)(?:/|$)|/(?:FeatureServer|MapServer)(?:/|$)", re.I)


def fixture_requests(server_log, offset):
    with server_log.open("rb") as source:
        check(os.fstat(source.fileno()).st_size >= offset, "The fixture server log was truncated")
        source.seek(offset)
        snapshot = source.read()
        # A live console write can expose part of its final line to this reader.
        # Wait for the whole line so an incomplete write cannot count as evidence.
        deadline = time.monotonic() + 5
        while snapshot and not snapshot.endswith(b"\n"):
            check(time.monotonic() < deadline, "Fixture server log ended with an incomplete line")
            time.sleep(0.05)
            snapshot += source.read()

    for line in snapshot.decode("utf-8").splitlines():
        if not REQUEST_LOG_PREFIX.match(line):
            continue
        request = REQUEST_LOG.fullmatch(line)
        check(request is not None, "Malformed fixture HTTP request log")
        method, path, status, raw_properties = request.groups()
        properties = json.loads(raw_properties)
        check(isinstance(properties, dict) and all(
            isinstance(properties.get(key), str) for key in ("UserAgent", "RequestHost", "Protocol")
        ), "Fixture HTTP request log is missing transport properties")
        yield method, path, status, properties


def edit_transport(server_log, offset, oracle_agent, oracle_host, feature_id, attachment_id):
    attachment_list = f"{LAYER_PATH}/{feature_id}/attachments"
    expected_oracle = Counter({
        f"{LAYER_PATH}/query": 3,
        attachment_list: 2,
        f"{attachment_list}/{attachment_id}": 2,
    })
    oracle = Counter()
    unexpected = Counter()
    grpc = {operation: [] for operation in NATIVE_OPERATIONS}
    for method, path, status, properties in fixture_requests(server_log, offset):
        if properties["UserAgent"] == oracle_agent:
            if (method == "GET" and properties["RequestHost"] == oracle_host
                    and path in expected_oracle and status == "200"):
                oracle[path] += 1
                continue
            unexpected[(method, path)] += 1
            continue
        if GEO_SERVICES_PATH.search(unquote(path)):
            unexpected[(method, path)] += 1
        if operation := NATIVE_PATHS.get(path):
            grpc[operation].append({
                "method": method,
                "httpStatus": int(status),
                "protocol": properties["Protocol"],
            })

    return {
        "geoGrpcRequests": grpc,
        "geoGrpcRequestCounts": {operation: len(requests) for operation, requests in grpc.items()},
        "geoServicesUnexpectedRequests": [
            {"method": method, "path": path, "count": count} for (method, path), count in sorted(unexpected.items())
        ],
        "geoServicesOracleCounts": dict(oracle),
        "geoServicesOracleCountsMatch": oracle == expected_oracle,
    }


def verify_transport(transport, resume_events=None):
    check(transport["geoServicesOracleCountsMatch"], "Expected exactly seven successful REST oracle GETs")
    check(not transport["geoServicesUnexpectedRequests"], "Unexpected GeoServices traffic in fixture server log")
    expected = {"method": "POST", "httpStatus": 200, "protocol": "HTTP/2"}
    request_log = transport["geoGrpcRequests"]
    check(request_log["ApplyEdits"] == [expected], "Expected exactly one successful native ApplyEdits over HTTP/2")
    for operation in NATIVE_OPERATIONS[1:]:
        requests = request_log[operation]
        check(requests and all(request == expected for request in requests),
              f"Expected successful native {operation} requests over HTTP/2")
    if resume_events is not None:
        accepted = Counter(event["operation"] for event in resume_events)
        check(all(len(request_log[operation]) == accepted[operation] for operation in NATIVE_OPERATIONS),
              "Server request counts differ from the accepted upload trace")



def wait_for_withheld_replies(proxy, expected):
    deadline = time.monotonic() + 45
    while time.monotonic() < deadline:
        withheld = [event["operation"] for event in proxy.events() if event["withheld"]]
        if withheld == expected:
            return
        check(withheld == expected[:len(withheld)], f"Unexpected withheld replies: {withheld}")
        time.sleep(0.25)
    raise RuntimeError(f"Timed out waiting for withheld native replies: {expected}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial")
    parser.add_argument("report", type=Path)
    parser.add_argument("key_file", type=Path)
    parser.add_argument("--server-log", type=Path, required=True,
                        help="Append-only console log of the dedicated Development fixture")
    parser.add_argument("--resumable", action="store_true", help="Withhold accepted native chunk and commit replies")
    args = parser.parse_args()
    args.report.mkdir(parents=True, exist_ok=True)
    device = Android(os.environ.get("ADB", "adb"), args.serial)
    key = args.key_file.read_text().strip()
    check(bool(key), "The fixture key file is empty")
    check(device.shell("getprop", "ro.kernel.qemu") == "1", "Use a disposable emulator")
    port = int(os.environ.get("HONUA_E2E_HTTP_PORT", "5189"))
    grpc_port = int(os.environ.get("HONUA_E2E_GRPC_PORT", "5190"))
    check(port != grpc_port, "The fixture needs separate HTTP/1 and HTTP/2 ports")
    endpoint = f"http://127.0.0.1:{port}"
    grpc_endpoint = f"http://127.0.0.1:{grpc_port}"
    layer_url = endpoint + LAYER_PATH
    oracle_agent = "HonuaFieldPhotoOracle/" + uuid.uuid4().hex
    marker = "fieldphoto" + uuid.uuid4().hex[:16]
    settings = {"server": {"baseUrl": endpoint, "grpcDevelopmentBaseUrl": grpc_endpoint},
                "demo": {"apiKey": key}}
    log_offset = args.server_log.stat().st_size
    check(device.shell("settings", "get", "global", "airplane_mode_on") == "0",
          "Start the emulator with airplane mode disabled")
    override = "files/appsettings.local.json"
    has_override = device.shell(f"run-as {PACKAGE} sh -c 'if test -e {override}; then echo yes; else echo no; fi'")
    check(has_override == "no",
          "Start with a freshly cleared app sandbox")
    args.phase = "offline capture"
    proxy = None
    try:
        subprocess.run([*device.command, "shell", f"run-as {PACKAGE} sh -c 'mkdir -p files && cat > {override}'"],
                       input=json.dumps(settings), text=True, check=True, timeout=15)
        set_airplane_mode(device, True)
        if args.resumable:
            with tempfile.TemporaryDirectory() as capture:
                prepare_capture(capture)
                run_flow(args, 1, "capture-ordinary-photo", flow_dir=Path(capture),
                         INSPECTION_NAME=marker, OUTBOX_COUNT="1")
        else:
            run_flow(args, 1, "capture-ordinary-photo", INSPECTION_NAME=marker, OUTBOX_COUNT="1")
        stop(device)
        args.phase = "offline reopen"
        run_flow(args, 2, "verify-outbox")
        media = device.shell("run-as", PACKAGE, "find", "files/media", "-type", "f").splitlines()
        check(len(media) == 1, "Expected one private photo after process death")
        photo = device.adb("exec-out", "run-as", PACKAGE, "cat", media[0])
        check(photo.startswith(b"\xff\xd8"), "Private capture is not a JPEG")
        readback(layer_url, key, marker, oracle_agent)
        args.phase = "online sync"
        if args.resumable:
            check(len(photo) > 2 * 256 * 1024, "Private photo is too small to exercise middle-chunk recovery")
            proxy = NativeUploadFault(grpc_port)
        device.adb("reverse", f"tcp:{port}", f"tcp:{port}")
        device.adb("reverse", f"tcp:{grpc_port}", f"tcp:{proxy.port if proxy else grpc_port}")
        set_airplane_mode(device, False)
        if proxy:
            args.phase = "accepted middle chunk with reply withheld"
            run_flow(args, 3, "attempt-ordinary-photo-sync")
            wait_for_withheld_replies(proxy, ["UploadAttachmentChunk"])
            stop(device)
            args.phase = "resume after process death and withhold accepted commit reply"
            run_flow(args, 4, "verify-outbox")
            run_flow(args, 5, "attempt-ordinary-photo-sync")
            wait_for_withheld_replies(proxy, ["UploadAttachmentChunk", "CommitAttachmentUpload"])
        else:
            run_flow(args, 3, "sync")
        first = readback(layer_url, key, marker, oracle_agent, photo)
        stop(device)
        if proxy:
            args.phase = "verify accepted commit after process death"
            run_flow(args, 6, "verify-outbox")
            run_flow(args, 7, "sync")
            stop(device)
            run_flow(args, 8, "verify-ordinary-photo-sent")
            retained = device.shell("run-as", PACKAGE, "find", "files/media", "-type", "f").splitlines()
            check(retained == media and device.adb("exec-out", "run-as", PACKAGE, "cat", retained[0]) == photo,
                  "The original private photo did not survive replay and restart")
        else:
            args.phase = "sent after restart"
            run_flow(args, 4, "verify-ordinary-photo-sent")
        after_restart = readback(layer_url, key, marker, oracle_agent, photo)
        check(after_restart == first, "Feature or attachment identity changed after restart")
        if proxy:
            verify_resume(proxy.events(), photo, after_restart, check)
        stop(device)
        transport = edit_transport(args.server_log, log_offset, oracle_agent, f"127.0.0.1:{port}",
                                   after_restart["featureId"], after_restart["attachmentId"])
        (args.report / "edit-transport.json").write_text(json.dumps(transport, indent=2) + "\n")
        verify_transport(transport, proxy.events() if proxy else None)
        after_restart["apkSha256"] = helpers["installed_digest"](device)
        if "HONUA_E2E_SERVER_REVISION" in os.environ:
            pin = Path(__file__).parent / "fixtures" / "server-revision.txt"
            check(os.environ["HONUA_E2E_SERVER_REVISION"] == pin.read_text().strip(),
                  "The running fixture checkout differs from the pinned server revision")
            after_restart["serverRevision"] = os.environ["HONUA_E2E_SERVER_REVISION"]
            after_restart["fieldRevision"] = os.environ["GITHUB_SHA"]
        (args.report / "server-readback.json").write_text(json.dumps(after_restart, indent=2) + "\n")
    except Exception:
        helpers["capture_failure"](args, device)
        raise
    finally:
        if proxy:
            proxy.close()
            (args.report / "upload-resume.json").write_text(json.dumps(proxy.events(), indent=2) + "\n")
        stop(device)
        device.shell("run-as", PACKAGE, "rm", "-f", override)
        device.shell("cmd", "connectivity", "airplane-mode", "disable")
        reversed_ports = device.adb("reverse", "--list").decode()
        for forwarded_port in (port, grpc_port):
            if f"tcp:{forwarded_port} " in reversed_ports:
                device.adb("reverse", "--remove", f"tcp:{forwarded_port}")


if __name__ == "__main__":
    main()
