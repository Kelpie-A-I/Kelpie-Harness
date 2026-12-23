import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from threading import Thread
from uuid import uuid4

from subagent_profiles_host import Smoke


class Model(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        messages = request["messages"]
        latest = max(i for i, row in enumerate(messages) if row["role"] == "user")
        prompt = messages[latest]["content"]
        tool = any(row["role"] == "tool" for row in messages[latest + 1:])
        if tool or prompt not in ("Edit fixture.", "Create fixture.", "Shell fixture."):
            message = {"content": "fixture returned"}
        elif prompt == "Shell fixture.":
            name, command = ("powershell", "[IO.File]::WriteAllText('shell.md','disposable')") if os.name == "nt" and os.getenv("KELPIE_RUNNER") != "wsl" else (
                "shell", "mv 'new file.md' shell.md"
            )
            message = {"content": "", "tool_calls": [{"function": {"name": name, "arguments": {"command": command}}}]}
        else:
            args = {"path": "draft.txt", "oldText": "staged", "newText": "agent edit"} if prompt.startswith("Edit") else {
                "path": "new file.md", "content": "new file content\n"
            }
            message = {"content": "", "tool_calls": [{"function": {"name": "edit" if prompt.startswith("Edit") else "write",
                                                                   "arguments": args}}]}
        body = json.dumps({"message": message, "done": True}).encode() + b"\n"
        self.send_response(200)
        self.send_header("Content-Type", "application/x-ndjson")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


def create_repo(workspace):
    workspace.mkdir()

    def git(*args):
        subprocess.run(["git", "-C", str(workspace), *args], check=True, stdout=subprocess.DEVNULL)

    git("init", "-q")
    (workspace / "draft.txt").write_text("user base\nold\n")
    (workspace / "gone.md").write_text("deleted line\n")
    (workspace / ".gitattributes").write_text("draft.txt filter=fixture\n")
    git("add", "--", ".")
    git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "commit", "-qm", "Fixture")
    (workspace / "draft.txt").write_text("user base\nstaged\n")
    (workspace / "art.bin").write_bytes(b"\0\xfffixture")
    (workspace / "labels.txt").write_text("password = synthetic-review-value\n")
    (workspace / ".env.local").write_text("private synthetic file\n")
    git("add", "--", ".")
    git("rm", "-q", "--", "gone.md")
    (workspace / "draft.txt").write_text("user local change\nstaged\n")
    (workspace / "untracked space.md").write_text("untracked note\n")
    git("config", "filter.fixture.clean", "unavailable-fixture-filter")
    git("config", "filter.fixture.required", "true")


