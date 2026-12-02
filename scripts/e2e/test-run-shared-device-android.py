#!/usr/bin/env python3
"""Verify the signed-out screen and the identity checks used during a worker switch."""
from email.message import Message
from pathlib import Path
import runpy
from types import SimpleNamespace
import unittest
from xml.etree import ElementTree


gate = runpy.run_path(str(Path(__file__).with_name("run-shared-device-android.py")))


class SharedDeviceTests(unittest.TestCase):
    def test_observer_counts_all_supported_credentials_in_signed_out_window(self):
        pilot = gate["pilot"]
        path = pilot["DEPLOYMENT_PREFIX"] + pilot["TASKS_ROUTE"]
        headers = Message()
        self.assertFalse(pilot["carries_credentials"](path, headers))
        self.assertTrue(pilot["carries_credentials"](pilot["DEPLOYMENT_PREFIX"] + pilot["TOKEN_ROUTE"], headers))
        for name in ("authorization", "x-api-key"):
            with self.subTest(name=name):
                headers[name] = "fixture"
                self.assertTrue(pilot["carries_credentials"](path, headers))
                del headers[name]

    def test_sign_out_requires_two_empty_fields_and_enabled_sign_in(self):
        package = gate["PACKAGE"]
        screen = ElementTree.fromstring(f"""
            <hierarchy>
                <node package="{package}" class="android.widget.EditText" text="Username"/>
                <node package="{package}" class="android.widget.EditText" text="API key / token"/>
                <node package="{package}" class="android.widget.Button" text="Sign in" enabled="true"/>
            </hierarchy>""")
        self.assertIs(gate["signed_out"](screen), True)
        for index, attribute, value in [(0, "text", "old-worker"), (1, "text", "••••"),
                                        (2, "enabled", "false"), (2, "text", "Sign out")]:
            with self.subTest(value=value):
                previous = screen[index].get(attribute)
                screen[index].set(attribute, value)
                self.assertIsNone(gate["signed_out"](screen))
                screen[index].set(attribute, previous)
        ElementTree.SubElement(screen, "node", {"package": package, "text": "Signed in as old-worker."})
        self.assertIsNone(gate["signed_out"](screen))

    def test_switch_requires_the_verified_personal_identity_and_exact_assignment(self):
        fixture = SimpleNamespace(assignee="crew", personal_actor="worker-b", task="b", allow_other_assignments=True)
        profile = {"actorId": "crew", "personalActorId": "worker-b"}
        self.assertTrue(gate["pilot"]["has_named_profile"](profile, fixture))
        self.assertFalse(gate["pilot"]["has_named_profile"](profile | {"personalActorId": "worker-a"}, fixture))
        target = {"taskId": "b", "assignee": "crew"}
        previous = {"taskId": "a", "assignee": "crew"}
        for items, accepted in [([previous, target], True), ([target, target], False), ([previous], False),
                                ([target, previous | {"assignee": "another-crew"}], False)]:
            with self.subTest(items=items):
                self.assertEqual(accepted, gate["pilot"]["has_assignment"]({"items": items}, fixture))


if __name__ == "__main__":
    unittest.main()
