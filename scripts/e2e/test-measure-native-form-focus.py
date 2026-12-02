import json
from pathlib import Path
import runpy
import unittest
from unittest.mock import Mock, patch
import xml.etree.ElementTree as ET

driver = runpy.run_path(str(Path(__file__).with_name("measure-native-form-focus.py")))


def focus(field, **overrides):
    return {"type": "TYPE_VIEW_ACCESSIBILITY_FOCUSED", "package": driver["PACKAGE"],
            "id": "io.honua.collect:id/" + field, "class": "android.widget.EditText", **overrides}


def measure(*events):
    return driver["summarize"]("\n".join(json.dumps(event) for event in events))


class FocusTests(unittest.TestCase):
    def test_reverse_gesture_retraces_the_path_to_the_invalid_editor(self):
        paths = []
        for forward in (True, False):
            device = Mock()
            device.adb.return_value = b"OK\n"
            with patch("time.sleep"):
                driver["swipe"](device, [(10, 410), (20, 820)], 5, forward=forward)
            paths.append([int(frame.split(":")[-1]) for call in device.adb.call_args_list
                          for frame in call.args if frame.startswith("3:53:")])
        self.assertEqual([110, 150, 190, 230, 270, 310], paths[0])
        self.assertEqual(list(reversed(paths[0])), paths[1])

    def test_setup_retries_dropped_shutter_only_on_live_camera_then_returns_to_field(self):
        camera = "com.android.camera2"
        device = Mock()
        device.bounds.side_effect = lambda node: (int(node.get("x")), 0, int(node.get("x")), 10)

        def screen(predicate, description, **options):
            def observe(package, *buttons):
                root = ET.Element("hierarchy")
                for name, enabled, x in buttons:
                    ET.SubElement(root, "node", {"package": package, "resource-id": f"{package}:id/{name}",
                                                 "enabled": enabled, "x": str(x)})
                return predicate(root)

            shutter = ("shutter_button", "true", 10)
            confirm = ("done_button", "true", 20)
            self.assertIsNone(observe("another.camera", shutter))
            self.assertIsNone(observe(camera, ("shutter_button", "false", 2)))
            self.assertIsNone(observe(camera, shutter))
            self.assertIsNone(observe(camera, shutter))
            self.assertIsNone(observe(camera, shutter))
            self.assertIsNone(observe(camera, shutter, confirm))
            self.assertIsNone(observe(camera, shutter))
            self.assertTrue(observe(driver["PACKAGE"], ("site_name", "true", 30)))

        device.screen.side_effect = screen
        with patch("time.monotonic", side_effect=[10, 11, 14, 15]):
            driver["capture_setup_photo"](device, camera)
        self.assertEqual([("input", "tap", x, "5") for x in ("10", "10", "20")],
                         [call.args for call in device.shell.call_args_list])

    def test_order_rejects_traversal_that_wraps_or_skips_photo_actions(self):
        actions = list(driver["PHOTO_ACTIONS"])

        def observed(sequence):
            rows = [{"photoTraversal": True}, *(focus("", description=name) for name in sequence)]
            return driver["observed_photo_actions"]("\n".join(map(json.dumps, rows)))

        self.assertEqual(actions, observed(["Remove Photo 1", *actions]))
        for wrong in (actions[0:2] + actions, [*actions[1:]], actions[:3] + actions[4:],
                      actions[:2] + [actions[3], actions[2]] + actions[4:]):
            with self.assertRaises(RuntimeError):
                observed(wrong)

    def test_snapshots_require_targeted_dialog_and_native_error_transition(self):
        matches = driver["snapshot_matches"]
        dialog = dict(package=driver["PACKAGE"], snapshot="remove-photo-2", dialogTitle="Remove attachment",
                      dialogMessage="Remove Photo 2?", hasRemove=True, hasCancel=True)
        self.assertTrue(matches(dialog, "remove-photo-2"))
        for override in ({"dialogMessage": "Remove Photo 1?"}, {"hasCancel": False}, {"package": "android"}):
            self.assertFalse(matches(dialog | override, "remove-photo-2"))
        status = dict(package=driver["PACKAGE"], snapshot="missing-status", requiredError=True, statusValue="")
        self.assertTrue(matches(status, "missing-status"))
        corrected = status | dict(snapshot="resolved-status", statusValue="New", requiredError=False)
        self.assertTrue(matches(corrected, "resolved-status"))
        self.assertFalse(matches(corrected | {"requiredError": True}, "resolved-status"))
        self.assertFalse(matches(corrected | {"statusValue": ""}, "resolved-status"))

    def test_notification_grant_only_for_reported_ungranted_runtime_permission(self):
        needs = driver["needs_notification_grant"]
        permission = driver["NOTIFICATIONS"]
        self.assertTrue(needs("    " + permission + ": granted=false, flags=[ ]"))
        for other in (permission, permission + ": granted=true, flags=[]", ""):
            self.assertFalse(needs(other))

    def test_first_run_requires_field_window_to_hold_actual_input_focus(self):
        device, receipt = Mock(), Mock()
        app = driver["PACKAGE"] + "/.Main"
        other = "mCurrentFocus=Window{abc u0 com.android.permissioncontroller/.Prompt}"
        field = f"mCurrentFocus=Window{{abc u0 {app}}}"
        states = iter([other + "\nmFocusedApp=" + app, field, other, field, field])
        device.shell.side_effect = lambda *args: next(states) if args[0] == "dumpsys" else ""
        with patch("time.sleep"):
            driver["focus_prepared_form"](device, app, receipt)
        self.assertEqual(5, receipt.write_text.call_count)
        self.assertIn(("am", "start", "--activity-reorder-to-front", "-n", app),
                      [c.args for c in device.shell.call_args_list])

    def test_restart_uses_android_launcher_intent(self):
        device = Mock()
        driver["launch_from_home"](device, "app/.Main")
        device.shell.assert_called_once_with("am", "start", "-W", "-a", "android.intent.action.MAIN",
                                             "-c", "android.intent.category.LAUNCHER", "-n", "app/.Main")

    def test_second_photo_removal_requires_the_original_marked_photo_and_single_item(self):
        def tree(count, summary, package=driver["PACKAGE"]):
            root = ET.Element("hierarchy")
            for text in (f"{count} attached", summary):
                ET.SubElement(root, "node", {"package": package, "text": text})
            return root

        retained = driver["remaining_marked_photo"]
        summary = "Photo · 1600×1200 · 1 markup"
        self.assertEqual(summary, retained(tree(1, summary)))
        self.assertIsNone(retained(tree(2, summary)))
        self.assertIsNone(retained(tree(1, "Photo · 1600×1200")))
        self.assertIsNone(retained(tree(1, summary, "other.package")))

    def test_new_step_requires_fresh_focus_and_ignores_foreign_window(self):
        def last(*rows):
            return driver["focus_after"]("\n".join(json.dumps(row) for row in rows), "status")

        start = {"step": "status"}
        node = focus("status")
        self.assertEqual({}, last(node, start))
        self.assertEqual(node, last(start, node, {"swipe": 2}))
        self.assertEqual({}, last(start, node, focus("system", package="android")))
        self.assertEqual({}, last(start, node, {"step": "Submit"}))

    def test_only_a_focused_pending_record_identifies_the_submission(self):
        record = "bf0b3605e21b4c6f82df005e2b335f45"
        identify = driver["pending_record_id"]
        self.assertEqual(record, identify({"eventText": f"[{record}, Pending]"}))
        for text in (f"[{record}, Sent]", "[Pending]", "[Outbox 1]", f"[{record}, Pending, Other]"):
            self.assertIsNone(identify({"eventText": text}))

    def test_reads_touchscreen_axes_without_using_mouse_range(self):
        listing = """add device 1: /dev/input/event1
  name: mouse
  ABS_MT_POSITION_X : value 0, min 0, max 10
add device 2: /dev/input/event2
  name: virtio_input_multi_touch_1
  ABS_MT_POSITION_X : value 0, min 0, max 32767, fuzz 0
  ABS_MT_POSITION_Y : value 8, min 1, max 32767, fuzz 0
  ABS_MT_TRACKING_ID : value 0, min 0, max 65535
  input props:
    INPUT_PROP_DIRECT"""
        self.assertEqual([(0, 32767), (1, 32767)], driver["touch_axes"](listing))
        with self.assertRaises(RuntimeError):
            driver["touch_axes"](listing.replace("INPUT_PROP_DIRECT", "INPUT_PROP_POINTER"))

    def test_play_store_virtual_panels_must_agree_and_exclude_mouse(self):
        panel = """add device 2: /dev/input/event2
  name: "virtio_input_multi_touch_1"
  ABS_MT_POSITION_X : value 0, min 0, max 32767, fuzz 0
  ABS_MT_POSITION_Y : value 0, min 0, max 32767, fuzz 0
  ABS_MT_TRACKING_ID : value 0, min 0, max 65535
  input props:
    <none>
"""
        self.assertEqual([(0, 32767), (0, 32767)], driver["touch_axes"](panel + panel))
        with self.assertRaises(RuntimeError):
            driver["touch_axes"](panel + panel.replace("max 32767", "max 1000"))
        with self.assertRaises(RuntimeError):
            driver["touch_axes"](panel.replace("virtio_input_multi_touch_1", "mouse"))

    def test_inputs_receive_native_focus_with_labels(self):
        result = measure({"swipe": 1}, focus("site_name", label="Site name"), {"swipe": 2},
                         focus("status", **{"hint": "Status (required)", "class": "android.widget.Spinner"}))
        self.assertEqual([], result["missingInputs"])
        self.assertEqual(["site_name"], result["missingRequirement"])
        self.assertEqual([1, 2], [e["afterSwipe"] for e in result["fieldFocusEvents"]])

    def test_static_labels_and_user_values_do_not_prove_labelled_editor_focus(self):
        result = measure({"swipe": 1}, focus("site_name", text="Site name", eventText="[Site name]"),
                         focus("status", **{"class": "android.widget.TextView", "description": "Status"}))
        self.assertEqual(["site_name", "status"], result["missingInputs"])

    def test_requires_swipe_field_package_focus_and_correct_identity(self):
        result = measure(focus("site_name", label="Site name"), {"swipe": 1},
                         focus("status", package="android", label="Status"),
                         focus("status", type="TYPE_VIEW_FOCUSED", label="Status"),
                         focus("unrelated", label="Site name"))
        self.assertEqual(["site_name", "status"], result["missingInputs"])
        self.assertEqual(1, len(result["fieldFocusEvents"]))


if __name__ == "__main__":
    unittest.main()
