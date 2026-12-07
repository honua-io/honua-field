"""Seed one scoped assignment and write no credentials to stdout."""

import argparse
import base64
import hashlib
import hmac
import json
import os
from pathlib import Path
from runpy import run_path
import ssl
import time
from urllib.parse import urlencode
from urllib.request import Request, urlopen
from uuid import uuid4


def segment(value):
    return base64.urlsafe_b64encode(value).rstrip(b"=")


def county_signs(post):
    layer = json.loads((Path(__file__).resolve().parents[1] / "county/assets.json").read_text())
    signs = next(record for record in layer if record["id"] == 69101)
    query = urlencode({"f": "json", "where": "1=1", "returnGeometry": "true", "outSR": "4326", "outFields": "*"})
    features = post("/rest/services/field_county/FeatureServer/69101/query?" + query, None, {})["features"]
    return read_county_signs(signs, features)


def read_county_signs(layer, features):
    verifier = run_path(str(Path(__file__).resolve().parents[1] / "county/verify.py"))
    verifier["check_features"](layer, features)
    return {asset["asset_code"]: {"assetId": str(asset["objectid"]), "name": asset["name"],
                                  "condition": asset["condition"], "coordinates": asset["geometry"]["coordinates"]}
            for asset in layer["assets"]}


def worker_credentials(directory, username, *, roles=("editor",)):
    now = int(time.time())
    header = segment(b'{"alg":"HS256","typ":"JWT"}')
    claims = segment(json.dumps({
        "iss": "https://fixture.invalid", "aud": "honua-fixture", "sub": username,
        "roles": roles, "amr": ["mfa"], "nbf": now - 10, "exp": now + 1800,
    }).encode())
    signature = segment(hmac.digest((directory / "signing").read_bytes().strip(),
                                    header + b"." + claims, hashlib.sha256))
    jwt = b".".join((header, claims, signature)).decode()
    return {"username": username, "password": jwt}


def main(directory, inspection, county_service, county_sign, worker_b,
         county_road=False, county_parcel=False, county_stormwater=False):
    base = "https://127.0.0.1:5191"
    service_name = "field_county_inspections" if county_service else "field_inspections"
    service = "svc-field-county-inspections-feature" if county_service else "svc-field-inspections-feature"
    credentials = worker_credentials(directory, "pilot-crew-b" if worker_b else "pilot-crew-a")
    username, jwt = credentials["username"], credentials["password"]
    credential_file = "worker-b.json" if worker_b else "worker.json"
    (directory / credential_file).write_text(json.dumps(credentials))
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
        fixture = {}
        fields = {"assetId": "objectid"}
        title = "Assigned inspection host fixture"
        layer_id = 69101 if county_service else 68950
        revision = os.environ.get("GITHUB_SHA", "local")
        if county_road:
            layer_id = 69106
            road = run_path(str(Path(__file__).resolve().parents[1] / "county/road_inspection.py"))
            roads = road["read_roads"](lambda route: post(route, None, {}))
            road["check_seed"](roads)
            asset_id = str(road["TARGET_ID"])
            code = roads[asset_id]["attributes"]["asset_code"]
            title = "Inspect " + code
            fields.update(condition="condition", lastInspected="last_inspected")
            fixture = {"fixtureRevision": revision, "layerId": layer_id,
                       "roadCode": code, "roadsBefore": roads}
        elif county_stormwater:
            layer_id = 69105
            storm = run_path(str(Path(__file__).resolve().parents[1] / "county/stormwater.py"))
            assets = storm["read_assets"](lambda route: post(route, None, {}))
            outfall, basin = storm["selected_pair"](assets)
            asset_id = str(outfall["objectid"])
            title = "Screen " + outfall["asset_code"]
            fixture = {"fixtureRevision": revision, "layerId": layer_id,
                       "basinLabel": basin["name"], "stormwaterBefore": assets}
        elif county_parcel:
            layer_id = 69107
            parcel = run_path(str(Path(__file__).resolve().parents[1] / "county/parcel_reinspection.py"))
            parcels = parcel["read_parcels"](lambda route: post(route, None, {}))
            asset_id = parcel["PARCEL_ID"]
            title = "Re-inspect " + parcels[asset_id]["attributes"]["asset_code"]
            fixture = {"fixtureRevision": revision, "layerId": layer_id, "parcelsBefore": parcels}
        elif county_sign:
            title = "Inspect COUNTY-SIGN-001"
            signs = county_signs(post)
            asset_id = signs["COUNTY-SIGN-001"]["assetId"]
            fixture = {"fixtureRevision": "98411a25f8a6726bdb5400922d8d5878559c6f4d", "layerId": layer_id, "signCode": "COUNTY-SIGN-001", "signs": signs}
        else:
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
                "commandId": str(uuid4()), "serviceId": service, "layerId": layer_id,
                "name": "Assigned work host fixture", "fields": fields,
                "conditionLabels": ["Excellent", "Good", "Fair", "Poor", "Failed"],
                "inspectionFormId": "field_runtime_inspection", "serviceFormId": "field_runtime_inspection",
                "state": "active",
            }).encode(), admin)["profile"]
            profile_id = profile["profileId"]
        if county_road:
            described = post(f"/api/v1/assets/profiles/{profile_id}", None, admin)
            if not described["completionCapabilities"]["mappedAssetWriteback"]:
                raise ValueError("County road profile requires mapped asset writeback")
        assignment = {"type": "inspection", "serviceId": service, "profileId": profile_id,
                      "assetId": asset_id, "assignee": actor}
        if county_parcel:
            worker = {"Authorization": "Bearer " + token, "Content-Type": "application/json"}
            fixture.update(parcel["seed_prior"](post, admin, worker, assignment))
            assignment["dueAt"] = fixture["scheduledDueAt"]
        task = post("/api/v1/tasks", json.dumps(dict(assignment, commandId=str(uuid4()), taskId=task_id,
                                                     title=title)).encode(), admin)["task"]
        if task["taskId"] != task_id or task["assignee"] != actor or task["serviceId"] != service:
            raise ValueError("Assigned inspection did not match")
        print(json.dumps({"taskId": task_id, "serviceId": service, "assignee": actor,
                          "profileId": profile_id, "assetId": asset_id, **fixture}))
        return

    task = post("/api/v1/tasks", json.dumps({
        "commandId": str(uuid4()), "taskId": task_id, "type": "request", "serviceId": service_name,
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
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("directory", type=Path)
    group = args.add_mutually_exclusive_group()
    group.add_argument("--county-service", action="store_true")
    group.add_argument("--inspection", action="store_true")
    group.add_argument("--county-sign", action="store_true")
    group.add_argument("--county-road", action="store_true")
    group.add_argument("--county-parcel", action="store_true")
    group.add_argument("--county-stormwater", action="store_true")
    group.add_argument("--worker-b", action="store_true")
    options = args.parse_args()
    try:
        county = options.county_sign or options.county_road or options.county_parcel or options.county_stormwater
        main(options.directory, options.inspection or county,
             options.county_service or county, options.county_sign, options.worker_b,
             options.county_road, options.county_parcel, options.county_stormwater)
    except (OSError, ValueError, KeyError) as error:
        raise SystemExit(f"Assignment fixture setup failed ({type(error).__name__})") from None
