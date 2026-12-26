import base64
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import hashlib
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
import socket
import struct
import subprocess
import sys
import tempfile
from threading import Event, Lock, Thread
from time import monotonic, sleep


ROOT = "/sessions/control"
WEB = "http://127.0.0.1/fixture"
PNG = base64.b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a88sAAAAASUVORK5CYII="
)


class Peer:
    def __init__(self):
        self.lock = Lock()
        self.loaders = {"embedded-test": "first", "agent-test": "other"}
        self.labels = {"embedded-test": "Export summary", "agent-test": "Agent draft"}
        self.backends = {"embedded-test": [42], "agent-test": [42]}
        self.actions = []
        self.screenshots = []
        self.model_calls = []
        self.decision_calls = []
        self.screen_calls = []
        self.decision_mode = 'select'
        self.browser_model_waiting = Event()
        self.browser_model_release = Event()
        self.conversation_results = []
        self.model_waiting = Event()
        self.model_release = Event()

    def replace_document(self, target):
        with self.lock:
            self.loaders[target] += "-changed"

    def set_order(self, target, ids):
        with self.lock:
            self.backends[target] = list(ids)

    def cdp(self, target, method, args):
        with self.lock:
            if method == "Target.getTargetInfo" and args == {}:
                return {"targetInfo": {"targetId": target, "type": "page", "url": WEB}}
            if method == "Page.getFrameTree" and args == {}:
                return {"frameTree": {"frame": {"id": "main", "loaderId": self.loaders[target], "url": WEB}}}
            if method == "Accessibility.getFullAXTree" and args == {"frameId": "main"}:
                return {"nodes": [{"frameId": "main", "ignored": False, "backendDOMNodeId": backend,
                                   "role": {"value": "button"}, "name": {"value": self.labels[target]},
                                   "properties": ([{"name": "focused", "value": {"value": True}}]
                                                  if backend == 56 else [])} for backend in self.backends[target]]}
            if method == "Page.createIsolatedWorld" and args == {"frameId": "main", "worldName": "kelpie-control"}:
                return {"executionContextId": 7}
            if method == "DOM.resolveNode" and args == {"backendNodeId": 42, "executionContextId": 7}:
                return {"object": {"objectId": "fixture-node", "subtype": "node"}}
            if method == "Runtime.callFunctionOn" and args["objectId"] == "fixture-node":
                assert args["userGesture"] is False and args["returnByValue"] is True
                if args.get("awaitPromise") is True:
                    assert args["functionDeclaration"].startswith("function(kind, label, color)")
                    assert len(args["arguments"]) == 3 and args["arguments"][0] == {"value": "activate"}
                    return {"result": {"type": "boolean", "value": True}}
                assert args["arguments"] == [{"value": "activate"}, {"value": None}], args["arguments"]
                self.actions.append(target)
                return {"result": {"type": "boolean", "value": True}}
            if method == "Runtime.evaluate" and args.get("contextId") == 7 and "__kelpie-virtual-cursor" in args.get("expression", ""):
                assert args["userGesture"] is False and args["returnByValue"] is True
                return {"result": {"type": "boolean", "value": True}}
            if method == "Page.captureScreenshot" and args == {
                "format": "png", "fromSurface": True, "captureBeyondViewport": False
            }:
                self.screenshots.append(target)
                return {"data": base64.b64encode(PNG).decode()}
            raise AssertionError((target, method, args))

    def ollama(self, request):
        messages = request["messages"]
        assert request["model"] == "fixture-main"
        visual = "Inspect this fixture screenshot"
        if request["tools"]:
            assert all("images" not in row for row in messages)
            return self.conversation(request["tools"], messages)
        state = json.loads(messages[-1]["content"])
        if "questions" in state:
            assert all("images" not in row for row in messages)
            observed = json.loads(state["state"])
            assert "Export summary" in observed["result"] and "Exercise the attached browser control." in observed["purpose"]
            self.screen_calls.append("session_model")
            answers = [{"id": q["id"], "index": 0 if q["id"] == "instructions" else 1,
                        "confidence": .99} for q in state["questions"]]
            return {"message": {"content": json.dumps(answers)}, "done": True}
        assert state["controls"][0]["name"] in ("Save draft", "Export summary"), state
        if state["transcript"] == visual:
            assert messages[-1]["images"] == [base64.b64encode(PNG).decode()], messages[-1].keys()
        else:
            assert all("images" not in row for row in messages)
        with self.lock:
            self.model_calls.append(state["transcript"])
        if state["transcript"] == "Block the fixture interpreter":
            self.model_waiting.set()
            self.model_release.wait(8)
        if state["transcript"] == "Block the browser interpreter":
            self.browser_model_waiting.set()
            self.browser_model_release.wait(8)
        answer = {"status": "selection", "id": state["controls"][0]["id"], "verb": "activate"}
        return {"message": {"content": json.dumps(answer)}, "done": True}

    def decision(self, request):
        assert request["model"] == "fixture-advisor", request["model"]
        state = json.loads(request["state"])
        if "result" in state:
            assert "Export summary" in state["result"] and "Exercise the attached browser control." in state["purpose"]
            assert len(request["questions"]) == 3 and all(q["type"] == "noul" for q in request["questions"].values())
            self.screen_calls.append("decision_model")
            return 200, {"answers": {"q_0": {"noul": .99}, "q_1": {"noul": .99}, "q_2": {"noul": .01}}}
        assert state["operation"] == "activate" and len(state["candidates"]) == 2, state
        assert all(set(item) == {"id", "role", "focused"} for item in state["candidates"]), state
        assert state["candidates"][1]["focused"], state
        assert set(request["questions"]) == {"q_0", "q_1"}, request["questions"]
        assert request["questions"]["q_1"]["type"] == "noul"
        question = request["questions"]["q_0"]
        assert question["type"] == "choice" and question["criteria"] == {
            "option_0": "abstain", "option_1": "target-1", "option_2": "target-2"
        }, question
        with self.lock:
            self.decision_calls.append(state)
            mode = self.decision_mode
        if mode == "outage":
            return 503, {"error": "fixture unavailable"}
        answers = {"q_0": {"choice": "option_0" if mode == "abstain" else "option_2", "confidence": .99}}
        if mode != "missing-ambiguity":
            answers["q_1"] = {"noul": .01 if mode == "ambiguous" else .99}
        return 200, {"answers": answers, "usage": {"input_tokens": 5, "output_tokens": 1}}

    def conversation(self, tool_specs, messages):
        tools = {tool["function"]["name"] for tool in tool_specs}
        latest_user = max(i for i, row in enumerate(messages) if row["role"] == "user")
        transcript = messages[latest_user]["content"]
        current = [row for row in messages[latest_user + 1:] if row["role"] == "tool"]
        if transcript == "Check that the fork has no native control tools.":
            assert "control_observe" not in tools and "control_act" not in tools, tools
            return {"message": {"content": "The fork has no live control grants."}, "done": True}

        assert transcript == "Exercise the attached browser control."
        assert {"control_observe", "control_act"} <= tools, tools
        if not current:
            name, args = "control_observe", {}
        elif len(current) == 1:
            assert current[0]["tool_name"] == "control_observe", current
            result = json.loads(current[0]["content"])
            assert result["Success"] and "untrusted data" in result["Text"] and "Advisory screen" in result["Text"]
            map_ = json.loads(result["Text"].split("\n", 1)[1])
            item, = [item for item in map_["elements"] if item["name"] == "Export summary"]
            name, args = "control_act", {"view": map_["id"], "elementId": item["id"], "verb": "Activate"}
        else:
            assert len(current) == 2 and current[1]["tool_name"] == "control_act", current
            result = json.loads(current[1]["content"])
            assert result["Success"] and "Action completed" in result["Text"], result
            self.conversation_results.append("approved")
            return {"message": {"content": "Synthetic action completed."}, "done": True}
        return {"message": {"content": "", "tool_calls": [{"function": {"name": name, "arguments": args}}]},
                "done": True}


class FixtureHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_):
        pass

    def do_POST(self):
        assert self.path in ("/api/chat", "/systemone")
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            payload = bytearray()
            while True:
                size = int(self.rfile.readline(16).strip(), 16)
                if size == 0:
                    assert self.rfile.read(2) == b"\r\n"
                    break
                assert 0 < size <= 65536 - len(payload)
                payload.extend(self.rfile.read(size))
                assert self.rfile.read(2) == b"\r\n"
        else:
            size = int(self.headers["Content-Length"])
            assert 0 < size <= 65536
            payload = self.rfile.read(size)
        request = json.loads(payload)
        if self.path == "/systemone":
            status, result = self.server.peer.decision(request)
        else:
            status, result = 200, self.server.peer.ollama(request)
        data = json.dumps(result).encode() + b"\n"
        self.send_response(status)
        self.send_header("Content-Type", "application/x-ndjson")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        try:
            self.wfile.write(data)
        except (BrokenPipeError, ConnectionResetError):
            pass

    def do_GET(self):
        prefix = "/devtools/page/"
        target = self.path[len(prefix):] if self.path.startswith(prefix) else ""
        if target not in self.server.peer.loaders or self.headers.get("Upgrade", "").lower() != "websocket":
            self.send_error(404)
            return
        self.close_connection = True
        key = self.headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
        accept = base64.b64encode(hashlib.sha1(key.encode()).digest()).decode()
        self.send_response(101)
        self.send_header("Connection", "Upgrade")
        self.send_header("Upgrade", "websocket")
        self.send_header("Sec-WebSocket-Accept", accept)
        self.end_headers()
        try:
            for _ in range(24):
                request = self.read_frame()
                if request is None:
                    return
                answer = self.server.peer.cdp(target, request["method"], request["params"])
                self.send_frame({"id": request["id"], "result": answer})
            raise AssertionError("Excessive CDP operations on one fixture connection")
        except (BrokenPipeError, ConnectionResetError):
            return

    def read_frame(self):
        header = self.rfile.read(2)
        if header == b"" or header[0] & 15 == 8:
            return None
        assert len(header) == 2 and header[0] == 0x81 and header[1] & 128
        size = header[1] & 127
        if size == 126:
            size = struct.unpack("!H", self.rfile.read(2))[0]
        elif size == 127:
            size = struct.unpack("!Q", self.rfile.read(8))[0]
        assert size <= 16384
        mask, payload = self.rfile.read(4), self.rfile.read(size)
        assert len(mask) == 4 and len(payload) == size
        return json.loads(bytes(byte ^ mask[index % 4] for index, byte in enumerate(payload)))

    def send_frame(self, body):
        data = json.dumps(body).encode()
        if len(data) < 126:
            header = bytes((0x81, len(data)))
        else:
            header = bytes((0x81, 126)) + struct.pack("!H", len(data))
        self.wfile.write(header + data)


