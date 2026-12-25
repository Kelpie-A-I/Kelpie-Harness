import json
import re
import sys
import tempfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Thread

from subagent_profiles_host import Smoke


class Provider(BaseHTTPRequestHandler):
    summaries = []
    primaries = []
    truncate = False

    def log_message(self, *_):
        pass

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        messages = request["messages"]
        prompt = messages[-1]["content"]
        finish, count, output = "stop", 125, 2
        if messages[0]["content"].startswith("Update a concise handoff"):
            assert not request["tools"] and len(messages) == 2
            self.summaries.append(prompt)
            if len(self.summaries) == 1:
                finish, count, output = "length", 270, 768
                text = "PARTIAL-FRAGMENT"
            else:
                text = " ".join(sorted(set(re.findall(r"PRIOR_[0-9]+_PROOF", prompt))))
        elif self.truncate:
            self.primaries.append(messages)
            text = "kept"
        else:
            n = int(prompt.split()[-1])
            text = f"PRIOR_{n}_PROOF " + chr(65 + n) * (2100 + n * 10)
        body = (json.dumps({"message": {"content": text}, "done": True, "done_reason": finish,
                            "eval_count": output, "prompt_eval_count": count}) + "\n").encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Content-Type", "application/x-ndjson")
        self.end_headers()
        self.wfile.write(body)


class Trial(Smoke):
    def run(self):
        self.start()
        try:
            sid = self.call("POST", "/sessions/", 200, {"project": "refit"})["id"]
            session = "/sessions/" + sid
            options = {"model": "main", "codeMode": "Off", "contextTokenBudget": 20000, "reserveTokens": 240}
            for n in range(9):
                self.call("POST", session, 200, {"kind": "send", "text": f"phase {n}", "options": options})
            before = self.call("GET", session, 200)["history"]
            Provider.truncate = True
            options.update(contextTokenBudget=3072, keepRecentTokens=96)
            answer = self.call("POST", session, 200, {"kind": "send", "text": "Finish from the records.", "options": options})
            self.call("GET", session + "/tasks?project=refit", 401, authorized=False)
            tid = self.call("GET", session + "/tasks?project=refit", 200)["tasks"][0]["id"]
            trace = self.call("GET", session + "/tasks/" + tid + "?project=refit", 200)
            events = trace["events"]
            assert answer == "kept" and self.call("GET", session, 200)["history"][:len(before)] == before
            assert 2 <= len(Provider.summaries) <= 4 and Provider.summaries[0].startswith(Provider.summaries[1])
            assert len(set(Provider.summaries)) == len(Provider.summaries) and len(Provider.primaries) == 1
            visible = json.dumps(Provider.primaries[0])
            assert all(f"PRIOR_{n}_PROOF" in visible for n in range(9)) and "PARTIAL-FRAGMENT" not in visible
            assert "PRIOR_" not in json.dumps(events) and "PARTIAL-FRAGMENT" not in json.dumps(events)
            replanned = [e for e in events if e["kind"] == "context_summary_replanned"]
            assert len(replanned) == 1 and replanned[0]["span"]["durationMs"] >= 0
            summaries = [e["inference"] for e in events if (e.get("inference") or {}).get("purpose") == "ContextCompaction"]
            assert len(summaries) == len(Provider.summaries) and summaries[0]["status"] == "failed"
            assert summaries[0]["inputTokens"] == 270 and summaries[0]["outputTokens"] == 768
            print(f"PASS authenticated Host: {len(summaries)} distinct summary receipts, one fitting primary, all nine records preserved")
        finally:
            self.stop()


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as directory, ThreadingHTTPServer(("127.0.0.1", 0), Provider) as server:
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            Trial(sys.argv[1], str(Path(sys.argv[2]).resolve()), Path(directory),
                  f"http://127.0.0.1:{server.server_port}/api/chat").run()
        finally:
            server.shutdown()
            thread.join()
