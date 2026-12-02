#!/usr/bin/env python3
"""Exercise the installed signed-in Field app against the disposable assigned-work fixture."""
import argparse
import gzip
import hashlib
import http.client
import json
import re
import runpy
import ssl
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlencode, urlsplit, urlunsplit
from urllib.request import Request, urlopen
from uuid import UUID

HERE = Path(__file__).resolve().parent
PACKAGE = "io.honua.collect"
ORIGIN = "https://127.0.0.1:5191"
PORT = "tcp:5191"
PREFIX = "/deployment"
MAX_BODY = 20 * 1024 * 1024
HOP_HEADERS = {"transfer-encoding", "content-length", "connection", "keep-alive", "host",
               "proxy-connection", "proxy-authorization", "upgrade", "trailer", "te", "expect"}


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def read_body(handler):
    if handler.headers.get("Transfer-Encoding", "").lower() == "chunked":
        chunks = bytearray()
        while True:
            size = int(handler.rfile.readline(100).split(b";", 1)[0], 16)
            require(0 <= size <= MAX_BODY - len(chunks), "Oversized request chunk")
            if not size:
                require(handler.rfile.readline(100) == b"\r\n", "Unexpected request trailers")
                return bytes(chunks)
            chunks.extend(handler.rfile.read(size))
            require(handler.rfile.read(2) == b"\r\n", "Invalid chunk terminator")
    length = int(handler.headers.get("Content-Length", "0"))
    require(0 <= length <= MAX_BODY, "Unexpected request size")
    return handler.rfile.read(length)


def receipt_json(data, encoding):
    encoding = (encoding or "identity").strip().lower()
    if encoding == "gzip":
        data = gzip.decompress(data)
    else:
        require(encoding == "identity", f"Unsupported receipt content encoding {encoding}")
    return json.loads(data)


class ReceiptProxy:
    def __init__(self, state, task_id, upstream_port=5191):
        upstream = ssl.create_default_context(cafile=state / "tls.crt")
        self.replay = threading.Event()
        self.accepted = threading.Event()
        self.duplicate = threading.Event()
        self.first = self.last = None
        self.error = None
        proxy = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass

            def forward(self):
                url = urlsplit(self.path)
                if not url.path.startswith(PREFIX + "/"):
                    self.send_error(404)
                    return
                path = url.path[len(PREFIX):]
                target = urlunsplit(("", "", path, url.query, ""))
                completion = self.command == "POST" and path == f"/api/v1/tasks/{task_id}/completion"
                conn = http.client.HTTPSConnection("127.0.0.1", upstream_port, context=upstream, timeout=45)
                try:
                    body = read_body(self)
                    headers = {k: v for k, v in self.headers.items() if k.lower() not in HOP_HEADERS}
                    if completion:
                        # Observe JSON regardless of which codecs the installed HTTP client supports.
                        headers = {k: v for k, v in headers.items() if k.lower() != "accept-encoding"}
                        headers["Accept-Encoding"] = "identity"
                    conn.request(self.command, target, body or None, headers)
                    response = conn.getresponse()
                    content = response.read()
                    if self.command == "POST":
                        for operation in ("attachments", "completion", "transitions"):
                            if path == f"/api/v1/tasks/{task_id}/{operation}":
                                print(f"Assigned inspection {operation} HTTP {response.status}", flush=True)
                    if completion and 200 <= response.status < 300:
                        command = receipt_json(body, self.headers.get("Content-Encoding"))
                        receipt = receipt_json(content, response.getheader("Content-Encoding"))
                        require(command["commandId"] == receipt["commandId"], "Unexpected completion identity")
                        if not proxy.replay.is_set():
                            if not proxy.first:
                                require(receipt["outcome"] == "accepted", "First completion was not accepted")
                                proxy.first = (command, receipt)
                            proxy.accepted.set()
                            # Close the client connection without sending even the HTTP status line.
                            self.close_connection = True
                            return
                        require(receipt["outcome"] == "duplicate" and proxy.first and command == proxy.first[0]
                                and receipt["inspectionId"] == proxy.first[1]["inspectionId"],
                                "Replay did not resolve the exact accepted completion")
                        proxy.last = receipt
                        proxy.duplicate.set()
                    self.send_response(response.status)
                    for key, value in response.getheaders():
                        if key.lower() not in HOP_HEADERS:
                            self.send_header(key, value)
                    self.send_header("Content-Length", str(len(content)))
                    self.end_headers()
                    self.wfile.write(content)
                except (BrokenPipeError, ConnectionResetError):
                    pass
                except Exception as exc:
                    proxy.error = str(exc)
                    self.send_error(502)
                finally:
                    conn.close()

            do_GET = do_POST = forward

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        tls.load_cert_chain(state / "tls.crt", state / "tls.key")
        self.server.socket = tls.wrap_socket(self.server.socket, server_side=True)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)

    def wait(self, event, name):
        require(event.wait(120), self.error or f"Did not observe {name}")


