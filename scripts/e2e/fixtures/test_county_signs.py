"""Check assigned inspection identity against the same catalog served by the county fixture."""
import json
from pathlib import Path
import runpy
import unittest
from urllib.parse import parse_qs, urlsplit


seed = runpy.run_path(str(Path(__file__).with_name("seed-assigned-work.py")))
catalog = json.loads((Path(__file__).resolve().parents[1] / "county/assets.json").read_text())
signs = next(layer for layer in catalog if layer["id"] == 69101)


class CountySigns(unittest.TestCase):
    def rows(self):
        return [{"attributes": {k: v for k, v in asset.items() if k != "geometry"},
                 "geometry": dict(zip(("x", "y"), asset["geometry"]["coordinates"]))}
                for asset in signs["assets"]]

    def test_reads_canonical_public_signs(self):
        def public(route, body, headers):
            parsed = urlsplit(route)
            self.assertEqual("/rest/services/field_county/FeatureServer/69101/query", parsed.path)
            self.assertEqual(["true"], parse_qs(parsed.query)["returnGeometry"])
            self.assertIsNone(body)
            self.assertEqual({}, headers)
            return {"features": self.rows()}

        actual = seed["county_signs"](public)
        self.assertEqual("6910101", actual["COUNTY-SIGN-001"]["assetId"])
        self.assertEqual("fair", actual["COUNTY-SIGN-002"]["condition"])

    def test_swapped_asset_ids_fail(self):
        rows = self.rows()
        first, second = (row["attributes"] for row in rows)
        first["objectid"], second["objectid"] = second["objectid"], first["objectid"]
        with self.assertRaisesRegex(ValueError, "asset_code"):
            seed["read_county_signs"](signs, rows)

    def test_changed_neighbor_location_fails(self):
        rows = self.rows()
        rows[1]["geometry"]["x"] += 0.01
        with self.assertRaisesRegex(ValueError, "geometry"):
            seed["read_county_signs"](signs, rows)


if __name__ == "__main__":
    unittest.main()
