"""Regression tests for the ordinary replay authority acceptance evidence."""
import json
from pathlib import Path
import runpy
import tempfile
import unittest
from unittest.mock import patch

harness = runpy.run_path(str(Path(__file__).with_name("run-ordinary-scope-android.py")))
query = harness["LAYER_PATH"] + "/query"
agent = "HonuaFieldScopeOracle/test"
alternate = "127.0.0.1:5191"
original = "127.0.0.1:5190"


def request(method, path, *, host=alternate, user_agent="Field", protocol="HTTP/1.1", status=200):
    properties = json.dumps({"RequestHost": host, "UserAgent": user_agent, "Protocol": protocol})
    return f"[16:18:26 INF] HTTP {method} {path} responded {status} in 1.0000 ms {properties}"


class OrdinaryScopeTransportTests(unittest.TestCase):
    def parse(self, *lines):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / "server.log"
            previous = request("POST", "/geospatial.v1.FeatureService/ApplyEdits") + "\n"
            log.write_text(previous + "\n".join(lines) + "\n")
            return harness["fixture_transport"](log, len(previous), agent, alternate)

    def test_accepts_reads_and_excludes_previous_phases(self):
        evidence = self.parse(
            request("GET", "/healthz/ready"),
            request("POST", "/geospatial.v1.FeatureService/QueryFeatures", host=original, protocol="HTTP/2"),
            request("GET", query, user_agent=agent),
            request("GET", query, user_agent=agent),
        )
        harness["verify_blocked"](evidence, 2)
        self.assertEqual({"oracleQueries": 2, "writeRequests": []}, evidence)

    def test_rejects_every_write_attempt_on_either_authority_even_if_unsuccessful(self):
        for line in (
            request("POST", "/geospatial.v1.FeatureService/ApplyServiceEdits", host=original,
                    protocol="HTTP/2", status=401),
            request("POST", "/geospatial.v1.FeatureService/BeginAttachmentUpload", status=400),
            request("POST", "/geospatial.v1.FeatureService/CommitAttachmentUpload"),
            request("POST", "/geospatial.v1.FeatureService/AbortAttachmentUpload"),
            request("POST", "/geospatial.v1.FeatureService/UploadAttachmentChunk"),
            request("POST", "/geospatial.v1.FeatureService/UploadAttachment"),
            request("POST", "/geospatial.v1.FeatureService/DeleteAttachment"),
            request("POST", query.replace("query", "15/addAttachment"), status=404),
            request("GET", query.replace("query", "%61pplyEdits")),
        ):
            with self.subTest(line=line):
                evidence = self.parse(line, request("GET", query, user_agent=agent))
                with self.assertRaisesRegex(RuntimeError, "received a write attempt"):
                    harness["verify_blocked"](evidence, 1)

    def test_oracle_requires_authenticated_success_on_alternate_authority(self):
        for line in (
            request("GET", query),
            request("GET", query, user_agent=agent, host=original),
            request("GET", query, user_agent=agent, status=403),
            request("GET", "/healthz/ready", user_agent=agent),
        ):
            with self.subTest(line=line):
                with self.assertRaisesRegex(RuntimeError, "Missing successful alternate-authority"):
                    harness["verify_blocked"](self.parse(line), 1)

    def test_waits_for_delayed_oracle_log_and_preserves_earlier_write_attempts(self):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / "server.log"
            log.write_text(request("GET", query, user_agent=agent) + "\n")
            wait = harness["await_fixture_transport"]

            def append_delayed_requests(_):
                with log.open("a") as output:
                    output.write(request("POST", "/geospatial.v1.FeatureService/CommitAttachmentUpload",
                                         host=original, protocol="HTTP/2") + "\n")
                    output.write(request("GET", query, user_agent=agent) + "\n")

            with patch.object(wait.__globals__["time"], "sleep", side_effect=append_delayed_requests) as sleep:
                evidence = wait(log, 0, agent, alternate, 2)
                sleep.assert_called_once()
            self.assertEqual(2, evidence["oracleQueries"])
            with self.assertRaisesRegex(RuntimeError, "received a write attempt"):
                harness["verify_blocked"](evidence, 2)

    def test_waits_for_partial_final_write_even_after_oracle_count_is_met(self):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / "server.log"
            write = request("POST", "/geospatial.v1.FeatureService/ApplyEdits",
                            host=original, protocol="HTTP/2") + "\n"
            split = write.index(" responded ")
            log.write_text(request("GET", query, user_agent=agent) + "\n" + write[:split])
            wait = harness["await_fixture_transport"]

            def finish_write(_):
                with log.open("a") as output:
                    output.write(write[split:])

            with patch.object(wait.__globals__["time"], "sleep", side_effect=finish_write) as sleep:
                evidence = wait(log, 0, agent, alternate, 1)
                sleep.assert_called_once()
            with self.assertRaisesRegex(RuntimeError, "received a write attempt"):
                harness["verify_blocked"](evidence, 1)

    def test_missing_reads_fail_after_polling_deadline(self):
        with tempfile.TemporaryDirectory() as directory:
            log = Path(directory) / "server.log"
            log.write_text(request("GET", query, user_agent=agent) + "\n")
            evidence = harness["await_fixture_transport"](log, 0, agent, alternate, 2, timeout=0)
            with self.assertRaisesRegex(RuntimeError, "Missing successful alternate-authority"):
                harness["verify_blocked"](evidence, 2)

    def test_malformed_fixture_evidence_fails_closed(self):
        with self.assertRaisesRegex(RuntimeError, "Malformed fixture HTTP request log"):
            self.parse(request("GET", query, user_agent=agent), "[16:18:26 INF] HTTP POST incomplete")


if __name__ == "__main__":
    unittest.main()
