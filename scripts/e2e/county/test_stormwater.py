import copy
import json
import unittest
from pathlib import Path
from runpy import run_path

storm = run_path(str(Path(__file__).with_name("stormwater.py")))
layers = json.loads(Path(__file__).with_name("assets.json").read_text())


def layer_query(route):
    layer = next(row for row in layers if f"/{row['id']}/query?" in route)
    return {"spatialReference": {"wkid": 4326}, "features": [
        {"attributes": {k: v for k, v in asset.items() if k != "geometry"},
         "geometry": dict(zip(("x", "y"), asset["geometry"]["coordinates"]))} for asset in layer["assets"]
    ]}


class StormwaterTests(unittest.TestCase):
    def setUp(self):
        self.assets = storm["read_assets"](layer_query)
        self.task = {"stormwaterBefore": self.assets, "assetId": "6910501", "serviceId": "county"}
        self.command = {"answers": {"name": "Turbid discharge", "catch_basin": "COUNTY-BASIN-001"}}

    def verify(self, after):
        return storm["verify_screening"](self.task, self.task, self.command, after)

    def test_selected_basin_and_stored_evidence(self):
        screening = self.verify(self.assets)
        self.assertEqual(("Yard inlet", "COUNTY-OUTFALL-001"), (screening["catchBasinLabel"], screening["outfallCode"]))
        report = {"stormwaterScreening": screening, "taskId": "task", "inspectionId": "inspection"}
        row = {"taskId": "task", "inspectionId": "inspection", "assetId": "6910501",
               "basin": "COUNTY-BASIN-001", "observation": "Turbid discharge"}
        storm["verify_record"](report, [row])
        for rows in ([], [row, row], [dict(row, observation="Clear")], [dict(row, basin="COUNTY-BASIN-002")]):
            with self.assertRaises(ValueError):
                storm["verify_record"](report, rows)

    def test_neighbor_selection_rejected(self):
        self.command["answers"]["catch_basin"] = "COUNTY-BASIN-002"
        with self.assertRaises(ValueError):
            self.verify(self.assets)

    def test_changed_neighbor_rejected(self):
        after = copy.deepcopy(self.assets)
        after["outfalls"]["6910502"]["geometry"]["x"] = 0
        with self.assertRaises(ValueError):
            self.verify(after)

    def test_public_relation_required(self):
        def wrong(route):
            result = layer_query(route)
            if "/69105/" in route:
                del result["features"][0]["attributes"]["catch_basin"]
            return result
        with self.assertRaises(ValueError):
            storm["read_assets"](wrong)


if __name__ == "__main__":
    unittest.main()
