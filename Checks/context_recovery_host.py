import base64
import json
import secrets
import socket
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPException
from time import monotonic, sleep
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Thread

from subagent_profiles_host import Smoke


PIN = "Keep the read-only fixture constraint."
EVIDENCE = "HISTORIC-724"


class Inference(BaseHTTPRequestHandler):
    summaries = 0
    requests = 0

    def log_message(self, *_):
        pass

    def do_POST(self):
        type(self).requests += 1
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        messages = request["messages"]
        if "Update a concise handoff" in messages[0]["content"]:
            type(self).summaries += 1
            text = EVIDENCE if EVIDENCE in messages[-1]["content"] else "No further evidence."
        else:
            assert next(m["content"] for m in messages if m["role"] == "user") == PIN
            if messages[-1]["content"] == PIN:
                text = EVIDENCE
            else:
                assert any(EVIDENCE in m["content"] for m in messages if m["role"] == "assistant")
                text = "resumed with evidence" if messages[-1]["content"] == "resume now" else "z" * 640
        message = {"content": text}
        if messages[-1]["content"] == "request fixture choice":
            message = {"content": "", "tool_calls": [
                {"function": {"name": "ask_user", "arguments": {"question": "Which fixture label?"}}}
            ]}
        row = {"message": message, "done": True, "eval_count": 6, "prompt_eval_count": 30}
        data = (json.dumps(row) + "\n").encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/x-ndjson")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


class Recovery(Smoke):
    def restart(self):
        self.host.kill()
        self.host.wait(timeout=5)
        self.log.close()
        self.start()

    def check_pending_recovery(self, send, session, recover, project):
        with ThreadPoolExecutor(max_workers=1) as pool:
            pending = pool.submit(send, "request fixture choice")
            deadline = monotonic() + 5
            while not self.call("GET", session, 200)["pendingInteractions"]:
                if monotonic() > deadline or pending.done():
                    raise AssertionError("Expected a pending interaction")
                sleep(.01)
            assert self.call("POST", session, 409, {"kind": "send", "text": "busy"}) is None
            self.restart()
            try:
                pending.result(timeout=5)
            except (OSError, HTTPException):
                pass
            else:
                raise AssertionError("An interrupted HTTP call unexpectedly completed")
        self.call("POST", recover, 200, project)
        assert self.call("GET", session, 200)["reviewRequired"]
        count = Inference.requests
        conflict = self.call("POST", session, 409, {"kind": "send", "text": "still blocked"})
        assert conflict["code"] == "recovery_review_required"
        assert conflict["nextCommand"] == "acknowledge_recovery" and "Inspect" in conflict["message"]
        assert EVIDENCE not in json.dumps(conflict) and Inference.requests == count
        self.call("POST", session, 204, {"kind": "acknowledge_recovery"})
        assert send("resume now") == "resumed with evidence"

    def run(self):
        self.env.update(KELPIE_CHECKPOINTS=str(self.directory / "checkpoints"),
                        KELPIE_CHECKPOINT_KEY=base64.b64encode(secrets.token_bytes(32)).decode())
        project = {"project": "long-run"}
        options = {"model": "main", "contextTokenBudget": 2400, "keepRecentTokens": 400, "codeMode": "Off"}
        self.start()
        try:
            session_id = self.call("POST", "/sessions/", 200, project)["id"]
            session = "/sessions/" + session_id
            recover = "/sessions/?recover=" + session_id

            def send(text):
                return self.call("POST", session, 200, {"kind": "send", "text": text, "options": options})

            send(PIN)
            for turn in range(160):
                send("observation " + str(turn))
            before = Inference.summaries
            assert before >= 10
            assert len(self.call("GET", session, 200)["history"]) == 322
            for _ in range(2):
                self.restart()
                assert self.call("POST", recover, 200, project)["id"] == session_id
                count = Inference.requests
                veto = dict(options, decisionPolicy={"context": {"strategy": "hybrid", "allowGenerativeSummary": False}})
                self.call("POST", session, 422, {"kind": "send", "text": "temporarily disable summary", "options": veto})
                assert Inference.requests == count
                assert len(self.call("GET", session, 200)["history"]) == 322
                denied_id = self.call("GET", session + "/tasks?project=long-run", 200)["tasks"][0]["id"]
                denied_trace = self.call("GET", session + "/tasks/" + denied_id + "?project=long-run", 200)
                assert not any(e["kind"] == "context_handoff_restored" for e in denied_trace["events"])
            assert send("resume now") == "resumed with evidence"
            assert len(self.call("GET", session, 200)["history"]) == 324
            task_id = self.call("GET", session + "/tasks?project=long-run", 200)["tasks"][0]["id"]
            trace = self.call("GET", session + "/tasks/" + task_id + "?project=long-run", 200)
            assert sum(e["kind"] == "context_handoff_restored" for e in trace["events"]) == 1
            assert EVIDENCE not in json.dumps(trace)
            assert Inference.summaries - before <= 1
            resumed_summaries = Inference.summaries - before
            self.check_pending_recovery(send, session, recover, project)
            print(f"PASS authenticated Host: 161 turns, {before} summaries, two killed processes, "
                  f"{resumed_summaries} new summaries, two policy vetoes without inference, canonical history and private trace verified; "
                  "a third interruption required explicit review before inference")
        finally:
            self.stop()


def main(dotnet, host):
    with socket.socket() as probe:
        if probe.connect_ex(("127.0.0.1", 5248)) == 0:
            raise SystemExit("Loopback port 5248 is in use. Run this fixture after the other Host has stopped.")
    with ThreadingHTTPServer(("127.0.0.1", 0), Inference) as server, tempfile.TemporaryDirectory() as directory:
        worker = Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            endpoint = f"http://127.0.0.1:{server.server_port}/api/chat"
            Recovery(dotnet, str(Path(host).resolve()), Path(directory), endpoint).run()
        finally:
            server.shutdown()
            worker.join()


if __name__ == "__main__":
    main(*sys.argv[1:])
