#!/usr/bin/env python3
"""Verify that a queued Android capture can only replay to its original authority."""
import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import time
from urllib.parse import unquote, urlsplit
from urllib.request import Request, urlopen
import uuid

photo_gate = runpy.run_path(str(Path(__file__).with_name("run-ordinary-photo-android.py")))
Android, PACKAGE = photo_gate["Android"], photo_gate["PACKAGE"]
check, run_flow, stop = photo_gate["check"], photo_gate["run_flow"], photo_gate["stop"]
readback = photo_gate["readback"]
LAYER_PATH = photo_gate["LAYER_PATH"]
OVERRIDE = "files/appsettings.local.json"
REST_WRITE_PATH = re.compile(
    r"/(?:applyEdits|addFeatures|updateFeatures|deleteFeatures|"
    r"addAttachment|updateAttachment|deleteAttachments|append|truncate)(?:/|$)",
    re.I,
)
NATIVE_SERVICE = "/geospatial.v1.featureservice/"


def fixture_transport(log, offset, agent, http_host):
    writes = []
    oracle_reads = 0
    for method, raw_path, status, properties in photo_gate["fixture_requests"](log, offset):
        path = unquote(urlsplit(raw_path).path)
        host = properties["RequestHost"]
        protocol = properties["Protocol"]
        if (properties["UserAgent"] == agent and method == "GET" and status == "200"
                and host == http_host and path == f"{LAYER_PATH}/query"):
            oracle_reads += 1
        if path.lower().startswith(NATIVE_SERVICE):
            operation = path.rsplit("/", 1)[-1]
            operation_key = operation.lower()
            if "edits" in operation_key or ("attachment" in operation_key and any(
                term in operation_key for term in ("upload", "add", "update", "delete")
            )):
                writes.append({"transport": "GeoGrpc", "operation": operation, "method": method,
                               "host": host, "status": int(status), "protocol": protocol})
        elif photo_gate["GEO_SERVICES_PATH"].search(path) and (
            method not in ("GET", "HEAD") or REST_WRITE_PATH.search(path)
        ):
            writes.append({"transport": "GeoServices", "method": method,
                           "host": host, "status": int(status), "protocol": protocol})
    return {"oracleQueries": oracle_reads, "writeRequests": writes}


def await_fixture_transport(log, offset, agent, http_host, count, timeout=5):
    # The HTTP client can receive the response before the server logs completion.
    # Keep the original offset so each snapshot includes all earlier writes.
    deadline = time.monotonic() + timeout
    while True:
        evidence = fixture_transport(log, offset, agent, http_host)
        remaining = deadline - time.monotonic()
        if evidence["oracleQueries"] >= count or remaining <= 0:
            return evidence
        time.sleep(min(0.1, remaining))


def verify_blocked(evidence, count):
    check(evidence["oracleQueries"] == count, "Missing successful alternate-authority oracle queries")
    check(not evidence["writeRequests"], "The fixture received a write attempt while replay scope mismatched")


def configure(device, http_host, grpc_host, key, *, service_id=None, layer_id=None):
    stop(device)
    settings = {"server": {"baseUrl": f"http://{http_host}", "grpcDevelopmentBaseUrl": f"http://{grpc_host}"},
                "demo": {"apiKey": key}}
    if service_id is not None:
        settings["server"]["serviceId"] = service_id
    if layer_id is not None:
        settings["server"]["layerId"] = layer_id
    subprocess.run([*device.command, "shell", f"run-as {PACKAGE} sh -c 'mkdir -p files && cat > {OVERRIDE}'"],
                   input=json.dumps(settings), text=True, check=True, timeout=15)


