#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc.
# SPDX-License-Identifier: Apache-2.0
"""Verify the Mobile train and map its exact package IDs to an isolated NuGet feed."""
import argparse
import hashlib
import json
from pathlib import Path
import re
from urllib.request import urlopen
import xml.etree.ElementTree as ET
import zipfile

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("feed", type=Path)
parser.add_argument("config", type=Path)
parser.add_argument("--published", action="store_true", help="download the exact published versions from nuget.org")
parser.add_argument("--android-only", action="store_true", help="accept a local neutral + Android development build")
parser.add_argument("--mobile-head-sha", help="verify the artifact checkout against its pinned Mobile run head")
parser.add_argument("--package-source-receipt", type=Path)
args = parser.parse_args()
if args.published and args.android_only:
    parser.error("Published packages must include every platform")
if args.mobile_head_sha is not None:
    if args.published:
        parser.error("--mobile-head-sha requires a Mobile CI artifact")
    checkout = (args.feed / "mobile-build-sha.txt").read_text().strip()
    if not all(re.fullmatch(r"[0-9a-f]{40}", sha) for sha in (args.mobile_head_sha, checkout)):
        parser.error("Mobile commit IDs must contain exactly 40 lowercase hexadecimal characters")
    if checkout != args.mobile_head_sha:
        # A pull-request workflow may build GitHub's synthetic merge commit.
        def source_tree(commit):
            url = f"https://api.github.com/repos/honua-io/honua-mobile/git/commits/{commit}"
            with urlopen(url, timeout=30) as response:
                return json.load(response)["tree"]["sha"]

        if source_tree(checkout) != source_tree(args.mobile_head_sha):
            parser.error("The package checkout and the pinned Mobile commit have different source trees")

repo = Path(__file__).resolve().parents[2]
version = ET.parse(repo / "Directory.Packages.props").findtext("./PropertyGroup/HonuaMobileVersion")
if not version:
    parser.error("Missing HonuaMobileVersion in Directory.Packages.props")
maps = "Honua.Mobile.Maui.Maps"
ids = {"Honua.Mobile." + suffix for suffix in ("Sdk", "Offline", "Offline.Tasks", "Maui", "Maui.Maps")}
if args.published:
    args.feed.mkdir(parents=True, exist_ok=True)
    for package_id in sorted(ids):
        key = package_id.lower()
        filename = f"{key}.{version}.nupkg"
        url = f"https://api.nuget.org/v3-flatcontainer/{key}/{version}/{filename}"
        with urlopen(url, timeout=60) as response:
            (args.feed / filename).write_bytes(response.read())

found = set()
for package in sorted(args.feed.glob("*.nupkg")):
    with zipfile.ZipFile(package) as archive:
        names = archive.namelist()
        spec, = [name for name in names if name.endswith(".nuspec")]
        metadata = ET.fromstring(archive.read(spec)).find("{*}metadata")
        package_id = metadata.findtext("{*}id")
        if package_id not in ids or package_id in found or metadata.findtext("{*}version") != version:
            raise ValueError(f"Unexpected candidate package {package}")
        if package_id == maps:
            tfms = {path.split("/")[1] for path in names if path.startswith("lib/") and path.endswith(f"/{maps}.dll")}
            required = ["net11.0-android"] if args.android_only else ["net11.0-android", "net11.0-ios",
                                                                      "net11.0-maccatalyst", "net11.0-windows"]
            if "net11.0" not in tfms or any(not any(tfm.startswith(prefix) for tfm in tfms) for prefix in required):
                raise ValueError(f"{maps} is missing required platforms: {sorted(tfms)}")
        found.add(package_id)
        print(f"{hashlib.sha256(package.read_bytes()).hexdigest()}  {package.name}")
if found != ids:
    raise ValueError(f"Missing candidate packages: {sorted(ids - found)}")

root = ET.parse(Path(__file__).resolve().parents[2] / "NuGet.config")
ET.SubElement(root.find("packageSources"), "add", key="mapview-candidate", value=str(args.feed.resolve()))
mapping = ET.SubElement(root.find("packageSourceMapping"), "packageSource", key="mapview-candidate")
for package_id in sorted(ids):
    ET.SubElement(mapping, "package", pattern=package_id)
root.write(args.config, encoding="utf-8", xml_declaration=True)

if args.package_source_receipt:
    source = "nuget.org" if args.published else "artifact"
    args.package_source_receipt.write_text(f"{source} {version}\n")