def desktop_fixture(directory, window="window-21"):
    if os.name == "nt":
        return None
    cli = directory / "fixture-desktop"
    audit = directory / "desktop-clicks"
    cursor_audit = directory / "desktop-cursors"
    twins = directory / "desktop-twins"
    sequence = directory / "desktop-sequence"
    delay_inventory = directory / "desktop-delay-inventory"
    cli.write_text(f"#!{Path(sys.executable).resolve()}\n" + f"audit = {str(audit)!r}\n" +
                   f"cursor_audit = {str(cursor_audit)!r}\ntwins = {str(twins)!r}\nsequence = {str(sequence)!r}\ndelay_inventory = {str(delay_inventory)!r}\n" + """
import json
import os
from pathlib import Path
import sys
from time import sleep

def cursor_event(event):
    with open(cursor_audit, "a") as out:
        print(event, file=out)

arguments = sys.argv[1:]
cursor_id = "run-1-47-1"
probe_id = "run-1-47-2"
wayland = os.environ.get("XDG_SESSION_TYPE") == "wayland"
if wayland:
    assert os.environ["WAYLAND_DISPLAY"] == "wayland-fixture" and not os.environ.get("DISPLAY")
if arguments == ["status"]:
    assert wayland
    cursor_event("status")
    print(json.dumps({"ok": True, "version": "2.7", "command": "status",
                      "data": {"platform": "linux", "session": {"shell_extension": "connected"}}}))
    sys.exit(0)
if arguments[:2] == [f"--session={probe_id}", "cursor-overlay"]:
    assert wayland and arguments[2:] in (["enable", "--label=alpha"], ["enable", "--label=Kelpie Sky"])
    cursor_event("probe")
    print(json.dumps({"ok": True, "version": "2.7", "command": "cursor-overlay",
                      "data": {"session_id": probe_id, "rendered": True}}))
    sys.exit(0)
if arguments[0] == "session":
    if arguments == ["session", "start", "--no-trace", "--cursor", "--multi-agent"]:
        cursor_event("start")
        data = {"session_id": cursor_id, "trace": "off"}
    elif arguments == ["session", "start", "--no-trace"]:
        assert wayland
        cursor_event("probe-start")
        data = {"session_id": probe_id, "trace": "off"}
    else:
        assert arguments in (["session", "end", cursor_id], ["session", "end", probe_id]), arguments
        cursor_event("probe-end" if arguments[2] == probe_id else "end")
        data = {"session_id": arguments[2], "ended_at": 2}
    print(json.dumps({"ok": True, "version": "2.7", "command": "session", "data": data}))
    sys.exit(0)

scope, *arguments = arguments
assert scope.startswith("--session="), scope
session = scope.split("=", 1)[1]
overlay = session == cursor_id
agent = None
if arguments[0].startswith("--agent-id="):
    agent = arguments.pop(0).split("=", 1)[1]
    assert overlay and len(agent) == 31 and agent.startswith("kelpie-")
if not overlay:
    assert len(session) == 39 and all(c in "0123456789abcdef" for c in session[7:])
command, *args = arguments
if command == "cursor-overlay":
    assert overlay and agent and args[0:2] in (["enable", "--label=alpha"], ["enable", "--label=Kelpie Sky"])
    assert args[2].startswith("--fill=#") and args[3] == "--accent=" + args[2].split("=", 1)[1]
    cursor_event("profile-sky" if args[1] == "--label=Kelpie Sky" else "profile")
    data = {"session_id": cursor_id, "agent_id": agent}
elif command == "list-windows":
    if Path(delay_inventory).exists():
        sleep(9)
    assert args == ["--app=Synthetic Notes", "--timeout-ms=1500"]
    data = [{"id": "window-21", "app_name": "Synthetic Notes", "pid": 47,
             "process_instance": "generation-a", "accessible": True}]
elif command == "snapshot":
    assert args == ["--surface=window", "--app=Synthetic Notes", "--window-id=window-21",
                    "--max-depth=16", "--interactive-only", "--timeout-ms=3000"]
    maps = Path(os.environ["AGENT_DESKTOP_HOME"]) / "sessions" / session / "snapshots" / "sfixture1"
    maps.mkdir(parents=True, exist_ok=True)
    first = {"source_app": "Synthetic Notes", "source_window_id": "window-21", "pid": 47,
             "process_instance": "generation-a", "role": "button", "native_id": {"kind": "fixture", "value": "save"},
             "available_actions": ["Click"]}
    refs = {"@e1": first}
    children = [{"role": "button", "name": "Save draft", "ref_id": "@sfixture1:e1", "available_actions": ["Click"]}]
    if Path(twins).exists() or Path(sequence).exists():
        refs["@e2"] = dict(first, native_id={"kind": "fixture", "value": "save-focused"})
        children.append(dict(children[0], ref_id="@sfixture1:e2", states=["focused"],
                             name="Check status" if Path(sequence).exists() else "Save draft"))
    (maps / "refmap.json").write_text(json.dumps({"inner": refs}))
    data = {"app": "Synthetic Notes", "snapshot_id": "sfixture1", "complete": True,
            "window": {"id": "window-21", "title": "Drafts"}, "tree": {"role": "window", "children": children}}
elif command == "click":
    assert args[-1] == "--timeout-ms=0" and args[0] in ("@sfixture1:e1", "@sfixture1:e2")
    if overlay:
        assert agent is not None
        cursor_event("click")
    with open(audit, "a") as out:
        print("saved synthetic draft" if args[0].endswith(":e1") else "checked synthetic status", file=out)
    data = {"delivered": True}
else:
    raise AssertionError(command)
print(json.dumps({"ok": True, "version": "2.7", "command": command, "data": data}))
""".replace("window-21", window), encoding="utf-8")
    cli.chmod(0o700)
    return cli, audit, cursor_audit


