import copy
import unittest
from uuid import uuid4

from resident_request import (
    LINKED_ASSET_CODE, REPORT_ID, verify_anonymous_boundary, verify_followup_lifecycle, verify_public_projection,
)


class ResidentRequestTests(unittest.TestCase):
    def setUp(self):
        self.task_id = str(uuid4())
        self.command_id = str(uuid4())
        self.attachment_id = str(uuid4())
        self.intake = {
            "reportId": REPORT_ID,
            "category": "pothole",
            "assetCode": LINKED_ASSET_CODE,
            "contactEmail": "resident-synthetic@example.invalid",
            "contactPhone": "555-0199",
        }
        self.task = {
            "taskId": self.task_id,
            "reportId": REPORT_ID,
            "status": "completed",
            "assignee": "pilot-crew-a",
            "assetId": "6910601",
        }
        self.command = {
            "commandId": self.command_id,
            "privateNotes": "Internal crew note: gate code 4821 and adjacent fence dispute",
            "attachments": [self.attachment_id],
        }
        self.history = {
            "items": [
                {"action": "assign", "newStatus": "assigned", "commandId": str(uuid4())},
                {"action": "complete", "newStatus": "completed", "commandId": self.command_id},
            ]
        }
        self.public_before = {
            "reportId": REPORT_ID,
            "status": "assigned",
            "publicStatusNote": "Assigned to roads maintenance crew.",
            "category": "pothole",
            "assetCode": LINKED_ASSET_CODE,
            "updatedAt": "2026-12-02T10:00:00Z",
        }
        self.public_after = {
            "reportId": REPORT_ID,
            "status": "closed",
            "publicStatusNote": "Patch completed and verified.",
            "category": "pothole",
            "assetCode": LINKED_ASSET_CODE,
            "updatedAt": "2026-12-02T14:30:00Z",
        }
        self.anonymous_probes = {
            "": (401, {"status": 401, "title": "Unauthorized"}),
            "/history": (401, {"status": 401, "title": "Unauthorized"}),
            "/attachments": (401, {"status": 401, "title": "Unauthorized"}),
        }

    def test_valid_resident_lifecycle_passes(self):
        evidence = verify_followup_lifecycle(
            self.intake, self.task, self.command, self.history,
            self.public_before, self.public_after, self.anonymous_probes,
        )
        self.assertEqual(REPORT_ID, evidence["reportId"])
        self.assertEqual("assigned", evidence["publicStatusBefore"])
        self.assertEqual("closed", evidence["publicStatusAfter"])
        self.assertTrue(evidence["privateNoteRedacted"])
        self.assertTrue(evidence["privateAttachmentRedacted"])
        self.assertTrue(evidence["anonymousTaskRoutesBlocked"])

    def test_rejects_leaked_private_fields_or_note_in_public_projection(self):
        for field, value in (
            ("privateNotes", "secret"),
            ("assignee", "pilot-crew-a"),
            ("attachments", [self.attachment_id]),
            ("contactEmail", "resident-synthetic@example.invalid"),
            ("unexpectedExtraField", "should-fail-allowlist"),
        ):
            with self.subTest(field=field):
                bad = dict(self.public_after, **{field: value})
                with self.assertRaises(ValueError):
                    verify_public_projection(bad, expected_report_id=REPORT_ID, expected_status="closed")

        leaked_note = dict(self.public_after, publicStatusNote="Resolved. " + self.command["privateNotes"])
        with self.assertRaisesRegex(ValueError, "leaked private marker"):
            verify_followup_lifecycle(
                self.intake, self.task, self.command, self.history,
                self.public_before, leaked_note, self.anonymous_probes,
            )

        leaked_attachment = dict(self.public_after, publicStatusNote=f"See attachment {self.attachment_id}")
        with self.assertRaisesRegex(ValueError, "leaked private marker"):
            verify_followup_lifecycle(
                self.intake, self.task, self.command, self.history,
                self.public_before, leaked_attachment, self.anonymous_probes,
            )

    def test_rejects_anonymous_access_or_leaked_401_body(self):
        open_probe = copy.deepcopy(self.anonymous_probes)
        open_probe["/history"] = (200, {"items": []})
        with self.assertRaisesRegex(ValueError, "401"):
            verify_anonymous_boundary(open_probe)

        leaky_probe = copy.deepcopy(self.anonymous_probes)
        leaky_probe[""] = (401, {"status": 401, "assignee": "pilot-crew-a"})
        with self.assertRaisesRegex(ValueError, "leaked"):
            verify_anonymous_boundary(leaky_probe)

    def test_rejects_duplicate_completion_or_stale_timestamp(self):
        dup_history = copy.deepcopy(self.history)
        dup_history["items"].append(dict(self.history["items"][1]))
        with self.assertRaisesRegex(ValueError, "exactly one completion"):
            verify_followup_lifecycle(
                self.intake, self.task, self.command, dup_history,
                self.public_before, self.public_after, self.anonymous_probes,
            )

        stale_after = dict(self.public_after, updatedAt=self.public_before["updatedAt"])
        with self.assertRaisesRegex(ValueError, "updatedAt"):
            verify_followup_lifecycle(
                self.intake, self.task, self.command, self.history,
                self.public_before, stale_after, self.anonymous_probes,
            )


if __name__ == "__main__":
    unittest.main()
