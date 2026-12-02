#!/usr/bin/env python3
"""Qualify one published-workbook upgrade on a physical AWS iPhone."""
import argparse
import base64
import importlib
import json
import os
import re
import subprocess
import sys
import time
from contextlib import suppress
from datetime import UTC, datetime
from pathlib import Path
from xml.etree import ElementTree

import boto3
from appium import webdriver
from appium.options.ios import XCUITestOptions
from appium.webdriver.client_config import AppiumClientConfig
from appium.webdriver.common.appiumby import AppiumBy
from selenium.common.exceptions import WebDriverException

farm_tools = importlib.import_module("run-devicefarm-smoke")
BUNDLE = "io.honua.collect"
DOCUMENTS = f"@{BUNDLE}:documents/"
SCRIPTS = Path(__file__).resolve().parent


class Screen:
    def __init__(self, driver):
        self.driver = driver

    def find(self, label, *, index=0):
        # XCUITest accessibilityIdentifier and visible label can differ.
        pattern = json.dumps(label)
        matches = self.driver.find_elements(
            AppiumBy.IOS_PREDICATE, f"(name == {pattern} OR label == {pattern} OR value == {pattern}) AND visible == 1")
        height = self.driver.get_window_size()["height"]
        visible = [e for e in matches if 0 < e.rect["y"] + e.rect["height"] / 2 < height]
        return visible[index] if index < len(visible) else None

    def seek(self, label, *, index=0, scroll=False, timeout=25):
        deadline = time.monotonic() + timeout
        direction = "up"
        previous = None
        while time.monotonic() < deadline:
            element = self.find(label, index=index)
            if element is not None:
                return element
            if scroll:
                # Repeat rows and the capture actions can be on opposite sides of the viewport.
                source = self.driver.page_source
                if source == previous:
                    direction = "down" if direction == "up" else "up"
                previous = source
                self.driver.execute_script("mobile: swipe", {"direction": direction})
            else:
                time.sleep(.5)
        raise TimeoutError(f"Field did not show {label!r} (index {index})")

    def tap(self, label, **options):
        rect = self.seek(label, **options).rect
        self.driver.execute_script("mobile: tap", {"x": int(rect["x"] + rect["width"] / 2),
                                                 "y": int(rect["y"] + rect["height"] / 2)})

    def wait_text(self, pattern, *, timeout=45, location_permission=False):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            if location_permission:
                self.accept_permission(("Allow While Using App", "Allow Once"))
            for node in ElementTree.fromstring(self.driver.page_source).iter():
                if node.get("visible") == "true":
                    for attribute in ("label", "value"):
                        value = node.get(attribute, "")
                        if re.fullmatch(pattern, value):
                            return value
            time.sleep(.5)
        raise TimeoutError(f"Field did not show {pattern!r}")

    def finish_entry(self):
        if self.find("Done"):
            self.tap("Done")
        elif self.driver.is_keyboard_shown():
            self.driver.hide_keyboard()

    def accept_permission(self, choices):
        with suppress(WebDriverException):
            buttons = self.driver.execute_script("mobile: alert", {"action": "getButtons"})
            allow = next((s for s in choices if s in buttons), None)
            if allow:
                self.driver.execute_script("mobile: alert", {"action": "accept", "buttonLabel": allow})

    def until_permission_granted(self, *next_labels):
        deadline = time.monotonic() + 65
        while time.monotonic() < deadline:
            for label in next_labels:
                if self.find(label):
                    return label
            self.accept_permission(("Allow While Using App", "Allow Once", "Allow", "OK"))
            time.sleep(.6)
        raise TimeoutError(f"Did not reach any of {next_labels!r} after requesting permission")


def capture(screen, name):
    screen.tap("NewInspectionBtn")
    name_field = screen.seek("name")
    name_field.click()
    name_field.send_keys(name)
    screen.finish_entry()
    screen.tap("choice_Open")
    screen.tap("choice_Closed")
    screen.tap("Add photo", scroll=True)
    screen.tap("Take photo")
    screen.until_permission_granted("PhotoCapture")
    screen.tap("PhotoCapture")
    screen.tap("Use Photo")
    # Older installed baselines prompt for markup before attaching the photo.
    if screen.until_permission_granted("Skip", "1 attached") == "Skip":
        screen.tap("Skip")
    screen.seek("1 attached", scroll=True)
    screen.tap("Capture current location", scroll=True)
    point = screen.wait_text(r"-?\d+\.\d+,\s*-?\d+\.\d+.*", timeout=45, location_permission=True)
    latitude, longitude = re.match(r"(-?\d+\.\d+),\s*(-?\d+\.\d+)", point).groups()
    screen.tap("Add", scroll=True)
    screen.tap("Add", scroll=True)
    note = screen.seek("note", index=1, scroll=True)
    note.click()
    note.clear()
    note.send_keys("Offline visit two")
    screen.finish_entry()
    screen.tap("Save draft", scroll=True)
    screen.wait_text(r"Draft saved\. Open Records to continue\.")
    screen.tap("Records")
    screen.wait_text(r"Drafts 1 · Outbox 0 · Conflicts 0 · Sent 0")
    return latitude, longitude


