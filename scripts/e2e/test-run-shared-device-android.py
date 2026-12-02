#!/usr/bin/env python3
"""Verify the signed-out screen and the identity checks used during a worker switch."""
from email.message import Message
from http.client import HTTPSConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import runpy
import ssl
import subprocess
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
from urllib.parse import urlencode
from xml.etree import ElementTree


gate = runpy.run_path(str(Path(__file__).with_name("run-shared-device-android.py")))


class ObserverTrafficTests(unittest.TestCase):
    token_path = gate["pilot"]["DEPLOYMENT_PREFIX"] + gate["pilot"]["TOKEN_ROUTE"]
    form_headers = {"Content-Type": "application/x-www-form-urlencoded"}

    @classmethod
    def setUpClass(cls):
        directory = tempfile.TemporaryDirectory()
        cls.addClassCleanup(directory.cleanup)
        cert = Path(directory.name) / "cert.pem"
        key = Path(directory.name) / "key.pem"
        subprocess.run(["openssl", "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256",
                        "-nodes", "-days", "1", "-subj", "/CN=localhost", "-addext", "subjectAltName=IP:127.0.0.1",
                        "-keyout", str(key), "-out", str(cert)], check=True, capture_output=True)
        cls.context = ssl.create_default_context(cafile=str(cert))

        class Upstream(BaseHTTPRequestHandler):
            def do_POST(self):
                self.rfile.read(int(self.headers["Content-Length"]))
                self.send_response(200)
                self.end_headers()
                self.wfile.write(b'{"token":"fixture-token"}')

            def log_message(self, *_):
                pass

        server = ThreadingHTTPServer(("127.0.0.1", 0), Upstream)
        cls.addClassCleanup(server.server_close)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        cls.addClassCleanup(thread.join)
        cls.addClassCleanup(server.shutdown)
        cls.fixture = SimpleNamespace(url=f"http://127.0.0.1:{server.server_port}", ca=cert, tls_cert=cert, tls_key=key)

    def setUp(self):
        self.observer = gate["pilot"]["Observer"](self.fixture)
        self.observer.thread.start()
        self.addCleanup(self.observer.server.server_close)
        self.addCleanup(self.observer.thread.join)
        self.addCleanup(self.observer.server.shutdown)

    def connection(self):
        return HTTPSConnection("127.0.0.1", self.observer.server.server_port, context=self.context, timeout=5)

    def request(self, method, path, headers=None, data=None):
        conn = self.connection()
        try:
            conn.request(method, path, data, headers or {})
            response = conn.getresponse()
            response.read()
            return response.status
        finally:
            conn.close()

    def exchange(self, username="second", password="fixture"):
        body = urlencode({"username": username, "password": password})
        self.assertEqual(200, self.request("POST", self.token_path, self.form_headers, body))

    def test_clean_window_ends_with_the_requested_successful_exchange(self):
        self.assertEqual(404, self.request("GET", "/other"))
        self.observer.expect_worker_sign_in("second", "fixture")
        self.exchange()
        self.assertEqual(404, self.request("GET", "/other", {"Authorization": "Bearer fixture-token"}))
        self.assertEqual(0, self.observer.verify_signed_out_traffic())

    def test_delayed_and_unsupported_credential_requests_fail_the_receipt(self):
        # Signed-out UI is already visible. The input helper is filling the fields,
        # then the UI driver is finding and tapping the Sign in button.
        self.assertEqual(404, self.request("GET", "/other", {"authorization": "Bearer old"}))
        self.observer.expect_worker_sign_in("second", "fixture")
        self.assertEqual(501, self.request("PATCH", "/other", {"x-api-key": "old"}))
        self.assertEqual(501, self.request("DELETE", "/other", {"Authorization": "Bearer old"}))
        self.assertEqual(501, self.request("HEAD", self.token_path))
        self.exchange(password="old")
        with self.assertRaisesRegex(RuntimeError, "did not see the requested"):
            self.observer.verify_signed_out_traffic()
        self.exchange()
        with self.assertRaisesRegex(RuntimeError, "sent 5 credential-bearing requests"):
            self.observer.verify_signed_out_traffic()

    def test_request_started_before_sign_in_cannot_end_the_window(self):
        conn = self.connection()
        self.addCleanup(conn.close)
        body = urlencode({"username": "second", "password": "fixture"}).encode()
        conn.putrequest("POST", self.token_path)
        conn.putheader("Content-Type", self.form_headers["Content-Type"])
        conn.putheader("Content-Length", str(len(body)))
        conn.endheaders()
        deadline = time.monotonic() + 5
        while True:
            with self.observer.lock:
                if self.observer.credential_requests:
                    break
            self.assertLess(time.monotonic(), deadline, "Observer did not receive headers")
            time.sleep(0.01)
        self.observer.expect_worker_sign_in("second", "fixture")
        conn.send(body)
        with conn.getresponse() as response:
            self.assertEqual(200, response.status)
            response.read()
        with self.assertRaisesRegex(RuntimeError, "did not see the requested"):
            self.observer.verify_signed_out_traffic()
        self.exchange()
        with self.assertRaisesRegex(RuntimeError, "sent 1 credential-bearing"):
            self.observer.verify_signed_out_traffic()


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
