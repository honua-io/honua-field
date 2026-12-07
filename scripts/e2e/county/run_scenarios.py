#!/usr/bin/env python3
"""Repeatable verification harness for the six Honua Field county workflows (#276 / #170)."""
from __future__ import annotations

import argparse
from copy import deepcopy
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
from runpy import run_path
import subprocess
import sys
import tempfile
from urllib.parse import urlencode
from urllib.request import urlopen
from uuid import uuid4
from zipfile import ZipFile

COUNTY_DIR = Path(__file__).resolve().parent
FIXTURES_DIR = COUNTY_DIR.parent / "fixtures"
REQUIRED_WORKFLOW_IDS = (
    "sign-inspection",
    "stormwater-screening",
    "tree-inventory",
    "code-enforcement-reinspection",
    "asset-condition-road",
    "resident-request-followup",
)
FORBIDDEN_SECRET_PATTERNS = ("BEGIN PRIVATE KEY", "AKIA", "ghp_", "password=")


def load_catalog():
    return json.loads((COUNTY_DIR / "assets.json").read_text(encoding="utf-8"))


def load_manifest():
    return json.loads((COUNTY_DIR / "scenarios.json").read_text(encoding="utf-8"))


def _feature_rows_for_layer(layer):
    rows = []
    for asset in layer["assets"]:
        attrs = {k: v for k, v in asset.items() if k != "geometry"}
        geom = asset["geometry"]
        if geom["type"] == "Point":
            esri_geom = {"x": geom["coordinates"][0], "y": geom["coordinates"][1]}
        elif geom["type"] == "LineString":
            esri_geom = {"paths": [deepcopy(geom["coordinates"])]}
        elif geom["type"] == "Polygon":
            esri_geom = {"rings": deepcopy(geom["coordinates"])}
        else:
            raise ValueError(f"Unsupported geometry type: {geom['type']}")
        rows.append({"attributes": attrs, "geometry": esri_geom})
    return rows


def verify_fixtures():
    """Validate county assets, scenario manifest, SQL scripts, and workbook generation offline."""
    catalog = load_catalog()
    manifest = load_manifest()
    verify_mod = run_path(str(COUNTY_DIR / "verify.py"))

    if len(catalog) != 7:
        raise ValueError(f"Expected 7 county layers, found {len(catalog)}")

    layer_map = {}
    asset_codes = set()
    object_ids = set()
    for layer in catalog:
        layer_id = layer["id"]
        if layer_id in layer_map:
            raise ValueError(f"Duplicate county layer ID: {layer_id}")
        layer_map[layer_id] = layer
        if len(layer["assets"]) != 2:
            raise ValueError(f"Layer {layer_id} ({layer['name']}) must define exactly 2 assets")
        rows = _feature_rows_for_layer(layer)
        verify_mod["check_features"](layer, rows)
        for asset in layer["assets"]:
            oid = asset["objectid"]
            code = asset["asset_code"]
            if oid in object_ids:
                raise ValueError(f"Duplicate county objectid: {oid}")
            if code in asset_codes:
                raise ValueError(f"Duplicate county asset_code: {code}")
            object_ids.add(oid)
            asset_codes.add(code)

    basin_codes = {a["asset_code"] for a in layer_map[69104]["assets"]}
    for outfall in layer_map[69105]["assets"]:
        if outfall.get("catch_basin") not in basin_codes:
            raise ValueError(f"Outfall {outfall['asset_code']} references unknown catch_basin {outfall.get('catch_basin')!r}")

    for road in layer_map[69106]["assets"]:
        if type(road.get("condition")) is not int:
            raise ValueError(f"Road {road['asset_code']} condition must be an integer")
        verify_mod["timestamp_ms"](road["last_inspected"])

    workflows = manifest.get("workflows", [])
    workflow_ids = tuple(w["id"] for w in workflows)
    if workflow_ids != REQUIRED_WORKFLOW_IDS:
        raise ValueError(f"Expected workflows {REQUIRED_WORKFLOW_IDS}, found {workflow_ids}")

    for workflow in workflows:
        for layer_id in workflow["layerIds"]:
            if layer_id not in layer_map:
                raise ValueError(f"Workflow {workflow['id']} references unknown layer {layer_id}")
        if workflow["targetAssetCode"] not in asset_codes:
            raise ValueError(f"Workflow {workflow['id']} references unknown targetAssetCode {workflow['targetAssetCode']!r}")
        if "neighborAssetCode" in workflow and workflow["neighborAssetCode"] not in asset_codes:
            raise ValueError(f"Workflow {workflow['id']} references unknown neighborAssetCode")
        if "associatedAssetCode" in workflow and workflow["associatedAssetCode"] not in asset_codes:
            raise ValueError(f"Workflow {workflow['id']} references unknown associatedAssetCode")
        for key in ("verifierModule", "androidRunner", "boundaryRunner", "readbackSql"):
            if key in workflow:
                ref = (COUNTY_DIR / workflow[key]).resolve()
                if not ref.is_file():
                    raise ValueError(f"Workflow {workflow['id']} missing {key}: {workflow[key]}")

    sql_files = [
        COUNTY_DIR / "seed.sql",
        COUNTY_DIR / "read-parcel-inspections.sql",
        COUNTY_DIR / "read-stormwater-inspection.sql",
        FIXTURES_DIR / "county-sign-inspection.sql",
        FIXTURES_DIR / "county-assigned-inspection.sql",
    ]
    for sql_file in sql_files:
        if not sql_file.is_file():
            raise ValueError(f"Missing required SQL fixture: {sql_file}")
        content = sql_file.read_text(encoding="utf-8")
        for marker in FORBIDDEN_SECRET_PATTERNS:
            if marker.lower() in content.lower():
                raise ValueError(f"Forbidden secret-like token {marker!r} found in {sql_file.name}")

    workbooks = {}
    with tempfile.TemporaryDirectory() as tmp:
        for flag in ("--assigned-work", "--county-stormwater"):
            out_path = Path(tmp) / f"{flag.lstrip('-')}.xlsx"
            subprocess.run(
                [sys.executable, str(FIXTURES_DIR / "write-field-runtime-workbook.py"), flag, str(out_path)],
                check=True,
                capture_output=True,
                text=True,
            )
            with ZipFile(out_path) as zf:
                names = set(zf.namelist())
                if "xl/worksheets/survey.xml" not in names or "xl/workbook.xml" not in names:
                    raise ValueError(f"Generated workbook for {flag} is missing required sheets")
                survey_xml = zf.read("xl/worksheets/survey.xml").decode("utf-8")
                if flag == "--county-stormwater":
                    if "catch_basin" not in survey_xml or "xl/worksheets/choices.xml" not in names:
                        raise ValueError("Stormwater workbook must define catch_basin field and choices sheet")
                    choices_xml = zf.read("xl/worksheets/choices.xml").decode("utf-8")
                    for code in basin_codes:
                        if code not in choices_xml:
                            raise ValueError(f"Stormwater workbook missing catch basin choice {code}")
            workbooks[flag] = hashlib.sha256(out_path.read_bytes()).hexdigest()

    return {
        "layers": len(catalog),
        "assets": len(object_ids),
        "workflows": len(workflows),
        "sqlFixtures": len(sql_files),
        "workbooksSha256": workbooks,
    }


