#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc.
# SPDX-License-Identifier: Apache-2.0

"""Exercise installed Android and signed iPhone preflights without personal devices."""

from datetime import datetime
import hashlib
import json
from pathlib import Path
import plistlib
import runpy
import subprocess
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch


check = runpy.run_path(str(Path(__file__).with_name("check-upgrade-identity.py")))
APP_ID = check["APP_ID"]
DEVICE_UDID = "test-phone-udid"


class AndroidInstalledPreflightTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        self.args = SimpleNamespace(
            apk=root / "candidate.apk", adb="adb", aapt2="aapt2", apksigner="apksigner",
            android_serial="private-serial", android_report=root / "receipt.json",
        )
        self.args.apk.write_bytes(b"candidate")
        self.device_path = "/data/app/private-path/base.apk"
        self.paths = f"package:{self.device_path}\n"
        self.installed_id = APP_ID
        self.installed_version = 4
        self.installed_cert = "ab" * 32
        self.candidate_cert = self.installed_cert
        self.addCleanup(patch.stopall)
        patch.object(subprocess, "run", side_effect=self.pull).start()
        patch.object(subprocess, "check_output", side_effect=self.read_command).start()

    def pull(self, command, *, check, stdout):
        self.assertEqual(command[:-1], ["adb", "-s", self.args.android_serial, "pull", self.device_path])
        self.assertTrue(check)
        self.assertEqual(stdout, subprocess.DEVNULL)
        Path(command[-1]).write_bytes(b"installed")

    def read_command(self, command, *, text):
        self.assertTrue(text)
        if command[0] == "adb":
            self.assertEqual(command, ["adb", "-s", self.args.android_serial, "shell", "pm", "path", APP_ID])
            return self.paths
        candidate = command[-1] == self.args.apk
        if command[:3] == ["aapt2", "dump", "badging"]:
            package, version = (APP_ID, 5) if candidate else (self.installed_id, self.installed_version)
            return (f"package: name='{package}' versionCode='{version}'\n"
                    f"application-label:'{check['APP_TITLE']}'\n"
                    f"launchable-activity: name='{check['ANDROID_LAUNCHER']}'\n")
        if command[:3] == ["aapt2", "dump", "xmltree"]:
            return ("  E: queries (line=1)\n    E: intent (line=2)\n      E: action (line=3)\n"
                    '        A: http://schemas.android.com/apk/res/android:name(0x01010003)="android.media.action.IMAGE_CAPTURE"\n')
        self.assertEqual(command[:-1], ["apksigner", "verify", "--print-certs"])
        return f"Signer #1 certificate SHA-256 digest: {self.candidate_cert if candidate else self.installed_cert}\n"

    def test_receipt_identifies_verified_bytes_without_device_identifiers(self):
        check["check_installed_android"](self.args)
        receipt = json.loads(self.args.android_report.read_text())
        self.assertEqual(receipt, {
            "check": "installed-apk-preflight", "package": APP_ID,
            "signingCertificateSha256": [self.candidate_cert],
            "installed": {"versionCode": 4, "apkSha256": hashlib.sha256(b"installed").hexdigest()},
            "candidate": {"versionCode": 5, "apkSha256": hashlib.sha256(b"candidate").hexdigest()},
        })

    def test_unsupported_or_incompatible_baseline_does_not_produce_receipt(self):
        for key, value, error in (
            ("paths", "", "No installed"),
            ("paths", self.paths + "package:/data/app/private-path/split.apk\n", "standalone APK"),
            ("installed_id", "another.app", "application ID"),
            ("installed_version", 5, "must increase"),
            ("installed_version", 6, "must increase"),
            ("installed_cert", "ff" * 32, "certificates differ"),
        ):
            with self.subTest(value=value), patch.object(self, key, value):
                with self.assertRaisesRegex(SystemExit, error):
                    check["check_installed_android"](self.args)
                self.assertFalse(self.args.android_report.exists())

    def test_preserves_existing_receipt(self):
        self.args.android_report.write_text("existing receipt")
        with self.assertRaises(FileExistsError):
            check["check_installed_android"](self.args)
        self.assertEqual(self.args.android_report.read_text(), "existing receipt")


class IphonePreflightTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        self.args = SimpleNamespace(
            previous_ipa=root / "previous.ipa",
            candidate_ipa=root / "candidate.ipa",
            iphone_udid=DEVICE_UDID,
            iphone_report=root / "preflight.json",
        )
        self.args.previous_ipa.write_bytes(b"previous")
        self.args.candidate_ipa.write_bytes(b"candidate")
        self.candidate_team = "TESTTEAM"
        self.candidate_prefix = "TESTPREFIX"
        self.candidate_signed_prefix_suffix = ""
        self.candidate_build = "5.0"
        self.candidate_platform = "iPhoneOS"
        self.candidate_devices = [DEVICE_UDID.upper()]
        self.candidate_expiration = datetime(2099, 1, 1)
        self.candidate_signature_valid = True
        self.candidate_certificates = [b"test-cert"]
        self.addCleanup(patch.stopall)
        patch.object(subprocess, "run", side_effect=self.run_command).start()
        patch.object(subprocess, "check_output", side_effect=self.read_command).start()

    def run_command(self, command, *, check, cwd=None):
        if command[0] == "codesign":
            if "--extract-certificates=codesign" in command:
                (Path(cwd) / "codesign0").write_bytes(b"test-cert")
                return
            if command[-1].stem == "candidate" and not self.candidate_signature_valid:
                raise subprocess.CalledProcessError(1, ["codesign"])
            return
        self.assertEqual(command[:3], ["ditto", "-x", "-k"])
        ipa = Path(command[-2])
        app = Path(command[-1]) / "Payload" / f"{ipa.stem}.app"
        app.mkdir(parents=True)
        candidate = ipa.stem == "candidate"
        (app / "Info.plist").write_bytes(plistlib.dumps({
            "CFBundleIdentifier": APP_ID,
            "CFBundleSupportedPlatforms": [self.candidate_platform if candidate else "iPhoneOS"],
            "CFBundleShortVersionString": "1.0",
            "CFBundleVersion": self.candidate_build if candidate else "4.9",
        }))

    def read_command(self, command):
        app = Path(command[-1])
        if command[0] == "security":
            app = app.parent
        candidate = app.stem == "candidate"
        team = self.candidate_team if candidate else "TESTTEAM"
        prefix = self.candidate_prefix if candidate else "TESTPREFIX"
        signed_prefix_suffix = self.candidate_signed_prefix_suffix if candidate else ""
        entitlements = {
            "com.apple.developer.team-identifier": team,
            "application-identifier": f"{prefix}{signed_prefix_suffix}.{APP_ID}",
        }
        if command[0] == "codesign":
            return plistlib.dumps(entitlements)
        self.assertEqual(command[:4], ["security", "cms", "-D", "-i"])
        entitlements["application-identifier"] = f"{prefix}.*"
        return plistlib.dumps({
            "Entitlements": entitlements,
            "TeamIdentifier": [team],
            "ApplicationIdentifierPrefix": [prefix],
            "DeveloperCertificates": self.candidate_certificates if candidate else [b"test-cert"],
            "ProvisionedDevices": self.candidate_devices if candidate else [DEVICE_UDID],
            "ExpirationDate": self.candidate_expiration if candidate else datetime(2099, 1, 1),
        })

    def test_redacted_report_for_valid_pair(self):
        check["check_iphone_pair"](self.args)
        raw = self.args.iphone_report.read_text()
        report = json.loads(raw)
        self.assertEqual(report["candidate"]["build"], "5.0")
        self.assertEqual(len(report["candidate"]["ipaSha256"]), 64)
        self.assertNotIn(DEVICE_UDID, raw)

    def test_invalid_candidate_is_rejected(self):
        cases = (
            ("candidate_platform", "iPhoneSimulator", "device build"),
            ("candidate_devices", ["another-phone"], "does not list"),
            ("candidate_certificates", [b"wrong-cert"], "signing certificate"),
            ("candidate_expiration", datetime(2000, 1, 1), "expired"),
            ("candidate_team", "OTHERTEAM", "teamIdentifier"),
            ("candidate_prefix", "OTHERPREFIX", "applicationIdentifier"),
            ("candidate_signed_prefix_suffix", ".malformed", "does not authorize signed app identifier"),
            ("candidate_build", "4.9.0", "must increase"),
        )
        for attribute, value, message in cases:
            with self.subTest(attribute=attribute), patch.object(self, attribute, value):
                with self.assertRaisesRegex(SystemExit, message):
                    check["check_iphone_pair"](self.args)
                self.assertFalse(self.args.iphone_report.exists())

    def test_corrupt_signature_is_rejected(self):
        self.candidate_signature_valid = False
        with self.assertRaises(subprocess.CalledProcessError):
            check["check_iphone_pair"](self.args)
        self.assertFalse(self.args.iphone_report.exists())


if __name__ == "__main__":
    unittest.main()
