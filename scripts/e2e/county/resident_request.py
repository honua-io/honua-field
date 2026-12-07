"""Verify the county resident-request workflow: triage, crew follow-up, and public-status projection boundary."""
from datetime import datetime
import json
from uuid import UUID

REPORT_ID = "COUNTY-311-001"
LINKED_LAYER_ID = 69106
LINKED_ASSET_ID = "6910601"
LINKED_ASSET_CODE = "COUNTY-ROAD-001"
PUBLIC_STATUS_ALLOWLIST = frozenset({
    "reportId",
    "status",
    "publicStatusNote",
    "category",
    "updatedAt",
    "assetCode",
})
FORBIDDEN_PUBLIC_FIELDS = frozenset({
    "privateNotes",
    "workerNotes",
    "internalComments",
    "assignee",
    "assigneeId",
    "createdBy",
    "attachments",
    "attachmentIds",
    "photoUrl",
    "photoSha256",
    "contactName",
    "contactEmail",
    "contactPhone",
    "reporterEmail",
    "reporterPhone",
    "taskId",
    "taskHistory",
    "commandId",
    "profileId",
    "items",
    "form",
})
VALID_PUBLIC_STATUSES = ("open", "assigned", "closed")


def _parse_instant(value):
    if not isinstance(value, str):
        raise ValueError("Expected ISO-8601 UTC timestamp string")
    parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.utcoffset() is None:
        raise ValueError("Resident status timestamps must include an explicit timezone")
    return parsed


def verify_anonymous_boundary(responses):
    """Verify anonymous callers receive HTTP 401 with zero private task metadata leaked."""
    for suffix in ("", "/history", "/attachments"):
        if suffix not in responses:
            raise ValueError(f"Missing anonymous probe for task route suffix {suffix!r}")
        status, payload = responses[suffix]
        if status != 401:
            raise ValueError(f"Expected HTTP 401 for anonymous task{suffix}, received {status}")
        if isinstance(payload, dict):
            leaked = FORBIDDEN_PUBLIC_FIELDS.intersection(payload.keys())
            if leaked:
                raise ValueError(f"Anonymous response leaked private fields: {sorted(leaked)}")


def verify_public_projection(projection, *, expected_report_id, expected_status,
                             private_markers=(), expected_asset_code=LINKED_ASSET_CODE):
    """Verify that a public status view obeys the explicit field allowlist and omits all private worker content."""
    if not isinstance(projection, dict):
        raise ValueError("Public status projection must be a JSON object")
    unknown = sorted(set(projection.keys()) - PUBLIC_STATUS_ALLOWLIST)
    if unknown:
        raise ValueError(f"Public projection exposed non-allowlisted fields: {unknown}")
    forbidden = sorted(FORBIDDEN_PUBLIC_FIELDS.intersection(projection.keys()))
    if forbidden:
        raise ValueError(f"Public projection exposed private fields: {forbidden}")
    if projection.get("reportId") != expected_report_id:
        raise ValueError(f"Unexpected public reportId: {projection.get('reportId')!r}")
    if projection.get("status") != expected_status or expected_status not in VALID_PUBLIC_STATUSES:
        raise ValueError(f"Expected public status {expected_status!r}, received {projection.get('status')!r}")
    if expected_asset_code is not None and projection.get("assetCode") != expected_asset_code:
        raise ValueError(f"Unexpected linked assetCode: {projection.get('assetCode')!r}")
    _parse_instant(projection.get("updatedAt"))
    serialized = json.dumps(projection, sort_keys=True).lower()
    for marker in private_markers:
        if marker and str(marker).lower() in serialized:
            raise ValueError(f"Public status projection leaked private marker {marker!r}")
    return projection


def verify_followup_lifecycle(intake, triaged_task, completion_command, task_history,
                              public_before, public_after, anonymous_probes):
    """Verify a synthetic resident report across intake, private triage, crew completion, and public readback."""
    if intake.get("reportId") != REPORT_ID:
        raise ValueError(f"Expected synthetic resident report {REPORT_ID!r}")
    task_id = str(UUID(triaged_task["taskId"]))
    if triaged_task.get("reportId") != REPORT_ID:
        raise ValueError("Triaged task is not linked to the resident report")
    if triaged_task.get("status") != "completed":
        raise ValueError("Completed resident follow-up task must report completed status")
    if not triaged_task.get("assignee"):
        raise ValueError("Triaged task must record an assigned crew principal")

    completed_events = [item for item in task_history.get("items", []) if item.get("newStatus") == "completed"]
    if task_history.get("nextCursor") or len(completed_events) != 1:
        raise ValueError("Expected exactly one completion event in private task history")
    if completed_events[0].get("commandId") != completion_command["commandId"]:
        raise ValueError("Task history completion commandId differs from crew follow-up command")

    private_note = completion_command.get("privateNotes", "").strip()
    if not private_note:
        raise ValueError("Follow-up test must include a non-empty private worker note to verify redaction")
    attachments = completion_command.get("attachments") or []
    if len(attachments) != 1:
        raise ValueError("Follow-up test must include one private worker attachment to verify redaction")
    attachment_id = str(UUID(attachments[0]))

    private_markers = [
        private_note,
        attachment_id,
        task_id,
        completion_command["commandId"],
        triaged_task["assignee"],
        intake.get("contactEmail", ""),
        intake.get("contactPhone", ""),
    ]

    verify_anonymous_boundary(anonymous_probes)
    verify_public_projection(
        public_before,
        expected_report_id=REPORT_ID,
        expected_status="assigned",
        private_markers=private_markers,
        expected_asset_code=LINKED_ASSET_CODE,
    )
    verify_public_projection(
        public_after,
        expected_report_id=REPORT_ID,
        expected_status="closed",
        private_markers=private_markers,
        expected_asset_code=LINKED_ASSET_CODE,
    )
    if _parse_instant(public_after["updatedAt"]) <= _parse_instant(public_before["updatedAt"]):
        raise ValueError("Public status updatedAt must advance after crew follow-up completion")

    return {
        "reportId": REPORT_ID,
        "taskId": task_id,
        "assetCode": LINKED_ASSET_CODE,
        "publicStatusBefore": public_before["status"],
        "publicStatusAfter": public_after["status"],
        "privateNoteRedacted": True,
        "privateAttachmentRedacted": True,
        "anonymousTaskRoutesBlocked": True,
    }