def control(device, *, label=None, identifier=None, kind=None, package=None, scroll=False, toward_top=False, tap=False):
    def find(root):
        for node in root.iter("node"):
            labels = (node.get("text"), node.get("content-desc"))
            identity = node.get("resource-id", "").split("/")[-1]
            if ((kind is None or node.get("class", "").rsplit(".", 1)[-1] == kind)
                    and (package is None or node.get("package") == package)
                    and (label is None or label in labels) and
                    (identifier is None or any(re.fullmatch(identifier, value or "")
                                               for value in (identity, *labels)))):
                return node
        return None

    for attempt in range(5 if scroll else 1):
        try:
            node = device.screen(find, label or identifier, timeout=4 if scroll else 60)
        except RuntimeError:
            if not scroll or attempt == 4:
                raise
            width, height = map(int, re.findall(r"(\d+)x(\d+)", device.shell("wm", "size"))[-1])
            top, bottom = height // 3, height * 3 // 4
            start, end = (top, bottom) if toward_top else (bottom, top)
            device.shell("input", "swipe", str(width // 2), str(start), str(width // 2), str(end), "400")
            continue
        if tap:
            require(node.get("enabled") == "true", f"{label or identifier} is disabled")
            x, y, r, b = device.bounds(node)
            device.shell("input", "tap", str((x + r) // 2), str((y + b) // 2))
        return node


def capture_inspection_screen(device, directory):
    root = device.screen(lambda tree: tree, "inspection diagnostics", timeout=15)
    if any(node.get("password") == "true" for node in root.iter("node")):
        return
    fields = ("class", "text", "content-desc", "resource-id", "enabled", "bounds")
    nodes = [{key: node.get(key) for key in fields} for node in root.iter("node")
             if node.get("package") in {PACKAGE, "android"} and node.get("password") != "true"
             and any(node.get(key) for key in ("text", "content-desc", "resource-id"))]
    (directory / "assigned-inspection-screen.json").write_text(json.dumps(nodes, indent=2))
    (directory / "assigned-inspection-screen.png").write_bytes(device.adb("exec-out", "screencap", "-p"))


def public_readback(state, task, command, receipt, marker, captured):
    tls = ssl.create_default_context(cafile=str(state / "tls.crt"))
    credentials = json.loads((state / "worker.json").read_text())
    data = urlencode(dict(credentials, f="json", client="requestip")).encode()
    with urlopen(Request(ORIGIN + "/sharing/rest/generateToken", data), context=tls, timeout=30) as response:
        token = json.load(response)["token"]

    def get(route, headers=None):
        request = Request(ORIGIN + route, headers={"Authorization": "Bearer " + token} if headers is None else headers)
        with urlopen(request, context=tls, timeout=30) as response:
            return response.read()

    route = "/api/v1/tasks/" + task["taskId"]
    stored = json.loads(get(route))
    require(all(stored[key] == task[key] for key in ("taskId", "assetId", "profileId", "assignee"))
            and stored["status"] == "completed", "Public readback task or assignment differs")
    history = json.loads(get(route + "/history"))
    completed = [event["commandId"] for event in history["items"] if event["newStatus"] == "completed"]
    require(not history.get("nextCursor") and completed == [command["commandId"]],
            "Public task history did not contain exactly one completion for this command")
    require(command["answers"]["name"] == marker, "Offline form answer did not reach the completion")
    require(command["condition"] == 4, "Worker-selected asset condition differs")
    county_evidence = {}
    if "roadCode" in task:
        road = runpy.run_path(str(HERE / "county/road_inspection.py"))
        after = road["read_roads"](lambda route: json.loads(get(route, {})))
        require(task["serviceId"] == stored["serviceId"], "Unexpected county assignment service")
        road["check_writeback"](task["roadsBefore"], after, stored["assetId"], command["condition"], command["observedAt"])
        county_evidence = {"roadsAfter": after, "observedAt": command["observedAt"]}
    if "priorInspection" in task:
        parcel = runpy.run_path(str(HERE / "county/parcel_reinspection.py"))
        after = parcel["read_parcels"](lambda route: json.loads(get(route, {})))
        require(after == task["parcelsBefore"], "Public parcel features changed")
        observations = parcel["verify_histories"](lambda route: json.loads(get(route)), task, command, receipt["inspectionId"])
        county_evidence = {"parcelsAfter": after, "parcelObservations": observations}
    if "stormwaterBefore" in task:
        storm = runpy.run_path(str(HERE / "county/stormwater.py"))
        after = storm["read_assets"](lambda route: json.loads(get(route, {})))
        county_evidence = {"stormwaterScreening": storm["verify_screening"](task, stored, command, after),
                           "stormwaterAfter": after}
    if "signCode" in task:
        seed = runpy.run_path(str(HERE / "fixtures/seed-assigned-work.py"))
        actual = seed["county_signs"](lambda route, data, headers: json.loads(get(route, headers)))
        require(actual == task["signs"] and actual[task["signCode"]]["assetId"] == stored["assetId"]
                and task["serviceId"] == stored["serviceId"], "County sign, service or neighbor changed on public read")
    [attachment] = command["attachments"]
    photo = get(route + "/attachments/" + str(UUID(attachment)))
    require(photo == captured and len(photo) > 0, "Public attachment differs from the captured photo")
    return {**task, **county_evidence, "commandId": command["commandId"], "inspectionId": str(UUID(receipt["inspectionId"])),
            "condition": command["condition"], "attachmentId": attachment, "photoSha256": hashlib.sha256(photo).hexdigest(),
            "photoBytes": len(photo), "inspectionName": marker, "firstOutcome": "accepted",
            "coldReplayOutcome": receipt["outcome"]}


def run(state, serial, task_file, photo_source, report, diagnostics_dir):
    task = json.loads(task_file.read_text())
    task_id = task["taskId"]
    task_key = UUID(task_id).hex
    marker = ("Turbid discharge " if "stormwaterBefore" in task else "Inspection") + task_key[:12]
    device = runpy.run_path(str(HERE / "run-installed-android-upgrade.py"))["Android"]("adb", serial)
    require(device.shell("getprop", "ro.kernel.qemu").strip() == "1", "Disposable emulator required")
    require(PORT not in device.adb("reverse", "--list").decode().split(), "Fixture port already in use")
    offline = runpy.run_path(str(HERE / "run-ordinary-photo-android.py"))["set_airplane_mode"]
    proxy = ReceiptProxy(state, task_id)
    proxy.thread.start()
    reversed_port = False

    def reverse():
        nonlocal reversed_port
        device.adb("reverse", PORT, "tcp:" + str(proxy.server.server_port))
        reversed_port = True

    def disconnect():
        nonlocal reversed_port
        if reversed_port:
            device.adb("reverse", "--remove", PORT)
            reversed_port = False

    def inbox():
        device.tap("More", kind="FrameLayout")
        device.tap("Inbox")

    def refresh():
        control(device, identifier="AssignedRefresh", tap=True, scroll=True, toward_top=True)

    def inspector():
        control(device, identifier="AssignedInspect-" + task_key, tap=True, scroll=True)
        control(device, identifier="name", kind="EditText")

    media = "/data/user/0/" + PACKAGE + "/files/media"

    def files():
        result = device.shell("sh", "-c", '"find ' + media + ' -type f 2>/dev/null || true"')
        return {line for line in result.splitlines()
                if re.fullmatch(re.escape(media) + "/[A-Za-z0-9_.-]+", line)}

    def stage(name):
        print(f"Assigned {photo_source} inspection {name}", flush=True)

    try:
        reverse()
        camera = None
        if photo_source == "gallery":
            picture = "/sdcard/Pictures/assigned-inspection.png"
            device.adb("push", str(HERE / "maestro/inspection.png"), picture)
            device.shell("am", "broadcast", "-a", "android.intent.action.MEDIA_SCANNER_SCAN_FILE",
                         "-d", "file://" + picture)
        else:
            components = device.shell("cmd", "package", "resolve-activity", "--brief", "-a",
                                      "android.media.action.IMAGE_CAPTURE").splitlines()
            component = components[-1] if components else ""
            require(re.fullmatch(r"[\w.]+/[\w.$]+", component)
                    and not component.startswith(("android/", PACKAGE + "/")),
                    "No single external Android camera handles capture")
            camera = component.split("/")[0]
            for permission in ("CAMERA", "ACCESS_COARSE_LOCATION", "ACCESS_FINE_LOCATION"):
                device.shell("pm", "grant", PACKAGE, "android.permission." + permission)
        device.shell("am", "force-stop", PACKAGE)
        device.launch()
        stage("starting the selected asset and caching the published form")
        inbox()
        refresh()
        control(device, identifier="AssignedStart-" + task_key, tap=True, scroll=True)
        inspector()
        device.shell("input", "keyevent", "KEYCODE_BACK")
        control(device, identifier="AssignedInspect-" + task_key, scroll=True)
        offline(device, True)
        disconnect()
        stage("capturing the form and photo offline")
        inspector()
        control(device, identifier="name", kind="EditText", tap=True)
        device.shell("input", "text", marker.replace(" ", "%s"))
        control(device, identifier="name", kind="EditText", label=marker)
        device.shell("input", "keyevent", "KEYCODE_BACK")
        if "basinLabel" in task:
            control(device, identifier="catch_basin", tap=True, scroll=True)
            control(device, label=task["basinLabel"], tap=True)
        before = files()
        control(device, label="Add photo", tap=True, scroll=True)
        if camera:
            control(device, label="Take photo", tap=True)
            control(device, package=camera, identifier=r"(?i:shutter_button|photo_capture|take photo|take picture|shutter)", tap=True)
            control(device, package=camera, identifier=r"(?i:done_button|btn_done|review_done|done|use photo|confirm)", tap=True)
        else:
            control(device, label="Choose from gallery", tap=True)
            control(device, identifier="(?:icon_)?thumbnail", tap=True)
            control(device, label="Skip", tap=True)
        control(device, label="1 attached", scroll=True)
        [path] = files() - before
        captured = device.adb("exec-out", "cat", path)
        require(captured, "No captured photo bytes")
        if camera:
            require(captured.startswith(b"\xff\xd8") and captured.endswith(b"\xff\xd9"),
                    "The saved Field camera file is not a JPEG")
        stage("rating the observed condition and submitting the populated inspection")
        control(device, identifier="AssignedInspectionCondition", tap=True, scroll=True)
        control(device, label="4", tap=True)
        control(device, label="Submit", kind="Button", tap=True, scroll=True)
        pending = control(device, label=task_id + ": Pending", identifier="AssignedCommand-[a-f0-9]{32}", scroll=True)
        key = next(re.search(r"AssignedCommand-([a-f0-9]{32})", value).group(1)
                   for value in (pending.get("resource-id", ""), pending.get("content-desc", ""))
                   if re.search(r"AssignedCommand-([a-f0-9]{32})", value))
        command_id = "AssignedCommand-" + key
        stage("checking the persisted command and photo after an offline cold launch")
        device.shell("am", "force-stop", PACKAGE)
        device.launch()
        inbox()
        control(device, label=task_id + ": Pending", identifier=command_id, scroll=True)
        offline_photo = device.adb("exec-out", "cat", path)
        require(offline_photo == captured, "Offline cold launch changed photo bytes")
        stage("reconnecting and dropping the successful completion response")
        reverse()
        offline(device, False)
        # The refresh also initiates replay when Android's background signal is delayed.
        refresh()
        proxy.wait(proxy.accepted, "server acceptance")
        refresh()
        control(device, identifier="AssignedSyncError", scroll=True, toward_top=True)
        control(device, label=task_id + ": Pending", identifier=command_id, scroll=True)
        device.shell("am", "force-stop", PACKAGE)
        proxy.replay.set()
        stage("waiting for the cold replay of the identical completion")
        device.launch()
        replay_photo = device.adb("exec-out", "cat", path)
        require(replay_photo == captured, "Cold replay launch changed photo bytes")
        inbox()
        refresh()
        proxy.wait(proxy.duplicate, "duplicate receipt")
        control(device, label=task_id + ": Confirmed", identifier=command_id, scroll=True)
        command, _ = proxy.first
        require(UUID(command["commandId"]).hex == key, "Readback command differs from the installed outbox")
        receipt = public_readback(state, task, command, proxy.last, marker, captured)
        receipt.update(photoSource=photo_source, cameraPackage=camera,
                       capturedSha256=hashlib.sha256(captured).hexdigest(),
                       offlineColdLaunchSha256=hashlib.sha256(offline_photo).hexdigest(),
                       replayColdLaunchSha256=hashlib.sha256(replay_photo).hexdigest())
        report.write_text(json.dumps(receipt, indent=2) + "\n")
    except Exception:
        try:
            capture_inspection_screen(device, diagnostics_dir)
        except Exception as exc:
            print(f"Could not collect inspection screen: {exc}", flush=True)
        raise
    finally:
        try:
            offline(device, False)
        finally:
            try:
                disconnect()
            finally:
                proxy.server.shutdown()
                proxy.server.server_close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--state", required=True, type=Path)
    parser.add_argument("--serial", required=True)
    parser.add_argument("--task", required=True, type=Path)
    parser.add_argument("--photo-source", required=True, choices=("camera", "gallery"))
    parser.add_argument("--report", required=True, type=Path)
    parser.add_argument("--diagnostics-dir", required=True, type=Path)
    args = parser.parse_args()
    run(args.state, args.serial, args.task, args.photo_source, args.report, args.diagnostics_dir)
