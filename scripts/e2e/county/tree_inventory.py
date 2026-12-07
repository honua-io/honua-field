"""Verify the county tree inventory seed, offline isolation, and WGS84 coordinate/condition update."""
import json
import math
from pathlib import Path
from runpy import run_path
from urllib.parse import urlencode

LAYER_ID = 69102
TARGET_ID = 6910201
NEIGHBOR_ID = 6910202
TARGET_CODE = "COUNTY-TREE-001"
NEIGHBOR_CODE = "COUNTY-TREE-002"
UPDATED_CONDITION = "poor"
UPDATED_LAT = 20.89115
UPDATED_LON = -156.47139
COORD_TOLERANCE = 1e-7


def read_trees(get):
    query = urlencode({"f": "json", "where": "1=1", "outFields": "*", "returnGeometry": "true", "outSR": 4326})
    route = f"/rest/services/field_county/FeatureServer/{LAYER_ID}/query?{query}"
    data = get(route)
    run_path(str(Path(__file__).with_name("verify.py")))["check_spatial_reference"](route, data)
    features = data["features"]
    if len(features) != 2:
        raise ValueError(f"Expected exactly two county trees, received {len(features)}")
    rows = {row["attributes"]["objectid"]: row for row in features}
    if set(rows) != {TARGET_ID, NEIGHBOR_ID}:
        raise ValueError(f"County tree IDs changed: {sorted(rows)}")
    return rows


def check_seed(before):
    catalog = json.loads(Path(__file__).with_name("assets.json").read_text())
    layer = next(item for item in catalog if item["id"] == LAYER_ID)
    run_path(str(Path(__file__).with_name("verify.py")))["check_features"](layer, before.values())
    target = before[TARGET_ID]
    if target["attributes"]["asset_code"] != TARGET_CODE or target["attributes"]["condition"] != "good":
        raise ValueError("Unexpected seeded target tree attributes")
    if before[NEIGHBOR_ID]["attributes"]["asset_code"] != NEIGHBOR_CODE:
        raise ValueError("Unexpected seeded neighbor tree identity")
    if (target["geometry"]["x"], target["geometry"]["y"]) == (UPDATED_LON, UPDATED_LAT):
        raise ValueError("Observation must change both location and condition")


def check_offline_unchanged(before, during_offline):
    if during_offline != before:
        raise ValueError("Server changed while the app was offline")


def check_update(before, after, *, expected_condition=UPDATED_CONDITION,
                 expected_lon=UPDATED_LON, expected_lat=UPDATED_LAT, abs_tol=COORD_TOLERANCE):
    check_seed(before)
    if not (isinstance(expected_lon, (int, float)) and isinstance(expected_lat, (int, float))):
        raise ValueError("Expected numeric WGS84 coordinates")
    if not (-180.0 <= expected_lon <= 180.0 and -90.0 <= expected_lat <= 90.0) or math.isnan(expected_lon) or math.isnan(expected_lat):
        raise ValueError("Updated tree coordinates must be valid WGS84 degrees")
    if set(after) != {TARGET_ID, NEIGHBOR_ID}:
        raise ValueError("County tree IDs changed after sync")
    if after[NEIGHBOR_ID] != before[NEIGHBOR_ID]:
        raise ValueError("Neighboring tree changed")
    target_before = before[TARGET_ID]
    target_after = after[TARGET_ID]
    for field in ("objectid", "asset_code", "name"):
        if target_after["attributes"].get(field) != target_before["attributes"].get(field):
            raise ValueError(f"Selected tree identity field {field!r} changed")
    if target_after["attributes"].get("condition") != expected_condition:
        raise ValueError(f"Expected updated tree condition {expected_condition!r}, received {target_after['attributes'].get('condition')!r}")
    geom = target_after["geometry"]
    if not (math.isclose(geom["x"], expected_lon, rel_tol=0.0, abs_tol=abs_tol)
            and math.isclose(geom["y"], expected_lat, rel_tol=0.0, abs_tol=abs_tol)):
        raise ValueError("Selected tree point did not move to the observed coordinates")
    return {
        "targetId": TARGET_ID,
        "targetCode": target_after["attributes"]["asset_code"],
        "conditionBefore": target_before["attributes"]["condition"],
        "conditionAfter": target_after["attributes"]["condition"],
        "coordinatesBefore": [target_before["geometry"]["x"], target_before["geometry"]["y"]],
        "coordinatesAfter": [geom["x"], geom["y"]],
        "neighborId": NEIGHBOR_ID,
        "neighborUnchanged": True,
    }
