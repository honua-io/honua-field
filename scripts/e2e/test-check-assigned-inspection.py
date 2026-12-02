#!/usr/bin/env python3
"""Check the installed receipt observer against real TLS, compressed JSON and a lost response."""
import gzip
import http.client
import json
import runpy
import ssl
import subprocess
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

driver = runpy.run_path(str(Path(__file__).with_name("check-assigned-inspection.py")))


class ReceiptProxyTests(unittest.TestCase):
    def test_compressed_acceptance_is_lost_and_duplicate_is_forwarded_intact(self):
        with tempfile.TemporaryDirectory() as directory:
            state = Path(directory)
            subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                            "-subj", "/CN=127.0.0.1", "-addext", "subjectAltName=IP:127.0.0.1",
                            "-keyout", state / "tls.key", "-out", state / "tls.crt"],
                           capture_output=True, check=True)
            task_id = "task-1"
            route = f"/api/v1/tasks/{task_id}/completion"
            command = {"commandId": "command-1", "condition": 4}
            calls, responses = [], []

            class Fixture(BaseHTTPRequestHandler):
                def log_message(self, *_):
                    pass

                def do_POST(self):
                    request = self.rfile.read(int(self.headers["Content-Length"]))
                    calls.append((self.path, self.headers["Accept-Encoding"], request))
                    receipt = {"outcome": "accepted" if len(calls) == 1 else "duplicate",
                               "commandId": command["commandId"], "inspectionId": "inspection-1"}
                    encoded = gzip.compress(json.dumps(receipt).encode())
                    responses.append(encoded)
                    self.send_response(200)
                    self.send_header("Content-Encoding", "gzip")
                    self.send_header("Content-Length", str(len(encoded)))
                    self.end_headers()
                    self.wfile.write(encoded)

            upstream = ThreadingHTTPServer(("127.0.0.1", 0), Fixture)
            tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            tls.load_cert_chain(state / "tls.crt", state / "tls.key")
            upstream.socket = tls.wrap_socket(upstream.socket, server_side=True)
            upstream_thread = threading.Thread(target=upstream.serve_forever, daemon=True)
            upstream_thread.start()
            self.addCleanup(upstream.server_close)
            self.addCleanup(upstream.shutdown)

            proxy = driver["ReceiptProxy"](state, task_id, upstream.server_port)
            proxy.thread.start()
            self.addCleanup(proxy.server.server_close)
            self.addCleanup(proxy.server.shutdown)
            trust = ssl.create_default_context(cafile=state / "tls.crt")
            body = gzip.compress(json.dumps(command).encode())

            def post():
                conn = http.client.HTTPSConnection("127.0.0.1", proxy.server.server_port, context=trust, timeout=5)
                self.addCleanup(conn.close)
                conn.request("POST", driver["PREFIX"] + route, body,
                             {"Content-Encoding": "gzip", "Accept-Encoding": "br, gzip"})
                return conn.getresponse()

            with self.assertRaises(http.client.RemoteDisconnected):
                post()
            self.assertTrue(proxy.accepted.is_set())
            self.assertEqual(command, proxy.first[0])
            self.assertEqual("accepted", proxy.first[1]["outcome"])
            proxy.replay.set()
            with post() as reply:
                self.assertEqual(200, reply.status)
                self.assertEqual("gzip", reply.getheader("Content-Encoding"))
                self.assertEqual(responses[1], reply.read())
            self.assertEqual("duplicate", proxy.last["outcome"])
            self.assertTrue(proxy.duplicate.is_set())
            self.assertEqual([(route, "identity", body)] * 2, calls)
            self.assertIsNone(proxy.error)


if __name__ == "__main__":
    unittest.main()
