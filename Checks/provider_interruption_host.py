import base64
from concurrent.futures import ThreadPoolExecutor
from contextlib import suppress
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import socket
import struct
import sys
import tempfile
from threading import Event, Thread

from subagent_profiles_host import Smoke


MARK = "synthetic-provider-payload-marker"
RESET_MARK = "synthetic-reset-delta-observed"
EXPECTED = {
    "code": "provider_response_interrupted",
    "message": "The model provider did not return a complete response. Inspect the session history before retrying."
}


class Provider(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    disable_nagle_algorithm = True

    def log_message(self, *_):
        pass

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        command = request["messages"][-1]["content"]
        self.server.requests += 1
        if command == "wait":
            self.server.entered.set()
            self.server.release.wait(8)
        if command in ("before-headers", "partial", "reset-after-delta", "wait"):
            if command in ("partial", "reset-after-delta"):
                marker = RESET_MARK if command == "reset-after-delta" else MARK
                data = (json.dumps({"message": {"content": marker}, "done": False}) + "\n").encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/x-ndjson")
                self.send_header("Content-Length", str(len(data) + 32))
                self.end_headers()
                self.wfile.write(data)
                self.wfile.flush()
            self.close_connection = True
            if command == "reset-after-delta":
                self.server.reset_ready.set()
                if self.server.reset_now.wait(8):
                    self.connection.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER,
                                               struct.pack("hh" if os.name == "nt" else "ii", 1, 0))
                    socket.close(self.connection.detach())
                    return
            with suppress(OSError):
                self.connection.shutdown(socket.SHUT_RDWR)
            return
        data = b"invalid " + MARK.encode() if command == "malformed" else (
            json.dumps({"message": {"content": "done"}, "done": True, "prompt_eval_count": 12, "eval_count": 1}) + "\n").encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/x-ndjson")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


def run(dotnet, assembly, root, server):
    host = Smoke(dotnet, assembly, root, f"http://127.0.0.1:{server.server_port}/api/chat")
    store = root / "checkpoints"
    host.env.update(KELPIE_CHECKPOINTS=str(store), KELPIE_CHECKPOINT_KEY=base64.b64encode(secrets.token_bytes(32)).decode())
    project = {"project": "provider-interruption"}
    host.start()
    try:
        sid = host.call("POST", "/sessions/", 200, project)["id"]
        path = "/sessions/" + sid
        tasks = path + "/tasks?project=provider-interruption"
        def send(text, status, options=None):
            return host.call("POST", path, status, {"kind": "send", "text": text,
                             "options": options or {"model": "main", "codeMode": "Off"}})
        def last_task():
            tid = host.call("GET", tasks, 200)["tasks"][0]["id"]
            return host.call("GET", path + "/tasks/" + tid + "?project=provider-interruption", 200)

        assert send("baseline", 200) == "done"
        for shape in ("before-headers", "partial", "reset-after-delta"):
            before = server.requests
            history = host.call("GET", path, 200)["history"]
            if shape == "reset-after-delta":
                with ThreadPoolExecutor(max_workers=1) as executor:
                    result = executor.submit(send, shape, 502)
                    client = HTTPConnection("127.0.0.1", 5248, timeout=5)
                    try:
                        assert server.reset_ready.wait(5)
                        client.request("GET", path + "/events?after=0", headers={"Authorization": "Bearer " + host.token})
                        stream = client.getresponse()
                        assert stream.status == 200
                        for line in stream:
                            activity = json.loads(line).get("Activity") or {}
                            if activity.get("Kind") == "message_update" and activity.get("Detail") == RESET_MARK:
                                break
                        else:
                            raise AssertionError("Expected a parsed provider delta before the connection reset")
                    finally:
                        client.close()
                        server.reset_now.set()
                    assert result.result(timeout=5) == EXPECTED
            else:
                assert send(shape, 502) == EXPECTED
            assert server.requests == before + 1
            assert host.call("GET", path, 200)["history"] == history
            trace = last_task()
            failures = [event["inference"] for event in trace["events"] if event["kind"] == "inference"]
            assert trace["summary"]["status"] == "failed" and all(value not in json.dumps(trace) for value in (MARK, RESET_MARK))
            assert len(failures) == 1 and failures[0]["status"] == "failed"
            assert failures[0]["inputTokens"] is None and failures[0]["outputTokens"] is None
            assert trace["usage"][0]["unknownInputRequests"] == trace["usage"][0]["unknownOutputRequests"] == 1
            host.stop()
            host.start()
            assert host.call("POST", "/sessions/?recover=" + sid, 200, project)["id"] == sid
            assert last_task() == trace and server.requests == before + 1
            assert send("explicit new turn", 200) == "done"
        before = server.requests
        send("q" * 20000, 422, {"model": "main", "codeMode": "Off", "contextTokenBudget": 320})
        assert server.requests == before
        with ThreadPoolExecutor(max_workers=1) as executor:
            waiting = executor.submit(send, "wait", 499)
            assert server.entered.wait(5)
            host.call("POST", path, 204, {"kind": "cancel"})
            waiting.result(timeout=5)
            server.release.set()
        assert last_task()["summary"]["status"] == "cancelled"
        assert send("malformed", 500) is None
        backup = root / "saved-checkpoints"
        store.rename(backup)
        try:
            store.write_bytes(b"ordinary storage failure")
            assert send("checkpoint unavailable", 500) is None
        finally:
            if store.is_file():
                store.unlink()
            backup.rename(store)
        print("PASS typed 502 for provider disconnect boundaries including TCP reset after a parsed delta; explicit retry, unknown usage, restart, cancellation, overflow and independent failures")
    finally:
        server.reset_now.set()
        server.release.set()
        host.stop()


if __name__ == "__main__":
    with socket.socket() as probe:
        if probe.connect_ex(("127.0.0.1", 5248)) == 0:
            raise SystemExit("Loopback port 5248 is in use.")
    with ThreadingHTTPServer(("127.0.0.1", 0), Provider) as server, tempfile.TemporaryDirectory() as directory:
        server.requests = 0
        server.entered, server.release = Event(), Event()
        server.reset_ready, server.reset_now = Event(), Event()
        worker = Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            run(sys.argv[1], str(Path(sys.argv[2]).resolve()), Path(directory), server)
        finally:
            server.shutdown()
            worker.join()
