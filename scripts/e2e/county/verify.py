"""Verify the county fixture through anonymous FeatureServer requests."""
from datetime import datetime, timedelta
import json
import sys
from pathlib import Path
from urllib.parse import urlencode
from urllib.request import urlopen


TYPES = {"Point": "esriGeometryPoint", "LineString": "esriGeometryPolyline", "Polygon": "esriGeometryPolygon"}
EPOCH = datetime.fromisoformat("1970-01-01T00:00:00+00:00")


def timestamp_ms(value):
    if type(value) is int:
        return value
    if not isinstance(value, str):
        raise ValueError(f"Unexpected timestamp value: {value!r}")
    instant = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if instant.utcoffset() is None:
        raise ValueError(f"Expected timezone on timestamp: {value!r}")
    return (instant - EPOCH) // timedelta(milliseconds=1)


def request(url, **query):
    with urlopen(f"{url}?{urlencode({'f': 'json', **query})}", timeout=20) as response:
        data = json.load(response)
    if "error" in data:
        raise ValueError(f"{url}: {data['error']}")
    return data


def ring_key(points):
    if len(points) < 4 or points[0] != points[-1]:
        raise ValueError(f"Expected a closed polygon ring, received {points}")
    vertices = points[:-1]
    return min(direction[i:] + direction[:i] for direction in (vertices, vertices[::-1]) for i in range(len(vertices)))


def geometry_matches(expected, geometry):
    coords = expected["coordinates"]
    if expected["type"] == "Point":
        return [geometry["x"], geometry["y"]] == coords
    if expected["type"] == "LineString":
        return geometry["paths"] == [coords]
    return [ring_key(r) for r in geometry["rings"]] == [ring_key(r) for r in coords]


def check_spatial_reference(source, document):
    reference = document.get("spatialReference")
    if not isinstance(reference, dict) or reference.get("wkid") != 4326 or reference.get("latestWkid", 4326) != 4326:
        raise ValueError(f"{source}: expected EPSG:4326, received {reference!r}")


def check_features(layer, rows):
    expected = {asset["objectid"]: asset for asset in layer["assets"]}
    ids = [row["attributes"]["objectid"] for row in rows]
    if sorted(ids) != sorted(expected):
        raise ValueError(f"{layer['name']}: expected IDs {sorted(expected)}, received {ids}")
    for row in rows:
        fields = row["attributes"]
        asset = expected[fields["objectid"]]
        for field in ("asset_code", "name", "condition", "catch_basin"):
            if field not in asset:
                continue
            if fields.get(field) != asset[field]:
                raise ValueError(f"{layer['name']}/{fields['objectid']}: unexpected {field}: {fields.get(field)!r}")
        if "last_inspected" in asset:
            actual_ts = fields.get("last_inspected")
            if actual_ts is None or timestamp_ms(actual_ts) != timestamp_ms(asset["last_inspected"]):
                raise ValueError(f"{layer['name']}/{fields['objectid']}: unexpected last_inspected: {actual_ts!r}")
        if not geometry_matches(asset["geometry"], row["geometry"]):
            raise ValueError(f"{layer['name']}/{fields['objectid']}: unexpected geometry {row['geometry']!r}")


def verify(base_url):
    layers = json.loads(Path(__file__).with_name("assets.json").read_text())
    service = f"{base_url.rstrip('/')}/rest/services/field_county/FeatureServer"
    catalog = request(service)["layers"]
    if sorted((l["id"], l["name"]) for l in catalog) != sorted((l["id"], l["name"]) for l in layers):
        raise ValueError(f"Unexpected county service catalog: {catalog}")
    for layer in layers:
        url = f"{service}/{layer['id']}"
        metadata = request(url)
        check_spatial_reference(url, metadata)
        if metadata["geometryType"] != TYPES[layer["type"]]:
            raise ValueError(f"{layer['name']}: unexpected geometry type {metadata['geometryType']}")
        result = request(f"{url}/query", where="1=1", outFields="*", returnGeometry="true", outSR=4326)
        check_spatial_reference(f"{url}/query", result)
        check_features(layer, result["features"])
    print(f"Verified {sum(len(layer['assets']) for layer in layers)} county assets in {len(layers)} layers at {service}")


if __name__ == "__main__":
    verify(sys.argv[1] if len(sys.argv) == 2 else "http://localhost:18080")
