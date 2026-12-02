"""Read the county outfalls and verify the selected catch basin for a screening."""
import json
from pathlib import Path
from runpy import run_path
from urllib.parse import urlencode

OUTFALL_ID = "6910501"


def read_assets(get):
    verifier = run_path(str(Path(__file__).with_name("verify.py")))
    layers = {row["id"]: row for row in json.loads(Path(__file__).with_name("assets.json").read_text())}
    query = urlencode(dict(f="json", where="1=1", outFields="*", returnGeometry="true", outSR=4326))
    assets = {}
    for name, layer_id in (("basins", 69104), ("outfalls", 69105)):
        route = f"/rest/services/field_county/FeatureServer/{layer_id}/query?{query}"
        data = get(route)
        verifier["check_spatial_reference"](route, data)
        verifier["check_features"](layers[layer_id], data["features"])
        assets[name] = {str(row["attributes"]["objectid"]): row for row in data["features"]}
    return assets


def selected_pair(assets):
    outfall = assets["outfalls"][OUTFALL_ID]["attributes"]
    [basin] = [row["attributes"] for row in assets["basins"].values()
               if row["attributes"]["asset_code"] == outfall["catch_basin"]]
    return outfall, basin


def verify_screening(task, stored, command, after):
    if (task["stormwaterBefore"] != after or task["assetId"] != OUTFALL_ID
            or stored["assetId"] != OUTFALL_ID or stored["serviceId"] != task["serviceId"]):
        raise ValueError("County stormwater assets or assignment changed")
    outfall, basin = selected_pair(after)
    if command["answers"]["catch_basin"] != basin["asset_code"]:
        raise ValueError("Selected catch basin does not drain to the assigned outfall")
    return {"outfallId": OUTFALL_ID, "outfallCode": outfall["asset_code"],
            "catchBasinId": str(basin["objectid"]), "catchBasinCode": basin["asset_code"],
            "catchBasinLabel": basin["name"], "observation": command["answers"]["name"]}


def verify_record(report, rows):
    result = report["stormwaterScreening"]
    expected = {"taskId": report["taskId"], "inspectionId": report["inspectionId"],
                "assetId": result["outfallId"], "basin": result["catchBasinCode"],
                "observation": result["observation"]}
    if rows != [expected]:
        raise ValueError("Expected one stored screening with the selected outfall, catch basin and observation")


if __name__ == "__main__":
    import sys
    verify_record(*(json.loads(Path(path).read_text()) for path in sys.argv[1:]))