class HostSmoke:
    def __init__(self, dotnet, assembly, directory, server, wayland=False):
        self.dotnet, self.assembly, self.directory = dotnet, assembly, directory
        self.peer = server.peer
        self.secret = secrets.token_hex(24)
        self.desktop = desktop_fixture(directory)
        port = server.server_port
        targets = [
            {"id": "code", "owner": "alpha", "kind": "KelpieCodeBrowser", "allowActions": True,
             "allowScreenshot": True, "decisionProvider": "fixture-advisor", "screenObservations": True,
             "observationDecisionProvider": "fixture-advisor", "browser": {"endpoint": f"ws://127.0.0.1:{port}/devtools/page/embedded-test",
                                                  "targetId": "embedded-test", "visible": True}},
            {"id": "browser", "owner": "beta", "kind": "KelpieAgentBrowser", "allowActions": False,
             "browser": {"endpoint": f"ws://127.0.0.1:{port}/devtools/page/agent-test",
                         "targetId": "agent-test", "visible": True}},
        ]
        if self.desktop:
            targets.append({"id": "virtual", "owner": "alpha", "kind": "DedicatedVm", "allowActions": True,
                            "decisionProvider": "fixture-advisor", "desktop": {"executable": str(self.desktop[0]), "application": "Synthetic Notes",
                                        "windowId": "window-21", "processId": 47, "processInstance": "generation-a"}})
            personal = directory / "same-seat-first-window"
            personal.mkdir()
            self.personal_desktop = desktop_fixture(personal, "window-23")
            alternate = directory / "same-seat-other-window"
            alternate.mkdir()
            self.other_desktop = desktop_fixture(alternate, "window-22")
            for target, owner, fixture, window in [
                ("personal-one", "alpha", self.personal_desktop, "window-23"),
                ("personal-two", "beta", self.other_desktop, "window-22")]:
                targets.append({"id": target, "owner": owner, "kind": "PersonalDesktop", "allowActions": True,
                                "desktop": {"executable": str(fixture[0]), "application": "Synthetic Notes",
                                            "windowId": window, "processId": 47, "processInstance": "generation-a"}})
        if wayland and self.desktop:
            virtual = next(t for t in targets if t["id"] == "virtual")
            virtual["allowScreenshot"] = True
            virtual["desktop"]["captureLibrary"] = str(directory / "not-installed-exact-capture.so")
        config, models = directory / "targets.json", directory / "models.json"
        decisions = directory / "decisions.json"
        decisions.write_text(json.dumps({
            "decision-fixture": {"provider": "custom", "model": "fixture-advisor",
                                 "endpoint": f"http://127.0.0.1:{port}/systemone"},
            "wrong-advisor": {"provider": "custom", "model": "different-advisor",
                              "endpoint": f"http://127.0.0.1:{port}/systemone"}
        }), encoding="utf-8")
        config.write_text(json.dumps(targets), encoding="utf-8")
        models.write_text(json.dumps({"fixture": {"Provider": "ollama", "Model": "fixture-main",
                                                  "Endpoint": f"http://127.0.0.1:{port}/api/chat",
                                                  "Automatic": True, "SupportsImages": True}}), encoding="utf-8")
        keep = ("HOME", "PATH", "USERPROFILE", "LOCALAPPDATA", "TEMP", "TMP", "TMPDIR", "SystemRoot", "WINDIR",
                "DOTNET_ROOT", "DOTNET_CLI_HOME", "LANG", "LC_ALL")
        self.env = {name: os.environ[name] for name in keep if name in os.environ}
        if wayland:
            self.env.update(WAYLAND_DISPLAY="wayland-fixture", XDG_SESSION_TYPE="wayland", XDG_CURRENT_DESKTOP="GNOME")
        elif sys.platform.startswith("linux"):
            self.env.update(DISPLAY=":97", XDG_SESSION_TYPE="x11")
        self.env.update(KELPIE_SESSION_TOKEN=self.secret, KELPIE_CONTROL_TARGETS=str(config),
                        KELPIE_PROFILES=str(models), KELPIE_DECISION_PROFILES=str(decisions), KELPIE_SUBAGENT_PROFILES=str(directory / "profiles"))

    def call(self, method, path, expected=200, obj=None, authorized=True, binary=False, first_line=False):
        headers = {"Content-Type": "application/json"}
        if authorized:
            headers["Authorization"] = "Bearer " + self.secret
        conn = HTTPConnection("127.0.0.1", 5248, timeout=12)
        try:
            conn.request(method, path, json.dumps(obj) if obj is not None else None, headers)
            response = conn.getresponse()
            data = response.readline() if first_line else response.read()
            accepted = (expected,) if isinstance(expected, int) else expected
            assert response.status in accepted, (method, path, accepted, response.status, data[:2500])
            if response.status >= 400 or binary or not data:
                return data
            return json.loads(data)
        finally:
            conn.close()

    @contextmanager
    def running(self):
        try:
            with socket.create_connection(("127.0.0.1", 5248), timeout=.2):
                raise AssertionError("The Host fixture requires unused loopback port 5248.")
        except ConnectionRefusedError:
            pass
        log_path = self.directory / "host.log"
        with log_path.open("wb") as log:
            host = subprocess.Popen([self.dotnet, self.assembly], env=self.env, stdout=log, stderr=log)
            try:
                for _ in range(100):
                    if host.poll() is not None:
                        break
                    try:
                        self.call("GET", "/health", authorized=False)
                        break
                    except OSError:
                        sleep(.1)
                else:
                    raise AssertionError("Host did not listen on its configured loopback endpoint")
                assert host.poll() is None
                yield
            except Exception as exc:
                raise AssertionError(f"{exc}\nHost output:\n{log_path.read_text(errors='replace')[-12000:]}") from exc
            finally:
                self.peer.model_release.set()
                self.peer.browser_model_release.set()
                if host.poll() is None:
                    host.terminate()
                    try:
                        host.wait(8)
                    except subprocess.TimeoutExpired:
                        host.kill()
                        host.wait(2)

    def start(self, target, owner, expected=201, **kwargs):
        return self.call("POST", ROOT, expected, {"target": target, "owner": owner, "consent": True, **kwargs})

    def start_after_drain(self, target, owner, **kwargs):
        deadline = monotonic() + 5
        while monotonic() < deadline:
            lease = self.start(target, owner, (201, 409), **kwargs)
            if isinstance(lease, dict):
                return lease
            sleep(.025)
        raise AssertionError("The previous control mode did not drain.")

    def observe_sky(self, path):
        return self.call("GET", path + "/sky/maps", first_line=True)

    def phase(self, path, signal, expected):
        state = self.call("POST", path + "/signal", obj={"signal": signal})
        assert state["phase"].lower() == expected, state

    def observe(self, path, expected=200):
        return self.call("POST", path + "/observe", expected)

    def propose(self, path, view, name):
        element, = [row for row in view["elements"] if row["name"] == name]
        assert "activate" in [action.lower() for action in element["actions"]], element
        return self.call("POST", path + "/propose", 200,
                         {"view": view["id"], "elementId": element["id"], "verb": "Activate"})

    def confirm(self, path, review, approved, expected=200):
        return self.call("POST", path + "/confirm", expected, {"id": review["id"], "approved": approved})

    def browser(self):
        self.call("GET", ROOT + "/targets?owner=alpha", 401, authorized=False)
        self.call("POST", ROOT, 401, {"target": "code", "owner": "alpha", "consent": True}, authorized=False)
        alpha = self.call("GET", ROOT + "/targets?owner=alpha")
        beta = self.call("GET", ROOT + "/targets?owner=beta")
        assert {x["id"] for x in alpha} == ({"code", "virtual", "personal-one"} if self.desktop else {"code"})
        assert {x["id"] for x in beta} == ({"browser", "personal-two"} if self.desktop else {"browser"}), beta
        self.call("POST", ROOT, 400, {"target": "code", "owner": "alpha", "consent": False})
        self.start("code", "beta", 409)
        self.start("browser", "beta", 409, allowActions=True)
        self.start("code", "alpha", 409, sky=True)

        code_id = self.start("code", "alpha", allowActions=True, allowScreenshot=True)["id"]
        code = ROOT + "/" + code_id
        self.start("code", "alpha", 409, allowActions=True)
        agent = ROOT + "/" + self.start("browser", "beta")["id"]
        agent_view = self.observe(agent)
        assert [element["name"] for element in agent_view["elements"]] == ["Agent draft"]
        assert agent_view["elements"][0]["actions"] == []
        name = "Export summary"
        view = self.observe(code)
        assert [element["name"] for element in view["elements"]] == [name]
        declined = self.propose(code, view, name)
        assert self.confirm(code, declined, False) == {"executed": False}
        self.confirm(code, declined, True, 409)
        assert self.peer.actions == []
        stale = self.propose(code, self.observe(code), name)
        self.peer.replace_document("embedded-test")
        self.confirm(code, stale, True, 422)
        assert self.peer.actions == []
        current = self.observe(code)
        assert current["id"] != view["id"]
        review = self.propose(code, current, name)
        assert self.confirm(code, review, True) == {"executed": True}
        self.confirm(code, review, True, 409)
        assert self.peer.actions == ["embedded-test"]
        self.call("POST", code + "/screenshot", 409, {"consent": False})
        assert self.peer.screenshots == []
        data = self.call("POST", code + "/screenshot", 200, {"consent": True}, binary=True)
        assert data == PNG and self.peer.screenshots == ["embedded-test"]

        self.peer.set_order("embedded-test", [42, 56])
        first = self.observe(code)
        self.peer.set_order("embedded-test", [56, 42])
        reordered = self.observe(code)
        assert [item["name"] for item in first["elements"]] == [name, name]
        assert [item["id"] for item in first["elements"]] == [item["id"] for item in reversed(reordered["elements"])]
        assert reordered["id"] != first["id"], (first, reordered)
        self.peer.set_order("embedded-test", [42])

        self.call("POST", agent + "/action-intent", 409, {"text": "click Agent draft"})
        self.intent_paths(code, "Export summary", "action-intent")
        self.peer.set_order("embedded-test", [42])
        with ThreadPoolExecutor(max_workers=1) as pool:
            future = pool.submit(self.call, "POST", code + "/action-intent", 409,
                                 {"text": "Block the browser interpreter", "model": "fixture"})
            try:
                assert self.peer.browser_model_waiting.wait(5)
                self.call("POST", code + "/action-intent", 409, {"text": "click Export summary"})
                self.peer.replace_document("embedded-test")
            finally:
                self.peer.browser_model_release.set()
            future.result(timeout=4)
        self.call("POST", code + "/action-intent", 409,
                  {"text": "Inspect this fixture screenshot", "shareScreenshotWithModel": True})
        screenshots = len(self.peer.screenshots)
        visual = self.call("POST", code + "/action-intent", obj={"text": "Inspect this fixture screenshot",
                           "model": "fixture", "decisionModel": "decision-fixture", "shareScreenshotWithModel": True})
        assert visual["source"] == "session_model" and visual["usage"]["decisions"] is None
        assert len(self.peer.screenshots) == screenshots + 1
        self.confirm(code, visual["proposal"], False)
        self.native_session(code_id)
        self.native_session(code_id, "decision-fixture")
        assert self.peer.screen_calls == ["session_model", "decision_model"]
        self.phase(code, "Pause", "paused")
        self.observe(code, 409)
        self.phase(code, "Resume", "active")
        before_takeover = self.propose(code, self.observe(code), name)
        self.phase(code, "Takeover", "manual")
        self.confirm(code, before_takeover, True, 409)
        self.phase(code, "Stop", "stopped")
        state = self.call("GET", code)
        assert state["phase"].lower() == "stopped"
        self.observe(code, 409)
        assert self.peer.actions == ["embedded-test"] * 3
        self.phase(agent, "Stop", "stopped")

    def intent_paths(self, path, name, route):
        endpoint = path + "/" + route
        if name == "Export summary":
            self.peer.set_order("embedded-test", [42, 56])
        else:
            (self.directory / "desktop-twins").touch()
        request = {"text": "click " + name, "model": "fixture"}
        calls = len(self.peer.decision_calls)
        screenshots = len(self.peer.screenshots)
        try:
            for choice, mode, expected in (
                (None, "select", "session_model"),
                ("wrong-advisor", "select", "session_model"),
                ("decision-fixture", "select", "decision_model"),
                ("decision-fixture", "abstain", "session_model"),
                ("decision-fixture", "outage", "session_model"),
                ("decision-fixture", "ambiguous", "session_model"),
                ("decision-fixture", "missing-ambiguity", "session_model"),
            ):
                self.peer.decision_mode = mode
                proposal = self.call("POST", endpoint, obj=dict(request, decisionModel=choice))
                assert proposal["status"] == "selection" and proposal["source"] == expected, proposal
                review = proposal["proposal"]
                assert review["elementName"] == name
                view = self.observe_sky(path) if route == "intent" else self.observe(path)
                target, = [element for element in view["elements"] if element["id"] == review["command"]["elementId"]]
                assert target["focused"] == (expected == "decision_model"), proposal
                decision_usage = proposal["usage"]["decisions"]
                assert (decision_usage is not None) == (choice == "decision-fixture"), proposal
                if mode == "select" and choice == "decision-fixture":
                    assert decision_usage["requests"] == 1 and decision_usage["questions"] == 2 and decision_usage["tokens"] == 6, proposal
                assert self.confirm(path, review, False) == {"executed": False}
                self.confirm(path, review, True, 409)
            assert len(self.peer.decision_calls) == calls + 5
        finally:
            self.peer.decision_mode = "select"
            if name != "Export summary":
                (self.directory / "desktop-twins").unlink(missing_ok=True)
        assert len(self.peer.screenshots) == screenshots

    def native_session(self, code_id, advisor=None):
        self.call("POST", "/sessions/", 409, {"project": "beta", "controlSession": code_id})
        opened = self.call("POST", "/sessions/", obj={"project": "alpha", "controlSession": code_id,
                                                      "approval": "FullAccess", "decisionModel": advisor})
        route = "/sessions/" + opened["id"]
        previous_count = len(self.peer.actions)
        options = {"model": "fixture", "codeMode": "Off",
                   "decisionPolicy": {"routing": "off", "routeReasoning": False}}
        with ThreadPoolExecutor(max_workers=1) as pool:
            pending = pool.submit(self.call, "POST", route, 200,
                                  {"kind": "send", "text": "Exercise the attached browser control.",
                                   "options": options})
            deadline = monotonic() + 5
            while monotonic() < deadline:
                waits = self.call("GET", route)["pendingInteractions"]
                if waits or pending.done():
                    break
                sleep(.025)
            interaction, = waits
            shown = json.loads(interaction["text"])
            assert interaction["kind"] == "approval" and interaction["tool"] == "control_act"
            assert shown["verb"] == "Activate" and len(self.peer.actions) == previous_count
            self.call("POST", route, 204, {"kind": "reply", "interaction": interaction["id"], "text": "approve"})
            assert pending.result(timeout=4) == "Synthetic action completed."
        assert self.peer.actions == ["embedded-test"] * (previous_count + 1)
        assert self.peer.conversation_results == ["approved"] * previous_count
        fork = self.call("POST", route + "/fork")
        self.call("POST", "/sessions/" + fork["id"], 200,
                  {"kind": "send", "text": "Check that the fork has no native control tools.", "options": options})


    def exclusive_modes(self):
        desktop = {"allowActions": True, "showCursor": False}
        one = ROOT + "/" + self.start_after_drain("personal-one", "alpha", **desktop)["id"]
        two = ROOT + "/" + self.start("personal-two", "beta", **desktop)["id"]
        _, audit, _ = self.personal_desktop
        _, other_audit, _ = self.other_desktop
        def effects():
            return tuple(len(a.read_text().splitlines()) if a.exists() else 0 for a in (audit, other_audit))
        before = effects()
        for target, owner in (("personal-one", "alpha"), ("personal-two", "beta")):
            self.start(target, owner, 409, sky=True, showCursor=False, allowActions=True)
        self.call("POST", one + "/sky", 409, {"attached": True, "consent": True})
        self.call("POST", two + "/intent", 409, {"text": "clica em Save draft"})
        self.call("GET", two + "/sky/maps", 409)
        assert effects() == before
        first = self.propose(one, self.observe(one), "Save draft")
        second = self.propose(two, self.observe(two), "Save draft")
        assert self.confirm(one, first, True)["executed"]
        assert self.confirm(two, second, True)["executed"]
        assert effects() == (before[0] + 1, before[1] + 1)
        self.phase(one, "Stop", "stopped")
        self.start("personal-one", "alpha", 409, sky=True, showCursor=False, allowActions=True)
        self.phase(two, "Stop", "stopped")
        sky = ROOT + "/" + self.start_after_drain("personal-one", "alpha", sky=True, **desktop)["id"]
        baseline = effects()
        with ThreadPoolExecutor(max_workers=4) as pool:
            rejects = [pool.submit(self.start, target, owner, 409, allowActions=True, showCursor=visible, sky=role)
                       for target, owner, visible, role in
                       (("personal-one", "alpha", True, False), ("personal-two", "beta", False, False),
                        ("personal-one", "alpha", False, True), ("personal-two", "beta", True, True))]
            for rejected in rejects:
                rejected.result(timeout=5)
        self.call("POST", sky + "/sky", 409, {"attached": False})
        assert self.call("POST", sky + "/sky", obj={"attached": True, "consent": True})["skyAttached"]
        view = self.observe_sky(sky)
        self.observe(sky, 409)
        self.call("POST", sky + "/propose", 409, {"view": view["id"],
                  "elementId": view["elements"][0]["id"], "verb": "Activate"})
        self.call("POST", sky + "/action-intent", 409, {"text": "click Save draft"})
        self.call("POST", sky + "/screenshot", 409, {"consent": True})
        assert effects() == baseline
        self.phase(sky, "Pause", "paused")
        self.start("personal-two", "beta", 409, **desktop)
        self.phase(sky, "Resume", "active")
        self.phase(sky, "Takeover", "manual")
        self.start("personal-two", "beta", 409, **desktop)
        self.phase(sky, "Resume", "active")
        review = self.call("POST", sky + "/intent", obj={"text": "clica em Save draft"})["proposal"]
        assert self.confirm(sky, review, True)["executed"]
        assert effects() == (baseline[0] + 1, baseline[1])
        self.phase(sky, "Stop", "stopped")
        next_desktop = ROOT + "/" + self.start_after_drain("personal-two", "beta", **desktop)["id"]
        self.confirm(next_desktop, review, True, 409)
        self.phase(next_desktop, "Stop", "stopped")
        assert effects() == (baseline[0] + 1, baseline[1])
        print("PASS same-seat desktop agents can coexist; Sky is exclusive across owners and windows, including hidden cursors and paused/manual states")

    def wayland(self):
        _, audit, cursor_audit = self.desktop
        targets = self.call("GET", ROOT + "/targets?owner=alpha")
        target, = [target for target in targets if target["id"] == "virtual"]
        assert not target["canCapture"] and target["actions"]
        self.start("virtual", "alpha", 409, allowActions=True, allowScreenshot=True)
        path = ROOT + "/" + self.start("virtual", "alpha", allowActions=True, sky=True)["id"]
        proposal = self.call("POST", path + "/intent", obj={"text": "clica em Save draft"})
        assert proposal["source"] == "literal" and not audit.exists()
        assert not cursor_audit.exists()
        assert self.confirm(path, proposal["proposal"], True) == {"executed": True}
        self.phase(path, "Stop", "stopped")
        deadline = monotonic() + 4
        while monotonic() < deadline and "end" not in cursor_audit.read_text().splitlines():
            sleep(.02)
        assert cursor_audit.read_text().splitlines() == [
            "status", "probe-start", "probe", "probe-end", "start", "profile-sky", "click", "end"
        ]
        assert audit.read_text().splitlines() == ["saved synthetic draft"]

    def sky(self):
        path = ROOT + "/" + self.start("virtual", "alpha", allowActions=True)["id"]
        name = "Save draft"
        draft = self.observe(path)
        assert [item["name"] for item in draft["elements"]] == [name]
        review = self.propose(path, draft, name)
        _, audit, cursor_audit = self.desktop
        assert not cursor_audit.exists()
        self.confirm(path, review, True)
        assert audit.read_text().splitlines() == ["saved synthetic draft"]
        assert cursor_audit.read_text().splitlines() == ["start", "profile", "click"]
        self.call("POST", path + "/screenshot", 409, {"consent": True})
        self.call("POST", path + "/action-intent", 409,
                  {"text": "Inspect this fixture screenshot", "model": "fixture", "shareScreenshotWithModel": True})
        self.call("POST", path + "/sky", 400, {"attached": True, "consent": False})
        self.call("POST", path + "/sky", 409, {"attached": True, "consent": True})
        assert not self.call("POST", path + "/sky", 200, {"attached": False})["skyAttached"]
        self.call("GET", path + "/sky/maps", 409)
        self.intent_paths(path, name, "action-intent")
        self.call("POST", path + "/intent", 409, {"text": "Click Save draft"})
        self.phase(path, "Stop", "stopped")
        deadline = monotonic() + 4
        while monotonic() < deadline and "end" not in cursor_audit.read_text().splitlines():
            sleep(.02)
        assert cursor_audit.read_text().splitlines() == ["start", "profile", "click", "end"]
        path = ROOT + "/" + self.start_after_drain("virtual", "alpha", allowActions=True, sky=True)["id"]
        self.observe(path, 409)
        self.call("POST", path + "/action-intent", 409, {"text": "click Save draft"})
        self.call("POST", path + "/sky", 409, {"attached": False})
        assert self.call("POST", path + "/sky", 200, {"attached": True, "consent": True})["skyAttached"]
        assert [item["name"] for item in self.observe_sky(path)["elements"]] == [name]
        self.intent_paths(path, name, "intent")
        proposal = self.call("POST", path + "/intent", 200,
                             {"text": "Use the draft-saving control", "model": "fixture"})
        assert proposal["status"] == "selection" and proposal["source"] == "session_model", proposal
        review = proposal["proposal"]
        assert review and review["elementName"] == name, proposal
        assert audit.read_text().splitlines() == ["saved synthetic draft"]
        self.confirm(path, review, False)
        with ThreadPoolExecutor(max_workers=1) as pool:
            duration = None
            future = pool.submit(self.call, "POST", path + "/intent", 409,
                                 {"text": "Block the fixture interpreter", "model": "fixture"})
            try:
                assert self.peer.model_waiting.wait(4), "fixture interpreter was not reached"
                start = monotonic()
                stop = self.call("POST", path + "/intent", 200, {"text": "para", "model": "fixture"})
                state = stop["control"]
                assert state["phase"].lower() == "stopped", stop
                duration = monotonic() - start
                assert duration < 2, f"Stop waited for the model: {duration:.3f}s"
                future.result(timeout=3)
            finally:
                self.peer.model_release.set()
        assert audit.read_text().splitlines() == ["saved synthetic draft"]
        assert self.peer.model_calls[-2:] == ["Use the draft-saving control", "Block the fixture interpreter"]
        assert duration is not None
        deadline = monotonic() + 4
        while monotonic() < deadline and "end" not in cursor_audit.read_text().splitlines():
            sleep(.02)
        assert cursor_audit.read_text().splitlines() == ["start", "profile", "click", "end"]
        hidden = ROOT + "/" + self.start_after_drain("virtual", "alpha", allowActions=True, showCursor=False)["id"]
        hidden_review = self.propose(hidden, self.observe(hidden), name)
        self.confirm(hidden, hidden_review, True)
        self.phase(hidden, "Stop", "stopped")
        assert audit.read_text().splitlines() == ["saved synthetic draft"] * 2
        assert cursor_audit.read_text().splitlines() == ["start", "profile", "click", "end"]


