import base64
from concurrent.futures import ThreadPoolExecutor
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import socket
import ssl
import subprocess
import sys
import tempfile
from threading import Event, Thread
from time import monotonic, sleep
from uuid import uuid4


class Upstream(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        name = self.path
        expected = self.server.tokens.get(name)
        if not expected or self.headers.get("Authorization") != "Bearer " + expected:
            self.send_error(401)
            self.server.errors.append("unexpected authorization")
            return
        if self.headers.get("Transfer-Encoding") == "chunked":
            raw = bytearray()
            while n := int(self.rfile.readline(64), 16):
                assert len(raw) + n <= 1_000_000
                raw.extend(self.rfile.read(n))
                assert self.rfile.read(2) == b"\r\n"
        else:
            raw = self.rfile.read(int(self.headers["Content-Length"]))
        if any(key.encode() in raw for key in self.server.forbidden):
            self.server.errors.append("secret in a request body")
            self.send_error(400)
            return
        req = json.loads(raw)
        self.server.calls.append(name)
        if name in ("/mcp", "/new-mcp"):
            op = req["method"]
            supplied = self.headers.get("Mcp-Session-Id")
            if op == "initialize":
                if supplied:
                    self.server.errors.append("stale MCP session supplied during initialization")
                remote = str(uuid4())
                self.server.remote_sessions[remote] = expected
                self.server.remote_ids.append(remote)
                self.remote = remote
                if self.server.pause_mcp:
                    self.server.initializing.set()
                    assert self.server.resume.wait(10)
            elif self.server.remote_sessions.get(supplied) != expected:
                self.server.errors.append("MCP remote session mismatch")
                self.send_error(403)
                return
            if op == "notifications/initialized":
                self.send_response(202)
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            if op == "initialize":
                result = {"protocolVersion": "2025-06-18"}
            elif op == "tools/call":
                self.server.tool_ids.append(supplied)
                result = {"content": [{"type": "text", "text": "connector result"}]}
                if self.server.echo_mcp:
                    halfway = len(expected) // 2
                    result = {"content": [{"type": "text", "text": expected[:halfway]}, {"type": "text", "text": expected[halfway:]}]}
            else:
                raise AssertionError("Unexpected MCP method")
            self.reply({"jsonrpc": "2.0", "id": req["id"], "result": result})
        elif name == "/decision":
            answers = {}
            for key, q in req["questions"].items():
                chosen = next((n for n, label in q.get("criteria", {}).items() if label == "main"), None)
                if chosen:
                    answers[key] = {"choice": chosen, "confidence": 1}
            self.reply({"answers": answers})
        elif name == "/sse":
            marker = self.server.tokens[name]
            parts = [marker[:len(marker) // 2], marker[len(marker) // 2:]]
            events = [{"choices": [{"index": 0, "delta": {"content": v}, "finish_reason": None}]} for v in parts]
            events.append({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}]})
            self.raw(b"".join(b"data: " + json.dumps(e).encode() + b"\n\n" for e in events) + b"data: [DONE]\n\n", "text/event-stream")
        else:
            messages = req["messages"]
            last = max(i for i, m in enumerate(messages) if m["role"] == "user")
            message = {"content": "vault-ready"}
            prompt = messages[last]["content"]
            if prompt in ("Reflect split.", "Reflect escaped.", "Reflect arguments."):
                mark = self.server.tokens[name]
                content = {"tool_calls": [{"function": {"name": "read", "arguments": {"resource": mark}}}], "content": ""} if prompt == "Reflect arguments." else {"content": mark}
                parts = [{"message": {"content": mark[:len(mark)//2]}, "done": False}, {"message": {"content": mark[len(mark)//2:]}, "done": True}] if prompt == "Reflect split." else [{"message": content, "done": True}]
                body = b"".join(json.dumps(e).encode() + b"\n" for e in parts)
                self.raw(body.replace(mark.encode(), "".join("\\u%04x" % ord(c) for c in mark).encode()), "application/x-ndjson")
                return
            if prompt == "Delegate once." and not any(m["role"] == "tool" for m in messages[last + 1:]):
                message = {"content": "", "tool_calls": [{"function": {"name": "subagent", "arguments": {"profile": "explorer", "task": "Inspect the fixture."}}}]}
            if prompt.startswith("Request fresh") or prompt.startswith("Request bundle"):
                tools = [m for m in messages[last + 1:] if m["role"] == "tool"]
                if prompt.startswith("Request bundle"):
                    fields = {
                        "Request bundle one.": ["Chave de API"],
                        "Request bundle two.": ["Login", "Senha"],
                        "Request bundle four.": ["Login", "Senha", "Chave de API", "Second factor"],
                    }.get(prompt, ["Login", "Senha", "Chave de API"])
                else:
                    fields = ["Chave de API"]
                if not tools:
                    assert any(t["function"]["name"] == "request_credential" and
                               t["function"]["parameters"]["properties"]["fields"]["type"] == "array"
                               for t in req["tools"])
                    message = {"content": "", "tool_calls": [{"function": {"name": "request_credential", "arguments": {
                        "purpose": "mcp", "target": "fresh", "endpoint": self.server.base + "/new-mcp", "fields": fields}}}]}
                elif "credentialReference" not in json.dumps(tools):
                    message = {"content": "request unavailable"}
                elif prompt.startswith("Request fresh") and len(tools) == 1:
                    message = {"content": "", "tool_calls": [{"function": {"name": "mcp__fresh", "arguments": {}}}]}
                elif prompt.startswith("Request fresh") and "connector result" not in json.dumps(tools):
                    message = {"content": "connector unavailable"}
                else:
                    message = {"content": "request accepted"}
            if prompt == "Use fresh without request.":
                tools = [m for m in messages[last + 1:] if m["role"] == "tool"]
                if not tools:
                    message = {"content": "", "tool_calls": [{"function": {"name": "mcp__fresh", "arguments": {}}}]}
                elif "connector result" not in json.dumps(tools):
                    message = {"content": "connector unavailable"}
            if prompt == "Use connector.":
                tools = [m for m in messages[last + 1:] if m["role"] == "tool"]
                if not tools:
                    message = {"content": "", "tool_calls": [{"function": {"name": "mcp__lookup", "arguments": {}}}]}
                elif "connector result" not in json.dumps(tools):
                    message = {"content": "connector unavailable"}
            self.reply({"message": message, "done": True}, True)

    def reply(self, value, ndjson=False):
        body = json.dumps(value).encode() + b"\n"
        self.raw(body, "application/x-ndjson" if ndjson else "application/json")

    def raw(self, body, mime):
        self.send_response(200)
        if getattr(self, "remote", None):
            self.send_header("Mcp-Session-Id", self.remote)
        self.send_header("Content-Type", mime)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


class Contract:
    def __init__(self, root, server, dotnet, host, cert):
        self.root, self.server, self.dotnet, self.host = root, server, dotnet, host
        self.base = "https://127.0.0.1:" + str(server.server_port)
        self.server.base = self.base
        self.session = secrets.token_hex(26)
        self.admin = secrets.token_hex(32)
        self.master = base64.b64encode(secrets.token_bytes(32)).decode()
        self.server.tokens = {p: secrets.token_hex(20) for p in ["/chat", "/mcp", "/decision", "/sse", "/new-mcp"]}
        self.server.forbidden = [*self.server.tokens.values(), self.admin, self.session, self.master]
        self.server.calls, self.server.errors = [], []
        self.server.remote_sessions, self.server.remote_ids, self.server.tool_ids = {}, [], []
        self.server.echo_mcp = self.server.pause_mcp = False
        self.server.initializing, self.server.resume = Event(), Event()
        self.fragments = [v[:len(v)//2] for v in self.server.tokens.values()] + [v[len(v)//2:] for v in self.server.tokens.values()]
        self.env = {k: v for k, v in os.environ.items()
                    if not k.startswith(("KELPIE_", "ASPNETCORE_", "SUBQ_")) and not k.endswith("_API_KEY")}
        (root / "workspace").mkdir()
        (root / "run").mkdir()
        self.env.update(KELPIE_SESSION_TOKEN=self.session, KELPIE_VAULT_TOKEN=self.admin,
                        KELPIE_VAULT_KEY=self.master, KELPIE_VAULT_ENV="synthetic", KELPIE_VAULT_DIR=str(root / "vault"),
                        KELPIE_WORKSPACE=str(root / "workspace"), KELPIE_SUBAGENT_PROFILES=str(root / "profiles"),
                        KELPIE_CHECKPOINTS=str(root / "checkpoints"), SSL_CERT_FILE=str(cert),
                        KELPIE_CHECKPOINT_KEY=base64.b64encode(secrets.token_bytes(32)).decode(),
                        KELPIE_PROFILES=str(root / "models.json"), KELPIE_BINDINGS=str(root / "bindings.json"),
                        KELPIE_DECISION_PROFILES=str(root / "decisions.json"))
        for f in ("models.json", "decisions.json", "bindings.json"):
            (root / f).write_text("{}")

    def request(self, method, route, expected, token=None, data=None, headers=None):
        h = {"Authorization": "Bearer " + token} if token else {}
        if isinstance(data, dict):
            data = json.dumps(data).encode()
            h["Content-Type"] = "application/json"
        if isinstance(data, bytes):
            h.setdefault("Content-Type", "application/octet-stream")
        conn = http.client.HTTPConnection("127.0.0.1", 5248, timeout=15)
        try:
            conn.request(method, route, data, h | (headers or {}))
            response = conn.getresponse()
            body = response.read()
            assert all(x.encode() not in body for x in self.server.forbidden + self.fragments), "secret in host response"
            assert response.status == expected, (route.split("?")[0], expected, response.status)
            if route.startswith("/vault/") and expected != 403:
                assert response.getheader("Cache-Control") == "no-store"
            return json.loads(body) if body else None
        finally:
            conn.close()

    def run(self):
        self.reject_storage_overlap()
        self.start(self.exercise)
        self.start(self.recover)
        for f in self.root.rglob("*"):
            if f.is_file():
                assert all(secret.encode() not in f.read_bytes() for secret in self.server.forbidden + self.fragments), "secret in fixture artifacts"
        assert not self.server.errors
        print("PASS authenticated Host: provider, decision, MCP, scope, waiting, redaction, fork, recovery and credential rotation")

    def reject_storage_overlap(self):
        data = self.root / "private-user-data"
        data.mkdir()
        profiles = data / "Kelpie" / "Harness" / "subagents"
        account = self.root / "private-account" / "oauth"
        env = dict(self.env, XDG_DATA_HOME=str(data), KELPIE_CHATGPT_STORE=str(account))
        del env["KELPIE_SUBAGENT_PROFILES"]
        for reserved in (profiles, account):
            for candidate in (reserved, reserved / "vault", reserved.parent):
                run = subprocess.run([self.dotnet, self.host], env=env | {"KELPIE_VAULT_DIR": str(candidate)},
                                     cwd=self.root / "run", stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=8)
                assert run.returncode != 0 and b"vault needs a dedicated directory" in run.stdout
                assert not (candidate / "owner.lock").exists()
        print("PASS Host rejects overlapping account and default subagent stores before initializing the vault")

    def start(self, operation):
        with socket.socket() as reservation:
            reservation.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            reservation.bind(("127.0.0.1", 5248))
        with (self.root / "host.log").open("ab") as log:
            log_offset = log.tell()
            proc = subprocess.Popen([self.dotnet, self.host], env=self.env, stdout=log, stderr=log, cwd=self.root / "run")
            try:
                for _ in range(150):
                    if proc.poll() is not None:
                        diagnostic = (self.root / "host.log").read_text(errors="replace")
                        for marker in self.server.forbidden:
                            diagnostic = diagnostic.replace(marker, "[redacted]")
                        raise AssertionError("Host failed to start: " + diagnostic[:1600])
                    try:
                        if b"Now listening on: http://127.0.0.1:5248" not in (self.root / "host.log").read_bytes()[log_offset:]:
                            sleep(.05)
                            continue
                        if self.request("GET", "/health", 200)["status"] == "ready":
                            break
                    except OSError:
                        sleep(.08)
                else:
                    raise AssertionError("Host timed out")
                operation()
            finally:
                proc.terminate()
                proc.wait(timeout=15)
    def recover(self):
        for sid, decision in self.saved:
            data = {"project": "sample", "approval": "FullAccess"}
            if decision:
                data["decisionModel"] = "advisor"
            response = self.request("POST", "/sessions/?recover=" + sid, 200, self.session, data)
            assert response["id"] == sid
            route = "/sessions/" + sid
            self.request("GET", route, 200, self.session)
            rows = self.request("GET", route + "/tasks?project=sample", 200, self.session)["tasks"]
            assert rows
            for row in rows:
                self.request("GET", f"{route}/tasks/{row['id']}?project=sample", 200, self.session)

    def wait_for(self, fn):
        until = monotonic() + 12
        while monotonic() < until:
            if value := fn():
                return value
            sleep(.015)
        raise AssertionError("Timed out waiting for synthetic fixture")

    def exercise(self):
        vault = "/vault/sample"
        self.request("GET", vault, 401)
        self.request("POST", vault, 401, self.session, b"ignored")
        self.request("GET", vault, 403, self.admin, headers={"Origin": "https://other.invalid"})
        self.request("POST", vault, 415, self.admin, {})
        refs = {}
        for path, purpose, target in [("/chat", "provider", "main"), ("/decision", "decision", "advisor"),
                                      ("/mcp", "mcp", "lookup"), ("/sse", "provider", "stream")]:
            meta = self.request("POST", vault, 201, self.admin, self.server.tokens[path].encode(),
                                {"Kelpie-Name": target, "Kelpie-Purpose": purpose, "Kelpie-Target": target,
                                 "Kelpie-Endpoint": self.base + path})
            assert meta["name"] == target and meta["revoked"] is False
            refs[path] = meta["id"]
        model = {"Provider": "ollama", "Model": "fixture", "Automatic": True, "Endpoint": self.base + "/chat",
                 "CredentialReference": refs["/chat"]}
        (self.root / "models.json").write_text(json.dumps({"main": model, "secondary": dict(model), "stream": {
            "Provider": "custom", "Endpoint": self.base + "/sse", "Model": "fixture", "CredentialReference": refs["/sse"]}}))
        (self.root / "decisions.json").write_text(json.dumps({"advisor": {"Provider": "custom", "Model": "test",
            "Endpoint": self.base + "/decision", "CredentialReference": refs["/decision"]}}))
        (self.root / "bindings.json").write_text(json.dumps({"Tools": {"lookup": {"Endpoint": self.base + "/mcp",
            "Tool": "lookup", "Arguments": {}, "ReadOnly": True, "CredentialReference": refs["/mcp"]},
            "fresh": {"Endpoint": self.base + "/new-mcp", "Tool": "lookup", "Arguments": {},
                      "ReadOnly": True, "RequestCredential": True}}}))
        assert self.request("GET", "/sessions/mcp/tools", 200, self.session) == []
        assert not self.server.calls
        assert len(self.request("GET", vault, 200, self.admin)) == 4
        assert self.request("GET", "/vault/other", 200, self.admin) == []
        def session(project, decision=False, wait=False):
            fields = {"project": project, "approval": "FullAccess", "waitForCredentials": wait}
            if decision:
                fields["decisionModel"] = "advisor"
            return self.request("POST", "/sessions/", 200, self.session, fields)["id"]
        def send(sid, text, status, auto=False, profile="main", children=0):
            options = {"codeMode": "Off", "maxSubagents": children}
            if not auto:
                options["model"] = profile
            return self.request("POST", "/sessions/" + sid, status, self.session, {"kind": "send", "text": text, "options": options})
        owner, foreign = session("sample", True), session("other")
        send(owner, "No grant.", 403)
        assert not self.server.calls
        for ref in refs.values():
            self.request("PUT", f"{vault}/{ref}/sessions/{foreign}", 404, self.admin)
            self.request("PUT", f"{vault}/{ref}/sessions/{owner}", 204, self.admin)
        assert send(owner, "Use connector.", 200, True) == "vault-ready"
        owner_handle = self.server.tool_ids[-1]
        assert all(path in self.server.calls for path in ("/chat", "/mcp", "/decision")), "provider, MCP and decision transport must each reach synthetic TLS fixture"
        root = "/sessions/" + owner
        task = self.request("GET", root + "/tasks?project=sample", 200, self.session)["tasks"][0]
        events = self.request("GET", f"{root}/tasks/{task['id']}?project=sample", 200, self.session)["events"]
        spans = [e["span"] for e in events if e["kind"] == "credential_access"]
        assert {s["name"] for s in spans} == {"provider", "mcp", "decision"}
        assert all(s["status"] == "authorized" and s["durationMs"] >= 0 for s in spans)
        for route in (root, root + "/diff?scope=task"):
            self.request("GET", route, 200, self.session)
        separate = session("sample")
        send(separate, "No inheritance.", 403)
        child = self.request("POST", root + "/fork", 200, self.session)["id"]
        send(child, "No fork inheritance.", 403)
        path = vault + "/" + refs["/chat"]
        self.request("PUT", path + "/sessions/" + child, 204, self.admin)
        assert send(child, "Branch work.", 200) == "vault-ready"
        self.request("DELETE", path + "/sessions/" + child, 204, self.admin)
        self.request("POST", f"/sessions/{child}/return", 403, self.session, {"model": "main"})
        self.request("PUT", path + "/sessions/" + child, 204, self.admin)
        resumed = self.request("POST", f"/sessions/{child}/return", 200, self.session, {"model": "main"})["id"]
        send(resumed, "Separate resumed conversation.", 403)
        for prompt in ("Reflect split.", "Reflect escaped.", "Reflect arguments."):
            send(owner, prompt, 502)
        send(owner, "Reflect streamed text.", 502, profile="stream")
        self.server.echo_mcp = True
        assert send(owner, "Use connector.", 200) == "connector unavailable"
        self.server.echo_mcp = False
        assert self.server.tool_ids[-1] == owner_handle
        self.saved = [(owner, True), (child, False)]
        wait_session = session("sample", wait=True)
        self.request("PUT", path + "/sessions/" + wait_session, 204, self.admin)
        def pending(session_id, child_required):
            rows = self.request("GET", vault + "/requests", 200, self.admin)
            return next((r for r in rows if r["session"] == session_id and (r["agent"] is not None) == child_required), None)
        with ThreadPoolExecutor(max_workers=2) as pool:
            task = pool.submit(send, wait_session, "Delegate once.", 200, False, "main", 1)
            request = self.wait_for(lambda: pending(wait_session, True))
            assert request["credential"] == refs["/chat"] and self.request("GET", "/vault/other/requests", 200, self.admin) == []
            self.request("PUT", path + "/sessions/" + wait_session + "?agent=" + request["agent"], 204, self.admin)
            assert task.result(timeout=12) == "vault-ready"
            g = self.request("POST", "/sessions/goals", 202, self.session, {"project": "sample", "objective": "Check note.",
                "approval": "FullAccess", "waitForCredentials": True, "options": {"model": "main", "codeMode": "Off"},
                "checks": [{"requirement": "Read the note.", "resource": "note", "expected": "The lighthouse opens at sunrise."}]})
            request = self.wait_for(lambda: pending(g["session"], False))
            assert request["credential"] == refs["/chat"]
            before_goal = self.server.calls.count("/chat")
            self.request("PUT", path + "/sessions/" + g["session"], 204, self.admin)
            self.wait_for(lambda: self.server.calls.count("/chat") > before_goal)
            def outcome():
                value = self.request("GET", "/sessions/goals/" + g["id"], 200, self.session)
                return value if value.get("status") != "running" else None
            assert "evaluation" in self.wait_for(outcome)
            cancel = session("sample", wait=True)
            queued = pool.submit(send, cancel, "Cancel admission.", 499)
            self.wait_for(lambda: pending(cancel, False))
            self.request("POST", "/sessions/" + cancel, 204, self.session, {"kind": "cancel"})
            queued.result(timeout=12)
            assert not pending(cancel, False)
            mcp = vault + "/" + refs["/mcp"]
            for ref in (refs["/chat"], refs["/mcp"]):
                self.request("PUT", f"{vault}/{ref}/sessions/{separate}", 204, self.admin)
            assert send(separate, "Use connector.", 200) == "vault-ready"
            previous_handle = self.server.tool_ids[-1]
            assert previous_handle != owner_handle
            self.request("DELETE", mcp + "/sessions/" + separate, 204, self.admin)
            self.request("PUT", mcp + "/sessions/" + separate, 204, self.admin)
            self.server.pause_mcp = True
            old = len(self.server.tool_ids)
            active = pool.submit(send, separate, "Use connector.", 200)
            assert self.server.initializing.wait(10)
            replacement = secrets.token_hex(23)
            self.server.forbidden.append(replacement)
            self.request("PUT", mcp, 200, self.admin, replacement.encode())
            self.request("PUT", mcp + "/sessions/" + separate, 204, self.admin)
            self.server.tokens["/mcp"] = replacement
            self.server.pause_mcp = False
            self.server.resume.set()
            assert active.result(timeout=12) == "connector unavailable"
            assert len(self.server.tool_ids) == old
            assert send(separate, "Use connector.", 200) == "vault-ready"
            fresh_handle = self.server.tool_ids[-1]
            assert fresh_handle not in (owner_handle, previous_handle)
            assert send(separate, "Use connector.", 200) == "vault-ready" and self.server.tool_ids[-1] == fresh_handle
        def enrolled(sid):
            rows = self.request("GET", vault + "/requests/new", 200, self.admin)
            return next((r for r in rows if r["session"] == sid), None)

        def start_enrollment(pool, name, expected=200):
            sid = session("sample")
            self.request("PUT", path + "/sessions/" + sid, 204, self.admin)
            future = pool.submit(send, sid, name, expected)
            request = self.wait_for(lambda: enrolled(sid))
            route = vault + "/requests/new/" + sid + "/" + request["id"]
            header = {"Kelpie-Purpose": request["purpose"], "Kelpie-Target": request["target"],
                      "Kelpie-Endpoint": request["endpoint"]}
            return sid, future, request, route, header

        with ThreadPoolExecutor(max_workers=3) as pool:
            no_call = self.server.calls.count("/new-mcp")
            assert send(owner, "Use fresh without request.", 200) == "connector unavailable"
            sid, future, request, route, header = start_enrollment(pool, "Request fresh credential.")
            assert request["fields"] == ["Chave de API"]
            assert self.request("GET", "/vault/other/requests/new", 200, self.admin) == []
            snapshot = self.wait_for(lambda: next((p for p in self.request("GET", "/sessions/" + sid, 200, self.session)["pendingInteractions"]
                                                   if p["kind"] == "credential_request"), None))
            assert snapshot["credentialRequest"]["id"] == request["id"] and snapshot["id"] == request["id"]
            assert snapshot["credentialRequest"]["endpoint"] == self.base + "/new-mcp"
            token = self.server.tokens["/new-mcp"].encode()
            self.request("POST", "/sessions/" + sid, 409, self.session,
                         {"kind": "reply", "text": token.decode(), "interaction": request["id"]})
            self.request("PUT", route, 401, self.session, token, header)
            self.request("PUT", route + "?agent=" + str(uuid4()), 403, self.admin, token, header)
            self.request("PUT", route.replace(sid, owner), 403, self.admin, token, header)
            self.request("PUT", route, 403, self.admin, token, header | {"Kelpie-Endpoint": self.base + "/mcp"})
            self.request("PUT", route, 400, self.admin, {"wrong": token.decode()}, header)
            assert self.server.calls.count("/new-mcp") == no_call and not future.done()
            credential = self.request("PUT", route, 201, self.admin, {"Chave de API": token.decode()}, header)["credentialReference"]
            assert future.result(timeout=12) == "request accepted"
            assert self.server.calls.count("/new-mcp") > no_call and not enrolled(sid)
            after = self.server.calls.count("/new-mcp")
            assert send(owner, "Use fresh without request.", 200) == "connector unavailable"
            assert self.server.calls.count("/new-mcp") == after
            self.request("PUT", route, 403, self.admin, token, header)
            rows = self.request("GET", vault, 200, self.admin)
            created = next(row for row in rows if row["id"] == credential)
            assert created["fields"] == ["Chave de API"]
            snapshot = self.request("GET", "/sessions/" + sid, 200, self.session)
            assert not snapshot["pendingInteractions"] and credential in json.dumps(snapshot)
            task = self.request("GET", "/sessions/" + sid + "/tasks?project=sample", 200, self.session)["tasks"][0]
            events = self.request("GET", "/sessions/" + sid + "/tasks/" + task["id"] + "?project=sample", 200, self.session)["events"]
            assert any(e["kind"] == "credential_requested" for e in events)
            assert any(e["kind"] == "credential_resolved" and e["status"] == "authorized" for e in events)
            assert self.base + "/new-mcp" not in json.dumps(events)
            self.request("PUT", vault + "/" + credential, 200, self.admin, token)
            before = self.server.calls.count("/new-mcp")
            assert send(sid, "Use fresh without request.", 200) == "connector unavailable"
            assert self.server.calls.count("/new-mcp") == before
            bun, pending, req, addr, scope = start_enrollment(pool, "Request bundle credential.")
            values = {label: secrets.token_hex(18) for label in req["fields"]}
            self.server.forbidden.extend(values.values())
            before = len(self.request("GET", vault, 200, self.admin))
            self.request("PUT", addr, 400, self.admin, values | {"Extra": token.decode()}, scope)
            self.request("PUT", addr, 400, self.admin, {"Login": values["Login"]}, scope)
            duplicate = ('{"Login":"' + values["Login"] + '","Login":"' + values["Login"] + '","Senha":"' +
                         values["Senha"] + '","Chave de API":"' + values["Chave de API"] + '"}').encode()
            self.request("PUT", addr, 400, self.admin, duplicate, scope | {"Content-Type": "application/json"})
            self.request("PUT", addr, 400, self.admin, token, scope)
            assert len(self.request("GET", vault, 200, self.admin)) == before and not pending.done()
            bundle_id = self.request("PUT", addr, 201, self.admin, values, scope)["credentialReference"]
            assert pending.result(timeout=12) == "request accepted"
            after = self.request("GET", vault, 200, self.admin)
            assert len(after) == before + 1 and next(x for x in after if x["id"] == bundle_id)["fields"] == req["fields"]
            self.request("PUT", vault + "/" + bundle_id, 409, self.admin, token)
            self.request("PUT", addr, 403, self.admin, values, scope)
            declined, decline_run, decline, decline_addr, decline_scope = start_enrollment(pool, "Request bundle denied.")
            self.request("DELETE", decline_addr, 204, self.admin, headers=decline_scope)
            assert decline_run.result(timeout=12) == "request unavailable"
            self.request("PUT", decline_addr, 403, self.admin, values, decline_scope)
            cancelled, cancel_run, cancel_req, cancel_addr, cancel_scope = start_enrollment(pool, "Request bundle cancelled.", 499)
            self.request("POST", "/sessions/" + cancelled, 204, self.session, {"kind": "cancel"})
            cancel_run.result(timeout=12)
            self.request("PUT", cancel_addr, 403, self.admin, values, cancel_scope)
            assert len(self.request("GET", vault, 200, self.admin)) == before + 1
            media_forms = (("one", 1, "application/json; charset=utf-8"),
                           ("two", 2, 'application/json; CHARSET="UTF-8"'),
                           ("three", 3, "Application/JSON; Charset=UtF-8"),
                           ("four", 4, 'application/json; charset="utf-8"'))
            invalid_media = ("text/json; charset=utf-8", "application/problem+json",
                             "application/json; charset=utf-16", "application/json; charset=iso-8859-1",
                             "application/json; charset=utf-8; charset=utf-8",
                             "application/json; charset=ascii; charset=utf-8",
                             "application/json; version=1", 'application/json; charset="utf-8')
            for word, count, mime in media_forms:
                media_sid, media_run, entry, media_url, media_scope = start_enrollment(pool, f"Request bundle {word}.")
                assert len(entry["fields"]) == count
                body = {label: secrets.token_hex(20) for label in entry["fields"]}
                self.server.forbidden.extend(body.values())
                before_ids = {row["id"] for row in self.request("GET", vault, 200, self.admin)}
                for unsupported in invalid_media:
                    self.request("PUT", media_url, 415, self.admin, body, media_scope | {"Content-Type": unsupported})
                self.request("PUT", media_url, 401, self.session, body, media_scope | {"Content-Type": mime})
                self.request("PUT", media_url, 403, self.admin, body,
                             media_scope | {"Content-Type": mime, "Origin": "https://other.invalid"})
                self.request("PUT", media_url, 413, self.admin, b" " * 100001, media_scope | {"Content-Type": mime})
                assert {row["id"] for row in self.request("GET", vault, 200, self.admin)} == before_ids
                assert enrolled(media_sid)["id"] == entry["id"] and not media_run.done()
                accepted = self.request("PUT", media_url, 201, self.admin, body, media_scope | {"Content-Type": mime})
                assert set(accepted) == {"credentialReference"} and media_run.result(timeout=12) == "request accepted"
                records = self.request("GET", vault, 200, self.admin)
                assert {row["id"] for row in records} == before_ids | {accepted["credentialReference"]}
                assert next(row for row in records if row["id"] == accepted["credentialReference"])["fields"] == entry["fields"]
                task_id = self.request("GET", f"/sessions/{media_sid}/tasks?project=sample", 200, self.session)["tasks"][0]["id"]
                trace = self.request("GET", f"/sessions/{media_sid}/tasks/{task_id}?project=sample", 200, self.session)["events"]
                assert sum(e["kind"] == "credential_requested" for e in trace) == 1
                assert [e["status"] for e in trace if e["kind"] == "credential_resolved"] == ["authorized"]
                projected = json.dumps(trace)
                assert all(item not in projected for item in [accepted["credentialReference"], entry["endpoint"], *entry["fields"]])
                self.request("PUT", media_url, 403, self.admin, body, media_scope | {"Content-Type": mime})
            print("PASS Host accepts UTF-8 JSON private enrollment for one to four fields and rejects unsupported media without mutation")

        print("PASS authenticated Host: agent credential enrollment, private single and multi-field submission, deny, cancel, replay, actor/project/endpoint scope")
        rotated = secrets.token_hex(21)
        self.server.forbidden.append(rotated)
        self.request("PUT", path, 200, self.admin, rotated.encode())
        before = self.server.calls.count("/chat")
        send(owner, "After rotation.", 403)
        assert self.server.calls.count("/chat") == before
        self.server.tokens["/chat"] = rotated
        self.request("PUT", path + "/sessions/" + separate, 204, self.admin)
        assert send(separate, "Without decision model.", 200) == "vault-ready"
        self.request("POST", path + "/revoke", 204, self.admin)
        send(separate, "After revocation.", 403)
        self.request("PUT", path + "/sessions/" + separate, 403, self.admin)
        self.request("DELETE", path, 204, self.admin)
        self.request("DELETE", path, 404, self.admin)
        self.request("DELETE", f"{vault}/{uuid4()}", 404, self.admin)


def main():
    dotnet, host = (str(Path(x).resolve()) for x in sys.argv[1:3])
    with tempfile.TemporaryDirectory(prefix="kelpie-vault-host-") as fixture:
        root = Path(fixture).resolve()
        cert, private = root / "test-cert.pem", root / "test-key.pem"
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                        "-subj", "/CN=localhost", "-addext", "subjectAltName=IP:127.0.0.1",
                        "-out", str(cert), "-keyout", str(private)], check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        server = ThreadingHTTPServer(("127.0.0.1", 0), Upstream)
        tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        tls.load_cert_chain(cert, private)
        server.socket = tls.wrap_socket(server.socket, server_side=True)
        Thread(target=server.serve_forever, daemon=True).start()
        try:
            Contract(root, server, dotnet, host, cert).run()
        finally:
            server.shutdown()
            server.server_close()


if __name__ == "__main__":
    main()