def submit_draft(screen, *, legacy):
    screen.tap("Draft")
    if legacy:
        screen.tap("Open draft")
    screen.seek("1 attached", scroll=True)
    screen.seek("Offline visit one", scroll=True)
    screen.seek("Offline visit two", scroll=True)
    screen.tap("Submit", scroll=True)
    screen.wait_text(r"Drafts 0 · Outbox 1 · Conflicts 0 · Sent 0")


def retry_legacy(screen, failed):
    screen.tap("Records")
    row = screen.wait_text(r"Failed — .+") if failed else "Ready to send"
    screen.tap(row)
    screen.tap("Retry")
    screen.tap("OK", timeout=50)


def photo_hash(driver):
    raw = driver.pull_file(DOCUMENTS + "honua-captured-attachment.sha256")
    digest = base64.b64decode(raw, validate=True).decode("ascii").strip()
    if not re.fullmatch("[a-f0-9]{64}", digest):
        raise ValueError("Invalid device photo digest")
    return digest


def run(args):
    server_revision = (SCRIPTS / "fixtures/server-revision.txt").read_text().strip()
    if os.environ.get("HONUA_E2E_SERVER_REVISION") != server_revision:
        raise ValueError("Set HONUA_E2E_SERVER_REVISION to the checked-out, pinned fixture revision")
    for archive in (args.baseline, args.candidate):
        if archive.suffix != ".ipa" or not re.fullmatch(r"[0-9a-f]{40}", archive.stem):
            raise ValueError("Use revision-named device IPAs from the verified workflow artifact")
    if args.baseline.stem == args.candidate.stem:
        raise ValueError("Select two distinct source revisions")
    args.output.mkdir(parents=True, exist_ok=False)
    farm = boto3.client("devicefarm", region_name="us-west-2")
    old, new = (farm_tools.read_device_build(p) for p in (args.baseline, args.candidate))
    if new <= old:
        raise ValueError("Candidate CFBundleVersion must increase")
    device = farm.get_device(arn=args.device_arn)["device"]
    if device["platform"] != "IOS" or "iPhone" not in device["name"] or "Simulator" in device["name"]:
        raise ValueError("Select a physical iPhone")
    state = args.fixture_control
    offline, lose, withheld = [state / n for n in ("offline", "lose-receipt", "withheld")]
    if not state.is_dir() or any(p.exists() for p in (offline, lose, withheld)):
        raise ValueError("Use a fresh, online fixture with version 1")
    name = "Physical" + args.scenario.title() + datetime.now(UTC).strftime("%y%m%d%H%M%S")
    report = {"outcome": "failed", "scenario": args.scenario, "device": device["name"], "os": device["os"],
              "deviceArn": args.device_arn, "serverRevision": server_revision, "baselineBuild": old, "candidateBuild": new,
              "baselineRevision": args.baseline.stem, "candidateRevision": args.candidate.stem}
    driver = session = None
    try:
        previous, report["baselineSha256"] = farm_tools.upload_app(farm, args.baseline, args.project_arn, android=False)
        candidate, report["candidateSha256"] = farm_tools.upload_app(farm, args.candidate, args.project_arn, android=False)
        session = farm.create_remote_access_session(projectArn=args.project_arn, deviceArn=args.device_arn,
            appArn=previous, name="Field published workbook " + args.scenario)["remoteAccessSession"]["arn"]
        report["sessionArn"] = session
        running = farm_tools.ready(lambda: farm.get_remote_access_session(arn=session)["remoteAccessSession"], "RUNNING", 480)
        options = XCUITestOptions()
        options.no_reset = True
        options.new_command_timeout = 120
        driver = webdriver.Remote(options=options, client_config=AppiumClientConfig(
            remote_server_addr=running["endpoints"]["remoteDriverEndpoint"], timeout=90))
        config = json.dumps({"demo": {"apiKey": args.worker_key.read_text().strip()}}).encode()
        farm_tools.wait_for_ios_build(driver, old)
        if driver.query_app_state(BUNDLE) >= 3:
            driver.terminate_app(BUNDLE)
        driver.push_file(DOCUMENTS + "appsettings.local.json", base64.b64encode(config).decode())
        farm_tools.check_ios_build(driver, old, args.output / "baseline.png")
        screen = Screen(driver)
        screen.tap("DownloadFormBtn", timeout=60)
        screen.wait_text(r"Loaded .* \(version 1\)\.")
        offline.touch()
        driver.terminate_app(BUNDLE)
        driver.activate_app(BUNDLE)
        report["phase"] = "baseline offline capture"
        latitude, longitude = capture(screen, name)
        digest = photo_hash(driver)
        report.update(capturedLatitude=float(latitude), capturedLongitude=float(longitude), attachmentSha256=digest)
        if args.scenario == "outbox":
            submit_draft(screen, legacy=False)
        identifier = screen.wait_text("[a-f0-9]{32}")
        report["recordId"] = identifier
        driver.save_screenshot(str(args.output / "before-upgrade.png"))
        driver.terminate_app(BUNDLE)
        version = subprocess.check_output([SCRIPTS / "publish-next-inspection-version.sh", str(args.server_port),
                                           "1", args.admin_key], text=True).strip()
        if version != "2":
            raise RuntimeError("Fixture did not publish version 2")
        report["phase"] = "same-session install"
        farm.install_to_remote_access_session(remoteAccessSessionArn=session, appArn=candidate)
        farm_tools.check_ios_build(driver, new, args.output / "candidate.png")
        screen.tap("Records")
        screen.wait_text(f"Drafts {int(args.scenario == 'draft')} · Outbox {int(args.scenario == 'outbox')} · Conflicts 0 · Sent 0")
        screen.wait_text(re.escape(identifier))
        if photo_hash(driver) != digest:
            raise RuntimeError("Captured photo digest changed across upgrade")
        if args.scenario == "draft":
            submit_draft(screen, legacy=True)
        screen.tap("Sync")
        screen.wait_text(r"Outbox 1 .*")
        lose.touch()
        offline.unlink()
        report["phase"] = "lose accepted receipt"
        if args.scenario == "outbox":
            retry_legacy(screen, False)
        else:
            screen.tap("Sync now")
            screen.wait_text(r"Outbox 1 .* Failed 1", timeout=100)
        if not withheld.exists():
            raise RuntimeError("Server did not accept a submission before the lost reply")
        driver.terminate_app(BUNDLE)
        driver.activate_app(BUNDLE)
        screen.tap("Sync")
        screen.wait_text(r"Outbox 1 .*")
        lose.unlink()
        report["phase"] = "idempotent retry"
        if args.scenario == "outbox":
            retry_legacy(screen, True)
            screen.tap("Sync")
        else:
            screen.tap("Sync now")
        screen.wait_text(r"Outbox 0 .* Sent 1 .*")
        driver.save_screenshot(str(args.output / "sent.png"))
        subprocess.run([sys.executable, SCRIPTS / "assert-field-record.py", "--server", f"http://127.0.0.1:{args.server_port}",
            "--api-key-file", args.admin_key, "--name", name, "--version", "1", "--latest-version", "2",
            "--status", "open", "--status", "closed", "--total", "2", "--repeat-note", "Offline visit one",
            "--repeat-note", "Offline visit two", "--latitude=" + latitude, "--longitude=" + longitude,
            "--attachment-sha256", digest, "--expected-idempotency-key", identifier,
            "--report", args.output / "server-readback.json"], check=True,
            env={**os.environ, "GITHUB_SHA": args.candidate.stem})
        report["outcome"] = "passed"
    finally:
        if driver:
            if report["outcome"] != "passed":
                with suppress(Exception):
                    driver.save_screenshot(str(args.output / "failure.png"))
                    (args.output / "failure.xml").write_text(driver.page_source)
            with suppress(Exception):
                driver.quit()
        try:
            if session:
                farm.stop_remote_access_session(arn=session)
        finally:
            offline.unlink(missing_ok=True)
            lose.unlink(missing_ok=True)
            (args.output / "device.json").write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project-arn", required=True)
    parser.add_argument("--device-arn", required=True)
    parser.add_argument("--scenario", choices=["draft", "outbox"], required=True)
    parser.add_argument("--server-port", type=int, required=True)
    for arg in ("baseline", "candidate", "fixture-control", "worker-key", "admin-key", "output"):
        parser.add_argument("--" + arg, type=Path, required=True)
    run(parser.parse_args())