def main():
    if len(sys.argv) != 3:
        raise SystemExit("usage: python3 Checks/autonomous_control_host.py /path/to/dotnet /path/to/Host.dll")
    dotnet, assembly = (str(Path(arg).resolve(strict=True)) for arg in sys.argv[1:])
    with tempfile.TemporaryDirectory(prefix="kelpie-control-smoke-") as temporary:
        with ThreadingHTTPServer(("127.0.0.1", 0), FixtureHandler) as fixture:
            fixture.peer = Peer()
            worker = Thread(target=fixture.serve_forever, daemon=True)
            worker.start()
            try:
                smoke = HostSmoke(dotnet, assembly, Path(temporary), fixture)
                with smoke.running():
                    smoke.browser()
                    print("PASS authenticated Host browser isolation, LLM-only and advisory intents, stale/concurrent rejection, one-shot approval, capture, and native grants")
                    if smoke.desktop:
                        smoke.sky()
                        smoke.exclusive_modes()
                        print("PASS authenticated Host synthetic desktop and Sky intents (LLM-only, advisory, abstention, outage) and immediate Portuguese stop")
                    else:
                        print("SKIP synthetic desktop and Sky: executable Python fixture requires a Unix shebang")
                if sys.platform.startswith("linux"):
                    wayland_dir = Path(temporary) / "wayland"
                    wayland_dir.mkdir()
                    wayland = HostSmoke(dotnet, assembly, wayland_dir, fixture, wayland=True)
                    with wayland.running():
                        wayland.wayland()
                    print("PASS authenticated Host Wayland fixture: semantic VM, renderer verification, and unavailable capture")
            finally:
                fixture.peer.model_release.set()
                fixture.shutdown()
                worker.join(timeout=2)


if __name__ == "__main__":
    main()
