import argparse
from contextlib import contextmanager
from http.client import HTTPConnection
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile
from time import monotonic, sleep


HOST = "127.0.0.1"
PORT = 5248
ROOT = "/sessions/control"
OWNER = "kelpie-local-check"


def choose(rows, title, labels):
    if not rows:
        raise ValueError(title + ": nothing authorized and available.")
    print(title + ":")
    for number, row in enumerate(rows, 1):
        print(f"  {number}. {labels(row)}")
    raw = input("Number (Enter to stop): ").strip()
    if not raw:
        raise KeyboardInterrupt
    selected = int(raw)
    if not 1 <= selected <= len(rows):
        raise ValueError("Select one of the displayed entries.")
    return rows[selected - 1]


def child_environment():
    permitted = ("HOME", "PATH", "TMPDIR", "LANG", "LC_ALL", "DISPLAY", "XAUTHORITY", "WAYLAND_DISPLAY",
                 "XDG_RUNTIME_DIR", "XDG_SESSION_TYPE", "XDG_CURRENT_DESKTOP", "DBUS_SESSION_BUS_ADDRESS",
                 "AT_SPI_BUS_ADDRESS", "DOTNET_ROOT", "DOTNET_CLI_HOME")
    return {key: os.environ[key] for key in permitted if os.environ.get(key)}


def call(token, method, path, payload=None, expected=200, first_line=False):
    with_connection = HTTPConnection(HOST, PORT, timeout=12)
    try:
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = f"Bearer {token}"
        with_connection.request(method, path, json.dumps(payload) if payload is not None else None, headers)
        response = with_connection.getresponse()
        body = response.readline() if first_line else response.read()
        accepted = (expected,) if isinstance(expected, int) else expected
        if response.status not in accepted:
            info = ""
            try:
                safe = json.loads(body)
                if isinstance(safe, str):
                    info = ": " + safe
            except (ValueError, UnicodeError):
                pass
            raise RuntimeError(f"{method} {path} returned HTTP {response.status}, expected {expected}{info}")
        return json.loads(body) if body and response.status < 400 else None
    finally:
        with_connection.close()


def inventory(cli, app, env):
    command = [str(cli), "--session=kelpie-" + secrets.token_hex(16), "list-windows", "--app=" + app, "--timeout-ms=1500"]
    result = subprocess.run(command, env=env, capture_output=True, timeout=9, check=False)
    try:
        reply = json.loads(result.stdout)
    except (json.JSONDecodeError, UnicodeError) as error:
        raise RuntimeError("Agent Desktop did not produce its expected JSON envelope.") from error
    if result.returncode or reply.get("version") != "2.7" or not reply.get("ok") or not isinstance(reply.get("data"), list):
        error = reply.get("error")
        label = error.get("code", "incompatible response") if isinstance(error, dict) else "incompatible response"
        raise RuntimeError(f"Agent Desktop inventory failed: {label}. Check the graphical session and AT-SPI.")
    return [window for window in reply["data"] if window.get("app_name") == app and
            isinstance(window.get("id"), str) and window.get("id") and
            isinstance(window.get("pid"), int) and window["pid"] > 0 and
            isinstance(window.get("process_instance"), str) and window.get("process_instance") and
            window.get("accessible") is not False]


@contextmanager
def run_host(dotnet, assembly, directory, targets, config):
    try:
        with socket.create_connection((HOST, PORT), timeout=.3):
            raise RuntimeError(f"Port {PORT} is in use; stop the existing Host before starting this check.")
    except ConnectionRefusedError:
        pass
    settings = directory / "control-targets.json"
    settings.write_text(json.dumps(targets), encoding="utf-8")
    settings.chmod(0o600)
    token = secrets.token_urlsafe(40)
    environment = dict(config, KELPIE_CONTROL_TARGETS=str(settings), KELPIE_SESSION_TOKEN=token,
                       KELPIE_SUBAGENT_PROFILES=str(directory / "profiles"))
    with (directory / "host.log").open("wb") as log:
        host = subprocess.Popen([str(dotnet), str(assembly)], env=environment, stdout=log, stderr=log)
        try:
            deadline = monotonic() + 10
            while monotonic() < deadline and host.poll() is None:
                try:
                    call(None, "GET", "/health")
                    break
                except OSError:
                    sleep(.1)
            else:
                raise RuntimeError("Kelpie Host did not start on loopback.")
            if host.poll() is not None:
                raise RuntimeError("Kelpie Host exited while starting.")
            yield token
        finally:
            if host.poll() is None:
                host.terminate()
                try:
                    host.wait(8)
                except subprocess.TimeoutExpired:
                    host.kill()
                    host.wait(2)


