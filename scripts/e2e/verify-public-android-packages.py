"""Record the Android APK and verify its restored first-party package archives on NuGet.org."""

import argparse
import hashlib
import json
import subprocess
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

PUBLIC_SOURCE = "https://api.nuget.org/v3/index.json"
FLAT_CONTAINER = "https://api.nuget.org/v3-flatcontainer"
TARGET = "net11.0-android/android-x64"
PREFIXES = {"Honua.Sdk.": "HonuaSdkDotNetTrainVersion", "Honua.Mobile.": "HonuaMobileVersion"}


def committed(path):
    return subprocess.check_output(["git", "show", f"HEAD:{path}"])


def digest(stream):
    return hashlib.file_digest(stream, "sha256").hexdigest()


def verify(apk, assets, core_lock, props, fetch=urllib.request.urlopen):
    with zipfile.ZipFile(apk) as archive:
        if not any(name.startswith("lib/x86_64/") and name.endswith(".so") for name in archive.namelist()):
            raise ValueError("The APK has no x86_64 native libraries")
    with apk.open("rb") as stream:
        apk_hash = digest(stream)
    versions = {}
    for prefix, prop in PREFIXES.items():
        nodes = [node for group in props.findall("PropertyGroup") if "Condition" not in group.attrib
                 for node in group.findall(prop) if "Condition" not in node.attrib]
        if len(nodes) != 1 or not nodes[0].text:
            raise ValueError(f"Expected one unconditional {prop} in Directory.Packages.props")
        versions[prefix] = nodes[0].text.strip()

    packages = {}
    for key in assets["targets"][TARGET]:
        name, version = key.split("/")
        prefix = next((p for p in PREFIXES if name.startswith(p)), None)
        if prefix is None:
            continue
        if version != versions[prefix]:
            raise ValueError(f"{key} differs from the committed {prefix} version {versions[prefix]}")
        library = assets["libraries"][key]
        folder = next((path for root in assets["packageFolders"]
                       if (path := Path(root) / library["path"] / ".nupkg.metadata").is_file()), None)
        if folder is None:
            raise ValueError(f"Missing restore metadata for {key}")
        metadata = json.loads(folder.read_bytes())
        if metadata.get("source") != PUBLIC_SOURCE or metadata.get("contentHash") != library["sha512"]:
            raise ValueError(f"Unexpected package source or restore content hash for {key}")
        if not library["sha512"]:
            raise ValueError(f"Missing restore content hash for {key}")

        filename = f"{name}.{version}.nupkg".lower()
        with (folder.parent / filename).open("rb") as stream:
            local_hash = digest(stream)
        with fetch(f"{FLAT_CONTAINER}/{key.lower()}/{filename}", timeout=45) as stream:
            if digest(stream) != local_hash:
                raise ValueError(f"Restored archive differs from the NuGet.org archive for {key}")
        packages[name] = {"version": version, "nugetContentHash": library["sha512"], "archiveSha256": local_hash}

    if not {"Honua.Sdk.Field", "Honua.Mobile.Offline", "Honua.Mobile.Offline.Tasks"} <= packages.keys():
        raise ValueError("Required Field SDK or Mobile Offline packages are missing")
    for name, locked in core_lock["dependencies"]["net11.0"].items():
        if name.startswith(tuple(PREFIXES)):
            actual = packages.get(name)
            if not actual or (actual["version"], actual["nugetContentHash"]) != (locked["resolved"], locked["contentHash"]):
                raise ValueError(f"Android restore differs from the committed Core lock for {name}")
    return {"field": subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip(),
            "target": TARGET, "packageSource": PUBLIC_SOURCE, "apkSha256": apk_hash, "packages": packages}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apk", type=Path, required=True, help="The exact APK distributed to the emulator")
    args = parser.parse_args()
    assets = json.loads(Path("src/Honua.Field.App/obj/project.assets.json").read_bytes())
    lock = json.loads(committed("src/Honua.Field.Core/packages.lock.json"))
    props = ET.fromstring(committed("Directory.Packages.props"))
    receipt = verify(args.apk, assets, lock, props)
    print(json.dumps(receipt, indent=2, sort_keys=True))


if __name__ == "__main__":
    main()
