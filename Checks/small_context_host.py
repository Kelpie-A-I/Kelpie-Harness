import json
import sys
import tempfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Thread

from subagent_profiles_host import Smoke


MARKER = "PRIVATE-ORIGIN-572"
CURRENT = "PRIVATE-CURRENT-419"
DENSE = '晶🌒SãoΔ𝄞 {"a":"\\d"} ' * 68


class Provider(BaseHTTPRequestHandler):
    mode = "ok"
    summaries = primary = 0

    def log_message(self, *_):
        pass

    def do_POST(self):
        payload = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        rows = payload["messages"]
        instructions = rows[0]["content"]
        if instructions.startswith("Update a concise handoff"):
            type(self).summaries += 1
            assert not payload.get("tools") and len(rows) == 2
            assert MARKER in rows[1]["content"]
            text = MARKER if self.mode == "ok" else "晶" * 6000
            count = 541
        else:
            type(self).primary += 1
            prompt = rows[-1]["content"]
            if prompt == "pinned goal":
                text = MARKER + DENSE
            elif prompt == "latest user direction":
                text = CURRENT + DENSE
            else:
                assert any("Historical notes for messages" in row.get("content", "") and
                           MARKER in row["content"] for row in rows)
                assert rows[1]["content"] == "pinned goal" and any(CURRENT in row.get("content", "") for row in rows)
                text = "evidence kept"
            count = 121
        body = (json.dumps({"message": {"content": text}, "done": True,
                            "eval_count": 8, "prompt_eval_count": count}) + "\n").encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Content-Type", "application/x-ndjson")
        self.end_headers()
        self.wfile.write(body)


class Trial(Smoke):
    def run(self):
        self.start()
        try:
            for mode in ("ok", "oversized"):
                Provider.mode = mode
                sid = self.call("POST", "/sessions/", 200, {"project": "small-context"})["id"]
                session = "/sessions/" + sid
                options = {"model": "main", "codeMode": "Off", "contextTokenBudget": 12000, "reserveTokens": 240}
                for prompt in ("pinned goal", "latest user direction"):
                    self.call("POST", session, 200, {"kind": "send", "text": prompt, "options": options})
                before = self.call("GET", session, 200)["history"]
                summaries, primary = Provider.summaries, Provider.primary
                options.update(contextTokenBudget=2600, keepRecentTokens=90, contextTurns=1, systemPrompt="header " * 240)
                answer = self.call("POST", session, 200 if mode == "ok" else 422,
                                   {"kind": "send", "text": "verify the evidence", "options": options})
                self.call("GET", session + "/tasks?project=small-context", 401, authorized=False)
                tid = self.call("GET", session + "/tasks?project=small-context", 200)["tasks"][0]["id"]
                trace = self.call("GET", session + "/tasks/" + tid + "?project=small-context", 200)
                history = self.call("GET", session, 200)["history"]
                assert history[:len(before)] == before
                assert MARKER not in json.dumps(trace) and CURRENT not in json.dumps(trace)
                measured = [e["inference"] for e in trace["events"] if e.get("inference")]
                usage = [m for m in measured if m["purpose"] == "ContextCompaction"]
                assert Provider.summaries == summaries + 1 and len(usage) == 1 and usage[0]["inputTokens"] == 541
                if mode == "ok":
                    assert Provider.primary == primary + 1 and answer == "evidence kept"
                    assert len(history) == len(before) + 2 and any(e["kind"] == "context_compacted" for e in trace["events"])
                else:
                    blocked = [e for e in trace["events"] if e["kind"] == "context_preflight_blocked"]
                    assert Provider.primary == primary and history == before and len(blocked) == 1
                    assert blocked[0]["span"]["source"] == "history_projection" and blocked[0]["status"] == "blocked"
                print(f"PASS authenticated Host/Ollama {mode}: one accounted summary, "
                      f"{Provider.primary - primary} new primary, private trace and canonical evidence")
        finally:
            self.stop()


def main(dotnet, host):
    with tempfile.TemporaryDirectory() as scratch, ThreadingHTTPServer(("127.0.0.1", 0), Provider) as provider:
        runner = Thread(target=provider.serve_forever, daemon=True)
        runner.start()
        try:
            endpoint = f"http://127.0.0.1:{provider.server_port}/api/chat"
            Trial(dotnet, str(Path(host).resolve()), Path(scratch), endpoint).run()
        finally:
            provider.shutdown()
            runner.join()


if __name__ == "__main__":
    main(*sys.argv[1:])