def require_cursor(status, role, watermark):
    events = (status.get("overlay") or {}).get("events", [])
    if not any(event.get("role") == role and event.get("sequence", 0) > watermark and event.get("result") == "cursor"
               and event.get("state") == "working" and (not event.get("stage") or
                   (event.get("stage"), event.get("reason")) == ("aim", "arrived")) for event in events):
        raise RuntimeError("No verified cursor for this approved action; an absent, stale or indicator-only overlay is not a pass.")


def run_lease(token, sky, visible_cursor, expect_cursor=False):
    lease = call(token, "POST", ROOT, {"target": "local-window", "owner": OWNER, "consent": True,
                 "allowActions": True, "sky": sky, "showCursor": visible_cursor, "minutes": 5}, 201)
    path = ROOT + "/" + lease["id"]

    def control(command):
        if sky:
            phase = {"Pause": "pausa", "Resume": "retomar", "Stop": "para"}[command]
            return call(token, "POST", path + "/intent", {"text": phase})["control"]["phase"]
        return call(token, "POST", path + "/signal", {"signal": command})["phase"]

    def observe():
        if sky:
            return call(token, "GET", path + "/sky/maps", first_line=True)
        return call(token, "POST", path + "/observe")

    def review(view, element):
        if sky:
            preview = call(token, "POST", path + "/intent", {"text": "click " + element["name"]})
            proposal = preview.get("proposal")
            if preview.get("source") != "literal" or not proposal or proposal["command"]["elementId"] != element["id"]:
                raise RuntimeError("Sky did not resolve a unique, literal match; try a uniquely named button.")
            return proposal
        return call(token, "POST", path + "/propose", {"view": view["id"], "elementId": element["id"], "verb": "Activate"})

    try:
        view = observe()
        candidates = [element for element in view["elements"] if "Activate" in element["actions"]]
        if sky:
            labels = [element["name"].casefold() for element in candidates]
            candidates = [element for element in candidates if labels.count(element["name"].casefold()) == 1]
        element = choose(candidates, "Activate-capable controls from the selected window",
                         lambda row: f"{row['role']}: {row['name']!r}")
        prior = review(view, element)
        if control("Pause") != "Paused":
            raise RuntimeError("Pause did not enter the expected state.")
        call(token, "POST", path + "/confirm", {"id": prior["id"], "approved": True}, expected=409)
        if control("Resume") != "Active":
            raise RuntimeError("Resume did not restore the active lease.")
        print("PASS: pause retired the previous review; resume restored observation.")
        current = observe()
        candidates = [row for row in current["elements"] if row["id"] == element["id"] and
                      row["name"] == element["name"] and "Activate" in row["actions"]]
        if len(candidates) != 1:
            raise RuntimeError("The selected control changed after resume. No action was sent.")
        pending = review(current, candidates[0])
        print(f"One native action awaits your approval: Activate {pending['elementName']!r}.")
        approved = input("Type approve to send once (Enter to decline): ").strip() == "approve"
        before = call(token, "GET", path) if expect_cursor else {}
        watermark = max((event["sequence"] for event in (before.get("overlay") or {}).get("events", [])), default=0)
        result = call(token, "POST", path + "/confirm", {"id": pending["id"], "approved": approved})
        if result.get("executed") is not approved:
            raise RuntimeError("Unexpected approval response.")
        call(token, "POST", path + "/confirm", {"id": pending["id"], "approved": True}, expected=409)
        print("PASS: " + ("one action delivered; verify the visible result yourself." if approved else "the action was declined."))
        print("PASS: the review cannot be replayed.")
        if approved:
            status = call(token, "GET", path)
            if expect_cursor:
                require_cursor(status, "sky" if sky else "desktop", watermark)
            if overlay := status.get("overlay"):
                role = "sky" if sky else "desktop"
                states = [event["result"] for event in overlay["events"] if event["role"] == role]
                print("Overlay:", ", ".join(states))
            input("Press Enter to end the lease after inspecting the result: ")
        elif expect_cursor:
            raise RuntimeError("SKIPPED visual acceptance: the action was declined; no mapped cursor was tested.")
    finally:
        call(token, "POST", path + "/signal", {"signal": "Stop"})


