import copy
import json
import unittest
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

from tree_inventory import (
    LAYER_ID, NEIGHBOR_ID, TARGET_ID, UPDATED_CONDITION, UPDATED_LAT, UPDATED_LON,
    check_offline_unchanged, check_seed, check_update, read_trees,
)


class TreeInventoryTests(unittest.TestCase):
    def setUp(self):
        layers = json.loads(Path(__file__).with_name("assets.json").read_text())
        assets = next(layer["assets"] for layer in layers if layer["id"] == LAYER_ID)
        self.rows = [
            {"attributes": {k: v for k, v in asset.items() if k != "geometry"},
             "geometry": dict(zip(("x", "y"), asset["geometry"]["coordinates"]))}
            for asset in assets
        ]
        self.before = read_trees(self.get)
        self.after = copy.deepcopy(self.before)
        self.after[TARGET_ID]["attributes"]["condition"] = UPDATED_CONDITION
        self.after[TARGET_ID]["geometry"] = {"x": UPDATED_LON, "y": UPDATED_LAT}

    def get(self, route):
        url = urlsplit(route)
        self.assertEqual(f"/rest/services/field_county/FeatureServer/{LAYER_ID}/query", url.path)
        self.assertEqual({"f": ["json"], "where": ["1=1"], "outFields": ["*"], "returnGeometry": ["true"],
                          "outSR": ["4326"]}, parse_qs(url.query))
        return {"spatialReference": {"wkid": 4326}, "features": self.rows}

    def test_verifies_seed_offline_isolation_and_update(self):
        check_seed(self.before)
        check_offline_unchanged(self.before, copy.deepcopy(self.before))
        summary = check_update(self.before, self.after)
        self.assertEqual("COUNTY-TREE-001", summary["targetCode"])
        self.assertEqual("poor", summary["conditionAfter"])
        self.assertEqual([UPDATED_LON, UPDATED_LAT], summary["coordinatesAfter"])
        self.assertTrue(summary["neighborUnchanged"])

    def test_rejects_server_change_while_offline(self):
        with self.assertRaisesRegex(ValueError, "offline"):
            check_offline_unchanged(self.before, self.after)

    def test_rejects_neighbor_drift_or_wrong_asset_update(self):
        for mutate in (
            lambda after: after[NEIGHBOR_ID]["attributes"].__setitem__("condition", "poor"),
            lambda after: after[NEIGHBOR_ID]["geometry"].__setitem__("x", UPDATED_LON),
            lambda after: after[TARGET_ID]["attributes"].__setitem__("asset_code", "COUNTY-TREE-002"),
            lambda after: after[TARGET_ID]["attributes"].__setitem__("condition", "good"),
            lambda after: after[TARGET_ID]["geometry"].__setitem__("y", 20.8911),
        ):
            after = copy.deepcopy(self.after)
            mutate(after)
            with self.assertRaises(ValueError):
                check_update(self.before, after)

    def test_rejects_invalid_coordinates(self):
        for lon, lat in ((-181.0, 20.89), (-156.47, 91.0), (float("nan"), 20.89)):
            with self.assertRaisesRegex(ValueError, "WGS84"):
                check_update(self.before, self.after, expected_lon=lon, expected_lat=lat)


if __name__ == "__main__":
    unittest.main()
