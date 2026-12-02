"""Seed one scoped assignment and write no credentials to stdout."""

import argparse
import base64
import hashlib
import hmac
import json
from pathlib import Path
import ssl
import time
from urllib.parse import urlencode
from urllib.request import Request, urlopen
from uuid import uuid4


def segment(value):
    return base64.urlsafe_b64encode(value).rstrip(b"=")


def main(directory, inspection, worker_b):
    base = "https://127.0.0.1:5191"
    username = "pilot-crew-b" if worker_b else "pilot-crew-a"
    service = "svc-field-inspections-feature"
    now = int(time.time())
    header = segment(b'{"alg":"HS256","typ":"JWT"}')
    claims = segment(json.dumps({
        "iss": "https://fixture.invalid", "aud": "honua-fixture", "sub": username,
        "roles": ["editor"], "amr": ["mfa"], "nbf": now - 10, "exp": now + 1800,
    }).encode())
    signature = segment(hmac.digest((directory / "signing").read_bytes().strip(),
                                    header + b"." + claims, hashlib.sha256))
    jwt = b".".join((header, claims, signature)).decode()
    credential_file = "worker-b.json" if worker_b else "worker.json"
    (directory / credential_file).write_text(json.dumps({"username": username, "password": jwt}))
    context = ssl.create_default_context(cafile=str(directory / "tls.crt"))

    def post(route, data, headers):
        with urlopen(Request(base + route, data, headers), context=context, timeout=20) as response:
            return json.load(response)

    token = post("/sharing/rest/generateToken", urlencode({
        "username": username, "password": jwt, "client": "requestip", "f": "json",
    }).encode(), {"Content-Type": "application/x-www-form-urlencoded"})["token"]
    task_id = str(uuid4())
    if inspection or worker_b:
        with urlopen(Request(base + "/api/v1/auth/session",
                             headers={"Authorization": "Bearer " + token}),
                     context=context, timeout=20) as response:
            actor = json.load(response)["actorId"]
        if worker_b:
            original = json.loads((directory / "task.json").read_text())
            if original["assignee"] == actor:
                # This server can project two named accounts onto one legacy task actor.
                print(json.dumps(original))
                return
    if inspection:
        admin = {"X-API-Key": (directory / "admin").read_text().strip()}
        edits = post("/rest/services/field_inspections/FeatureServer/68950/addFeatures", urlencode({
            "f": "json",
            "features": json.dumps([{
                "attributes": {"name": "Assigned work host fixture", "total": 1},
                "geometry": {"x": -156.47, "y": 20.89, "spatialReference": {"wkid": 4326}},
            }]),
        }).encode(), admin | {"Content-Type": "application/x-www-form-urlencoded"})
        [asset] = edits["addResults"]
        if not asset["success"]:
            raise ValueError("Could not create inspection asset")
        asset_id = str(asset["objectId"])
        admin["Content-Type"] = "application/json"
        native_task = directory / "native-task.json"
        if native_task.exists() and native_task.stat().st_size:
            profile_id = json.loads(native_task.read_text())["profileId"]
        else:
            profile = post("/api/v1/assets/profiles", json.dumps({
                "commandId": str(uuid4()), "serviceId": service, "layerId": 68950,
                "name": "Assigned work host fixture", "fields": {"assetId": "objectid"},
                "conditionLabels": ["Excellent", "Good", "Fair", "Poor", "Failed"],
                "inspectionFormId": "field_runtime_inspection", "serviceFormId": "field_runtime_inspection",
                "state": "active",
            }).encode(), admin)["profile"]
            profile_id = profile["profileId"]
        task = post("/api/v1/tasks", json.dumps({
            "commandId": str(uuid4()), "taskId": task_id, "type": "inspection", "serviceId": service,
            "profileId": profile_id, "assetId": asset_id, "assignee": actor,
            "title": "Assigned inspection host fixture",
        }).encode(), admin)["task"]
        if task["taskId"] != task_id or task["assignee"] != actor or task["serviceId"] != service:
            raise ValueError("Assigned inspection did not match")
        print(json.dumps({"taskId": task_id, "serviceId": service, "assignee": actor,
                          "profileId": profile_id, "assetId": asset_id}))
        return

    task = post("/api/v1/tasks", json.dumps({
        "commandId": str(uuid4()), "taskId": task_id, "type": "request", "serviceId": "field_inspections",
        "formId": "field_runtime_inspection",
        "title": "Installed Android assignment fixture",
        "location": {"type": "Point", "coordinates": [-156.47, 20.89]},
    }).encode(), {"Authorization": "Bearer " + token, "Content-Type": "application/json"})["task"]
    if task["serviceId"] != service:
        raise ValueError("Unexpected canonical task service")
    actor = task["createdBy"]
    assigned = post(f"/api/v1/tasks/{task_id}/transitions", json.dumps({
        "commandId": str(uuid4()), "expectedVersion": task["version"], "action": "assign", "assignee": actor,
    }).encode(), {"X-API-Key": (directory / "admin").read_text().strip(),
                  "Content-Type": "application/json"})["task"]
    if assigned["taskId"] != task_id or assigned["assignee"] != actor:
        raise ValueError("Assigned task did not match")
    print(json.dumps({"taskId": task_id, "serviceId": service, "assignee": actor}))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--inspection", action="store_true")
    mode.add_argument("--worker-b", action="store_true")
    args = parser.parse_args()
    try:
        main(args.directory, args.inspection, args.worker_b)
    except (OSError, ValueError, KeyError) as error:
        raise SystemExit(f"Assignment fixture setup failed ({type(error).__name__})") from None
