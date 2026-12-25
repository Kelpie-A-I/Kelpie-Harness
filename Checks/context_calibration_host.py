import base64
import json
import secrets
import sys
import tempfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Thread

from subagent_profiles_host import Smoke


PIN = "Hold the first synthetic constraint."
BULK = "v" * 6784
CANARY = "synthetic-estimate-canary"


class Provider(BaseHTTPRequestHandler):
    calls = []

    def log_message(self, *_):
        pass

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        messages = request["messages"]
        summary = messages[0]["content"].startswith("Update a concise handoff")
        last = messages[-1]["content"]
        if summary:
            assert BULK in last and not request["tools"]
            text, count = "Old filler can be discarded.", 870
        else:
            assert next(m["content"] for m in messages if m["role"] == "user") == PIN
            old = any(m["role"] == "assistant" and m["content"] == BULK for m in messages)
            text = BULK if last == PIN else "ok"
            count = 5582 if old else 680
        type(self).calls.append((summary, count))
        data = (json.dumps({"message": {"content": text}, "done": True,
                            "prompt_eval_count": count, "eval_count": 4}) + "\n").encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/x-ndjson")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)


class Probe(Smoke):
    def run(self, baseline):
        self.env.update(KELPIE_CHECKPOINTS=str(self.directory / "sealed"),
                        KELPIE_CHECKPOINT_KEY=base64.b64encode(secrets.token_bytes(32)).decode())
        project = {"project": "numeric-admission"}
        options = {"model": "main", "contextTokenBudget": 3700, "reserveTokens": 240,
                   "keepRecentTokens": 140, "codeMode": "Off", "maxCalls": 2}
        self.start()
        try:
            sid = self.call("POST", "/sessions/", 200, project)["id"]
            session = "/sessions/" + sid
            context = session + "/context-usage?project=numeric-admission"

            def send(text, expected=200, selected=None):
                return self.call("POST", session, expected, {"kind": "send", "text": text, "options": selected or options})

            self.call("GET", context, 401, authorized=False)
            self.call("GET", session + "/context-usage?project=other", 404)
            assert send(PIN) == BULK
            assert send("Check " + CANARY) == "ok"
            before = self.call("GET", context, 200)["snapshot"]
            assert before["reportedInputTokens"] == 5582 and before["inputBudgetTokens"] == 3460
            self.stop()
            self.start()
            self.call("POST", "/sessions/?recover=" + sid, 200, project)
            assert self.call("GET", context, 200)["snapshot"] is None
            assert send("Another check.") == "ok"
            snap = self.call("GET", context, 200)["snapshot"]
            task_id = self.call("GET", session + "/tasks?project=numeric-admission", 200)["tasks"][0]["id"]
            trace = self.call("GET", session + "/tasks/" + task_id + "?project=numeric-admission", 200)
            assert CANARY not in json.dumps(trace) + json.dumps(snap) and BULK not in json.dumps(trace)
            over = sum(not aux and count > 3460 for aux, count in Provider.calls)
            summaries = sum(aux for aux, _ in Provider.calls)
            if baseline:
                assert (over, summaries) == (2, 0) and snap["reportedInputTokens"] == 5582
            else:
                assert (over, summaries) == (1, 1) and snap["reportedInputTokens"] == 680
                assert snap["preflightSource"] == "receiptAdjusted"
                assert 0 < snap["structuralInputTokens"] < snap["preflightInputTokens"] <= 3460
                measured = [e["inference"] for e in trace["events"] if e.get("inference")]
                assert len(measured) == 2
                primary = next(m for m in measured if m["purpose"] == "response")
                assert primary["preflight"]["preflightInputTokens"] == snap["preflightInputTokens"]
                assert primary["inputTokens"] == 680 and next(m for m in measured if m["purpose"] == "ContextCompaction").get("preflight") is None
                previous = len(Provider.calls)
                send("12345," * 3000, 422)
                task_id = self.call("GET", session + "/tasks?project=numeric-admission", 200)["tasks"][0]["id"]
                blocked = self.call("GET", session + "/tasks/" + task_id + "?project=numeric-admission", 200)
                assert len(Provider.calls) == previous and self.call("GET", context, 200)["snapshot"] == snap
                assert any(e["kind"] == "context_preflight_blocked" and e["status"] == "blocked" for e in blocked["events"])
            print(f"PASS authenticated Host ({'baseline' if baseline else 'candidate'}): primary overshoots={over}, summaries={summaries}, "
                  f"restored receipt={snap['reportedInputTokens']}, 3 primary requests, fixed 3700/240 window")
        finally:
            self.stop()


if __name__ == "__main__":
    dotnet, host, *extra = sys.argv[1:]
    with ThreadingHTTPServer(("127.0.0.1", 0), Provider) as server, tempfile.TemporaryDirectory() as directory:
        worker = Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            endpoint = f"http://127.0.0.1:{server.server_port}/api/chat"
            Probe(dotnet, str(Path(host).resolve()), Path(directory), endpoint).run(extra == ["--baseline"])
        finally:
            server.shutdown()
            worker.join()
