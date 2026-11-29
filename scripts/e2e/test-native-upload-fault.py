"""Exercise the Android gate's relay against an independent gRPC server."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import unittest

import grpc
from geospatial.v1 import feature_service_pb2
from google.protobuf.message_factory import GetMessageClass

from native_upload_fault import NativeUploadFault, verify_resume


SERVICE = feature_service_pb2.DESCRIPTOR.services_by_name["FeatureService"]


class NativeUploadFaultTests(unittest.TestCase):
    def test_only_accepted_replies_are_withheld_and_resume_matches_bytes(self):
        photo = b"abcdefghijkl"
        upstream_bytes = bytearray()
        attachment = {"attachment_id": 8, "size_bytes": len(photo), "sha256": hashlib.sha256(photo).digest()}
        committed = []

        def session():
            return {"session_id": "fixture-session", "next_offset_bytes": len(upstream_bytes), "max_chunk_bytes": 4}

        def handle(operation, request, context):
            if dict(context.invocation_metadata()).get("x-api-key") != "fixture-key":
                context.abort(grpc.StatusCode.PERMISSION_DENIED, "Missing fixture key")
            if operation == "DescribeLayer":
                return {}
            if operation == "ApplyEdits":
                return {"add_results": [{"object_id": 7, "success": True}]}
            if operation == "BeginAttachmentUpload":
                return {"session": session()}
            if operation == "UploadAttachmentChunk":
                if request.offset_bytes != len(upstream_bytes):
                    context.abort(grpc.StatusCode.FAILED_PRECONDITION, "Wrong offset")
                upstream_bytes.extend(request.content)
                return {"session": session()}
            if operation == "CommitAttachmentUpload":
                if not committed:
                    committed.append(bytes(upstream_bytes))
                return {"attachment": attachment}
            return {"attachments": [attachment] if committed else []}

        server = grpc.server(ThreadPoolExecutor(max_workers=2))
        handlers = {}
        for name in ("ApplyEdits", "BeginAttachmentUpload", "UploadAttachmentChunk",
                     "CommitAttachmentUpload", "ListAttachments", "DescribeLayer"):
            descriptor = SERVICE.methods_by_name[name]
            request_type = GetMessageClass(descriptor.input_type)
            response_type = GetMessageClass(descriptor.output_type)
            handlers[name] = grpc.unary_unary_rpc_method_handler(
                lambda request, context, name=name, response_type=response_type: response_type(
                    **handle(name, request, context)
                ),
                request_deserializer=request_type.FromString, response_serializer=response_type.SerializeToString,
            )

        server.add_generic_rpc_handlers((grpc.method_handlers_generic_handler(SERVICE.full_name, handlers),))
        port = server.add_insecure_port("127.0.0.1:0")
        server.start()
        self.addCleanup(lambda: server.stop(0).wait())
        proxy = NativeUploadFault(port)
        self.addCleanup(proxy.close)

        def call(channel, operation, **values):
            descriptor = SERVICE.methods_by_name[operation]
            request_type = GetMessageClass(descriptor.input_type)
            response_type = GetMessageClass(descriptor.output_type)
            rpc = channel.unary_unary(f"/{SERVICE.full_name}/{operation}",
                                      request_serializer=request_type.SerializeToString,
                                      response_deserializer=response_type.FromString)
            return rpc(request_type(**values), metadata=(("x-api-key", "fixture-key"),), timeout=5)

        def send(channel, offset, content):
            return call(channel, "UploadAttachmentChunk", session_id="fixture-session",
                        offset_bytes=offset, content=content, sha256=hashlib.sha256(content).digest())

        upload = {"size_bytes": len(photo), "sha256": attachment["sha256"], "parent": {"object_id": 7}}
        with grpc.insecure_channel(f"127.0.0.1:{proxy.port}") as before:
            call(before, "DescribeLayer")
            call(before, "ApplyEdits")
            self.assertEqual(0, call(before, "BeginAttachmentUpload", upload=upload).session.next_offset_bytes)
            send(before, 0, photo[:4])
            with self.assertRaises(grpc.RpcError) as rejected:
                send(before, 9, photo[4:8])
            self.assertEqual(grpc.StatusCode.FAILED_PRECONDITION, rejected.exception.code())
            with self.assertRaises(grpc.RpcError) as lost_chunk:
                send(before, 4, photo[4:8])
            self.assertEqual(grpc.StatusCode.UNAVAILABLE, lost_chunk.exception.code())
            self.assertEqual(photo[:8], bytes(upstream_bytes))

        with grpc.insecure_channel(f"127.0.0.1:{proxy.port}") as resumed:
            self.assertEqual(8, call(resumed, "BeginAttachmentUpload", upload=upload).session.next_offset_bytes)
            send(resumed, 8, photo[8:])
            with self.assertRaises(grpc.RpcError) as lost_commit:
                call(resumed, "CommitAttachmentUpload", session_id="fixture-session")
            self.assertEqual(grpc.StatusCode.UNAVAILABLE, lost_commit.exception.code())

        with grpc.insecure_channel(f"127.0.0.1:{proxy.port}") as reopened:
            call(reopened, "CommitAttachmentUpload", session_id="fixture-session")
        self.assertEqual([photo], committed)
        server_readback = {"featureId": 7, "attachmentId": 8}
        events = proxy.events()
        verify_resume(events, photo, server_readback, self.assertTrue)
        events[5] = {**events[5], "offset": 4}
        with self.assertRaisesRegex(AssertionError, "gap, overlap or changed session"):
            verify_resume(events, photo, server_readback, self.assertTrue)


if __name__ == "__main__":
    unittest.main()
