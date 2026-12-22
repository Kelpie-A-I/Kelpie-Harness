import http.client
import json
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import sys
import tempfile
from threading import Thread
from time import sleep
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


class Inference(BaseHTTPRequestHandler):
    requests = []

    def log_message(self, *_):
        pass

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        self.requests.append(request)
        messages = request["messages"]
        latest_user = max((i for i, row in enumerate(messages) if row["role"] == "user"), default=-1)
        if request["model"] == "main" and not any(row["role"] == "tool" for row in messages[latest_user + 1:]):
            assignment = {"task": "Review the synthetic note"}
            if any(row["role"] == "user" and "Use the removed legacy role" in row["content"] for row in messages):
                assignment["role"] = "explore"
            else:
                assignment["profile"] = "local-review"
            message = {"content": "", "tool_calls": [{"function": {"name": "subagent", "arguments": assignment}}]}
        else:
            phrase = "fixture specialization" if request["model"] == "specialist" else "fixture complete"
            message = {"content": phrase}
        body = json.dumps({"message": message, "done": True}).encode() + b"\n"
        self.send_response(200)
        self.send_header("Content-Type", "application/x-ndjson")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


class Smoke:
    def __init__(self, dotnet, assembly, directory, endpoint):
        self.dotnet, self.assembly, self.directory = dotnet, assembly, directory
        self.token = secrets.token_hex(24)
        profiles = directory / "models.json"
        profiles.write_text(json.dumps({
            "main": {"Provider": "ollama", "Model": "main", "Endpoint": endpoint, "Automatic": True},
            "specialist": {"Provider": "ollama", "Model": "specialist", "Endpoint": endpoint}
        }))
        self.env = {key: value for key, value in os.environ.items()
                    if not (key.startswith(("KELPIE_", "SUBQ_", "ASPNETCORE_")) or key.endswith("_API_KEY"))}
        self.env.update(KELPIE_SESSION_TOKEN=self.token, KELPIE_PROFILES=str(profiles),
                        KELPIE_SUBAGENT_PROFILES=str(directory / "store"))

    def call(self, method, route, expected, obj=None, authorized=True):
        conn = http.client.HTTPConnection("127.0.0.1", 5248, timeout=20)
        headers = {"Content-Type": "application/json"}
        if authorized:
            headers["Authorization"] = "Bearer " + self.token
        try:
            conn.request(method, route, json.dumps(obj) if obj is not None else None, headers)
            response = conn.getresponse()
            body = response.read()
            assert response.status == expected, (method, route, expected, response.status, body)
            return json.loads(body) if body else None
        finally:
            conn.close()

    def start(self):
        self.log = (self.directory / "host.log").open("wb")
        self.host = subprocess.Popen([self.dotnet, self.assembly], env=self.env, stdout=self.log, stderr=self.log)
        for _ in range(100):
            if self.host.poll() is not None:
                break
            try:
                self.call("GET", "/health", 200, authorized=False)
                return
            except OSError:
                sleep(.1)
        self.stop()
        raise AssertionError((self.directory / "host.log").read_text())

    def stop(self):
        if self.host.poll() is None:
            self.host.terminate()
        self.host.wait(timeout=15)
        self.log.close()

    def run(self):
        profiles = "/sessions/subagent-profiles"
        self.start()
        try:
            self.call("GET", profiles, 401, authorized=False)
            self.call("POST", profiles, 401, {}, authorized=False)
            seeded = self.call("GET", profiles, 200)
            assert seeded["enabled"]
            assert {p["id"]: p["allowWrites"] for p in seeded["profiles"]} == {
                "explorer": False, "executor": True, "reviewer": False, "tester": True
            }
            assert all(p["model"] is None and p["instructions"] for p in seeded["profiles"])
            custom = {"id": "local-review", "name": "Local review", "description": "Fixture-only review",
                      "instructions": "Only the child receives this fixture instruction.", "model": "specialist"}
            self.call("POST", profiles, 400, dict(custom, model="not-registered"))
            self.call("POST", profiles, 400, dict(custom, unexpected=True))
            self.call("POST", profiles, 201, custom)
            self.call("POST", profiles, 409, custom)
            child = profiles + "/local-review"
            self.call("PUT", child, 400, dict(custom, id="another"))
            changed = self.call("PUT", child, 200, dict(custom, description="Current selection data"))
            assert changed["description"] == "Current selection data"
            assert self.call("GET", child, 200)["model"] == "specialist"
            session = self.call("POST", "/sessions/", 200, {"project": "fixture"})["id"]
            self.call("POST", "/sessions/" + session, 200, {"kind": "send", "text": "Choose the review profile.",
                      "options": {"model": "main", "maxSubagents": 1, "codeMode": "Off"}})
            parent, specialist, completed = Inference.requests
            assert [parent["model"], specialist["model"], completed["model"]] == ["main", "specialist", "main"]
            assert "Current selection data" in parent["messages"][0]["content"]
            assert custom["instructions"] not in parent["messages"][0]["content"]
            assert custom["instructions"] in specialist["messages"][0]["content"]
            tools = {tool["function"]["name"]: tool["function"] for tool in parent["tools"]}
            assert "profile" in tools["subagent"]["parameters"]["properties"] and "subagent_profiles" in tools
            assert "fixture specialization" in completed["messages"][-1]["content"]
            self.call("PUT", child, 200, dict(custom, enabled=False))
            self.call("DELETE", profiles + "/explorer", 204)
            self.call("PUT", profiles + "/settings/enabled", 200, {"enabled": False})
        finally:
            self.stop()
        self.start()
        try:
            final = self.call("GET", profiles, 200)
            assert not final["enabled"]
            self.call("GET", profiles + "/explorer", 404)
            assert not self.call("GET", profiles + "/local-review", 200)["enabled"]
            index = len(Inference.requests)
            restart = self.call("POST", "/sessions/", 200, {"project": "after-restart"})["id"]
            self.call("POST", "/sessions/" + restart, 200, {"kind": "send", "text": "Try the disabled profile.",
                      "options": {"model": "main", "maxSubagents": 1, "codeMode": "Off"}})
            disabled = Inference.requests[index:]
            assert len(disabled) == 2 and "Delegation disabled" in disabled[1]["messages"][-1]["content"]
            self.call("PUT", profiles + "/settings/enabled", 200, {"enabled": True})
            index = len(Inference.requests)
            self.call("POST", "/sessions/" + restart, 200, {"kind": "send", "text": "Use the removed legacy role.",
                      "options": {"model": "main", "maxSubagents": 1, "codeMode": "Off"}})
            deleted = Inference.requests[index:]
            assert len(deleted) == 2 and "Subagent profile unavailable" in deleted[1]["messages"][-1]["content"]
            self.call("DELETE", profiles + "/local-review", 204)
            self.call("GET", profiles + "/local-review", 404)
            for key in ("executor", "reviewer", "tester"):
                self.call("DELETE", profiles + "/" + key, 204)
        finally:
            self.stop()
        self.start()
        try:
            assert self.call("GET", profiles, 200) == {"enabled": True, "profiles": []}
        finally:
            self.stop()

    def rejects_broken_template(self):
        host = self.directory / "broken-host"
        shutil.copytree(Path(self.assembly).parent, host)
        (host / "SubagentProfiles" / "explorer.md").write_text('---\n{"id":"explorer","id":"other"}\n---\nTest')
        env = dict(self.env, KELPIE_SUBAGENT_PROFILES=str(self.directory / "broken-store"))
        result = subprocess.run([self.dotnet, host / Path(self.assembly).name], env=env,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=15)
        assert result.returncode != 0 and b"Invalid subagent profile frontmatter" in result.stdout, result.stdout
        assert not (self.directory / "broken-store" / "profiles.json").exists()


def main():
    with tempfile.TemporaryDirectory(prefix="kelpie-profile-smoke-") as directory:
        fixture = ThreadingHTTPServer(("127.0.0.1", 0), Inference)
        thread = Thread(target=fixture.serve_forever, daemon=True)
        thread.start()
        try:
            check = Smoke(str(Path(sys.argv[1]).resolve()), str(Path(sys.argv[2]).resolve()), Path(directory),
                          "http://127.0.0.1:" + str(fixture.server_port) + "/api/chat")
            check.run()
            check.rejects_broken_template()
            print("PASS authenticated profile CRUD, fixed-model delegation, store restart/deletion, and Markdown validation")
        finally:
            fixture.shutdown()
            fixture.server_close()


if __name__ == "__main__":
    main()
