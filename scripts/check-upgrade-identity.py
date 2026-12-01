#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc.
# SPDX-License-Identifier: Apache-2.0

"""Check source and built artifacts for upgrade identity and Android camera visibility."""

import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import plistlib
import re
import subprocess
import tempfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parent.parent
APP = ROOT / "src/Honua.Field.App"
APP_ID = "io.honua.collect"
APP_TITLE = "Honua Field"
ANDROID_LAUNCHER = "crc6490b85cd101108deb.MainActivity"
LEGACY_VERSION = 1


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def badging(aapt2, apk):
    return subprocess.check_output([aapt2, "dump", "badging", apk], text=True)


def signing_certificates(apksigner, apk):
    result = subprocess.check_output(
        [apksigner, "verify", "--print-certs", apk], text=True
    )
    certificates = set(re.findall(r"^Signer #\d+ certificate SHA-256 digest: (\w+)$", result, re.M))
    require(certificates, f"No signing certificates found in {apk}")
    return certificates


def check_source():
    properties = ET.parse(APP / "Honua.Field.App.csproj")
    require(properties.findtext("./PropertyGroup/ApplicationId") == APP_ID, "App ID changed")
    require(properties.findtext("./PropertyGroup/ApplicationTitle") == APP_TITLE, "Unexpected app title")
    require(int(properties.findtext("./PropertyGroup/ApplicationVersion")) > LEGACY_VERSION, "Upgrade version must increase")

    stable_values = {
        APP / "Platforms/Android/MainActivity.cs": [f'Name = "{ANDROID_LAUNCHER}"'],
        APP / "Platforms/Windows/app.manifest": ['name="Honua.Collect.App.WinUI.app"'],
        APP / "MauiProgram.cs": [
            '"collect-records.db"', '"collect-audit.db"', 'Path.Combine(FileSystem.AppDataDirectory, "tiles")',
        ],
        APP / "Capture/CaptureFiles.cs": ['"media"'],
        APP / "Services/DbKeyProvider.cs": ['"collect_db_key"'],
        APP / "Services/SecureStorageSessionPersistence.cs": ['"collect_auth_session"'],
        APP / "Services/AppSettings.cs": ['"appsettings.local.json"'],
        APP / "Views/FormPage.xaml.cs": ['"anthropic_api_key"'],
        ROOT / "src/Honua.Field.Core/Sync/SelectiveSyncStore.cs": ['"collect_selective_sync"', "field_download_state", "field_download_features"],
        ROOT / "src/Honua.Field.Core/Storage/SqliteRecordStore.cs": ['"collect_records"'],
    }
    for path, values in stable_values.items():
        source = path.read_text(encoding="utf-8-sig")
        for value in values:
            require(value in source, f"Upgrade value {value} missing from {path.relative_to(ROOT)}")


def check_android_camera_visibility(aapt2, apk):
    manifest = subprocess.check_output(
        [aapt2, "dump", "xmltree", "--file", "AndroidManifest.xml", apk], text=True
    )
    # The merged manifest must expose the camera intent to Android's package manager.
    queries = re.findall(r"^( +)E: queries \(line=\d+\)\n((?:\1 +[^\n]*\n)*)", manifest, re.M)
    camera_intent = (
        r"^ +E: intent \(line=\d+\)\n"
        r" +E: action \(line=\d+\)\n"
        r' +A: http://schemas\.android\.com/apk/res/android:name\([^)]*\)="android\.media\.action\.IMAGE_CAPTURE"'
    )
    require(
        any(re.search(camera_intent, block, re.M) for _, block in queries),
        "Built Android manifest lacks the IMAGE_CAPTURE package visibility query",
    )


