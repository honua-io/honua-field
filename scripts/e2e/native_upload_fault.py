"""Fault injection and assertions for the installed Android native photo gate."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
from pathlib import Path
import random
import shutil
import struct
import threading
import zlib


def digest(data):
    return hashlib.sha256(data).hexdigest()


def prepare_capture(directory):
    """Copy the existing capture flow beside a reproducible, valid large image."""
    directory = Path(directory)
    shutil.copyfile(Path(__file__).with_name("maestro") / "capture-ordinary-photo.yaml",
                    directory / "capture-ordinary-photo.yaml")
    size = 1600
    rng = random.Random(2026)
    rows = b"".join(b"\x00" + rng.randbytes(size * 3) for _ in range(size))

    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))

    header = struct.pack(">IIBBBBB", size, size, 8, 2, 0, 0, 0)
    (directory / "inspection.png").write_bytes(
        b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header)
        + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b"")
    )


class NativeUploadFault:
    """Relay the fixture's native RPCs and withhold two accepted responses."""

    def __init__(self, upstream_port):
        import grpc
        from geospatial.v1 import feature_service_pb2
        from google.protobuf.message_factory import GetMessageClass

        self._events = []
        self._lock = threading.Lock()
        self._channel = grpc.insecure_channel(f"127.0.0.1:{upstream_port}")
        self._server = grpc.server(ThreadPoolExecutor(max_workers=4))
        service = feature_service_pb2.DESCRIPTOR.services_by_name["FeatureService"]

        def relay(method):
            request_type = GetMessageClass(method.input_type)
            response_type = GetMessageClass(method.output_type)
            upstream = self._channel.unary_unary(f"/{service.full_name}/{method.name}")

            def invoke(request, context):
                metadata = [(key, value) for key, value in context.invocation_metadata()
                            if key in ("x-api-key", "authorization")]
                try:
                    response = upstream(request, timeout=30, metadata=metadata)
                except grpc.RpcError as error:
                    context.abort(error.code(), error.details())
                if self._record(method.name, request_type.FromString(request), response_type.FromString(response)):
                    context.abort(grpc.StatusCode.UNAVAILABLE, "Android fixture withheld the accepted reply")
                return response

            return grpc.unary_unary_rpc_method_handler(invoke)

        operations = ("ApplyEdits", "BeginAttachmentUpload", "UploadAttachmentChunk",
                      "CommitAttachmentUpload", "ListAttachments", "GetAttachmentUrl")
        self._server.add_generic_rpc_handlers((grpc.method_handlers_generic_handler(
            service.full_name, {name: relay(service.methods_by_name[name]) for name in operations}
        ),))
        self.port = self._server.add_insecure_port("127.0.0.1:0")
        self._server.start()

    def _record(self, operation, request, response):
        event = {"operation": operation, "withheld": False}
        with self._lock:
            begins = [item for item in self._events if item["operation"] == "BeginAttachmentUpload"]
            if operation == "BeginAttachmentUpload":
                upload, session = request.upload, response.session
                event.update(session=digest(session.session_id.encode()), nextOffset=session.next_offset_bytes,
                             size=upload.size_bytes, sha256=upload.sha256.hex(), objectId=upload.parent.object_id)
            elif operation == "UploadAttachmentChunk":
                session = digest(request.session_id.encode())
                event.update(session=session, offset=request.offset_bytes, size=len(request.content),
                             sha256=digest(request.content), declaredSha256=request.sha256.hex(),
                             nextOffset=response.session.next_offset_bytes)
                chunks = [item for item in self._events if item["operation"] == operation]
                event["withheld"] = (
                    len(begins) == 1 and len(chunks) == 1 and session == begins[0]["session"]
                    and request.session_id == response.session.session_id
                    and 0 < event["offset"] < event["nextOffset"] < begins[0]["size"]
                    and event["nextOffset"] == event["offset"] + event["size"]
                )
            elif operation == "CommitAttachmentUpload":
                session, attachment = digest(request.session_id.encode()), response.attachment
                event.update(session=session, attachmentId=attachment.attachment_id,
                             size=attachment.size_bytes, sha256=attachment.sha256.hex())
                event["withheld"] = (
                    len(begins) == 2 and session == begins[0]["session"] and attachment.attachment_id > 0
                    and not any(item["operation"] == operation for item in self._events)
                )
            elif operation == "ListAttachments":
                event.update(objectId=request.parent.object_id,
                             attachmentIds=[item.attachment_id for item in response.attachments])
            self._events.append(event)
        return event["withheld"]

    def events(self):
        with self._lock:
            return list(self._events)

    def close(self):
        self._server.stop(0).wait()
        self._channel.close()


def verify_resume(events, photo, server, check):
    apply, begin, chunk, commit, listing = (
        "ApplyEdits", "BeginAttachmentUpload", "UploadAttachmentChunk",
        "CommitAttachmentUpload", "ListAttachments",
    )
    operations = [event["operation"] for event in events]
    check(operations[:6] == [apply, begin, chunk, chunk, begin, chunk],
          "Expected a process retry to resume immediately after the accepted middle chunk")
    check(operations.count(apply) == 1 and operations.count(begin) == 2 and operations.count(commit) == 1,
          "Expected a single feature edit, two upload starts and one commit")
    first, lost, resumed = events[1], events[3], events[4]
    check(first["nextOffset"] == 0 and lost["withheld"] and 0 < lost["offset"] < lost["nextOffset"] < len(photo),
          "The fixture did not withhold the reply for an accepted middle chunk")
    check(resumed == {**first, "nextOffset": lost["nextOffset"]},
          "Restart did not recover the existing upload at the server-confirmed offset")
    check(first["sha256"] == digest(photo) and first["size"] == len(photo)
          and first["objectId"] == server["featureId"], "Upload metadata differs from the captured photo")
    offset = 0
    commit_index = operations.index(commit)
    for event in (events[2], lost, *events[5:commit_index]):
        check(event["operation"] == chunk and event["session"] == first["session"]
              and event["size"] > 0 and event["offset"] == offset,
              "Accepted chunks have a gap, overlap or changed session")
        offset += event["size"]
        check(event["nextOffset"] == offset
              and event["sha256"] == event["declaredSha256"] == digest(photo[event["offset"]:offset]),
              "Accepted chunk content or server progress differs from the captured photo")
    check(offset == len(photo), "Accepted chunks did not cover the entire photo")
    published = events[commit_index]
    check(published["withheld"] and published["session"] == first["session"]
          and published["attachmentId"] == server["attachmentId"]
          and published["size"] == len(photo) and published["sha256"] == digest(photo),
          "The fixture did not withhold the accepted commit for the published photo")
    check(any(event["operation"] == listing and event["objectId"] == server["featureId"]
              and event["attachmentIds"] == [server["attachmentId"]] for event in events[commit_index + 1:]),
          "The restarted app did not reconcile the single committed attachment")
    check(all(operation in (listing, "GetAttachmentUrl") for operation in operations[commit_index + 1:]),
          "The app mutated the server after the accepted commit")
