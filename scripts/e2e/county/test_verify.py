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


if __name__ == "__main__":
    unittest.main()
