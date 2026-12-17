"""Opt-in Windows acceptance: local CLI, isolated local API, no user credentials."""
import json
import os
import re
import subprocess
import sys
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


class OfflineMessages(BaseHTTPRequestHandler):
    markers = []

    def log_message(self, *args):
        pass

    def do_POST(self):
        data = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        print("Loopback request, native tool count", len(data.get("tools") or []), flush=True)
        path = self.path.split("?")[0]
        if path not in ("/v1/messages", "/v1/responses", "/v1/chat/completions"):
            self.send_error(404)
            return
        if (not native and data.get("tools")) or not (self.headers.get("x-api-key") == "offline-test-only" or
                                     self.headers.get("Authorization") == "Bearer offline-test-only"):
            self.send_error(403)
            return
        markers = re.findall(r"AW_TOOL_[a-f0-9]{32}:", json.dumps(data.get("messages", data.get("input"))))
        reply, n = "Offline", 0
        use_read = False
        if native and any(t.get("name") == "Read" for t in data.get("tools", [])):
            history = json.dumps(data.get("messages", []))
            if "NativeReadConfirmed" in history and "tool_result" in history:
                reply = "NativeVerified"
                OfflineMessages.markers.append("result")
            elif "review.html" in history and "tool_result" not in history:
                use_read = True
                OfflineMessages.markers.append("read")
        if markers:
            marker = markers[-1]
            if marker not in OfflineMessages.markers:
                OfflineMessages.markers.append(marker)
            n = 1 + OfflineMessages.markers.index(marker)
            print(f"Offline call {n}, native tools disabled", flush=True)
            reply = {
                1: marker + json.dumps(dict(tool="write", path="index.html", content="<h1>离线</h1>")),
                2: marker + json.dumps(dict(tool="command", program="where", args=["where.exe"])),
            }.get(n, "完成\n[FILE] index.html")
        if path == "/v1/chat/completions":
            expected = {"workbuddy": "glm-5.1", "workbuddy-ai": "fast-model"}[engine]
            if data["model"] != expected:
                self.send_error(400)
                return
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()
            for delta, reason in [({"role": "assistant", "content": reply}, None), ({}, "stop")]:
                chunk = dict(id="chatcmpl-local", object="chat.completion.chunk", model=expected, created=int(time.time()),
                             choices=[dict(index=0, delta=delta, finish_reason=reason)])
                self.wfile.write(f"data: {json.dumps(chunk)}\n\n".encode())
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()
            return
        if path == "/v1/responses":
            self.responses_api(reply)
            return
        message = dict(id=f"msg_local{n}", type="message", role="assistant", model=data["model"],
                       content=[], stop_reason=None, stop_sequence=None, usage=dict(input_tokens=50, output_tokens=1))
        events = [
            dict(type="message_start", message=message),
            dict(type="content_block_start", index=0, content_block=dict(type="text", text="")),
            dict(type="content_block_delta", index=0, delta=dict(type="text_delta", text=reply)),
            dict(type="content_block_stop", index=0),
            dict(type="message_delta", delta=dict(stop_reason="end_turn", stop_sequence=None), usage=dict(output_tokens=60)),
            dict(type="message_stop")
        ]
        if use_read:
            events[1]["content_block"] = dict(type="tool_use", id="toolu_offline", name="Read", input={})
            events[2]["delta"] = dict(type="input_json_delta", partial_json=json.dumps(
                dict(file_path=os.path.join(profile, "project", "review.html"))))
            events[4]["delta"]["stop_reason"] = "tool_use"
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        for event in events:
            self.wfile.write(f"event: {event['type']}\ndata: {json.dumps(event)}\n\n".encode())
        self.wfile.flush()


    def responses_api(self, text):
        item=dict(type="message",id="msg_1",role="assistant",content=[],status="in_progress")
        r=dict(id="resp_1",object="response",status="in_progress",model="gpt-4o",created_at=int(time.time()),output=[],error=None)
        part=dict(type="output_text",text="",annotations=[])
        done=dict(item,status="completed",content=[dict(part,text=text)])
        end=dict(r,status="completed",output=[done],usage=dict(input_tokens=5,output_tokens=3,total_tokens=8))
        events=[dict(type="response.created",response=r),dict(type="response.output_item.added",output_index=0,item=item),
                dict(type="response.content_part.added",item_id="msg_1",content_index=0,output_index=0,part=part),
                dict(type="response.output_text.delta",item_id="msg_1",content_index=0,output_index=0,delta=text),
                dict(type="response.output_text.done",item_id="msg_1",content_index=0,output_index=0,text=text),
                dict(type="response.content_part.done",item_id="msg_1",content_index=0,output_index=0,part=done["content"][0]),
                dict(type="response.output_item.done",output_index=0,item=done),dict(type="response.completed",response=end)]
        self.send_response(200)
        self.send_header("Content-Type","text/event-stream")
        self.end_headers()
        for i,e in enumerate(events):
            e['sequence_number']=i
            self.wfile.write(f"event: {e['type']}\ndata: {json.dumps(e)}\n\n".encode())
        self.wfile.flush()

engine = sys.argv[3]
native = engine == "native-claude-haha"
assert native or engine in ("claude-haha", "codex", "deveco", "workbuddy", "workbuddy-ai")
with tempfile.TemporaryDirectory(prefix="AgentWorkspace-loopback-") as profile:
    with ThreadingHTTPServer(("127.0.0.1", 0), OfflineMessages) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        result = subprocess.run([sys.argv[1], "test", "tests/AgentWorkspace.IntegrationTests",
                                 "--no-build", "--no-restore", "--filter",
                                 "FullyQualifiedName~NativeClientReadsInSelectedWorkspace" if native else
                                 "FullyQualifiedName~ApprovalBindsToTurnAndPayloadAndRecordsVerifiedFile",
                                 "--results-directory", sys.argv[2], "--logger", f"trx;LogFileName=loopback-{engine}.trx"],
                                env=dict(os.environ, AW_TEST_ENGINE=engine, AW_TEST_LOOPBACK_PORT=str(server.server_port), AW_TEST_PROFILE=profile))
        server.shutdown()
        ok = OfflineMessages.markers == ["read", "result"] if native else len(OfflineMessages.markers) == 3
        sys.exit(result.returncode or int(not ok))
