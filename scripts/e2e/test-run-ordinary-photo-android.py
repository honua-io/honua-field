"""Regression tests for the installed ordinary-photo transport gate."""
import json
from pathlib import Path
import runpy
import tempfile
import unittest

harness = runpy.run_path(str(Path(__file__).with_name("run-ordinary-photo-android.py")))
LAYER_PATH = harness["LAYER_PATH"]
NATIVE_OPERATIONS = harness["NATIVE_OPERATIONS"]
ORACLE_AGENT = "HonuaFieldPhotoOracle/a1b2"
ORACLE_HOST = "127.0.0.1:5189"


def request(method, path, *, host="127.0.0.1:5190", agent="Field", protocol="HTTP/2", status=200):
    properties = json.dumps({"RequestHost": host, "UserAgent": agent, "Protocol": protocol})
    return f"[16:18:26 INF] HTTP {method} {path} responded {status} in 1.0000 ms {properties}"


def native(operation, **kwargs):
    return request("POST", f"/geospatial.v1.FeatureService/{operation}", **kwargs)


class OrdinaryPhotoTransportTests(unittest.TestCase):
    def setUp(self):
        self.oracle_query = f"{LAYER_PATH}/query"
        self.oracle_list = f"{LAYER_PATH}/27/attachments"
        self.oracle_get = f"{self.oracle_list}/318"
        self.oracle_lines = [
            request("GET", path, host=ORACLE_HOST, agent=ORACLE_AGENT, protocol="HTTP/1.1")
            for path in ([self.oracle_query] * 3 + [self.oracle_list] * 2 + [self.oracle_get] * 2)
        ]
        self.native_lines = [native(operation) for operation in NATIVE_OPERATIONS]

    def parse(self, lines):
        with tempfile.TemporaryDirectory() as directory:
            logfile = Path(directory) / "fixture.log"
            before_capture = request("GET", LAYER_PATH) + "\n"
            logfile.write_text(before_capture + "\n".join(lines) + "\n")
            return harness["edit_transport"](logfile, len(before_capture), ORACLE_AGENT, ORACLE_HOST, 27, 318)

    def test_exact_oracle_is_excluded_and_multiple_native_chunks_are_allowed(self):
        transport = self.parse(self.oracle_lines + self.native_lines + [native("UploadAttachmentChunk")])
        harness["verify_transport"](transport)
        self.assertEqual(7, sum(transport["geoServicesOracleCounts"].values()))
        self.assertEqual(2, transport["geoGrpcRequestCounts"]["UploadAttachmentChunk"])

    def test_geo_services_any_verb_and_origin_is_forbidden(self):
        unusual = [
            request("OPTIONS", "/ReSt/SeRvIcEs/test/mApSeRvEr"),
            request("HEAD", "/ShArInG/rEsT/generateToken", host=ORACLE_HOST),
            request("PATCH", "/some/%46eatureServer/1"),
            request("GET", self.oracle_query, host=ORACLE_HOST),
            request("GET", self.oracle_query, agent=ORACLE_AGENT),  # tagged but wrong host
            request("POST", self.oracle_query, host=ORACLE_HOST, agent=ORACLE_AGENT),
            request("GET", f"{LAYER_PATH}/28/attachments", host=ORACLE_HOST, agent=ORACLE_AGENT),
        ]
        transport = self.parse(self.oracle_lines + self.native_lines + unusual)
        self.assertEqual(len(unusual), sum(row["count"] for row in transport["geoServicesUnexpectedRequests"]))
        with self.assertRaisesRegex(RuntimeError, "Unexpected GeoServices traffic"):
            harness["verify_transport"](transport)

    def test_extra_or_missing_oracle_request_fails(self):
        for lines in (self.oracle_lines[:-1], self.oracle_lines + self.oracle_lines[:1]):
            with self.subTest(total=len(lines)):
                transport = self.parse(lines + self.native_lines)
                with self.assertRaisesRegex(RuntimeError, "seven successful REST oracle GETs"):
                    harness["verify_transport"](transport)

    def test_missing_duplicate_or_incorrect_native_evidence_fails(self):
        for lines, expected in (
            (self.native_lines + [native("ApplyEdits")], "ApplyEdits"),
            ([native("ApplyEdits", protocol="HTTP/1.1")] + self.native_lines[1:], "ApplyEdits"),
            (self.native_lines[:-1], "CommitAttachmentUpload"),
            (self.native_lines + [native("UploadAttachmentChunk", status=500)], "UploadAttachmentChunk"),
        ):
            with self.subTest(expected=expected):
                with self.assertRaisesRegex(RuntimeError, expected):
                    harness["verify_transport"](self.parse(self.oracle_lines + lines))

    def test_malformed_http_record_fails_closed(self):
        for malformed in (
            "[16:18:26 INF] HTTP GET /rest/services/x incomplete",
            "[16:18:26 INF] HTTP GET /rest/services/x responded 200 in 1.0000 ms {}",
        ):
            with self.subTest(malformed=malformed):
                with self.assertRaisesRegex(RuntimeError, "[Ff]ixture HTTP request log"):
                    self.parse(self.oracle_lines + self.native_lines + [malformed])


if __name__ == "__main__":
    unittest.main()
