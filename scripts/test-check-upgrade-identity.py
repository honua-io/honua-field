#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc.
# SPDX-License-Identifier: Apache-2.0

"""Exercise signed IPA preflight validation without macOS or a connected iPhone."""

from datetime import datetime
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
