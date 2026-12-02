import json
import unittest
from copy import deepcopy
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

from road_inspection import LAYER_ID, NEIGHBOR_ID, TARGET_ID, check_seed, check_writeback, milliseconds, read_roads


class RoadInspectionTests(unittest.TestCase):
    def setUp(self):
        layers = json.loads(Path(__file__).with_name("assets.json").read_text())
        assets = next(layer["assets"] for layer in layers if layer["id"] == LAYER_ID)
        self.rows = [{"attributes": {key: value for key, value in asset.items() if key != "geometry"},
                      "geometry": {"paths": [asset["geometry"]["coordinates"]]}} for asset in assets]
        self.before = read_roads(self.get)
        self.observed = "2026-11-30T08:15:34.123456-10:00"
        self.after = deepcopy(self.before)
        self.after[str(TARGET_ID)]["attributes"].update(condition=4, last_inspected=milliseconds(self.observed))

    def get(self, route):
        url = urlsplit(route)
        self.assertEqual(f"/rest/services/field_county/FeatureServer/{LAYER_ID}/query", url.path)
        self.assertEqual({"f": ["json"], "where": ["1=1"], "outFields": ["*"], "returnGeometry": ["true"],
                          "outSR": ["4326"]}, parse_qs(url.query))
        return {"spatialReference": {"wkid": 4326}, "features": self.rows}

    def test_checks_both_public_roads_and_normalizes_observation(self):
        check_writeback(self.before, self.after, str(TARGET_ID), 4, self.observed)
        self.assertEqual(milliseconds("2026-11-30T18:15:34.123Z"), milliseconds(self.observed))

    def test_rejects_wrong_observation_or_target(self):
        for target, condition, observed in [
            (NEIGHBOR_ID, 4, self.observed), (TARGET_ID, 3, self.observed),
            (TARGET_ID, 4, "2026-01-01T00:00:00Z"), (TARGET_ID, 4, "2026-11-30T18:15:34.124Z"),
            (TARGET_ID, 4, "2026-11-30T18:15:34")]:
            with self.subTest(target=target, condition=condition, observed=observed), self.assertRaises(ValueError):
                check_writeback(self.before, self.after, target, condition, observed)

    def test_detects_changed_geometry_or_unrelated_attributes_on_either_road(self):
        for feature_id in (TARGET_ID, NEIGHBOR_ID):
            for section, field, value in (("geometry", "paths", []), ("attributes", "name", "Other road")):
                after = deepcopy(self.after)
                after[str(feature_id)][section][field] = value
                with self.subTest(feature_id=feature_id, field=field), self.assertRaises(ValueError):
                    check_writeback(self.before, after, TARGET_ID, 4, self.observed)

    def test_rejects_duplicate_ids_and_incorrect_seed(self):
        self.rows.append(self.rows[0])
        with self.assertRaisesRegex(ValueError, "IDs"):
            read_roads(self.get)
        self.before[str(NEIGHBOR_ID)]["attributes"]["last_inspected"] = 0
        with self.assertRaisesRegex(ValueError, "initial"):
            check_seed(self.before)


if __name__ == "__main__":
    unittest.main()