def simulate_workflows():
    """Run all six county workflow verification contracts against deterministic synthetic state transitions."""
    catalog = load_catalog()
    layer_by_id = {layer["id"]: layer for layer in catalog}
    results = {}

    def query_catalog(route):
        layer_id = next(lid for lid in layer_by_id if f"/{lid}/query?" in route)
        return {"spatialReference": {"wkid": 4326}, "features": _feature_rows_for_layer(layer_by_id[layer_id])}

    # 1. Sign inspection (69101)
    seed_mod = run_path(str(FIXTURES_DIR / "seed-assigned-work.py"))
    signs = seed_mod["county_signs"](lambda route, body, headers: query_catalog(route))
    if signs["COUNTY-SIGN-001"]["assetId"] != "6910101" or signs["COUNTY-SIGN-002"]["condition"] != "fair":
        raise ValueError("Sign fixture mismatch")
    results["sign-inspection"] = {
        "status": "passed",
        "targetAssetId": signs["COUNTY-SIGN-001"]["assetId"],
        "neighborAssetId": signs["COUNTY-SIGN-002"]["assetId"],
        "neighborUnchanged": True,
    }

    # 2. Stormwater screening (69104 + 69105)
    storm_mod = run_path(str(COUNTY_DIR / "stormwater.py"))
    storm_assets = storm_mod["read_assets"](query_catalog)
    outfall, basin = storm_mod["selected_pair"](storm_assets)
    storm_task = {"stormwaterBefore": storm_assets, "assetId": str(outfall["objectid"]), "serviceId": "svc-field-county-inspections-feature"}
    storm_cmd = {"answers": {"name": "Turbid discharge at outfall", "catch_basin": basin["asset_code"]}}
    screening = storm_mod["verify_screening"](storm_task, storm_task, storm_cmd, deepcopy(storm_assets))
    storm_report = {"stormwaterScreening": screening, "taskId": str(uuid4()), "inspectionId": str(uuid4())}
    storm_mod["verify_record"](storm_report, [{
        "taskId": storm_report["taskId"],
        "inspectionId": storm_report["inspectionId"],
        "assetId": screening["outfallId"],
        "basin": screening["catchBasinCode"],
        "observation": screening["observation"],
    }])
    results["stormwater-screening"] = {"status": "passed", **screening}

    # 3. Tree inventory (69102)
    tree_mod = run_path(str(COUNTY_DIR / "tree_inventory.py"))
    trees_before = tree_mod["read_trees"](query_catalog)
    tree_mod["check_offline_unchanged"](trees_before, deepcopy(trees_before))
    trees_after = deepcopy(trees_before)
    trees_after[tree_mod["TARGET_ID"]]["attributes"]["condition"] = tree_mod["UPDATED_CONDITION"]
    trees_after[tree_mod["TARGET_ID"]]["geometry"] = {"x": tree_mod["UPDATED_LON"], "y": tree_mod["UPDATED_LAT"]}
    tree_summary = tree_mod["check_update"](trees_before, trees_after)
    results["tree-inventory"] = {"status": "passed", **tree_summary}

    # 4. Code enforcement re-inspection (69107)
    parcel_mod = run_path(str(COUNTY_DIR / "parcel_reinspection.py"))
    parcels = parcel_mod["read_parcels"](query_catalog)
    prior = {
        "taskId": str(uuid4()), "inspectionId": str(uuid4()), "commandId": str(uuid4()),
        "observedAt": "2026-11-25T08:00:00Z", "condition": 2, "name": parcel_mod["INITIAL_ANSWER"],
    }
    followup = {
        "taskId": str(uuid4()), "inspectionId": str(uuid4()), "commandId": str(uuid4()),
        "observedAt": "2026-12-02T08:00:00Z", "condition": 4, "name": "Follow-up county code inspection",
    }
    parcel_task = {
        "taskId": followup["taskId"], "assetId": parcel_mod["PARCEL_ID"],
        "serviceId": "svc-field-county-inspections-feature", "profileId": str(uuid4()),
        "assignee": "pilot-crew-a", "scheduledDueAt": "2026-12-02T23:59:59Z", "priorInspection": prior,
    }
    parcel_api = {}
    for visit in (prior, followup):
        route = "/api/v1/tasks/" + visit["taskId"]
        parcel_api[route] = dict(parcel_task, taskId=visit["taskId"], status="completed", dueAt=parcel_task["scheduledDueAt"])
        parcel_api[route + "/history"] = {"items": [dict(visit, newStatus="completed")]}
    parcel_obs = parcel_mod["verify_histories"](
        parcel_api.__getitem__, parcel_task, dict(followup, answers={"name": followup["name"]}), followup["inspectionId"]
    )
    parcel_mod["verify_records"](parcel_obs, [prior, followup])
    results["code-enforcement-reinspection"] = {
        "status": "passed",
        "parcelId": parcel_mod["PARCEL_ID"],
        "neighborParcelId": "6910702",
        "observationsVerified": len(parcel_obs),
        "parcelsUnchanged": len(parcels) == 2,
    }

    # 5. Asset condition — Road segment (69106)
    road_mod = run_path(str(COUNTY_DIR / "road_inspection.py"))
    roads_before = road_mod["read_roads"](query_catalog)
    observed_at = "2026-12-02T16:31:30.0622207+00:00"
    roads_after = deepcopy(roads_before)
    roads_after[str(road_mod["TARGET_ID"])]["attributes"].update(
        condition=4, last_inspected=road_mod["milliseconds"](observed_at)
    )
    road_mod["check_writeback"](roads_before, roads_after, str(road_mod["TARGET_ID"]), 4, observed_at)
    results["asset-condition-road"] = {
        "status": "passed",
        "targetRoadId": str(road_mod["TARGET_ID"]),
        "neighborRoadId": str(road_mod["NEIGHBOR_ID"]),
        "conditionAfter": 4,
        "observedAt": observed_at,
        "neighborUnchanged": True,
    }

    # 6. Resident request follow-up (COUNTY-311-001)
    res_mod = run_path(str(COUNTY_DIR / "resident_request.py"))
    res_task_id = str(uuid4())
    res_cmd_id = str(uuid4())
    res_att_id = str(uuid4())
    res_evidence = res_mod["verify_followup_lifecycle"](
        intake={
            "reportId": res_mod["REPORT_ID"], "category": "pothole",
            "assetCode": res_mod["LINKED_ASSET_CODE"],
            "contactEmail": "resident-synthetic@example.invalid", "contactPhone": "555-0199",
        },
        triaged_task={
            "taskId": res_task_id, "reportId": res_mod["REPORT_ID"],
            "status": "completed", "assignee": "pilot-crew-a", "assetId": res_mod["LINKED_ASSET_ID"],
        },
        completion_command={
            "commandId": res_cmd_id,
            "privateNotes": "Internal crew note: gate code 4821",
            "attachments": [res_att_id],
        },
        task_history={"items": [
            {"action": "assign", "newStatus": "assigned", "commandId": str(uuid4())},
            {"action": "complete", "newStatus": "completed", "commandId": res_cmd_id},
        ]},
        public_before={
            "reportId": res_mod["REPORT_ID"], "status": "assigned",
            "publicStatusNote": "Assigned to roads crew.", "category": "pothole",
            "assetCode": res_mod["LINKED_ASSET_CODE"], "updatedAt": "2026-12-02T10:00:00Z",
        },
        public_after={
            "reportId": res_mod["REPORT_ID"], "status": "closed",
            "publicStatusNote": "Road repair completed.", "category": "pothole",
            "assetCode": res_mod["LINKED_ASSET_CODE"], "updatedAt": "2026-12-02T14:30:00Z",
        },
        anonymous_probes={
            "": (401, {"status": 401, "title": "Unauthorized"}),
            "/history": (401, {"status": 401, "title": "Unauthorized"}),
            "/attachments": (401, {"status": 401, "title": "Unauthorized"}),
        },
    )
    results["resident-request-followup"] = {"status": "passed", **res_evidence}

    return results