def main():
    cli = argparse.ArgumentParser(description="Interactively check a personal Linux window with the real Kelpie Host.")
    cli.add_argument("--agent-desktop", required=True, help="Absolute path of the trusted native executable outside any workspace")
    cli.add_argument("--app", required=True, help="Exact app_name from Agent Desktop's window inventory")
    cli.add_argument("--dotnet", default=shutil.which("dotnet"))
    cli.add_argument("--host", default="Host/bin/Release/net10.0/Host.dll")
    cli.add_argument("--sky", action="store_true", help="Test Sky transcript intent instead of Desktop controls; does not test a microphone")
    cli.add_argument("--gnome-overlay", action="store_true", help="Select the local Kelpie renderer for this window")
    cli.add_argument("--expect-mapped-cursor", action="store_true", help="Require the renderer to acknowledge a verified target")
    cli.add_argument("--hide-cursor", action="store_true", help="Disable virtual cursor presentation")
    args = cli.parse_args()
    if args.expect_mapped_cursor and (not args.gnome_overlay or args.hide_cursor):
        cli.error("--expect-mapped-cursor requires --gnome-overlay and a visible cursor")
    if not sys.platform.startswith("linux") or not (os.environ.get("WAYLAND_DISPLAY") or os.environ.get("DISPLAY")):
        raise ValueError("Run from a terminal inside your own graphical Linux session.")
    if not args.dotnet:
        raise ValueError("Install .NET 10 or pass --dotnet /absolute/path/to/dotnet.")
    native = Path(args.agent_desktop)
    if not native.is_absolute() or native.resolve(strict=True) != native or not native.is_file():
        raise ValueError("Pass an absolute native binary path without symlinks.")
    source = Path(__file__).resolve().parent.parent
    if native.is_relative_to(source):
        raise ValueError("Keep the native executable outside this checkout.")
    dotnet = Path(args.dotnet).resolve(strict=True)
    host = Path(args.host).resolve(strict=True)
    with tempfile.TemporaryDirectory(prefix="kelpie-local-check-") as temporary:
        directory = Path(temporary)
        env = child_environment()
        for the_probe in ("XDG_SESSION_TYPE", "WAYLAND_DISPLAY"):
            if env.get(the_probe):
                print(f"{the_probe}={env[the_probe]!r}")
        native_home = directory / "inventory"
        native_home.mkdir(mode=0o700)
        windows = inventory(native, args.app, dict(env, AGENT_DESKTOP_HOME=str(native_home)))
        selected = choose(windows, "Exact windows from the requested app",
                          lambda window: f"{window.get('title', '')!r} (PID {window['pid']}, ID {window['id']!r})")
        if input("Type attach to authorize only this test window: ").strip() != "attach":
            return
        target = {"id": "local-window", "owner": OWNER, "kind": "PersonalDesktop", "allowActions": True,
                  "actions": ["Activate"], "desktop": {"executable": str(native), "application": selected["app_name"],
                  "windowId": selected["id"], "processId": selected["pid"], "processInstance": selected["process_instance"]}}
        if args.gnome_overlay:
            target["desktop"]["overlay"] = {"backend": "gnome"}
        with run_host(dotnet, host, directory, [target], env) as token:
            run_lease(token, args.sky, not args.hide_cursor, args.expect_mapped_cursor)


if __name__ == "__main__":
    try:
        main()
    except (EOFError, KeyboardInterrupt):
        raise SystemExit("Stopped locally.")
    except (ValueError, OSError, RuntimeError, subprocess.TimeoutExpired) as exc:
        raise SystemExit(str(exc))
