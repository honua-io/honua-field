#!/usr/bin/env python3
"""Edit one seeded site on two offline Field installations and adjudicate the withheld upload."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import ssl
import subprocess
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, urlopen
import uuid

gate = runpy.run_path(str(Path(__file__).with_name("check-download-scope.py")))
Android, PACKAGE, check = gate["Android"], gate["PACKAGE"], gate["check"]
SITE, LAYER = 6891001, 68910
SERVICE = "mobile_offline_demo"
SEED_NAME = "Pump Station Alpha"
SITE_QUERY = (f"/rest/services/{SERVICE}/FeatureServer/{LAYER}/query?where=objectid%3D{SITE}"
              "&outFields=objectid,site_name&returnGeometry=false&f=json")


auth_gate = runpy.run_path(str(Path(__file__).with_name("run-assigned-work-android.py")))


class Fixture:
    def __init__(self, port, ca):
        self.url = f"https://127.0.0.1:{port}"
        self.tls = ssl.create_default_context(cafile=str(ca))

    def call(self, route, headers, body=None):
        request = Request(self.url + route, data=body, headers=headers)
        try:
            with urlopen(request, context=self.tls, timeout=20) as response:
                return json.load(response)
        except HTTPError as error:
            raise RuntimeError(f"{request.get_method()} {route.partition('?')[0]} returned HTTP {error.code}") from error

    def sign_in(self, credentials):
        fields = urlencode({**credentials, "client": "requestip", "f": "json"}).encode()
        token = self.call(auth_gate["TOKEN_ROUTE"], {"Content-Type": "application/x-www-form-urlencoded"}, fields)
        check(bool(token.get("token")), "Worker token exchange failed")
        headers = {"Authorization": "Bearer " + token["token"]}
        profile = self.call(auth_gate["PROFILE_ROUTE"], headers)
        check(bool(profile.get("actorId") and profile.get("personalActorId")), "Worker profile was incomplete")
        return headers, profile


def read_site(fixture, headers):
    features = fixture.call(SITE_QUERY, headers)["features"]
    check(len(features) == 1 and features[0]["attributes"]["objectid"] == SITE, "Ordinary query did not return the seeded site")
    return features[0]["attributes"]["site_name"]


def require_private_site(fixture):
    try:
        body = fixture.call(SITE_QUERY, {})
    except RuntimeError as error:
        if isinstance(error.__cause__, HTTPError) and error.__cause__.code in (401, 403):
            return
        raise
    check(body.get("error", {}).get("code") in (401, 403, 499),
          "The fixture must require authentication for independent feature reads")


def verify_replica_access(fixture, headers):
    route = f"/rest/services/{SERVICE}/FeatureServer"
    headers = headers | {"Content-Type": "application/x-www-form-urlencoded"}
    metadata = fixture.call(f"{route}/{LAYER}?f=json", headers)
    check(str(metadata.get("objectIdField", "")).lower() == "objectid",
          "The layer does not publish the seeded object ID field")
    fields = {
        "f": "json", "replicaName": f"preflight-{uuid.uuid4().hex}", "syncModel": "perReplica",
        "layers": str(LAYER),
        "layerQueries": json.dumps({str(LAYER): {"queryOption": "useFilter", "where": f"objectid={SITE}"}}),
    }
    created = fixture.call(route + "/createReplica", headers, urlencode(fields).encode())
    replica = created.get("replicaID")
    check(bool(replica), f"Worker replica creation failed (server code {created.get('error', {}).get('code', 'unknown')})")
    try:
        [layer] = created["layers"]
        [feature] = layer["features"]
        check(layer["id"] == LAYER and feature["attributes"]["objectid"] == SITE,
              "Worker replica did not return the selected site")
    finally:
        cleanup = urlencode({"f": "json", "replicaID": replica}).encode()
        released = fixture.call(route + "/unRegisterReplica", headers, cleanup)
        check(released.get("success") is True, "Could not unregister worker preflight replica")


def verify_replica_ownership(fixture, sessions, baselines):
    route = f"/rest/services/{SERVICE}/FeatureServer/replicas?f=json"
    replicas = [uuid.UUID(baseline["replica"]) for baseline in baselines]
    ownership = []
    for (headers, profile), expected in zip(sessions, replicas, strict=True):
        registered = {uuid.UUID(row["replicaID"]) for row in fixture.call(route, headers)}
        check(registered.intersection(replicas) == {expected},
              "Worker's registered replicas do not match their installed client")
        ownership.append({"actorId": profile["actorId"], "replica": str(expected)})
    return ownership


def value(device, control, expected=None):
    last = {}

    def read(root):
        status = gate["visible_node"](root, "ReplicaStatus")
        if status is not None:
            last["status"] = status.get("text", "")
        node = gate["visible_node"](root, control)
        if node is None:
            return None
        text = node.get("text", "").strip()
        label = node.get("content-desc", "").strip()
        if label and text.startswith(label + ","):
            text = text[len(label) + 1:].strip()
        actual = text or label
        return actual if actual and (expected is None or actual == expected) else None
    try:
        return device.screen(read, f"{control} {expected or ''}".strip())
    except RuntimeError as error:
        raise RuntimeError(f"{error} Last replica status: {last.get('status', 'unavailable')}") from error


def enter(device, control, text):
    gate["tap_id"](device, control)
    device.shell("input", "keycombination", "113", "29")  # Ctrl+A in the focused Entry.
    device.shell("input", "text", text)
    if re.search(r"(mInputShown|isInputViewShown)=true", device.shell("dumpsys", "input_method")):
        device.shell("input", "keyevent", "KEYCODE_BACK")


def open_record(device, state, name):
    gate["launched_sync"](device)
    gate["tap_id"](device, "SyncReplicaEditorButton")
    enter(device, "ReplicaObjectIdEntry", str(SITE))
    gate["tap_id"](device, "ReplicaOpenButton")
    value(device, "ReplicaStatus", state)
    value(device, "ReplicaSiteNameEntry", name)
    baseline = re.fullmatch(r"Replica ([a-fA-F0-9-]+) · generation (\d+)", value(device, "ReplicaBaseline"))
    check(baseline is not None, "Missing replica identity or generation")
    uuid.UUID(baseline[1])
    return {"replica": baseline[1], "generation": int(baseline[2])}


def restore_network(device):
    device.shell("cmd", "connectivity", "airplane-mode", "disable")
    device.shell("svc", "wifi", "enable")
    device.shell("svc", "data", "enable")
    gate["airplane"](device, False)  # Wait for an active default network.


def route(device, ports, online):
    if online:
        restore_network(device)
        for port in ports:
            device.adb("reverse", f"tcp:{port}", f"tcp:{port}")
    else:
        for port in ports:
            device.adb("reverse", "--remove", f"tcp:{port}")
        check(not device.adb("reverse", "--list").strip(), "Unexpected remaining reverse route")
        device.shell("cmd", "connectivity", "airplane-mode", "enable")
        device.shell("svc", "wifi", "disable")
        device.shell("svc", "data", "disable")
        try:
            return gate["ui"]["wait_offline"](device)
        except RuntimeError as error:
            radios = gate["ui"]["radio_settings"](device)
            active = re.search(r"Active default network:\s*(none|\d+)", device.shell("dumpsys", "connectivity"), re.I)
            raise RuntimeError(f"{error}; settings={radios}, default={active[1] if active else 'unreported'}") from error


def sign_in_device(device, url, input_apk, credentials):
    override = gate["ordinary"]["OVERRIDE"]
    subprocess.run([*device.command, "shell", f"run-as {PACKAGE} sh -c 'mkdir -p files && cat > {override}'"],
                   input=json.dumps({"server": {"baseUrl": url}}), text=True, check=True, timeout=30)
    auth_gate["launch_and_check"](device, "sign-in")
    device.tap("More", kind="FrameLayout")
    device.tap("Account")
    auth_gate["enter"](device, input_apk, credentials["username"], credentials["password"])
    device.tap("Sign in", kind="Button")
    device.screen(lambda root: any(n.get("package") == PACKAGE and n.get("text", "").startswith("Signed in as ")
                                   for n in root.iter("node")) or None, "authenticated worker")
    device.shell("am", "force-stop", PACKAGE)


def adjudicate(fixture, operator, replica, conflict, names):
    path = f"/api/v1/admin/services/{SERVICE}/replicas/{replica}/conflicts/{conflict}"
    headers = {"X-API-Key": operator, "Content-Type": "application/json"}
    detail = fixture.call(path, headers)["data"]
    check(detail["status"] == "pending" and detail["objectId"] == SITE and detail["layerId"] == LAYER
          and detail["conflictId"] == conflict and detail["replicaId"] == replica, "Operator read a different conflict")
    check(detail["clientState"]["attributes"]["site_name"] == names[1]
          and detail["serverState"]["attributes"]["site_name"] == names[0], "Conflict omitted the competing states")
    resolved = fixture.call(path + "/resolve", headers, json.dumps({"action": "acceptClient"}).encode())["data"]
    check(resolved["committedNewServerState"] is True and resolved["conflict"]["status"] == "resolved",
          "Resolution did not commit the held edit")
    stored = fixture.call(path, headers)["data"]
    check(stored["conflictId"] == conflict and stored["replicaId"] == replica
          and stored["status"] == "resolved" and stored["resolutionAction"] == "acceptClient",
          "Operator could not read back the saved resolution for the held conflict")
    return {"before": detail["status"], "after": stored["status"], "action": stored["resolutionAction"],
            "clientName": names[1], "serverName": names[0], "committed": True, "effect": resolved["effect"]}


def run(args, report):
    devices = [Android(os.environ.get("ADB", "adb"), serial) for serial in (args.client_a, args.client_b)]
    paths = [args.worker_a_credentials, args.worker_b_credentials, args.operator_key]
    check(all(path.stat().st_mode & 0o077 == 0 for path in paths), "Use private credential files")
    credentials = [json.loads(p.read_text()) for p in paths[:2]]
    operator = args.operator_key.read_text().strip()
    fixture = Fixture(args.port, args.ca)
    sessions = [fixture.sign_in(c) for c in credentials]
    workers = [headers for headers, _ in sessions]
    for key in ("actorId", "personalActorId"):
        ids = [profile[key] for _, profile in sessions]
        check(len(set(ids)) == 2, "Use different authenticated workers")
        report[key] = ids
    boot_ids = []
    for device in devices:
        check(device.shell("getprop", "ro.kernel.qemu") == "1", "Use two disposable Android emulators")
        boot_ids.append(str(uuid.UUID(device.shell("cat", "/proc/sys/kernel/random/boot_id"))))
        check(not device.shell("pm", "list", "packages", PACKAGE), "A clean install is required")
        check(not device.adb("reverse", "--list").strip(), "Use emulators without existing reverse routes")
    check(len(set(boot_ids)) == 2, "Select independently booted Android devices")
    report["bootIds"] = boot_ids
    initial = read_site(fixture, workers[0])
    check(initial == SEED_NAME, "The fixture did not start with the seeded value")
    report["initial"] = initial
    names = [f"Worker{letter}{uuid.uuid4().hex[:8]}" for letter in ("A", "B")]
    ports = (args.port,)
    owned = []
    try:
        baselines = report["baselines"] = []
        for device, worker in zip(devices, credentials):
            print(f"Installing client {len(owned)+1}", flush=True)
            owned.append(device)
            device.install(args.apk)
            route(device, ports, True)
            digest = gate["ordinary"]["photo_gate"]["helpers"]["installed_digest"](device)
            check(digest == report["apkSha256"], "Installed APK digest differs")
            report.setdefault("installedApkSha256", []).append(digest)
            sign_in_device(device, fixture.url, args.input_apk, worker)
            print(f"Client {len(owned)} signed in; opening replica", flush=True)
            baselines.append(open_record(device, "Ready", initial))
        check(baselines[0]["replica"] != baselines[1]["replica"] and baselines[0]["generation"] == baselines[1]["generation"],
              f"Expected distinct replicas at the same generation: {baselines}")
        report["replicaOwnership"] = verify_replica_ownership(fixture, sessions, baselines)
        print("Two independent replicas opened at the same generation", flush=True)
        report["offlineRadios"] = [route(device, ports, False) for device in devices]
        for i, device in enumerate(devices):
            enter(device, "ReplicaSiteNameEntry", names[i])
            gate["tap_id"](device, "ReplicaSaveButton")
            value(device, "ReplicaStatus", "Saved")
            device.shell("am", "force-stop", PACKAGE)
            check(open_record(device, "Saved", names[i]) == baselines[i], "Offline edit lost its baseline after restart")
            gate["snapshot"](device, args.artifacts, f"worker-{i+1}-offline-restart")
        report["offlineRestartNames"] = names
        check(read_site(fixture, workers[1]) == initial, "Offline save changed the server")
        for i, state in enumerate(("Applied", "Held for operator review")):
            device = devices[i]
            route(device, ports, True)
            gate["tap_id"](device, "ReplicaUploadButton")
            value(device, "ReplicaStatus", state)
            gate["snapshot"](device, args.artifacts, f"worker-{i+1}-upload")
            name = read_site(fixture, workers[1-i])
            check(name == names[0], f"Unexpected active server state after upload {i+1}")
            report[f"upload{i+1}"] = {"status": state, "independentRead": name}
            print(f"Worker {i+1}: {state}", flush=True)
        held = value(devices[1], "ReplicaConflictId")
        uuid.UUID(held)
        devices[1].shell("am", "force-stop", PACKAGE)
        open_record(devices[1], "Held for operator review", names[1])
        value(devices[1], "ReplicaConflictId", held)
        report["conflictIdAfterRestart"] = held
        report["operator"] = adjudicate(fixture, operator, baselines[1]["replica"], held, names)
        final = read_site(fixture, workers[0])
        check(final == names[1], "Ordinary query did not return the adjudicated value")
        report["independentResolvedRead"] = final
    except Exception:
        for index, device in enumerate(owned, 1):
            log = device.adb("logcat", "-d", "-v", "raw", "-s", "FieldReplica:W", "*:S").decode(errors="replace")
            report[f"worker{index}Errors"] = [
                line for line in log.splitlines()
                if re.fullmatch(r"operation-error [\w.`+<>= ]{1,1200}", line)
            ][-5:]
        raise
    finally:
        for device in owned:
            for port in ports:
                if f"tcp:{port}".encode() in device.adb("reverse", "--list").split():
                    device.adb("reverse", "--remove", f"tcp:{port}")
            restore_network(device)
            if device.shell("pm", "list", "packages", PACKAGE):
                device.adb("uninstall", PACKAGE)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("client_a")
    parser.add_argument("client_b")
    parser.add_argument("--artifacts", type=Path, required=True)
    for name in ("worker-a-credentials", "worker-b-credentials", "operator-key", "input-apk", "ca"):
        parser.add_argument(f"--{name}", type=Path, required=True)
    parser.add_argument("--port", type=int, required=True)
    args = parser.parse_args()
    report = {"passed": False, "service": SERVICE, "layer": LAYER, "objectId": SITE,
              "apkSha256": hashlib.sha256(args.apk.read_bytes()).hexdigest()}
    args.artifacts.mkdir(parents=True, exist_ok=True)
    try:
        run(args, report)
        report["passed"] = True
    except Exception as error:
        report["error"] = str(error)
        raise
    finally:
        (args.artifacts / "two-client-replica.json").write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    main()