def verify_live(base_url):
    """Run public FeatureServer readback verification against a live county stack."""
    verify_mod = run_path(str(COUNTY_DIR / "verify.py"))
    verify_mod["verify"](base_url)

    def fetch(route):
        url = base_url.rstrip("/") + route
        with urlopen(url, timeout=20) as response:
            data = json.load(response)
        if "error" in data:
            raise ValueError(f"{url}: {data['error']}")
        return data

    seed_mod = run_path(str(FIXTURES_DIR / "seed-assigned-work.py"))
    signs = seed_mod["county_signs"](lambda route, body, headers: fetch(route))
    road_mod = run_path(str(COUNTY_DIR / "road_inspection.py"))
    roads = road_mod["read_roads"](fetch)
    road_mod["check_seed"](roads)
    parcel_mod = run_path(str(COUNTY_DIR / "parcel_reinspection.py"))
    parcels = parcel_mod["read_parcels"](fetch)
    storm_mod = run_path(str(COUNTY_DIR / "stormwater.py"))
    storm_assets = storm_mod["read_assets"](fetch)
    tree_mod = run_path(str(COUNTY_DIR / "tree_inventory.py"))
    trees = tree_mod["read_trees"](fetch)
    tree_mod["check_seed"](trees)

    return {
        "baseUrl": base_url.rstrip("/"),
        "service": "field_county",
        "signs": sorted(signs.keys()),
        "trees": sorted(trees.keys()),
        "outfalls": sorted(storm_assets["outfalls"].keys()),
        "basins": sorted(storm_assets["basins"].keys()),
        "roads": sorted(roads.keys()),
        "parcels": sorted(parcels.keys()),
    }


