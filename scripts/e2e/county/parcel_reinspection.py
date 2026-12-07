"""Seed a first observation and verify the two dated inspections on the same county parcel."""
import json
from datetime import datetime, timedelta, timezone
from pathlib import Path
from runpy import run_path
from urllib.parse import urlencode
from uuid import UUID, uuid4

LAYER_ID = 69107
PARCEL_ID = "6910701"
INITIAL_ANSWER = "Initial county code inspection"


def instant(value):
    parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.utcoffset() is None:
        raise ValueError("Parcel observations need an explicit timezone")
    return parsed


def read_parcels(get):
    query = urlencode(dict(f="json", where="1=1", outFields="*", returnGeometry="true", outSR=4326))
    route = f"/rest/services/field_county/FeatureServer/{LAYER_ID}/query?{query}"
    data = get(route)
    verifier = run_path(str(Path(__file__).with_name("verify.py")))
    verifier["check_spatial_reference"](route, data)
    layer = next(layer for layer in json.loads(Path(__file__).with_name("assets.json").read_text()) if layer["id"] == LAYER_ID)
    verifier["check_features"](layer, data["features"])
    return {str(row["attributes"]["objectid"]): row for row in data["features"]}


def seed_prior(post, admin, worker, assignment):
    now = datetime.now(timezone.utc).replace(microsecond=0)
    task_id = str(uuid4())
    route = "/api/v1/tasks/" + task_id

    def submit(path, data, headers):
        return post(path, json.dumps(data).encode(), headers)

    first = submit("/api/v1/tasks", dict(assignment, commandId=str(uuid4()), taskId=task_id,
                                         title="Initial county code inspection"), admin)["task"]
    started = submit(route + "/transitions", dict(commandId=str(uuid4()), expectedVersion=first["version"],
                                                  action="start"), worker)["task"]
    command_id = str(uuid4())
    observed = (now - timedelta(days=7)).isoformat()
    result = submit(route + "/completion", dict(commandId=command_id, observedAt=observed,
                    expectedVersion=started["version"], form=started["form"], condition=2,
                    answers={"name": INITIAL_ANSWER}), worker)
    if result["outcome"] != "accepted":
        raise ValueError("Could not seed the parcel's initial inspection")
    return {"priorInspection": {"taskId": task_id, "commandId": command_id,
                                "inspectionId": str(UUID(result["inspectionId"])), "observedAt": observed,
                                "name": INITIAL_ANSWER, "condition": 2},
            "scheduledDueAt": now.replace(hour=23, minute=59, second=59).isoformat()}


def verify_histories(get, task, command, inspection_id):
    prior = task["priorInspection"]
    followup = {"taskId": task["taskId"], "commandId": command["commandId"], "observedAt": command["observedAt"],
                "inspectionId": str(UUID(inspection_id)), "name": command["answers"]["name"], "condition": command["condition"]}
    if (task["assetId"] != PARCEL_ID or followup["name"] == prior["name"]
            or instant(prior["observedAt"]).date() >= instant(followup["observedAt"]).date()
            or instant(task["scheduledDueAt"]) <= instant(prior["observedAt"])):
        raise ValueError("Expected a distinct dated follow-up on the target parcel")
    for key in ("taskId", "commandId", "inspectionId"):
        if UUID(prior[key]) == UUID(followup[key]):
            raise ValueError("Prior and follow-up identifiers must be distinct")
    observations = [prior, followup]
    for observation in observations:
        route = "/api/v1/tasks/" + observation["taskId"]
        stored = get(route)
        if (stored["status"] != "completed" or stored["taskId"] != observation["taskId"]
                or any(stored[key] != task[key] for key in ("profileId", "assetId", "serviceId", "assignee"))):
            raise ValueError("Parcel assignment or completion changed on worker readback")
        if observation is followup and instant(stored["dueAt"]) != instant(task["scheduledDueAt"]):
            raise ValueError("Scheduled re-inspection date changed")
        history = get(route + "/history")
        events = [item for item in history["items"] if item["newStatus"] == "completed"]
        if (history.get("nextCursor") or len(events) != 1 or events[0]["commandId"] != observation["commandId"]
                or instant(events[0]["observedAt"]) != instant(observation["observedAt"])):
            raise ValueError("Expected exactly one matching dated completion in each task history")
    return observations


def verify_records(observations, rows):
    if len(rows) != 2 or len(observations) != 2:
        raise ValueError("Expected exactly two inspection records for this parcel")
    for observation, row in zip(observations, rows):
        if (any(row[key] != observation[key] for key in ("taskId", "inspectionId", "condition", "name"))
                or instant(row["observedAt"]) != instant(observation["observedAt"])):
            raise ValueError("Stored parcel inspection differs from the worker observation")


if __name__ == "__main__":
    import sys
    report, rows = (json.loads(Path(arg).read_text()) for arg in sys.argv[1:])
    verify_records(report["parcelObservations"], rows)
