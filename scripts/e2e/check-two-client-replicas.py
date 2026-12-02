#!/usr/bin/env python3
"""Edit one seeded site on two offline Field installations and adjudicate the withheld upload."""
import argparse
import hashlib
import json
import os
from functools import partial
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


class TwoWorkerGate:
    def __init__(self, args):
        self.args = args
        self.devices = [Android(os.environ.get("ADB", "adb"), serial) for serial in (args.client_a, args.client_b)]
        self.ports = (args.port,)
        self.names = [f"Worker{letter}{uuid.uuid4().hex[:8]}" for letter in ("A", "B")]
        self.owned = []
        self.report = {"passed": False, "service": SERVICE, "layer": LAYER, "objectId": SITE,
                       "apkSha256": hashlib.sha256(args.apk.read_bytes()).hexdigest()}

    def authenticate(self):
        paths = [self.args.worker_a_credentials, self.args.worker_b_credentials, self.args.operator_key]
        check(all(path.stat().st_mode & 0o077 == 0 for path in paths), "Use private credential files")
        self.credentials = [json.loads(p.read_text()) for p in paths[:2]]
        self.operator = self.args.operator_key.read_text().strip()
        self.fixture = Fixture(self.args.port, self.args.ca)
        self.sessions = [self.fixture.sign_in(worker) for worker in self.credentials]
        for key in ("actorId", "personalActorId"):
            ids = [profile[key] for _, profile in self.sessions]
            check(len(set(ids)) == 2, "Use different authenticated workers")
            self.report[key] = ids

    def verify_starting_state(self):
        boot_ids = []
        for device in self.devices:
            check(device.shell("getprop", "ro.kernel.qemu") == "1", "Use two disposable Android emulators")
            boot_ids.append(str(uuid.UUID(device.shell("cat", "/proc/sys/kernel/random/boot_id"))))
            check(not device.shell("pm", "list", "packages", PACKAGE), "A clean install is required")
            check(not device.adb("reverse", "--list").strip(), "Use emulators without existing reverse routes")
        check(len(set(boot_ids)) == 2, "Select independently booted Android devices")
        self.report["bootIds"] = boot_ids
        initial = read_site(self.fixture, self.sessions[0][0])
        check(initial == SEED_NAME, "The fixture did not start with the seeded value")
        self.report["initial"] = initial

    def sign_in(self, device, credentials):
        override = gate["ordinary"]["OVERRIDE"]
        subprocess.run([*device.command, "shell", f"run-as {PACKAGE} sh -c 'mkdir -p files && cat > {override}'"],
                       input=json.dumps({"server": {"baseUrl": self.fixture.url}}), text=True, check=True, timeout=30)
        auth_gate["launch_and_check"](device, "sign-in")
        device.tap("More", kind="FrameLayout")
        device.tap("Account")
        auth_gate["enter"](device, self.args.input_apk, credentials["username"], credentials["password"])
        device.tap("Sign in", kind="Button")
        device.screen(lambda root: any(n.get("package") == PACKAGE and n.get("text", "").startswith("Signed in as ")
                                       for n in root.iter("node")) or None, "authenticated worker")
        device.shell("am", "force-stop", PACKAGE)

    def adjudicate(self, replica, conflict):
        path = f"/api/v1/admin/services/{SERVICE}/replicas/{replica}/conflicts/{conflict}"
        headers = {"X-API-Key": self.operator, "Content-Type": "application/json"}
        detail = self.fixture.call(path, headers)["data"]
        check(detail["status"] == "pending" and detail["objectId"] == SITE and detail["layerId"] == LAYER
              and detail["conflictId"] == conflict and detail["replicaId"] == replica, "Operator read a different conflict")
        check(detail["clientState"]["attributes"]["site_name"] == self.names[1]
              and detail["serverState"]["attributes"]["site_name"] == self.names[0], "Conflict omitted the competing states")
        resolved = self.fixture.call(path + "/resolve", headers, json.dumps({"action": "acceptClient"}).encode())["data"]
        check(resolved["committedNewServerState"] is True and resolved["conflict"]["status"] == "resolved",
              "Resolution did not commit the held edit")
        stored = self.fixture.call(path, headers)["data"]
        check(stored["conflictId"] == conflict and stored["replicaId"] == replica
              and stored["status"] == "resolved" and stored["resolutionAction"] == "acceptClient",
              "Operator could not read back the saved resolution for the held conflict")
        return {"before": detail["status"], "after": stored["status"], "action": stored["resolutionAction"],
                "clientName": self.names[1], "serverName": self.names[0], "committed": True, "effect": resolved["effect"]}

    def install_workers(self):
        self.baselines = self.report["baselines"] = []
        for device, worker in zip(self.devices, self.credentials, strict=True):
            print(f"Installing client {len(self.owned) + 1}", flush=True)
            self.owned.append(device)
            device.install(self.args.apk)
            route(device, self.ports, online=True)
            digest = gate["ordinary"]["photo_gate"]["helpers"]["installed_digest"](device)
            check(digest == self.report["apkSha256"], "Installed APK digest differs")
            self.report.setdefault("installedApkSha256", []).append(digest)
            self.sign_in(device, worker)
            print(f"Client {len(self.owned)} signed in; opening replica", flush=True)
            self.baselines.append(open_record(device, "Ready", SEED_NAME))
        first, second = self.baselines
        check(first["replica"] != second["replica"] and first["generation"] == second["generation"],
              f"Expected distinct replicas at the same generation: {self.baselines}")
        self.report["replicaOwnership"] = verify_replica_ownership(self.fixture, self.sessions, self.baselines)
        print("Two independent replicas opened at the same generation", flush=True)

    def edit_offline(self):
        self.report["offlineRadios"] = [route(device, self.ports, online=False) for device in self.devices]
        for i, device in enumerate(self.devices):
            enter(device, "ReplicaSiteNameEntry", self.names[i])
            gate["tap_id"](device, "ReplicaSaveButton")
            value(device, "ReplicaStatus", "Saved")
            device.shell("am", "force-stop", PACKAGE)
            check(open_record(device, "Saved", self.names[i]) == self.baselines[i], "Offline edit lost its baseline after restart")
            gate["snapshot"](device, self.args.artifacts, f"worker-{i+1}-offline-restart")
        self.report["offlineRestartNames"] = self.names
        check(read_site(self.fixture, self.sessions[1][0]) == SEED_NAME, "Offline save changed the server")

    def upload_edits(self):
        states = ("Applied", "Held for operator review")
        uploads = zip(self.devices, states, reversed(self.sessions), strict=True)
        for index, (device, state, (reader_headers, _)) in enumerate(uploads, 1):
            route(device, self.ports, online=True)
            gate["tap_id"](device, "ReplicaUploadButton")
            value(device, "ReplicaStatus", state)
            gate["snapshot"](device, self.args.artifacts, f"worker-{index}-upload")
            name = read_site(self.fixture, reader_headers)
            check(name == self.names[0], f"Unexpected active server state after upload {index}")
            self.report[f"upload{index}"] = {"status": state, "independentRead": name}
            print(f"Worker {index}: {state}", flush=True)

    def resolve_held_edit(self):
        device = self.devices[1]
        held = value(device, "ReplicaConflictId")
        uuid.UUID(held)
        device.shell("am", "force-stop", PACKAGE)
        open_record(device, "Held for operator review", self.names[1])
        value(device, "ReplicaConflictId", held)
        self.report["conflictIdAfterRestart"] = held
        self.report["operator"] = self.adjudicate(self.baselines[1]["replica"], held)
        final = read_site(self.fixture, self.sessions[0][0])
        check(final == self.names[1], "Ordinary query did not return the adjudicated value")
        self.report["independentResolvedRead"] = final

    def record_errors(self, device, index):
        log = device.adb("logcat", "-d", "-v", "raw", "-s", "FieldReplica:W", "*:S").decode(errors="replace")
        self.report[f"worker{index}Errors"] = [
            line for line in log.splitlines()
            if re.fullmatch(r"operation-error [\w.`+<>= ]{1,1200}", line)
        ][-5:]

    def remove_routes(self, device):
        routes = device.adb("reverse", "--list").split()
        for port in self.ports:
            if f"tcp:{port}".encode() in routes:
                device.adb("reverse", "--remove", f"tcp:{port}")

    @staticmethod
    def uninstall(device):
        if device.shell("pm", "list", "packages", PACKAGE):
            device.adb("uninstall", PACKAGE)

    def finish_workers(self, *, failed):
        secondary = []
        for index, device in enumerate(self.owned, 1):
            steps = [
                ("remove routes", self.remove_routes),
                ("restore network", restore_network),
                ("uninstall", self.uninstall),
            ]
            if failed:
                steps.insert(0, ("record errors", partial(self.record_errors, index=index)))
            for phase, operation in steps:
                try:
                    operation(device)
                except Exception as error:
                    secondary.append({"worker": index, "phase": phase, "errorType": type(error).__name__})
        if secondary:
            self.report["secondaryErrors"] = secondary
            if not failed:
                raise RuntimeError("Worker cleanup failed. See secondaryErrors in the receipt.")

    def run(self):
        self.authenticate()
        self.verify_starting_state()
        try:
            self.install_workers()
            self.edit_offline()
            self.upload_edits()
            self.resolve_held_edit()
        except Exception:
            self.finish_workers(failed=True)
            raise
        self.finish_workers(failed=False)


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
    acceptance = TwoWorkerGate(args)
    report = acceptance.report
    args.artifacts.mkdir(parents=True, exist_ok=True)
    try:
        acceptance.run()
        report["passed"] = True
    except Exception as error:
        report["error"] = str(error)
        raise
    finally:
        (args.artifacts / "two-client-replica.json").write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    main()