def check_android(args, previous_apk):
    result = badging(args.aapt2, args.apk)
    package = re.search(r"^package: name='([^']+)' versionCode='(\d+)'", result, re.M)
    require(package and package[1] == APP_ID, "Built Android application ID changed")
    require(f"application-label:'{APP_TITLE}'" in result, "Built Android launcher title changed")
    require(f"launchable-activity: name='{ANDROID_LAUNCHER}'" in result, "Built Android launcher component changed")
    check_android_camera_visibility(args.aapt2, args.apk)
    if previous_apk is None:
        require(int(package[2]) > LEGACY_VERSION, "Built Android upgrade version must increase")
        return
    prior = re.search(
        r"^package: name='([^']+)' versionCode='(\d+)'",
        badging(args.aapt2, previous_apk),
        re.M,
    )
    require(prior and prior[1] == APP_ID, "Previous APK has a different application ID")
    prior_version = int(prior[2])
    certificates = signing_certificates(args.apksigner, args.apk)
    require(certificates == signing_certificates(args.apksigner, previous_apk), "APK signing certificates differ")
    require(int(package[2]) > prior_version, "Built Android upgrade version must increase")
    if args.android_report:
        return {
            "check": "installed-apk-preflight",
            "package": APP_ID,
            "signingCertificateSha256": sorted(certificates),
            "installed": {"versionCode": prior_version, "apkSha256": file_sha256(previous_apk)},
            "candidate": {"versionCode": int(package[2]), "apkSha256": file_sha256(args.apk)},
        }


def file_sha256(path):
    with Path(path).open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def check_installed_android(args):
    adb = [args.adb, "-s", args.android_serial]
    output = subprocess.check_output([*adb, "shell", "pm", "path", APP_ID], text=True)
    paths = output.splitlines()
    require(paths, f"No installed Android baseline for {APP_ID}")
    require(len(paths) == 1 and re.fullmatch(r"package:/[^\r\n]+/base\.apk", paths[0]),
            "Expected one installed base.apk for a standalone APK upgrade; check the original distribution")
    with tempfile.TemporaryDirectory(prefix="field-apk-") as directory:
        installed = Path(directory) / "base.apk"
        subprocess.run([*adb, "pull", paths[0].removeprefix("package:"), str(installed)],
                       check=True, stdout=subprocess.DEVNULL)
        report = check_android(args, installed)
    with args.android_report.open("x", encoding="utf-8") as stream:
        stream.write(json.dumps(report, indent=2) + "\n")


def inspect_ipa(ipa, device_udid):
    with tempfile.TemporaryDirectory(prefix="field-ipa-") as extracted:
        subprocess.run(["ditto", "-x", "-k", str(ipa.resolve()), extracted], check=True)
        apps = list((Path(extracted) / "Payload").glob("*.app"))
        require(len(apps) == 1, "IPA must contain one top-level app")
        app = apps[0]
        with (app / "Info.plist").open("rb") as stream:
            info = plistlib.load(stream)
        require(info.get("CFBundleIdentifier") == APP_ID, "Built iPhone bundle ID changed")
        require(info.get("CFBundleSupportedPlatforms") == ["iPhoneOS"], "IPA requires a device build")
        subprocess.run(["codesign", "--verify", "--deep", "--strict", "-R", "anchor apple generic", app],
                       check=True)
        signed = plistlib.loads(subprocess.check_output(
            ["codesign", "--display", "--entitlements", "-", "--xml", app]
        ))
        profile = plistlib.loads(subprocess.check_output(
            ["security", "cms", "-D", "-i", app / "embedded.mobileprovision"]
        ))
        subprocess.run(["codesign", "--display", "--extract-certificates=codesign", app], cwd=extracted, check=True)
        certificate = (Path(extracted) / "codesign0").read_bytes()
        require(certificate in profile.get("DeveloperCertificates", []),
                "Provisioning profile does not authorize the signing certificate")
        team = signed.get("com.apple.developer.team-identifier")
        app_identifier = signed.get("application-identifier", "")
        allowed_identifier = profile["Entitlements"]["application-identifier"]
        if allowed_identifier.endswith(".*"):
            identifier_allowed = app_identifier.startswith(allowed_identifier[:-1])
        else:
            identifier_allowed = app_identifier == allowed_identifier
        require(team and team in profile.get("TeamIdentifier", []), "Profile does not authorize signing team")
        expected_identifiers = {f"{prefix}.{APP_ID}" for prefix in profile.get("ApplicationIdentifierPrefix", [])}
        require(app_identifier in expected_identifiers and identifier_allowed,
                "Profile does not authorize signed app identifier")
        require(profile["ExpirationDate"] > datetime.now(timezone.utc).replace(tzinfo=None), "Provisioning profile expired")
        require(device_udid.casefold() in {device.casefold() for device in profile.get("ProvisionedDevices", [])},
                "Provisioning profile does not list the target iPhone")
    return {
        "bundleId": APP_ID,
        "applicationIdentifier": app_identifier,
        "teamIdentifier": team,
        "version": info["CFBundleShortVersionString"],
        "build": info["CFBundleVersion"],
        "ipaSha256": file_sha256(ipa),
        "signingCertificateSha256": hashlib.sha256(certificate).hexdigest(),
    }


