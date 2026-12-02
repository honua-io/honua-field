import unittest
from copy import deepcopy
from uuid import uuid4

from parcel_reinspection import verify_histories, verify_records


class ParcelHistoryTests(unittest.TestCase):
    def setUp(self):
        self.prior = {"taskId": str(uuid4()), "inspectionId": str(uuid4()), "commandId": str(uuid4()),
                      "observedAt": "2026-11-25T08:00:00Z", "condition": 2, "name": "Original"}
        self.followup = dict(self.prior, taskId=str(uuid4()), inspectionId=str(uuid4()), commandId=str(uuid4()),
                             observedAt="2026-12-02T08:00:00Z", condition=4, name="Re-inspected")
        self.task = {"taskId": self.followup["taskId"], "assetId": "6910701", "serviceId": "county",
                     "profileId": str(uuid4()), "assignee": "crew", "scheduledDueAt": "2026-12-02T23:59:59Z",
                     "priorInspection": self.prior}
        self.api = {}
        for visit in [self.prior, self.followup]:
            route = "/api/v1/tasks/" + visit["taskId"]
            self.api[route] = dict(self.task, taskId=visit["taskId"], status="completed", dueAt=self.task["scheduledDueAt"])
            self.api[route + "/history"] = {"items": [dict(visit, newStatus="completed")]}

    def check(self):
        command = dict(self.followup, answers={"name": self.followup["name"]})
        return verify_histories(self.api.__getitem__, self.task, command, self.followup["inspectionId"])

    def test_both_dated_visits_match_durable_records(self):
        verify_records(self.check(), [self.prior, self.followup])

    def test_neighbor_task_and_missing_due_date_fail(self):
        route = "/api/v1/tasks/" + self.followup["taskId"]
        for field, value in (("assetId", "6910702"), ("dueAt", "2026-11-30T00:00:00Z")):
            with self.subTest(field=field):
                original = self.api[route][field]
                self.api[route][field] = value
                with self.assertRaises(ValueError):
                    self.check()
                self.api[route][field] = original

    def test_replaced_observation_or_duplicate_completion_fails(self):
        rows = self.check()
        for invalid in ([rows[1]], [rows[0], rows[0]], [rows[0], dict(rows[1], name=rows[0]["name"])]):
            with self.assertRaises(ValueError):
                verify_records(rows, invalid)
        history = self.api["/api/v1/tasks/" + self.prior["taskId"] + "/history"]["items"]
        history.append(deepcopy(history[0]))
        with self.assertRaises(ValueError):
            self.check()

    def test_collapsed_dates_or_reused_inspection_id_fail(self):
        original_date = self.followup["observedAt"]
        self.followup["observedAt"] = self.prior["observedAt"]
        with self.assertRaises(ValueError):
            self.check()
        self.followup["observedAt"] = original_date
        self.followup["inspectionId"] = self.prior["inspectionId"]
        with self.assertRaises(ValueError):
            self.check()


if __name__ == "__main__":
    unittest.main()
