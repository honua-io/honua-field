"""Cleanup must cover both installed workers and retain the gate's original failure."""
from pathlib import Path
import runpy
import unittest
from unittest.mock import Mock, patch

driver = runpy.run_path(str(Path(__file__).with_name("check-two-client-replicas.py")))
TwoWorkerGate = driver["TwoWorkerGate"]


class TwoWorkerCleanupTests(unittest.TestCase):
    def setUp(self):
        self.gate = TwoWorkerGate.__new__(TwoWorkerGate)
        self.gate.owned = [Mock(), Mock()]
        self.gate.report = {}
        for stage in ("authenticate", "verify_starting_state", "install_workers", "edit_offline",
                      "upload_edits", "resolve_held_edit", "record_errors", "remove_routes", "uninstall"):
            setattr(self.gate, stage, Mock())
        self.restore = Mock()
        self.network_patch = patch.dict(TwoWorkerGate.run.__globals__, restore_network=self.restore)
        self.network_patch.start()
        self.addCleanup(self.network_patch.stop)

    def test_unreachable_first_device_preserves_failure_and_finishes_second(self):
        first, second = self.gate.owned
        primary = RuntimeError("held edit not found")
        self.gate.resolve_held_edit.side_effect = primary
        self.gate.record_errors.side_effect = [TimeoutError("private log"), None]
        self.gate.remove_routes.side_effect = [OSError("private route"), None]
        with self.assertRaises(RuntimeError) as raised:
            self.gate.run()
        self.assertIs(raised.exception, primary)
        self.gate.record_errors.assert_any_call(first, index=1)
        self.gate.record_errors.assert_any_call(second, index=2)
        self.restore.assert_any_call(first)
        self.restore.assert_any_call(second)
        self.gate.uninstall.assert_any_call(first)
        self.gate.uninstall.assert_any_call(second)
        self.assertEqual(self.gate.report["secondaryErrors"], [
            {"worker": 1, "phase": "record errors", "errorType": "TimeoutError"},
            {"worker": 1, "phase": "remove routes", "errorType": "OSError"},
        ])

    def test_interrupted_gate_restores_both_devices(self):
        self.gate.edit_offline.side_effect = KeyboardInterrupt
        with self.assertRaises(KeyboardInterrupt):
            self.gate.run()
        for device in self.gate.owned:
            self.restore.assert_any_call(device)
            self.gate.uninstall.assert_any_call(device)

    def test_successful_flow_fails_when_cleanup_is_incomplete(self):
        self.gate.uninstall.side_effect = [TimeoutError(), None]
        with self.assertRaisesRegex(RuntimeError, "Worker cleanup failed"):
            self.gate.run()
        self.gate.record_errors.assert_not_called()
        self.gate.uninstall.assert_called_with(self.gate.owned[1])
        self.assertEqual(self.gate.report["secondaryErrors"], [
            {"worker": 1, "phase": "uninstall", "errorType": "TimeoutError"},
        ])


if __name__ == "__main__":
    unittest.main()
