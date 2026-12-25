import base64
import concurrent.futures
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import secrets
import shutil
import sys
import tempfile
from threading import Thread
from time import monotonic, sleep

from subagent_profiles_host import Smoke


SECRET = "fixture-observability-sensitive-content"


class Inference(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        if self.headers.get("Transfer-Encoding") == "chunked":
            body = bytearray()
            while count := int(self.rfile.readline(64).strip(), 16):
                assert count <= 131072 - len(body)
                body.extend(self.rfile.read(count))
                assert self.rfile.read(2) == b"\r\n"
            assert self.rfile.read(2) == b"\r\n"
        else:
            count = int(self.headers["Content-Length"])
            assert 0 < count <= 131072
            body = self.rfile.read(count)
        request = json.loads(body)
        if self.path == "/script-chat":
            self.script_chat(request)
            return
        if self.path == "/mcp":
            method = request["method"]
            if method == "notifications/initialized":
                self.send_response(202)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            if method == "initialize":
                result = {"protocolVersion": "2025-06-18"}
            elif method == "tools/call":
                assert request["params"] == {"name": "lookup_profile", "arguments": {}}
                result = {"content": [{"type": "text", "text": SECRET}]}
            else:
                raise AssertionError(method)
            self.reply({"jsonrpc": "2.0", "id": request["id"], "result": result})
            return
        if self.path == "/decisions":
            answers = {}
            for key, question in request["questions"].items():
                if question["type"] == "choice":
                    criteria = question["criteria"]
                    selected = next((option for option, label in criteria.items() if label == "verified"), None)
                    if selected:
                        answers[key] = {"choice": selected, "confidence": 1}
            self.reply({"answers": answers, "usage": {"input_tokens": 7, "output_tokens": 2, "cost": .0001}})
            return
        assert self.path == "/api/chat"
        messages = request["messages"]
        user_index = max(i for i, message in enumerate(messages) if message["role"] == "user")
        recent = messages[user_index:]
        text = recent[0]["content"]
        if text.startswith("Measure throughput"):
            slower = text.endswith("second")
            self.stream({"message": {"content": SECRET[:10]}, "done": False},
                        {"message": {"content": SECRET[10:]}, "done": True, "prompt_eval_count": 13,
                         "eval_count": 15 if slower else 5, "eval_duration": 500_000_000 if slower else 250_000_000})
            return
        tools_complete = any(message["role"] == "tool" for message in recent)
        message = {"content": SECRET}
        if request["model"] == "main" and not tools_complete:
            if text.startswith("Delegate"):
                message = {"content": "", "tool_calls": [
                    {"function": {"name": "subagent", "arguments": {"profile": "explorer", "task": "Inspect the note"}}}
                ]}
            elif text.startswith("Use trace connector"):
                message = {"content": "", "tool_calls": [
                    {"function": {"name": "mcp__trace_lookup", "arguments": {}}}
                ]}
            elif text.startswith(("Approve", "Cancel", "Reject")):
                message = {"content": "", "tool_calls": [
                    {"function": {"name": "read", "arguments": {"resource": "note"}}}
                ]}
        if request["model"] == "specialist" and not tools_complete:
            message = {"content": "", "tool_calls": [
                {"function": {"name": "read", "arguments": {"resource": "note"}}}
            ]}
        body = {"message": message, "done": True}
        if text.startswith("Input only"):
            body.update(prompt_eval_count=13)
        elif not text.startswith("No usage"):
            body.update(prompt_eval_count=13, eval_count=5)
        self.reply(body, stream=True)

    def script_chat(self, request):
        messages = request["messages"]
        assert SECRET not in json.dumps(messages)
        if messages[-1]["role"] == "user":
            function, = [t["function"] for t in request["tools"] if t["function"]["name"] == "codemode"]
            assert "JSON array" in function["description"] and "do not resend" in function["description"]
            schema = function["parameters"]
            assert schema["required"] == ["code"] and schema["additionalProperties"] is False
            assert "C# statements" in schema["properties"]["code"]["description"]
            delta = {"tool_calls": [{"index": 0, "id": "script-fixture", "type": "function",
                                     "function": {"name": "codemode", "arguments": json.dumps({"script": SECRET})}}]}
            finish = "tool_calls"
        else:
            call, = messages[-2]["tool_calls"]
            assert call["id"] == messages[-1]["tool_call_id"] == "script-fixture"
            assert json.loads(call["function"]["arguments"]) == {"code": ""}
            receipt = json.loads(messages[-1]["content"])
            assert receipt["Success"] is False and "No script or brokered operation ran for this call" in receipt["Text"]
            delta, finish = {"content": "inspected failure"}, "stop"
        frames = [{"choices": [{"delta": delta, "finish_reason": finish}]},
                  {"choices": [], "usage": {"prompt_tokens": 11, "completion_tokens": 3}}]
        body = ("".join("data: " + json.dumps(frame) + "\n" for frame in frames) + "data: [DONE]\n").encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def stream(self, first, final):
        before, after = [json.dumps(value).encode() + b"\n" for value in (first, final)]
        self.send_response(200)
        self.send_header("Content-Type", "application/x-ndjson")
        self.send_header("Content-Length", str(len(before) + len(after)))
        self.end_headers()
        sleep(.05)
        self.wfile.write(before)
        self.wfile.flush()
        sleep(.02)
        self.wfile.write(after)

    def reply(self, value, stream=False):
        body = json.dumps(value).encode() + (b"\n" if stream else b"")
        self.send_response(200)
        self.send_header("Content-Type", "application/x-ndjson" if stream else "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


class Observability(Smoke):
    def __init__(self, dotnet, host, directory, address):
        super().__init__(dotnet, host, directory, address + "/api/chat")
        profiles = directory / "models.json"
        models = json.loads(profiles.read_text())
        models["script-contract"] = {"Provider": "custom", "Model": "script-contract", "Endpoint": address + "/script-chat"}
        profiles.write_text(json.dumps(models))
        definitions = directory / "decisions.json"
        definitions.write_text(json.dumps({"advisor": {
            "provider": "custom", "model": "fixture-decision", "endpoint": address + "/decisions"
        }}))
        skill = directory / "trace-skill.md"
        skill.write_text(SECRET)
        bindings = directory / "bindings.json"
        bindings.write_text(json.dumps({
            "Tools": {"trace_lookup": {"Endpoint": address + "/mcp", "Tool": "lookup_profile",
                                       "Arguments": {}, "ReadOnly": True, "Namespace": "trace-connector"}},
            "Skills": {"trace-audit": {"Description": "Synthetic audit fixture", "Path": str(skill)}}
        }))
        self.env.update(KELPIE_DECISION_PROFILES=str(definitions), KELPIE_BINDINGS=str(bindings),
                        KELPIE_CHECKPOINTS=str(directory / "checkpoints"),
                        KELPIE_CHECKPOINT_KEY=base64.b64encode(secrets.token_bytes(32)).decode(),
                        KELPIE_TOKEN_PRICES='{"main":{"Input":2,"Output":4},"specialist":{"Input":1,"Output":1}}')

    def wait_for(self, condition, delay=10):
        until = monotonic() + delay
        while monotonic() < until:
            if result := condition():
                return result
            sleep(.01)
        raise AssertionError("Expected fixture state did not arrive.")

    def send(self, session, text, status=200, **options):
        return self.call("POST", session, status, {"kind": "send", "text": text,
                         "options": {"model": "main", "codeMode": "Off", **options}})

    def run(self):
        self.start()
        try:
            script_session = "/sessions/" + self.call("POST", "/sessions/", 200, {"project": "script-contract"})["id"]
            assert self.send(script_session, "Inspect an invalid Code Mode call", model="script-contract", codeMode="Only",
                             maxTurns=2, maxCalls=1) == "inspected failure"
            task, = self.call("GET", script_session + "/tasks?project=script-contract", 200)["tasks"]
            trace = self.call("GET", script_session + "/tasks/" + task["id"] + "?project=script-contract", 200)
            receipt, = [e for e in trace["events"] if e["kind"] == "tool_result"]
            inferences = [e for e in trace["events"] if e.get("inference")]
            assert task["status"] == "completed" and [e["status"] for e in inferences] == ["failed", "completed"]
            assert receipt["status"] == "failed" and receipt["span"]["source"] == "invalid_code_arguments"
            assert receipt["span"]["parentId"] == inferences[0]["span"]["id"] and receipt["span"]["durationMs"] >= 0
            assert not any(e.get("span") and e["span"]["parentId"] == receipt["span"]["id"] for e in trace["events"])
            assert SECRET not in json.dumps(trace) and trace["usage"][0]["requests"] == 2
            session_id = self.call("POST", "/sessions/", 200, {"project": "review", "decisionModel": "advisor"})["id"]
            session = "/sessions/" + session_id
            context_usage = session + "/context-usage?project=review"
            self.call("GET", context_usage, 401, authorized=False)
            self.call("GET", session + "/context-usage?project=other", 404)
            assert self.call("GET", context_usage, 200) == {"snapshot": None}
            tasks = session + "/tasks?project=review"
            self.call("GET", tasks, 401, authorized=False)
            quota = "/sessions/subscription-quotas"
            self.call("GET", quota, 401, authorized=False)
            assert self.call("GET", quota, 200) == [{"provider": "openai", "source": "codex_app_server",
                "accountScope": None, "status": "unavailable", "observedAt": None, "windows": []}]
            self.call("GET", session + "/tasks?project=other", 404)
            assert self.call("GET", tasks, 200)["tasks"] == []
            other = "/sessions/" + self.call("POST", "/sessions/", 200, {"project": "other"})["id"]
            with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
                future = pool.submit(self.send, session, "Approve " + SECRET)
                prompt = self.wait_for(lambda: next(iter(self.call("GET", session, 200)["pendingInteractions"]), None))
                running = self.call("GET", tasks, 200)["tasks"][0]
                assert running["status"] == "running"
                timeline = f"{session}/tasks/{running['id']}?project=review"
                self.call("GET", timeline, 404)
                assert self.send(other, "No usage " + SECRET) == SECRET
                self.call("POST", session, 204, {"kind": "reply", "text": "approve", "interaction": prompt["id"]})
                assert future.result(timeout=15) == SECRET
                approval = self.call("GET", timeline, 200)
                assert [e["status"] for e in approval["events"] if e["kind"] == "approval_resolved"] == ["approved"]
                assert approval["summary"]["status"] == "completed"
                started = next(e["span"] for e in approval["events"] if e["kind"] == "tool_started")
                waiting = next(e["span"] for e in approval["events"] if e["kind"] == "approval_resolved")
                assert waiting["parentId"] == started["id"] and waiting["durationMs"] >= 0
                assert SECRET not in json.dumps(approval)
                assert any(e["kind"] == "tool_result" and e["status"] == "completed" for e in approval["events"])
                assert next(row for row in approval["usage"] if row["kind"] == "llm")["inputTokens"] == 26
                window = self.call("GET", context_usage, 200)["snapshot"]
                assert window["requestNumber"] == 2 and window["reportedInputTokens"] == 13
                assert window["categories"]["toolResults"]["tokens"] > 0 and SECRET not in json.dumps(window)
                assert self.call("GET", timeline, 200) == approval
                estimated = self.call("GET", other + "/context-usage?project=other", 200)["snapshot"]
                assert estimated["occupied"]["source"] == "estimated" and estimated["capacityTokens"] is None
                no_usage = self.call("GET", other + "/tasks?project=other", 200)["usage"][0]
                assert no_usage["inputTokens"] is None and no_usage["unknownInputRequests"] == 1
                assert no_usage["rateLimits"] is None
                self.call("GET", timeline + "&limit=0", 400)
                self.call("GET", timeline + "&after=-1", 400)
                page = self.call("GET", timeline + "&limit=2", 200)
                assert page["hasMore"] and not page["gap"] and len(page["events"]) == 2
                second = self.call("GET", timeline + "&after=" + str(page["nextAfter"]), 200)
                assert second["events"][0]["sequence"] == page["nextAfter"] + 1
                self.call("GET", timeline.replace("project=review", "project=other"), 404)
                self.call("GET", timeline.replace(session, other), 404)
                failed = pool.submit(self.send, session, "Cancel " + SECRET, 499)
                self.wait_for(lambda: self.call("GET", session, 200)["pendingInteractions"])
                self.call("POST", session, 204, {"kind": "cancel"})
                assert failed.result(timeout=15) is None
                cancelled = self.call("GET", tasks, 200)["tasks"][0]
                assert cancelled["status"] == "cancelled"
                trace = self.call("GET", f"{session}/tasks/{cancelled['id']}?project=review", 200)
                assert "task_cancelled" in {e["kind"] for e in trace["events"]}
                assert any(e["kind"] == "approval_resolved" and e["status"] == "cancelled" for e in trace["events"])

            connector = "/sessions/" + self.call("POST", "/sessions/", 200,
                                                 {"project": "connector", "approval": "FullAccess"})["id"]
            self.send(connector, "Use trace connector", skills=["trace-audit"])
            connector_context = self.call("GET", connector + "/context-usage?project=connector", 200)["snapshot"]
            assert all(connector_context["categories"][key]["tokens"] > 0
                       for key in ("skills", "toolDefinitions", "toolResults"))
            assert SECRET not in json.dumps(connector_context)
            connector_id = self.call("GET", connector + "/tasks?project=connector", 200)["tasks"][0]["id"]
            trace = self.call("GET", f"{connector}/tasks/{connector_id}?project=connector", 200)
            assert trace["summary"]["traceCounts"]["toolCalls"] == 1
            mcp = next(e["span"] for e in trace["events"] if e["kind"] == "mcp_tool_end")
            tool = next(e["span"] for e in trace["events"] if e["kind"] == "tool_result")
            skill = next(e["span"] for e in trace["events"] if e["kind"] == "skill_load_end")
            assert mcp["mcp"] == {"connector": "trace-connector", "tool": "lookup_profile"}
            assert mcp["parentId"] == tool["id"] and mcp["status"] == "completed"
            assert skill["name"] == "trace-audit" and skill["source"] == "explicit" and skill["status"] == "completed"
            assert SECRET not in json.dumps(trace)

            partial = "/sessions/" + self.call("POST", "/sessions/", 200, {"project": "partial"})["id"]
            self.send(partial, "Input only")
            window = self.call("GET", partial + "/context-usage?project=partial", 200)["snapshot"]
            assert window["reportedInputTokens"] == 13 and window["occupied"]["source"] == "reported"
            assert window["categoryAllocationStatus"] == "exceedsReportedInput" and window["differenceFromEstimate"] < 0
            assert all(row["percentOfWindow"] is None for row in window["categories"].values())
            partial_usage = self.call("GET", partial + "/tasks?project=partial", 200)["usage"][0]
            assert partial_usage["inputTokens"] == 13 and partial_usage["outputTokens"] is None
            assert partial_usage["unknownInputRequests"] == 0 and partial_usage["unknownOutputRequests"] == 1
            assert partial_usage["responseTiming"]["providerGeneration"] is None

            timed = "/sessions/" + self.call("POST", "/sessions/", 200, {"project": "timing"})["id"]
            timed_tasks = timed + "/tasks?project=timing"
            assert self.send(timed, "Measure throughput first") == SECRET
            assert self.send(timed, "Measure throughput second") == SECRET
            assert self.send(timed, "No usage") == SECRET
            timed_view = self.call("GET", timed_tasks, 200)
            row = timed_view["usage"][0]
            assert row["requests"] == 3 and row["outputTokens"] == 20 and row["unknownOutputRequests"] == 1
            rate = row["responseTiming"]
            assert rate["firstTextRequests"] == 3 and rate["averageTimeToFirstTextMs"] > 0
            assert rate["providerGeneration"]["requests"] == 2
            assert rate["providerGeneration"]["durationMs"] == 750
            assert abs(rate["providerGeneration"]["tokensPerSecond"] - 20 / .75) < 1e-8
            assert rate["observedStream"] is None
            timed_task_id = timed_view["tasks"][-1]["id"]
            timed_task = self.call("GET", f"{timed}/tasks/{timed_task_id}?project=timing", 200)
            inference = next(event["inference"] for event in timed_task["events"] if event["kind"] == "inference")
            assert inference["responseTiming"]["timeToFirstTextMs"] >= 40
            assert inference["responseTiming"]["providerGeneration"]["tokensPerSecond"] == 20
            assert SECRET not in json.dumps(timed_task)

            delegate = "/sessions/" + self.call("POST", "/sessions/", 200,
                                               {"project": "agent", "approval": "FullAccess"})["id"]
            profile = self.call("GET", "/sessions/subagent-profiles/explorer", 200)
            profile.update(model="specialist")
            self.call("PUT", "/sessions/subagent-profiles/explorer", 200,
                      {k: profile[k] for k in ("id", "name", "description", "instructions", "model", "allowWrites", "enabled")})
            self.send(delegate, "Delegate " + SECRET, maxSubagents=1)
            delegated = self.call("GET", delegate + "/tasks?project=agent", 200)
            task = delegated["tasks"][0]["id"]
            delegated = self.call("GET", f"{delegate}/tasks/{task}?project=agent", 200)
            children = [event for event in delegated["events"] if event["subagentId"]]
            assert any(event["kind"] == "subagent_start" for event in children)
            assert any(event["kind"] == "tool_result" and event["status"] == "completed" for event in children)
            assert any(event["kind"] == "subagent_end" and event["status"] == "completed" for event in children)
            assert {row["identity"]["model"] for row in delegated["usage"]} == {"main", "specialist"}
            assert SECRET not in json.dumps(delegated)

            goal = self.call("POST", "/sessions/goals", 202, {
                "project": "goal", "objective": "Check the fixture", "decisionModel": "advisor", "approval": "FullAccess",
                "checks": [{"requirement": "Independent note evidence", "resource": "note",
                            "expected": "The lighthouse opens at sunrise."}]
            })
            goal_session = "/sessions/" + goal["session"]
            goal_timeline = f"{goal_session}/tasks/{goal['id']}?project=goal"
            self.wait_for(lambda: self.call("GET", "/sessions/goals/" + goal["id"], 200).get("evaluation"))
            observed = self.call("GET", goal_timeline, 200)
            assert observed["summary"]["attempts"] == 1
            assert observed["summary"]["status"] == "completed"
            decision = next(row for row in observed["usage"] if row["kind"] == "decision")
            assert decision["identity"]["profile"] == "advisor" and decision["reportedUsd"] > 0
            assert decision["estimatedUsd"] is None and decision["responseTiming"] is None
            goal_steps = [e["inference"] for e in observed["events"] if e["inference"] and e["inference"]["decisionWork"]]
            assert any(step["identity"]["model"] == "fixture-decision" and
                       any(hook["purpose"] == "Goal" for hook in step["decisionWork"]["hooks"]) for step in goal_steps)
            assert SECRET not in json.dumps(observed)
            before = self.call("GET", tasks, 200)
        finally:
            self.stop()
        self.start()
        try:
            assert self.call("GET", tasks, 200) == before
            assert self.call("GET", timed_tasks, 200) == timed_view
            assert self.call("GET", timeline, 200) == approval
            recovered = self.call("POST", "/sessions/?recover=" + session_id, 200,
                                  {"project": "review", "decisionModel": "advisor"})
            assert recovered["id"] == session_id
            assert self.call("GET", timeline, 200) == approval
            if self.call("GET", session, 200)["reviewRequired"]:
                self.call("POST", session, 204, {"kind": "acknowledge_recovery"})
            self.send(session, "No usage")
            rows = self.call("GET", tasks, 200)
            assert len(rows["tasks"]) == len(before["tasks"]) + 1
            assert next(row for row in rows["usage"] if row["kind"] == "llm")["unknownInputRequests"] == 1
        finally:
            self.stop()


if __name__ == "__main__":
    dotnet = sys.argv[1] if len(sys.argv) > 1 else shutil.which("dotnet")
    host = str(Path(sys.argv[2] if len(sys.argv) > 2 else "Host/bin/Release/net10.0/Host.dll").resolve())
    server = ThreadingHTTPServer(("127.0.0.1", 0), Inference)
    thread = Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        with tempfile.TemporaryDirectory(prefix="kelpie-observability-") as directory:
            Observability(dotnet, host, Path(directory).resolve(), f"http://127.0.0.1:{server.server_port}").run()
    finally:
        server.shutdown()
        server.server_close()
        thread.join()
    print("PASS authenticated Host observability: concurrent sessions, approvals, cancellation, subagents, Goal, TPS, skills, MCP, quota boundary, cursor, redaction, restart")
