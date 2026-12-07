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
            (TARGET_ID, 4, "2026-01-01T00:00:00Z"), (TARGET_ID, 4, "2026-11-30T18:15:34.123"),
        ]:
            with self.subTest(target=target, condition=condition, observed=observed):
                with self.assertRaises(ValueError):
                    check_writeback(self.before, self.after, str(target), condition, observed)

    def test_rejects_neighbor_geometry_or_timestamp_drift(self):
        for mutate in [
            lambda after: after[str(NEIGHBOR_ID)]["attributes"].__setitem__("condition", 4),
            lambda after: after[str(NEIGHBOR_ID)]["attributes"].__setitem__("last_inspected", milliseconds(self.observed)),
            lambda after: after[str(TARGET_ID)]["attributes"].__setitem__("last_inspected", milliseconds(self.observed) + 1),
            lambda after: after[str(TARGET_ID)]["geometry"]["paths"][0].__setitem__(0, [-156.472, 20.89]),
            lambda after: after[str(NEIGHBOR_ID)]["geometry"]["paths"][0].__setitem__(0, [-156.468, 20.89]),
        ]:
            after = deepcopy(self.after)
            mutate(after)
            with self.assertRaises(ValueError):
                check_writeback(self.before, after, str(TARGET_ID), 4, self.observed)

    def test_rejects_corrupted_seed(self):
        before = deepcopy(self.before)
        before[str(TARGET_ID)]["attributes"]["last_inspected"] = "2025-12-31T23:59:59Z"
        with self.assertRaises(ValueError):
            check_seed(before)


if __name__ == "__main__":
    unittest.main()
