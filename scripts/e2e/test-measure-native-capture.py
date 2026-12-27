#!/usr/bin/env python3
"""Exercise the boundaries of the installed Field capture timing measurement."""
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import Mock, patch
from xml.etree import ElementTree

timing = runpy.run_path(str(Path(__file__).with_name("measure-native-capture.py")))
measurements, stages = timing["measurements"], timing["STAGES"]
token, pid = "test-trial", "6130"


def line(index, tag, message, process):
    return f"    31.{index * 1000:06d}  {process}  7654 I {tag:16s}: {message}"


def trace():
    lines = []
    for index, (tag, stage) in enumerate(stages):
        if tag == timing["INPUT"]:
            lines.append(line(index, tag, token + "-" + stage, "991"))
        else:
            lines.append(line(index, tag, stage, pid))
    return lines


class CaptureTimingTests(unittest.TestCase):
    def test_missed_home_tap_retries_only_at_the_live_demo_button(self):
        package = timing["PACKAGE"]
        home = ElementTree.fromstring(f'<hierarchy><node package="{package}" class="android.widget.Button" '
                                      'enabled="true" text="Sample Inspection Demo" bounds="[0,0][100,60]"/></hierarchy>')
        editor = ElementTree.fromstring(f'<hierarchy><node package="{package}" resource-id="{package}:id/site_name"/></hierarchy>')
        other = ElementTree.fromstring('<hierarchy><node package="camera" text="Sample Inspection Demo"/></hierarchy>')
        device = Mock()
        device.bounds.side_effect = timing["Android"].bounds

        def screen(locate, description, **kwargs):
            if description == "Sample Inspection Demo":
                return locate(home)
            for tree in (other, home, home, home, editor):
                if locate(tree) is True:
                    return True
            self.fail("The form was not recognized")

        device.screen.side_effect = screen
        with patch("time.monotonic", side_effect=[0, 1, 6, 6, 7]):
            timing["open_sample_form"](device)
        self.assertEqual([("input tap 50 30",), ("input", "tap", "50", "30")],
                         [call.args for call in device.shell.call_args_list])

    def test_native_input_requires_one_seeded_geotag_and_a_successful_run(self):
        device = Mock()
        point = "GPS 45.52000, -122.67000 (±5.0m, 0m alt)"
        tag = f"INSTRUMENTATION_RESULT: geotag={point}"
        success = "INSTRUMENTATION_CODE: -1"
        device.shell.return_value = f"{tag}\n{success}"
        self.assertEqual(point, timing["native_camera_entry"](device, "camera", token))
        for receipt in [success, f"{tag}\nINSTRUMENTATION_CODE: 0",
                        f"{tag}\n{tag}\n{success}", f"{tag.replace('45.52000', '45.52001')}\n{success}"]:
            device.shell.return_value = receipt
            with self.subTest(receipt=receipt), self.assertRaisesRegex(RuntimeError, "Native camera interaction"):
                timing["native_camera_entry"](device, "camera", token)

    def test_restored_record_ids_require_the_expected_field_outbox(self):
        header = "Outbox 2 · Conflicts 0 · Sent 0 · Failed 0"
        record_id = "ac12" * 8
        package = timing["PACKAGE"]
        root = ElementTree.fromstring(f'''<hierarchy><node package="{package}" text="{header}"/>
            <node package="{package}" text="{record_id}"/><node package="other" text="{'ff' * 16}"/>
            <node package="{package}" text="Pending"/></hierarchy>''')
        visible = timing["visible_outbox_ids"]
        self.assertEqual({record_id}, visible(root, header))
        root[0].set("text", "Outbox 1 · Conflicts 0 · Sent 0 · Failed 0")
        self.assertFalse(visible(root, header))

    def test_geotag_belongs_to_one_attached_photo_at_the_seeded_position(self):
        package = timing["PACKAGE"]
        point = "GPS 45.52000, -122.67000 (±5.0m, 0m alt)"
        root = ElementTree.fromstring(f"""
            <hierarchy><node package="{package}" text="1 attached"/>
            <node package="{package}" text="Photo · {point}"/></hierarchy>
        """)
        locate = timing["attached_photo_geotag"]
        self.assertEqual(point, locate(root))
        root[1].set("package", "camera")
        self.assertIsNone(locate(root))
        root[1].set("package", package)
        root[1].set("text", "Photo · GPS 45.52000, -122.67001")
        self.assertIsNone(locate(root))
        root[1].set("text", "Photo")
        self.assertIsNone(locate(root))
        root[1].set("text", f"Photo · {point}")
        root[0].set("text", "0 attached")
        self.assertIsNone(locate(root))

    def test_denied_permission_requires_an_attached_photo_without_gps(self):
        package = timing["PACKAGE"]
        root = ElementTree.fromstring(f'''<hierarchy><node package="{package}" text="1 attached"/>
            <node package="{package}" text="Photo"/><node>
            <node package="{package}" text="Photo · 100×100"/>
            <node package="{package}" text="Markup"/></node></hierarchy>''')
        summary = root[2][0]
        locate = timing["attached_photo_without_location"]
        self.assertEqual("Photo · 100×100", locate(root))
        summary.set("text", "Photo · GPS 45.52000, -122.67000")
        self.assertIsNone(locate(root))
        summary.set("text", "Photo")
        self.assertEqual("Photo", locate(root))
        root[0].set("text", "0 attached")
        self.assertIsNone(locate(root))

    def test_selects_picker_before_matching_field_label(self):
        root = ElementTree.fromstring("""
            <hierarchy>
                <node package="field" text="Status" bounds="[20,30][90,70]"/>
                <node package="field" resource-id="field:id/status" bounds="[20,80][90,120]"/>
            </hierarchy>
        """)
        device = Mock()
        device.bounds.side_effect = timing["Android"].bounds
        device.screen.side_effect = lambda locate, *args, **kwargs: locate(root)
        self.assertIs(timing["control"](device, ["status"], "field"), root[1])

    def test_clipped_markup_scrolls_before_tapping(self):
        root = ElementTree.fromstring("""
            <hierarchy><node package="field" scrollable="true" bounds="[0,200][1100,1492]">
                <node package="field" text="Markup" bounds="[619,1600][752,1492]"/>
            </node></hierarchy>""")
        device = Mock()
        device.bounds.side_effect = timing["Android"].bounds

        def screen(locate, *args, **kwargs):
            self.assertIsNone(locate(root))
            device.shell.assert_called_once_with("input", "swipe", "550", "1169", "550", "523", "320")
            root[0][0].set("bounds", "[619,1050][752,1120]")
            return locate(root)

        device.screen.side_effect = screen
        self.assertIs(timing["control"](device, ["Markup"], "field", scroll=True), root[0][0])

    def test_fixed_footer_is_a_sibling_of_vertical_form_inside_shell_pager(self):
        package = timing["PACKAGE"]
        root = ElementTree.fromstring(f"""
            <hierarchy><node package="{package}" class="android.widget.ScrollView" resource-id="{package}:id/navigation_layout" scrollable="false">
                <node package="{package}" class="android.widget.ScrollView" scrollable="true" resource-id="{package}:id/field_form_fields"/>
                <node package="{package}" class="android.widget.Button" text="Submit" enabled="true"/>
            </node></hierarchy>
        """)
        device = Mock()
        device.screen.side_effect = lambda locate, *args: self.assertIs(locate(root), True)
        device.bounds.side_effect = lambda node: (10, 70, 100, 120) if node.get("text") else (0, 0, 120, 70)
        device.adb.return_value = b""
        with tempfile.TemporaryDirectory() as directory:
            timing["record_footer"](device, Path(directory), "ready", enabled=True)
            pager = root[0]
            summary = ElementTree.SubElement(
                pager,
                "node",
                package=package,
                text="2 fields need attention: Site name, Status.",
            )
            button = pager[1]
            button.set("enabled", "false")
            timing["record_footer"](device, Path(directory), "empty", enabled=False)
            summary.set("text", "2 field(s) need attention.")
            device.screen.side_effect = lambda locate, *args: self.assertIsNone(locate(root))
            timing["record_footer"](device, Path(directory), "legacy", enabled=False)
            pager.remove(summary)
            button.set("enabled", "true")
            form = pager[0]
            resource_id = form.attrib.pop("resource-id")
            device.screen.side_effect = lambda locate, *args: self.assertIsNone(locate(root))
            timing["record_footer"](device, Path(directory), "missing", enabled=True)
            form.set("resource-id", resource_id)
            device.screen.side_effect = lambda locate, *args: self.assertIs(locate(root), True)
            pager.remove(button)
            pager[0].append(button)
            with self.assertRaisesRegex(RuntimeError, "inside the scrolling form"):
                timing["record_footer"](device, Path(directory), "ready", enabled=True)

    def test_same_process_and_trial_use_device_timestamps(self):
        lines = trace()
        lines[2:2] = [line(2, timing["APP"], "outbox-saved", "8123"),
                       line(2, timing["INPUT"], "another-trial-submit", "991")]
        result = measurements("\n".join(lines), token, pid)
        self.assertEqual(8, result["shutterToDurableOutboxMs"])
        self.assertEqual(1, result["jpegReadyToPhotoAttachedMs"])
        self.assertEqual(2, result["submitToDurableOutboxMs"])
        self.assertEqual(1, result["submissionPersistenceMs"])

    def test_requires_one_complete_ordered_sequence(self):
        lines = trace()
        for invalid in [lines[:-2] + lines[-1:], lines[:4] + lines[3:],
                        lines[:1] + lines[2:3] + lines[1:2] + lines[3:]]:
            with self.subTest(trace=invalid), self.assertRaisesRegex(ValueError, "stages"):
                measurements("\n".join(invalid), token, pid)

    def test_rejects_backwards_time(self):
        lines = trace()
        lines[3] = lines[3].replace("31.003000", "31.001999")
        with self.assertRaisesRegex(ValueError, "backwards"):
            measurements("\n".join(lines), token, pid)


if __name__ == "__main__":
    unittest.main()