@contextmanager
def through_emulator(device, fixture_host):
    # Forward into the emulator's listener installed by adb reverse. A probe
    # through this round trip uses the same device socket as the installed app.
    fixture_port = fixture_host.split(":")[-1]
    forwarded_port = int(device.adb("forward", "tcp:0", f"tcp:{fixture_port}").strip())
    try:
        yield f"127.0.0.1:{forwarded_port}"
    finally:
        device.adb("forward", "--remove", f"tcp:{forwarded_port}")


def verify_reachable(device, http_host, grpc_host):
    import grpc

    with through_emulator(device, http_host) as through_device:
        request = Request(f"http://{through_device}/healthz/ready", headers={"Host": http_host})
        with urlopen(request, timeout=15) as response:
            check(response.status == 200, "The alternate fixture authority is unreachable from Android")
    with through_emulator(device, grpc_host) as through_device, grpc.insecure_channel(through_device) as channel:
        grpc.channel_ready_future(channel).result(timeout=15)


def report(path, value):
    path.write_text(json.dumps(value, indent=2) + "\n")


def attempt(args, device, phase, markers, original, alternate, key, agent):
    offset = args.server_log.stat().st_size
    configure(device, *alternate, key)
    photo_gate["set_airplane_mode"](device, False)
    verify_reachable(device, *alternate)
    try:
        run_flow(args, phase, "attempt-ordinary-scope-sync", OUTBOX_COUNT=str(len(markers)))
    finally:
        stop(device)
        # Authenticated reads after the UI attempt prove the alternate authority is live
        # and allow the fixture request log to account for both configured authorities.
        try:
            for marker in markers:
                readback(f"http://{alternate[0]}{LAYER_PATH}", key, marker, agent)
        finally:
            evidence = await_fixture_transport(args.server_log, offset, agent, alternate[0], len(markers))
            evidence.update({"queuedRecords": len(markers), "originalHttpAuthority": original[0],
                             "originalGrpcAuthority": original[1], "alternateHttpAuthority": alternate[0],
                             "alternateGrpcAuthority": alternate[1]})
            report(args.report / f"blocked-{len(markers)}.json", evidence)
            verify_blocked(evidence, len(markers))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("serial")
    parser.add_argument("report", type=Path)
    parser.add_argument("key_file", type=Path)
    parser.add_argument("--server-log", type=Path, required=True)
    args = parser.parse_args()
    args.report.mkdir(parents=True, exist_ok=True)
    device = Android(os.environ.get("ADB", "adb"), args.serial)
    ports = tuple(int(os.environ.get(variable, default)) for variable, default in (
        ("HONUA_E2E_HTTP_PORT", "5189"), ("HONUA_E2E_GRPC_PORT", "5190"),
        ("HONUA_E2E_ALTERNATE_HTTP_PORT", "5191"), ("HONUA_E2E_ALTERNATE_GRPC_PORT", "5192"),
    ))
    check(len(set(ports)) == 4 and all(0 < port < 65536 for port in ports),
          "Use four distinct fixture transport ports")
    original = tuple(f"127.0.0.1:{port}" for port in ports[:2])
    alternate = tuple(f"127.0.0.1:{port}" for port in ports[2:])
    key = args.key_file.read_text().strip()
    check(bool(key), "The fixture key file is empty")
    check(device.shell("getprop", "ro.kernel.qemu") == "1", "Use a disposable emulator")
    check(device.shell("settings", "get", "global", "airplane_mode_on") == "0",
          "Start the emulator with airplane mode disabled")
    has_override = device.shell(f"run-as {PACKAGE} sh -c 'if test -e {OVERRIDE}; then echo yes; else echo no; fi'")
    check(has_override == "no", "Start with a freshly cleared app sandbox")
    digest = photo_gate["helpers"]["installed_digest"]
    apk, uid = digest(device), device.uid()
    agent = "HonuaFieldScopeOracle/" + uuid.uuid4().hex
    feature_marker = "scopefeature" + uuid.uuid4().hex[:12]
    photo_marker = "scopephoto" + uuid.uuid4().hex[:12]
    set_airplane_mode = photo_gate["set_airplane_mode"]
    try:
        args.phase = "offline feature capture"
        for port in ports:
            device.adb("reverse", f"tcp:{port}", f"tcp:{port}")
        configure(device, *original, key)
        set_airplane_mode(device, True)
        run_flow(args, 1, "capture-ordinary-feature", INSPECTION_NAME=feature_marker)
        args.phase = "alternate authority with one queued record"
        attempt(args, device, 2, (feature_marker,), original, alternate, key, agent)

        args.phase = "offline photo capture"
        configure(device, *original, key)
        set_airplane_mode(device, True)
        run_flow(args, 3, "capture-ordinary-photo", INSPECTION_NAME=photo_marker, OUTBOX_COUNT="2")
        stop(device)
        media = device.shell("run-as", PACKAGE, "find", "files/media", "-type", "f").splitlines()
        check(len(media) == 1, "Expected one queued private photo")
        image = device.adb("exec-out", "run-as", PACKAGE, "cat", media[0])
        check(image.startswith(b"\xff\xd8") and len(image) > 2, "Private capture is not a JPEG")
        args.phase = "alternate authority with two queued records"
        attempt(args, device, 4, (feature_marker, photo_marker), original, alternate, key, agent)
        check(device.adb("exec-out", "run-as", PACKAGE, "cat", media[0]) == image,
              "The private queued photo changed while replay was blocked")

        args.phase = "replay restored original authority"
        configure(device, *original, key)
        offset = args.server_log.stat().st_size
        run_flow(args, 5, "sync-ordinary-scope")
        stop(device)
        run_flow(args, 6, "verify-ordinary-scope-sent")
        stop(device)
        check(digest(device) == apk and device.uid() == uid, "The APK or its Android UID changed during replay")
        layer_url = f"http://{original[0]}{LAYER_PATH}"
        feature = readback(layer_url, key, feature_marker, agent, feature_only=True)
        with_photo = readback(layer_url, key, photo_marker, agent, image)
        check(feature["featureId"] != with_photo["featureId"], "Expected two distinct records")
        transport = await_fixture_transport(args.server_log, offset, agent, original[0], 2)
        writes = transport["writeRequests"]
        operations = {entry.get("operation") for entry in writes}
        result = {"apkSha256": apk, "androidUid": uid, "featureOnly": feature,
                  "withPhoto": with_photo, "restoredTransport": transport}
        if "HONUA_E2E_SERVER_REVISION" in os.environ:
            pin = Path(__file__).parent / "fixtures" / "server-revision.txt"
            check(os.environ["HONUA_E2E_SERVER_REVISION"] == pin.read_text().strip(),
                  "The restored fixture differs from the pinned server revision")
            result.update(serverRevision=os.environ["HONUA_E2E_SERVER_REVISION"], fieldRevision=os.environ["GITHUB_SHA"])
        report(args.report / "server-readback.json", result)
        check(transport["oracleQueries"] == 2, "Missing independent restored-authority readback")
        check(set(photo_gate["NATIVE_OPERATIONS"]).issubset(operations), "Missing native replay writes")
        check(all(entry["host"] == original[1] and entry["transport"] == "GeoGrpc"
                  and entry["method"] == "POST" and entry["protocol"] == "HTTP/2" and entry["status"] == 200
                  for entry in writes), "Found restored replay writes outside the original native authority")
    except Exception:
        photo_gate["helpers"]["capture_failure"](args, device)
        raise
    finally:
        stop(device)
        device.shell("run-as", PACKAGE, "rm", "-f", OVERRIDE)
        device.shell("cmd", "connectivity", "airplane-mode", "disable")
        reversed_ports = device.adb("reverse", "--list").decode()
        for port in ports:
            if f"tcp:{port} " in reversed_ports:
                device.adb("reverse", "--remove", f"tcp:{port}")


if __name__ == "__main__":
    main()
