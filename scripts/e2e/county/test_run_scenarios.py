import json
import tempfile
import unittest
from pathlib import Path

from run_scenarios import REQUIRED_WORKFLOW_IDS, format_list, load_manifest, main, simulate_workflows, verify_fixtures


class CountyScenarioHarnessTests(unittest.TestCase):
    def test_verify_fixtures_passes_on_repository_dataset(self):
        summary = verify_fixtures()
        self.assertEqual(7, summary["layers"])
        self.assertEqual(14, summary["assets"])
        self.assertEqual(6, summary["workflows"])
        self.assertIn("--assigned-work", summary["workbooksSha256"])
        self.assertIn("--county-stormwater", summary["workbooksSha256"])

    def test_simulate_workflows_covers_all_six_county_scenarios(self):
        results = simulate_workflows()
        self.assertEqual(set(REQUIRED_WORKFLOW_IDS), set(results.keys()))
        for workflow_id, evidence in results.items():
            with self.subTest(workflow=workflow_id):
                self.assertEqual("passed", evidence["status"])

    def test_cli_writes_structured_evidence_report(self):
        with tempfile.TemporaryDirectory() as tmp:
            report_path = Path(tmp) / "county-evidence.json"
            exit_code = main(["--verify-fixtures", "--simulate", "--report", str(report_path)])
            self.assertEqual(0, exit_code)
            payload = json.loads(report_path.read_text(encoding="utf-8"))
            self.assertEqual(6, len(payload["simulation"]))
            self.assertEqual(14, payload["fixtures"]["assets"])

    def test_list_formats_all_six_workflows(self):
        text = format_list(load_manifest())
        for workflow_id in REQUIRED_WORKFLOW_IDS:
            self.assertIn(workflow_id, text)


if __name__ == "__main__":
    unittest.main()