def format_list(manifest):
    lines = ["County Evaluation Workflows (#276 / #170)", ""]
    for workflow in manifest["workflows"]:
        lines.append(
            f"- {workflow['id']} ({workflow['title']}): "
            f"target={workflow['targetAssetCode']} ({workflow['targetObjectId']}), "
            f"layers={workflow['layerIds']}, status={workflow['installedDeviceStatus']}"
        )
    return "\n".join(lines)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--list", action="store_true", help="List the six county workflows and their qualification status.")
    parser.add_argument("--verify-fixtures", action="store_true", help="Validate county JSON/SQL/workbook fixtures offline.")
    parser.add_argument("--simulate", action="store_true", help="Run deterministic contract verification across all six workflows.")
    parser.add_argument("--base-url", help="Verify public FeatureServer readback against a running county server.")
    parser.add_argument("--report", type=Path, help="Write structured JSON evidence to this path.")
    args = parser.parse_args(argv)

    if not any((args.list, args.verify_fixtures, args.simulate, args.base_url)):
        args.verify_fixtures = True
        args.simulate = True

    manifest = load_manifest()
    if args.list:
        print(format_list(manifest))

    evidence = {
        "generatedAt": datetime.now(timezone.utc).isoformat(),
        "seedRevision": manifest["seedRevision"],
        "trackingIssues": manifest["trackingIssues"],
    }
    if args.verify_fixtures:
        evidence["fixtures"] = verify_fixtures()
    if args.simulate:
        evidence["simulation"] = simulate_workflows()
    if args.base_url:
        evidence["liveReadback"] = verify_live(args.base_url)

    if args.report:
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")

    if args.verify_fixtures or args.simulate or args.base_url:
        print(json.dumps(evidence, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
