from contextlib import ExitStack
import hashlib
from io import BytesIO
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import zipfile
from xml.sax.saxutils import escape

from desktop_control_local import call, require_cursor, run_host


def archive(dotnet, host, base):
    def make(name, identity="wayland-overlay@kelpie-a-i.github.io", extra=None):
        data = BytesIO()
        with zipfile.ZipFile(data, "w") as z:
            z.writestr("metadata.json", json.dumps({"uuid": identity}))
            z.writestr("extension.js", "export default {};")
            if extra:
                z.writestr(extra, "fixture")
        file = base / name
        file.write_bytes(data.getvalue())
        return file, hashlib.sha256(data.getvalue()).hexdigest()

    for name, candidate, good in [
        ("intact", make("good.zip"), True), ("digest mismatch", (make("digest.zip")[0], "0" * 64), False),
        ("unexpected identity", make("identity.zip", "other"), False), ("unsafe archive path", make("path.zip", extra="../extra"), False)
    ]:
        result = subprocess.run([dotnet, host, "--overlay-verify", *candidate], capture_output=True, timeout=8)
        if (result.returncode == 0) != good:
            raise AssertionError(name)
        print("PASS local artifact verification:", name)


def launch(stack, args, env):
    p = subprocess.Popen(args, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    def stop():
        if p.poll() is None:
            p.terminate()
            try:
                p.wait(5)
            except subprocess.TimeoutExpired:
                p.kill()
                p.wait(2)
    stack.callback(stop)
    return p


def until(check, name):
    deadline = time.monotonic() + 8
    while time.monotonic() < deadline:
        if check():
            return
        time.sleep(.05)
    raise AssertionError(name)


def manual_assertions():
    event = {"role": "sky", "sequence": 2, "state": "working", "result": "cursor"}
    require_cursor({"overlay": {"events": [event]}}, "sky", 1)
    for status, watermark in [
        ({}, 0),
        ({"overlay": {"events": [event]}}, 2),
        ({"overlay": {"events": [dict(event, result="indicator")]}}, 1),
        ({"overlay": {"events": [dict(event, stage="hold", reason="held")]}}, 1),
        ({"overlay": {"events": [dict(event, stage="delivered", reason="pulsed")]}}, 1),
        ({"overlay": {"events": [dict(event, role="desktop")]}}, 1)
    ]:
        try:
            require_cursor(status, "sky", watermark)
        except RuntimeError:
            continue
        raise AssertionError("Visual acceptance incorrectly accepted absent, stale or unrelated cursor")
    print("PASS manual acceptance requires a newly mapped cursor for the expected role")


def main(dotnet, host, test_bus, motion=False):
    manual_assertions()
    here = Path(__file__).resolve().parent
    with tempfile.TemporaryDirectory(prefix="kelpie-overlay-check-") as tmp, ExitStack() as stack:
        root = Path(tmp)
        archive(dotnet, host, root)
        address = "unix:path=" + str(root / "private-bus")
        (root / "address").write_text(address)
        config = {"HOME": str(root), "PATH": "/usr/bin:/bin", "LANG": "C.UTF-8", "DBUS_SESSION_BUS_ADDRESS": address,
                  "XDG_SESSION_TYPE": "wayland", "XDG_CURRENT_DESKTOP": "GNOME", "XDG_RUNTIME_DIR": str(root)}
        if test_bus:
            if motion:
                (root / "motion").touch()
            bus_config = root / "bus.conf"
            bus_config.write_text('<busconfig><type>session</type><listen>' + escape(address) + '</listen>' +
                                  '<auth>EXTERNAL</auth><policy context="default"><allow own="*"/><allow send_destination="*"/>' +
                                  '<allow receive_sender="*"/></policy></busconfig>')
            daemon = launch(stack, ["/usr/bin/dbus-daemon", "--config-file=" + str(bus_config), "--nofork", "--nopidfile"], config)
            until(lambda: (root / "private-bus").is_socket() and daemon.poll() is None, "disposable bus")
            fixture = launch(stack, ["/usr/bin/python3", "-I", "-B", str(here / "overlay_bus_fixture.py"), root], config)
            until(lambda: (root / "service").exists() and fixture.poll() is None, "local renderer fixture")
            selected = {"backend": "gnome"}
        else:
            (root / "service").write_text(json.dumps({"pid": 47, "window": "window-fixture", "otherWindow": "window-other", "events": str(root / "events")}))
            renderer = root / "fixture-renderer"
            renderer.write_text("#!/usr/bin/python3 -I\n" + (here / "overlay_companion_fixture.py").read_text() +
                                "\nsys.exit(run(" + repr(str(root / "service")) + "))\n")
            renderer.chmod(0o700)
            selected = {"backend": "companion", "executable": str(renderer), "sha256": hashlib.sha256(renderer.read_bytes()).hexdigest()}
        source = json.loads((root / "service").read_text())
        cli = root / "fixture-cli"
        cli.write_text("#!/usr/bin/python3 -I\n" + (here / "overlay_desktop_fixture.py").read_text() +
                       "\nsys.exit(agent(" + repr(str(root / "service")) + "))\n")
        cli.chmod(0o700)
        desktop = {"executable": str(cli), "application": "Workshop", "windowId": source["window"], "processId": source["pid"],
                   "processInstance": "fixture", "overlay": selected}
        other_service = root / "other-service"
        other_service.write_text(json.dumps(dict(source, window=source["otherWindow"], title="Synthetic Workshop Other")))
        other_cli = root / "other-cli"
        other_cli.write_text("#!/usr/bin/python3 -I\n" + (here / "overlay_desktop_fixture.py").read_text() +
                             "\nsys.exit(agent(" + repr(str(other_service)) + "))\n")
        other_cli.chmod(0o700)
        targets = [{"id": "test", "owner": "tester", "kind": "PersonalDesktop", "allowActions": True, "desktop": desktop},
                   {"id": "second", "owner": "other-owner", "kind": "PersonalDesktop", "allowActions": True,
                    "desktop": dict(desktop, executable=str(other_cli), windowId=source["otherWindow"])}]
        with run_host(dotnet, host, root, targets, config) as token:
            base = {"target": "test", "owner": "tester", "consent": True, "allowActions": True}
            call(None, "POST", "/sessions/control", base, 401)

            def lines():
                log = root / "events"
                return [json.loads(line) for line in log.read_text().splitlines()] if log.is_file() else []

            def open_role(role, target="test", owner="tester"):
                deadline = time.monotonic() + 5
                while time.monotonic() < deadline:
                    lease = call(token, "POST", "/sessions/control", dict(base, target=target, owner=owner, sky=role == "sky"), (201, 409))
                    if lease:
                        return "/sessions/control/" + lease["id"]
                    time.sleep(.02)
                raise AssertionError("A stopped prior mode did not drain.")

            def action(path, role, approved):
                if role == "sky":
                    ticket = call(token, "POST", path + "/intent", {"text": "click Accept"})["proposal"]
                else:
                    view = call(token, "POST", path + "/observe")
                    request = {"view": view["id"], "elementId": view["elements"][0]["id"], "verb": "Activate"}
                    ticket = call(token, "POST", path + "/propose", request)
                assert call(token, "POST", path + "/confirm", {"id": ticket["id"], "approved": approved})["executed"] is approved

            def verify_role(role, path, offset):
                other = "sky" if role == "desktop" else "desktop"
                def local_rows():
                    return lines()[offset:]

                action(path, role, False)
                assert ["input"] not in local_rows()
                action(path, role, True)
                until(lambda: ["visual", role, "working", "cursor"] in local_rows(), "verified presentation")
                assert local_rows().count(["input"]) == 1
                assert not any(row[0] in ("visual", "open") and row[1] == other for row in local_rows())
                if motion:
                    until(lambda: ["phase", role, "hold", "held"] in local_rows(), "passive hold")
                    rows = local_rows()
                    assert rows.index(["phase", role, "aim", "arrived"]) < rows.index(["input"]) < rows.index(["phase", role, "delivered", "pulsed"])
                    assert rows.count(["phase", role, "delivered", "pulsed"]) == 1
                (root / "no-map").touch()
                action(path, role, True)
                assert ["visual", role, "working", "indicator"] in local_rows() and local_rows().count(["input"]) == 2
                (root / "no-map").unlink()
                call(token, "POST", path + "/signal", {"signal": "Pause"})
                if role == "sky":
                    until(lambda: ["visual", "sky", "paused", "indicator"] in local_rows(), "pause indicator")
                status = call(token, "GET", path)
                if motion:
                    assert any(e.get("stage") == "map" and e.get("reason") == "mapping_unverified" for e in status["overlay"]["events"])
                    assert local_rows().count(["phase", role, "delivered", "pulsed"]) == 1
                assert {e["role"] for e in status["overlay"]["events"]} == {role}
                public = json.dumps(status["overlay"])
                assert "Synthetic Workshop" not in public and "fixturepin" not in public and source["window"] not in public
                call(token, "POST", path + "/signal", {"signal": "Stop"})
                until(lambda: ["close", role] in local_rows(), "cleanup")
                print("PASS", role, "separate authenticated mode; mapped action, fallback, pause, cleanup, redaction and delivery")

            desktop_path = open_role("desktop")
            call(token, "POST", "/sessions/control", dict(base, sky=True, showCursor=False), 409)
            call(token, "POST", desktop_path + "/sky", {"attached": True, "consent": True}, 409)
            verify_role("desktop", desktop_path, 0)

            multi_offset = len(lines())
            a = open_role("desktop")
            b = open_role("desktop", "second", "other-owner")
            for path in (a, b):
                action(path, "desktop", True)
            both = lines()[multi_offset:]
            assert both.count(["open", "desktop"]) == both.count(["input"]) == 2
            assert both.count(["visual", "desktop", "working", "cursor"]) >= 2
            assert not any(row[:2] in (["open", "sky"], ["close", "desktop"]) for row in both)
            if motion:
                assert both.count(["phase", "desktop", "aim", "arrived"]) == 2
                assert both.count(["phase", "desktop", "delivered", "pulsed"]) == 2
                until(lambda: lines()[multi_offset:].count(["phase", "desktop", "hold", "held"]) >= 2, "two passive desktop markers")
            call(token, "POST", "/sessions/control", dict(base, sky=True), 409)
            for path in (a, b):
                call(token, "POST", path + "/signal", {"signal": "Stop"})
            until(lambda: lines()[multi_offset:].count(["close", "desktop"]) == 2, "both desktop markers removed")
            print("PASS two concurrent Desktop overlay leases, no Sky, one delivery per agent")
            offset = len(lines())
            sky_path = open_role("sky")
            until(lambda: ["visual", "sky", "active", "indicator"] in lines()[offset:], "active Sky renderer")
            call(token, "POST", "/sessions/control", dict(base, sky=False, showCursor=False), 409)
            call(token, "POST", "/sessions/control", dict(base, target="second", owner="other-owner", sky=False), 409)
            call(token, "POST", sky_path + "/observe", expected=409)
            call(token, "POST", sky_path + "/sky", {"attached": False}, 409)
            verify_role("sky", sky_path, offset)
            print("PASS no mixed-role visual sessions; explicit Stop precedes the next mode")


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve(), "--bus" in sys.argv[3:] or "--motion" in sys.argv[3:], "--motion" in sys.argv[3:])