def audit(smoke, workspace, require_native):
    start = "/sessions/"
    session = start + smoke.call("POST", start, 200, {"project": "owner", "approval": "FullAccess"})["id"]
    sibling = start + smoke.call("POST", start, 200, {"project": "sibling", "sandbox": "ReadOnly"})["id"]
    smoke.call("GET", session + "/diff", 401, authorized=False)
    smoke.call("GET", start + str(uuid4()) + "/diff", 404)
    smoke.call("GET", session + "/diff?scope=bad", 400)
    assert smoke.call("GET", session + "/diff", 200)["files"] == []
    index = (workspace / ".git" / "index").read_bytes()
    before = (workspace / "draft.txt").read_bytes()
    review = smoke.call("GET", sibling + "/diff?scope=git", 200)
    files = {(item["layer"], item["path"]): item for item in review["files"]}
    staged = files["staged", "draft.txt"]
    deleted = files["staged", "gone.md"]
    untracked = files["untracked", "untracked space.md"]
    unstaged = files["unstaged", "draft.txt"]
    assert staged["change"] == "modified" and deleted["change"] == "deleted"
    assert [line["text"] for line in staged["hunks"][0]["lines"]] == ["user base", "old", "staged"]
    assert [line["kind"] for line in staged["hunks"][0]["lines"]] == ["context", "remove", "add"]
    assert files["staged", "art.bin"]["content"] == "binary" and files["staged", "art.bin"]["hunks"] == []
    assert files["staged", "labels.txt"]["hunks"][0]["lines"][0]["text"] == "[redacted]"
    assert not any(path == ".env.local" for _, path in files)
    assert untracked["change"] == "added" and untracked["content"] in ("text", "unavailable")
    assert unstaged["content"] in ("text", "unavailable")
    assert (workspace / ".git" / "index").read_bytes() == index and (workspace / "draft.txt").read_bytes() == before
    print("PASS authenticated Git diff: staged/unstaged/untracked isolation, deletion, binary, redaction, safe Git filters, unchanged index and workspace")
    if not require_native:
        return

    assert untracked["hunks"][0]["lines"][0]["text"] == "untracked note"
    assert [line["text"] for line in unstaged["hunks"][0]["lines"]] == ["user base", "user local change", "staged"]
    options = {"model": "main", "codeMode": "Off"}
    smoke.call("POST", sibling, 200, {"kind": "send", "text": "Edit fixture.", "options": options})
    assert (workspace / "draft.txt").read_bytes() == before
    assert smoke.call("GET", sibling + "/diff", 200)["files"] == []

    smoke.call("POST", session, 200, {"kind": "send", "text": "Edit fixture.", "options": options})
    result = smoke.call("GET", session + "/diff", 200)
    main_file, = result["files"]
    options_lines = main_file["hunks"][0]["lines"]
    assert result["task"] and main_file["layer"] == "task" and main_file["path"] == "draft.txt"
    assert [line["text"] for line in options_lines] == ["user local change", "staged", "agent edit"]
    assert [line["kind"] for line in options_lines] == ["context", "remove", "add"]
    assert (workspace / "draft.txt").read_text() == "user local change\nagent edit\n"
    assert smoke.call("GET", sibling + "/diff", 200)["files"] == []
    fork = start + smoke.call("POST", session + "/fork", 200)["id"]
    assert smoke.call("GET", fork + "/diff", 200)["files"] == []

    smoke.call("POST", session, 200, {"kind": "send", "text": "Create fixture.", "options": options})
    created = smoke.call("GET", session + "/diff", 200)
    assert created["task"] != result["task"] and [file["path"] for file in created["files"]] == ["new file.md"]
    assert created["files"][0]["change"] == "added" and (workspace / "new file.md").read_text() == "new file content\n"
    assert created["workspaceObservation"] == "complete"
    smoke.call("POST", session, 200, {"kind": "send", "text": "Shell fixture.", "options": options})
    observed = smoke.call("GET", session + "/diff", 200)
    assert observed["workspaceObservation"] == "complete"
    if os.name == "nt" and os.getenv("KELPIE_RUNNER") != "wsl":
        assert observed["files"] == [] and not (workspace / "shell.md").exists()
    else:
        assert observed["unattributedChanges"]
        assert {(item["path"], item["layer"], item["change"]) for item in observed["files"]} == {
            ("new file.md", "observed", "deleted"), ("shell.md", "observed", "added")
        }
        assert (workspace / "shell.md").read_text() == "new file content\n"
    print("PASS authenticated native Task Diff: edit and create, unrelated user edits, task reset, sibling/fork scope and read-only denial")
    print("PASS authenticated native Task Diff: persisted shell rename or disposable Windows shell")


def main():
    if len(sys.argv) not in (3, 4) or len(sys.argv) == 4 and sys.argv[3] != "--native":
        raise SystemExit("usage: diff_host.py DOTNET HOST_DLL [--native]")
    dotnet, assembly = (str(Path(arg).resolve(strict=True)) for arg in sys.argv[1:3])
    with tempfile.TemporaryDirectory(prefix="kelpie-diff-host-") as path, ThreadingHTTPServer(("127.0.0.1", 0), Model) as fixture:
        directory = Path(path).resolve()
        workspace = directory / "workspace"
        create_repo(workspace)
        server = Thread(target=fixture.serve_forever, daemon=True)
        server.start()
        smoke = Smoke(dotnet, assembly, directory, f"http://127.0.0.1:{fixture.server_port}")
        smoke.env["KELPIE_WORKSPACE"] = str(workspace)
        smoke.start()
        try:
            audit(smoke, workspace, len(sys.argv) == 4)
        finally:
            smoke.stop()
            fixture.shutdown()
            server.join(timeout=2)


if __name__ == "__main__":
    main()
