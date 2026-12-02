"""Run locally with python3 scripts/e2e/fixtures/test_county_signs.py."""

import json
from pathlib import Path
import runpy
import unittest
from urllib.parse import parse_qs

fixture = runpy.run_path(str(Path(__file__).with_name("seed-assigned-work.py")))


class SignLayer:
    def __init__(self):
        self.rows = []
        self.insertions = []

    def post(self, route, body, headers):
        form = parse_qs(body.decode())
        if route.endswith("/query"):
            assert form["where"] == ["name IN ('COUNTY-SIGN-001','COUNTY-SIGN-002')"]
            return {"features": [{"attributes": row} for row in self.rows]}
        assert route.endswith("/addFeatures")
        additions = json.loads(form["features"][0])
        for item in additions:
            row = {**item["attributes"], "OBJECTID": len(self.rows) + 80}
            self.rows.append(row)
            self.insertions.append(row["name"])
        return {"addResults": [{"success": True} for row in additions]}


class CountySigns(unittest.TestCase):
    def test_second_seed_preserves_ids_and_existing_observations(self):
        layer = SignLayer()
        signs = fixture["county_signs"](layer.post, {})
        layer.rows[0]["status"] = "failed"
        again = fixture["county_signs"](layer.post, {})
        self.assertEqual(signs["COUNTY-SIGN-001"]["assetId"], again["COUNTY-SIGN-001"]["assetId"])
        self.assertEqual("failed", again["COUNTY-SIGN-001"]["status"])
        self.assertEqual(["COUNTY-SIGN-001", "COUNTY-SIGN-002"], layer.insertions)

    def test_partial_seed_adds_only_the_missing_sign(self):
        layer = SignLayer()
        layer.rows.append({"OBJECTID": 33, "name": "COUNTY-SIGN-002", "status": "fair"})
        signs = fixture["county_signs"](layer.post, {})
        self.assertEqual("33", signs["COUNTY-SIGN-002"]["assetId"])
        self.assertEqual(["COUNTY-SIGN-001"], layer.insertions)

    def test_ambiguous_sign_code_fails_before_another_insert(self):
        layer = SignLayer()
        row = {"OBJECTID": 70, "name": "COUNTY-SIGN-001", "status": "good"}
        layer.rows.extend((row, {**row, "OBJECTID": 71}))
        with self.assertRaisesRegex(ValueError, "duplicate"):
            fixture["county_signs"](layer.post, {})
        self.assertEqual([], layer.insertions)


if __name__ == "__main__":
    unittest.main()
