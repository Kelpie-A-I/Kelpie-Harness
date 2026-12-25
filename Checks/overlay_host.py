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
            (root / "service").write_text(json.dumps({"pid": 47, "window": "window-fixture", "events": str(root / "events")}))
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
        targets = [{"id": "test", "owner": "tester", "kind": "PersonalDesktop", "allowActions": True, "desktop": desktop}]
        with run_host(dotnet, host, root, targets, config) as token:
            payload = {"target": "test", "owner": "tester", "consent": True, "sky": True, "allowActions": True}
            call(None, "POST", "/sessions/control", payload, 401)
            lease = call(token, "POST", "/sessions/control", payload, 201)
            path = "/sessions/control/" + lease["id"]

            def lines():
                log = root / "events"
                return [json.loads(line) for line in log.read_text().splitlines()] if log.is_file() else []

            until(lambda: ["visual", "sky", "active", "indicator"] in lines(), "active renderer connection")
            print("PASS authenticated Host starts Sky over", "private D-Bus/GIO" if test_bus else "pinned local companion stdio")
            def action(approved):
                view = call(token, "POST", path + "/observe")
                request = {"view": view["id"], "elementId": view["elements"][0]["id"], "verb": "Activate"}
                ticket = call(token, "POST", path + "/propose", request)
                assert call(token, "POST", path + "/confirm", {"id": ticket["id"], "approved": approved})["executed"] is approved
            action(False)
            assert ["input"] not in lines()
            action(True)
            assert ["visual", "desktop", "working", "cursor"] in lines() and lines().count(["input"]) == 1
            print("PASS exact target, mapped geometry and approved input cross the Host transport exactly once")
            if motion:
                until(lambda: ["phase", "desktop", "hold", "held"] in lines(), "passive hold")
                rows = lines()
                assert rows.index(["phase", "desktop", "aim", "arrived"]) < rows.index(["input"]) < rows.index(["phase", "desktop", "delivered", "pulsed"])
                assert rows.count(["phase", "desktop", "delivered", "pulsed"]) == 1
                print("PASS motion v2 arrival precedes one input, one receipt-backed pulse and passive hold")
            (root / "no-map").touch()
            action(True)
            assert ["visual", "desktop", "working", "indicator"] in lines() and lines().count(["input"]) == 2
            print("PASS unsupported placement degrades to an indicator without changing action delivery")
            call(token, "POST", path + "/signal", {"signal": "Pause"})
            until(lambda: ["visual", "sky", "paused", "indicator"] in lines(), "pause badge")
            status = call(token, "GET", path)
            if motion:
                assert any(e.get("stage") == "map" and e.get("reason") == "mapping_unverified" for e in status["overlay"]["events"])
                assert lines().count(["phase", "desktop", "delivered", "pulsed"]) == 1
            public = json.dumps(status["overlay"])
            assert "Synthetic Workshop" not in public and "fixturepin" not in public and source["window"] not in public
            call(token, "POST", path + "/signal", {"signal": "Stop"})
            until(lambda: ["close", "sky"] in lines() and ["close", "desktop"] in lines(), "cleanup")
            print("PASS pause, stop, worker teardown and redacted status through authenticated HTTP")


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve(), "--bus" in sys.argv[3:] or "--motion" in sys.argv[3:], "--motion" in sys.argv[3:])
