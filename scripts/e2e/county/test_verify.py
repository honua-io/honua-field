import unittest
from copy import deepcopy

from verify import check_features, check_spatial_reference, ring_key


class ReadbackTests(unittest.TestCase):
    def setUp(self):
        self.asset = {"objectid": 42, "name": "Crossing", "asset_code": "S42", "condition": "good"}
        self.layer = {"name": "Signs", "assets": [{**self.asset, "geometry": {"type": "Point", "coordinates": [1, 2]}}]}
        self.row = {"attributes": deepcopy(self.asset), "geometry": {"x": 1, "y": 2}}

    def test_checks_attributes_geometry_and_multiplicity(self):
        check_features(self.layer, [self.row])
        with self.assertRaisesRegex(ValueError, "IDs"):
            check_features(self.layer, [self.row, self.row])
        self.row["attributes"]["condition"] = "fair"
        with self.assertRaisesRegex(ValueError, "condition"):
            check_features(self.layer, [self.row])
        self.row["attributes"]["condition"] = "good"
        self.row["geometry"]["x"] = 3
        with self.assertRaisesRegex(ValueError, "geometry"):
            check_features(self.layer, [self.row])

    def test_metadata_and_query_require_wgs84(self):
        for source in ("layer", "query"):
            check_spatial_reference(source, {"spatialReference": {"wkid": 4326}})
            check_spatial_reference(source, {"spatialReference": {"wkid": 4326, "latestWkid": 4326}})
            for invalid in ({}, {"wkid": 3857}, {"wkid": 4326, "latestWkid": 3857}):
                with self.subTest(source=source, reference=invalid), self.assertRaisesRegex(ValueError, "EPSG:4326"):
                    check_spatial_reference(source, {"spatialReference": invalid})
            with self.assertRaisesRegex(ValueError, "EPSG:4326"):
                check_spatial_reference(source, {})

    def test_closed_ring_can_rotate_or_reverse(self):
        a, b, c = [1, 1], [3, 1], [1, 3]
        self.assertEqual(ring_key([a, b, c, a]), ring_key([b, a, c, b]))
        with self.assertRaisesRegex(ValueError, "closed"):
            ring_key([a, b, c])

    def test_optional_catch_basin_and_last_inspected_fields(self):
        outfall = {
            "objectid": 6910501, "asset_code": "COUNTY-OUTFALL-001", "name": "North channel outlet",
            "condition": "good", "catch_basin": "COUNTY-BASIN-001",
            "geometry": {"type": "Point", "coordinates": [-156.472, 20.892]},
        }
        layer = {"name": "Outfalls", "assets": [outfall]}
        row = {
            "attributes": {k: v for k, v in outfall.items() if k != "geometry"},
            "geometry": {"x": -156.472, "y": 20.892},
        }
        check_features(layer, [row])
        row["attributes"]["catch_basin"] = "COUNTY-BASIN-002"
        with self.assertRaisesRegex(ValueError, "catch_basin"):
            check_features(layer, [row])

        road = {
            "objectid": 6910601, "asset_code": "COUNTY-ROAD-001", "name": "Depot approach",
            "condition": 2, "last_inspected": "2026-01-01T00:00:00Z",
            "geometry": {"type": "LineString", "coordinates": [[-156.471, 20.89], [-156.47, 20.89]]},
        }
        road_layer = {"name": "Road segments", "assets": [road]}
        road_row = {
            "attributes": {
                "objectid": 6910601, "asset_code": "COUNTY-ROAD-001", "name": "Depot approach",
                "condition": 2, "last_inspected": 1767225600000,
            },
            "geometry": {"paths": [road["geometry"]["coordinates"]]},
        }
        check_features(road_layer, [road_row])
        road_row["attributes"]["last_inspected"] = 1767225600001
        with self.assertRaisesRegex(ValueError, "last_inspected"):
            check_features(road_layer, [road_row])


if __name__ == "__main__":
    unittest.main()
