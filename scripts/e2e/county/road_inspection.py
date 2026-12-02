"""Verify both county roads through the public FeatureServer before and after task completion."""
from copy import deepcopy
from datetime import datetime, timedelta
import json
from pathlib import Path
from runpy import run_path
from urllib.parse import urlencode


LAYER_ID = 69106
TARGET_ID = 6910601
NEIGHBOR_ID = 6910602
EPOCH = datetime.fromisoformat("1970-01-01T00:00:00+00:00")


def milliseconds(value):
    if type(value) is int:
        return value
    instant = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if instant.utcoffset() is None:
        raise ValueError("Expected timezone on the public inspection timestamp")
    return (instant - EPOCH) // timedelta(milliseconds=1)


def read_roads(get):
    query = urlencode({"f": "json", "where": "1=1", "outFields": "*", "returnGeometry": "true", "outSR": 4326})
    route = f"/rest/services/field_county/FeatureServer/{LAYER_ID}/query?{query}"
    data = get(route)
    run_path(str(Path(__file__).with_name("verify.py")))["check_spatial_reference"](route, data)
    rows = data["features"]
    roads = {str(row["attributes"]["objectid"]): row for row in rows}
    if len(rows) != 2 or set(roads) != {str(TARGET_ID), str(NEIGHBOR_ID)}:
        raise ValueError("Unexpected public road IDs or multiplicity")
    return roads


def check_seed(roads):
    catalog = json.loads(Path(__file__).with_name("assets.json").read_text())
    layer = next(layer for layer in catalog if layer["id"] == LAYER_ID)
    run_path(str(Path(__file__).with_name("verify.py")))["check_features"](layer, roads.values())
    for asset in layer["assets"]:
        original = roads[str(asset["objectid"])]["attributes"]["last_inspected"]
        if milliseconds(original) != milliseconds(asset["last_inspected"]):
            raise ValueError("Unexpected initial public road inspection timestamp")


def check_writeback(before, after, asset_id, condition, observed_at):
    check_seed(before)
    if str(asset_id) != str(TARGET_ID) or type(condition) is not int or condition != 4:
        raise ValueError("Unexpected inspected asset or condition")
    expected = deepcopy(before)
    target = expected[str(TARGET_ID)]["attributes"]
    observed = milliseconds(observed_at)
    if observed <= milliseconds(target["last_inspected"]):
        raise ValueError("Expected a newer road inspection timestamp")
    target["condition"] = condition
    public_timestamp = after[str(TARGET_ID)]["attributes"]["last_inspected"]
    if milliseconds(public_timestamp) != observed:
        raise ValueError("Public road timestamp differs from the submitted observation")
    target["last_inspected"] = public_timestamp
    if after != expected:
        raise ValueError("Public road condition, identity, neighbor or geometry differs")
