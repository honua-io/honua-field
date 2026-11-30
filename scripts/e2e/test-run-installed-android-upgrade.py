"""Regression tests for installed Android system dialog recovery."""
from pathlib import Path
import runpy
import sys
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import call, Mock, patch
import xml.etree.ElementTree as ET

Android = runpy.run_path(str(Path(__file__).with_name("run-installed-android-upgrade.py")))["Android"]


def hierarchy(title, package="android", action="android:id/aerr_wait"):
    root = ET.Element("hierarchy")
    ET.SubElement(root, "node", {"package": package, "resource-id": "android:id/alertTitle", "text": title})
    ET.SubElement(root, "node", {"package": package, "resource-id": action, "bounds": "[10,20][30,60]"})
    return root


class AndroidSystemDialogTests(unittest.TestCase):
    def setUp(self):
        self.device = Android("adb", "emulator")
        self.device.shell = Mock(return_value="1")

    def test_only_waits_once_on_a_verified_system_dialog(self):
        for title in ("Pixel Launcher isn't responding", "System UI isn't responding"):
            with self.subTest(title=title):
                self.setUp()
                root = hierarchy(title)
                self.assertTrue(self.device.recover_system_anr(root))
                self.assertEqual(self.device.shell.call_args_list, [
                    call("getprop", "ro.kernel.qemu"), call("input", "tap", "20", "40"),
                ])
                with self.assertRaisesRegex(RuntimeError, "Repeated Android emulator ANR"):
                    self.device.recover_system_anr(root)
                self.assertEqual(self.device.shell.call_count, 2)

    def test_screen_checks_the_app_after_waiting_for_system_ui(self):
        expected = ET.Element("hierarchy")
        ET.SubElement(expected, "node", {"package": "io.honua.collect", "text": "Capture"})
        self.device.adb = Mock(side_effect=[
            ET.tostring(hierarchy("System UI isn't responding")),
            ET.tostring(expected),
        ])
        predicate = Mock(return_value="Capture")

        with patch.object(self.device.screen.__func__.__globals__["time"], "sleep"):
            self.assertEqual(self.device.screen(predicate, "Capture"), "Capture")

        predicate.assert_called_once()
        self.assertEqual(predicate.call_args.args[0].find("node").get("text"), "Capture")

    def test_field_anr_fails_without_dismissing(self):
        with self.assertRaisesRegex(RuntimeError, "Unexpected Android ANR: Honua Field"):
            self.device.recover_system_anr(hierarchy("Honua Field isn't responding"))
        self.device.shell.assert_not_called()

    def test_physical_device_anr_fails_without_dismissing(self):
        self.device.shell.return_value = "0"
        with self.assertRaisesRegex(RuntimeError, "Android ANR on a physical device"):
            self.device.recover_system_anr(hierarchy("System UI isn't responding"))
        self.device.shell.assert_called_once_with("getprop", "ro.kernel.qemu")

    def test_similar_text_without_android_control_is_not_handled(self):
        for root in (hierarchy("System UI isn't responding", "io.honua.collect"),
                     hierarchy("System UI isn't responding", action="")):
            self.assertFalse(self.device.recover_system_anr(root))
        self.device.shell.assert_not_called()


class AndroidBasemapPreparationTests(unittest.TestCase):
    def test_rejects_a_physical_device_before_preparation_without_explicit_serial(self):
        basemap_script = Path(__file__).with_name("run-installed-android-basemap.py")
        with patch.dict(sys.modules, {"PIL": SimpleNamespace(Image=None)}):
            basemap_main = runpy.run_path(str(basemap_script))["main"]

        for value in ("0", ""):
            with self.subTest(value=value), TemporaryDirectory() as report:
                device = Mock()
                device.shell.return_value = value
                android = Mock(return_value=device)
                args = [str(basemap_script), "--adb", "adb", "--previous", "old.apk",
                        "--candidate", "new.apk", "--report", report, "--profile", "pixel_c"]
                with patch.object(sys, "argv", args), patch.dict(basemap_main.__globals__, Android=android):
                    with self.assertRaisesRegex(RuntimeError, "Use a disposable Android emulator"):
                        basemap_main()
                android.assert_called_once_with("adb", "emulator-5554")
                device.shell.assert_called_once_with("getprop", "ro.kernel.qemu")


if __name__ == "__main__":
    unittest.main()