def build_version(build):
    require(re.fullmatch(r"[0-9]+(?:\.[0-9]+){0,2}", build), "Expected a numeric iPhone build number")
    parts = tuple(map(int, build.split(".")))
    return parts + (0,) * (3 - len(parts))


def check_iphone_pair(args):
    previous = inspect_ipa(args.previous_ipa, args.iphone_udid)
    candidate = inspect_ipa(args.candidate_ipa, args.iphone_udid)
    for field in ("teamIdentifier", "applicationIdentifier"):
        require(previous[field] == candidate[field], f"iPhone signing identity differs ({field})")
    require(build_version(candidate["build"]) > build_version(previous["build"]),
            "Built iPhone upgrade version must increase")
    report = {"check": "signed-ipa-preflight", "previous": previous, "candidate": candidate}
    with args.iphone_report.open("x", encoding="utf-8") as stream:
        stream.write(json.dumps(report, indent=2) + "\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apk")
    parser.add_argument("--aapt2", default="aapt2")
    previous_android = parser.add_mutually_exclusive_group()
    previous_android.add_argument("--previous-apk")
    previous_android.add_argument("--android-serial", help="Read the installed standalone APK from this device")
    parser.add_argument("--android-report", type=Path, help="Write installed Android preflight evidence")
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--apksigner", default="apksigner")
    parser.add_argument("--apple-info-plist", type=Path)
    parser.add_argument("--previous-ipa", type=Path)
    parser.add_argument("--candidate-ipa", type=Path)
    parser.add_argument("--iphone-udid")
    parser.add_argument("--iphone-report", type=Path)
    args = parser.parse_args()
    iphone_options = (args.previous_ipa, args.candidate_ipa, args.iphone_udid, args.iphone_report)
    if any(iphone_options) and not all(iphone_options):
        parser.error("--previous-ipa, --candidate-ipa, --iphone-udid and --iphone-report are required together")
    if (args.previous_apk or args.android_serial) and not args.apk:
        parser.error("--previous-apk and --android-serial require --apk")
    if bool(args.android_serial) != bool(args.android_report):
        parser.error("--android-serial and --android-report are required together")

    check_source()
    if args.android_serial:
        check_installed_android(args)
    elif args.apk:
        check_android(args, args.previous_apk)
    if args.apple_info_plist:
        with args.apple_info_plist.open("rb") as stream:
            plist = plistlib.load(stream)
        require(plist.get("CFBundleIdentifier") == APP_ID, "Built Apple bundle ID changed")
        require(plist.get("CFBundleDisplayName") == APP_TITLE, "Built Apple app title changed")
        require(int(plist["CFBundleVersion"].split(".")[0]) > LEGACY_VERSION, "Built Apple upgrade version must increase")
    if args.candidate_ipa:
        check_iphone_pair(args)
    print("Honua Field upgrade identity checks passed.")


if __name__ == "__main__":
    main()
