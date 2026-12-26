import json
import os
from pathlib import Path
import struct
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from http.server import ThreadingHTTPServer
from threading import Thread
from time import monotonic, sleep
from uuid import uuid4

from autonomous_control_host import ROOT, HostSmoke
from sky_voice_host import Client, DIGITS, PCM, SEQ, VoiceFixture, VoicePeer, answer, frame, read_frame


START = {"type": "start", "provider": "local", "model": "fixture", "shareAudioWithProvider": True}


class Matrix:
    def __init__(self, host):
        self.host = host
        self.passed = set()

    @contextmanager
    def case(self, name):
        assert name not in self.passed, name
        try:
            yield
        except Exception as exc:
            raise AssertionError(f"Host scenario failed: {name}") from exc
        self.passed.add(name)

    def run(self):
        self.http()
        self.handshakes()
        self.voice_boundary()
        self.voice_frames()
        self.voice_reviews()
        self.voice_provider()
        self.voice_state()
        self.native_deadlines()
        print(f"AUTONOMOUS HOST SIMULATION: {len(self.passed)} distinct E2E cases ({self.breakdown()}).")

    def breakdown(self):
        groups = {}
        for name in sorted(self.passed):
            group = name.split("/")[0]
            groups[group] = groups.get(group, 0) + 1
        return ", ".join(f"{group}={count}" for group, count in groups.items())

    def audit_count(self):
        _, audit, _ = self.host.desktop
        return len(self.host.peer.actions) + (len(audit.read_text().splitlines()) if audit.exists() else 0)

    def http(self):
        host = self.host
        browser = ROOT + "/" + host.start("code", "alpha", allowActions=True, allowScreenshot=True)["id"]
        desktop = ROOT + "/" + host.start("virtual", "alpha", allowActions=True)["id"]
        observer = ROOT + "/" + host.start("browser", "beta")["id"]
        for kind, path in (("browser", browser), ("desktop", desktop)):
            observed = host.observe(path)
            request = {"view": observed["id"], "elementId": observed["elements"][0]["id"], "verb": "Activate"}
            before = self.audit_count()
            mutations = [
                ("no-auth", request, 401, False),
                ("foreign-view", dict(request, view=host.observe(observer)["id"]), 409, True),
                ("unknown-element", dict(request, elementId="unavailable"), 409, True),
                ("missing-view", {k: v for k, v in request.items() if k != "view"}, 400, True),
                ("missing-element", {k: v for k, v in request.items() if k != "elementId"}, 400, True),
                ("missing-verb", {k: v for k, v in request.items() if k != "verb"}, 400, True),
                ("numeric-verb", dict(request, verb=0), 400, True),
                ("numeric-string-verb", dict(request, verb="0"), 400, True),
                ("null-verb", dict(request, verb=None), 400, True),
                ("unknown-verb", dict(request, verb="Drag"), 400, True),
                ("wrong-verb", dict(request, verb="Fill", text="draft"), 409, True),
                ("extra-action-field", dict(request, approve=True), 400, True),
                ("unexpected-text", dict(request, text="draft"), 400, True),
            ]
            for name, body, status, auth in mutations:
                with self.case(f"http/{kind}/proposal-{name}"):
                    host.call("POST", path + "/propose", status, body, authorized=auth)
                    assert self.audit_count() == before

            for name, action in [
                ("deny", "deny"), ("unknown-review", "unknown"), ("untrusted-caller", "auth"),
                ("foreign-lease", "foreign"), ("change-phase-pause", "Pause"), ("change-phase-takeover", "Takeover"),
            ]:
                with self.case(f"http/{kind}/confirmation-{name}"):
                    observed = host.observe(path)
                    review = host.propose(path, observed, observed["elements"][0]["name"])
                    if action == "deny":
                        assert host.confirm(path, review, False) == {"executed": False}
                    elif action == "unknown":
                        host.call("POST", path + "/confirm", 409, {"id": str(uuid4()), "approved": True})
                    elif action == "auth":
                        host.call("POST", path + "/confirm", 401,
                                  {"id": review["id"], "approved": True}, authorized=False)
                    elif action == "foreign":
                        host.confirm(observer, review, True, 409)
                    else:
                        host.phase(path, action, "paused" if action == "Pause" else "manual")
                        host.confirm(path, review, True, 409)
                        host.phase(path, "Resume", "active")

                    assert self.audit_count() == before
                    if action in {"unknown", "auth", "foreign"}:
                        assert host.confirm(path, review, False) == {"executed": False}
                    host.confirm(path, review, True, 409)
            with self.case(f"http/{kind}/concurrent-confirm-exactly-once"):
                observed = host.observe(path)
                review = host.propose(path, observed, observed["elements"][0]["name"])
                with ThreadPoolExecutor(max_workers=2) as pool:
                    attempts = [pool.submit(host.confirm, path, review, True, (200, 409)) for _ in range(2)]
                    responses = [item.result(timeout=8) for item in attempts]
                assert responses.count({"executed": True}) == 1 and self.audit_count() == before + 1, responses
            before = self.audit_count()
            body = {"text": "click " + observed["elements"][0]["name"]}
            for route, status, variant in [
                ("unavailable-llm", 409, {"model": "missing"}),
                ("only-whitespace", 400, {"text": " \t "}),
                ("too-long", 400, {"text": "x" * 2001}),
                ("screenshot-no-explicit-model", 409, {"shareScreenshotWithModel": True}),
            ]:
                with self.case(f"http/{kind}/intent-{route}"):
                    markers = (len(host.peer.model_calls), len(host.peer.screenshots))
                    host.call("POST", path + "/action-intent", status, dict(body, **variant))
                    assert self.audit_count() == before and markers == (len(host.peer.model_calls), len(host.peer.screenshots))
        with self.case("http/browser-no-sky"):
            host.call("POST", browser + "/sky", 409, {"attached": True, "consent": True})
        with self.case("http/desktop-sky-missing-consent"):
            host.call("POST", desktop + "/sky", 400, {"attached": True})
        with self.case("http/desktop-no-mode-switch"):
            host.call("POST", desktop + "/sky", 409, {"attached": True, "consent": True})
            assert not host.call("POST", desktop + "/sky", obj={"attached": False})["skyAttached"]
            host.call("GET", desktop + "/sky/maps", 409)
        with self.case("http/readonly-no-intent"):
            host.call("POST", observer + "/action-intent", 409, {"text": "click Agent draft"})
        for path in (browser, desktop, observer):
            host.phase(path, "Stop", "stopped")

    @contextmanager
    def voice_lease(self, sky=True, action=True):
        host = self.host
        path = ROOT + "/" + host.start_after_drain("virtual", "alpha", allowActions=action, sky=sky)["id"]
        try:
            yield path, path + "/sky/voice"
        finally:
            host.phase(path, "Stop", "stopped")

    @contextmanager
    def voice(self, endpoint, **start):
        client = self.connect(endpoint)
        try:
            client.send(dict(START, **start))
            ready = client.until("ready")
            assert ready["sampleRate"] == 24000 and ready["encoding"] == "pcm16le" and ready["channels"] == 1
            yield client
        finally:
            client.close()

    def connect(self, endpoint):
        deadline = monotonic() + 3
        while True:
            try:
                return Client(endpoint, self.host.secret)
            except AssertionError as error:
                if b" 409 " not in error.args[0] or monotonic() >= deadline:
                    raise
                sleep(.02)

    @staticmethod
    def read_closed(client, code=False):
        for _ in range(18):
            opcode, message = read_frame(client.io)
            if opcode == 8:
                assert not code or len(message) >= 2 and struct.unpack("!H", message[:2])[0] == code, (code, message)
                return
            assert opcode == 1 and json.loads(message)["type"] in {"interrupt", "control", "transcript_delta"}
        raise AssertionError("Voice channel did not close.")

    def handshakes(self):
        host = self.host
        with self.voice_lease() as (_, endpoint):
            with self.case("voice-hello/missing-auth"), Client(endpoint, None, 401):
                pass
            with self.case("voice-hello/no-upgrade"):
                host.call("GET", endpoint, 400)
            with self.case("voice-hello/wrong-lease"), Client(ROOT + "/" + str(uuid4()) + "/sky/voice", host.secret, 404):
                pass
            for name, packet in [
                ("no-consent", dict(START, shareAudioWithProvider=False)),
                ("no-consent-field", {key: value for key, value in START.items() if key != "shareAudioWithProvider"}),
                ("string-consent", dict(START, shareAudioWithProvider="true")),
                ("wrong-provider", dict(START, provider="unsupported")),
                ("missing-model-profile", dict(START, model="unconfigured")),
                ("null-model", dict(START, model=None)),
                ("oversized-model-key", dict(START, model="a" * 129)),
                ("unexpected-field", dict(START, ignored=1)),
                ("wrong-message-type", dict(START, type="ready")),
                ("array", [START]),
                ("duplicate-consent", b'{"type":"start","provider":"local","model":"fixture","shareAudioWithProvider":false,"shareAudioWithProvider":true}'),
                ("binary-before-consent", (2, b"data")),
                ("oversize-hello-message", (1, b" " * 8193)),
            ]:
                with self.case(f"voice-hello/{name}"):
                    before = len(host.peer.audios)
                    with self.connect(endpoint) as invalid:
                        if isinstance(packet, tuple):
                            frame(invalid.io, *packet, masked=True)
                        elif isinstance(packet, bytes):
                            frame(invalid.io, 1, packet, True)
                        else:
                            invalid.send(packet)
                        self.read_closed(invalid, 1008)
                    assert len(host.peer.audios) == before
            with self.case("voice-hello/one-client-per-lease"), self.voice(endpoint):
                with Client(endpoint, host.secret, 409):
                    pass
        with self.voice_lease(sky=False) as (_, endpoint):
            with self.case("voice-hello/no-sky-consent"), Client(endpoint, host.secret, 409):
                pass
        with self.voice_lease(action=False) as (_, endpoint):
            with self.case("voice-hello/read-only-lease"), Client(endpoint, host.secret, 409):
                pass

    def voice_boundary(self):
        host, peer = self.host, self.host.peer
        with self.case("voice-state/http-confirmation-excluded"), self.voice_lease() as (path, endpoint):
            before = self.audit_count()
            pending = host.call("POST", path + "/intent", obj={"text": "clica em Save draft"})["proposal"]
            with Client(endpoint, host.secret, 409):
                pass
            assert not host.confirm(path, pending, False)["executed"]
            assert self.audit_count() == before
            with self.voice(endpoint) as client:
                host.confirm(path, pending, True, 409)
                assert self.audit_count() == before
                host.call("POST", path + "/intent", 409, {"text": "clica em Save draft"})
                client.microphone(peer, "clica em Save draft")
                readback = client.listen(True)
                host.call("POST", path + "/confirm", 409, {"id": readback["receipt"], "approved": True})
                host.call("POST", path + "/confirm", 409, {"id": readback["receipt"], "approved": False})
                assert self.audit_count() == before
                client.played(readback)
                client.microphone(peer, answer(readback))
                assert client.until("delivered")["count"] == 1
                assert self.audit_count() == before + 1

    def voice_frames(self):
        def wire(client, *packets):
            for item in packets:
                if isinstance(item, bytes):
                    frame(client.io, 2, item, True)
                else:
                    client.send(item)

        begin, commit = {"type": "begin"}, {"type": "commit"}
        with self.voice_lease() as (_, endpoint):
            for name, packets in [
                ("binary-without-begin", [PCM]),
                ("commit-without-begin", [commit]),
                ("overlapping-begin", [begin, begin]),
                ("empty-pcm-frame", [begin, b""]),
                ("odd-frame", [begin, b"odd"]),
                ("maximum-plus-one-sample", [begin, PCM * 4 + b"\0\0"]),
                ("under-duration", [begin, PCM * 4, PCM[:958], commit]),
                ("malformed-control-object", [[{"type": "begin"}]]),
                ("control-null", [None]),
                ("unknown-control-message", [{"type": "restart"}]),
                ("extra-begin-field", [{"type": "begin", "turn": 1}]),
                ("malformed-type", [{"type": 1}]),
                ("bad-playback-id", [{"type": "played", "turn": "1", "receipt": str(uuid4())}]),
                ("missing-playback-receipt", [{"type": "played", "turn": 1}]),
                ("invalid-playback-receipt", [{"type": "played", "turn": 1, "receipt": "unknown"}]),
                ("too-large-control", [{"type": "none", "value": "x" * 8300}]),
            ]:
                with self.case(f"voice-frame/{name}"), self.voice(endpoint) as client:
                    before = self.audit_count()
                    wire(client, *packets)
                    self.read_closed(client, 1008)
                    assert self.audit_count() == before
            for name, pieces in [
                ("minimum-duration", [PCM * 4, PCM]),
                ("minimum-chunk", [PCM[:2], PCM[2:], *([PCM] * 5)]),
                ("maximum-chunk", [PCM * 4, PCM * 2]),
                ("nonuniform-chunks", [PCM[:200], PCM[200:] + PCM, *([PCM] * 4)]),
            ]:
                with self.case(f"voice-frame/{name}"), self.voice(endpoint) as client:
                    self.host.peer.utterances.append("clica em Save draft")
                    wire(client, begin, *pieces, commit)
                    assert "Save draft" in client.listen(True)["text"] and self.host.peer.audios[-1] == b"".join(pieces)

    def voice_reviews(self):
        peer = self.host.peer
        with self.voice_lease() as (_, endpoint):
            for name in [
                "no-playback-ack", "wrong-playback-ack", "wrong-playback-receipt", "wrong-code", "generic-yes",
                "cancel-exact", "wrong-language-word", "extra-word-after-code", "incomplete-code",
                "confirm-pt-numeric", "confirm-en-numeric", "confirm-pt-digits-spoken",
                "confirm-pt-digits-separated", "normalized-confirmation", "replay-after-success",
            ]:
                with self.case(f"voice-review/{name}"), self.voice(endpoint) as client:
                    before = self.audit_count()
                    client.microphone(peer, "clica em Save draft")
                    readback = client.listen(True)
                    correct = answer(readback)
                    code = correct.split()[1]
                    if name != "no-playback-ack":
                        client.played(readback, turn=readback["turn"] + (name == "wrong-playback-ack"),
                                      receipt=str(uuid4()) if name == "wrong-playback-receipt" else None)
                    reply = {
                        "wrong-code": "confirmar " + str((int(code[0]) + 1) % 10) + code[1:],
                        "generic-yes": "sim", "cancel-exact": "cancelar",
                        "wrong-language-word": "confirmar " + "yes " + " ".join(code[1:]),
                        "extra-word-after-code": correct + " por favor",
                        "incomplete-code": correct[:-1], "confirm-en-numeric": "confirm " + code,
                        "confirm-pt-digits-spoken": "confirmar " + " ".join(DIGITS[int(c)] for c in code),
                        "confirm-pt-digits-separated": "confirmar " + " ".join(code),
                        "normalized-confirmation": "  CONFIRMAR    " + code + "! ",
                    }.get(name, correct)
                    client.microphone(peer, reply)
                    successful = name.startswith("confirm-") or name in {"normalized-confirmation", "replay-after-success"}
                    if successful:
                        assert client.until("delivered")["count"] == 1
                        assert "Enviei" in client.listen(False)["text"]
                    else:
                        assert client.listen(False)["turn"] != readback["turn"]
                    assert self.audit_count() == before + int(successful)
                    if name == "replay-after-success":
                        client.microphone(peer, correct)
                        assert "Não confirmei" in client.listen(False)["text"]
                        assert self.audit_count() == before + 1

    def voice_provider(self):
        peer = self.host.peer
        with self.voice_lease() as (_, endpoint):
            for name, text in [
                ("final-before-ack", "clica em Save draft"),
                ("disconnect", ""),
                ("malformed", ""),
                ("server-error", ""),
                ("turn-failed", ""),
                ("oversized-final", "x" * 2001),
            ]:
                with self.case(f"voice-asr/{name}"), self.voice(endpoint) as client:
                    before = self.audit_count()
                    client.microphone(peer, ("normal" if name == "oversized-final" else name, text))
                    if name == "final-before-ack":
                        assert "Save draft" in client.listen(True)["text"]
                    else:
                        result = client.until("unavailable")
                        assert "Verifique a interface" in result["message"]
                        client.microphone(peer, "clica em Save draft")
                        assert "Save draft" in client.listen(True)["text"]
                    assert self.audit_count() == before

        directory = self.host.directory
        sequence = directory / "desktop-sequence"
        twins = directory / "desktop-twins"
        sequence.unlink()
        twins.touch()
        try:
            for name, profile, mode, advisor_call, llm_call, delivered in [
                ("llm-only", None, "select", 0, 1, "saved synthetic draft"),
                ("advisor-selected", "decision-fixture", "select", 1, 0, "checked synthetic status"),
                ("advisor-abstains", "decision-fixture", "abstain", 1, 1, "saved synthetic draft"),
                ("advisor-outage", "decision-fixture", "outage", 1, 1, "saved synthetic draft"),
                ("advisor-wrong-profile", "wrong-advisor", "select", 0, 1, "saved synthetic draft"),
            ]:
                with self.case(f"voice-routing/{name}"), self.voice_lease() as (_, endpoint):
                    peer.decision_mode = mode
                    counters = (len(peer.decision_calls), len(peer.model_calls), self.audit_count())
                    with self.voice(endpoint, **({"decisionModel": profile} if profile else {})) as client:
                        client.microphone(peer, "clica em Save draft")
                        confirmation = client.listen(True)
                        assert self.audit_count() == counters[2], "A model recommendation dispatched without consent."
                        client.played(confirmation)
                        client.microphone(peer, answer(confirmation))
                        assert client.until("delivered")["count"] == 1
                        client.listen(False)
                    assert (len(peer.decision_calls), len(peer.model_calls), self.audit_count()) == tuple(
                        before + increment for before, increment in zip(counters, (advisor_call, llm_call, 1))
                    )
                    assert self.host.desktop[1].read_text().splitlines()[-1] == delivered
        finally:
            twins.unlink()
            sequence.touch()
            peer.decision_mode = "select"

    def voice_state(self):
        host, peer = self.host, self.host.peer
        for verb, phase in [("pausa", "Paused"), ("assumir", "Manual")]:
            with self.case(f"voice-state/resume-after-{phase.lower()}"), self.voice_lease() as (path, endpoint), self.voice(endpoint) as client:
                before = self.audit_count()
                client.microphone(peer, "clica em Save draft")
                prior = client.listen(True)
                client.played(prior)
                client.microphone(peer, verb)
                assert client.until("control")["signal"] in ("Pause", "Takeover")
                assert host.call("GET", path)["phase"] == phase
                client.microphone(peer, "retomar")
                assert client.until("control")["signal"] == "Resume" and host.call("GET", path)["phase"] == "Active"
                client.microphone(peer, "clica em Save draft")
                fresh = client.listen(True)
                client.played(fresh, receipt=prior["receipt"])
                client.microphone(peer, answer(fresh))
                assert "Não confirmei" in client.listen(False)["text"]
                assert self.audit_count() == before
        for mode, expected in [("pause", "Paused"), ("assumir", "Manual"), ("para", "Stopped"), ("disconnect", "Active"), ("local-stop", "Stopped")]:
            with self.case(f"voice-state/{mode}"), self.voice_lease() as (path, endpoint), self.voice(endpoint) as client:
                before = self.audit_count()
                client.microphone(peer, "clica em Save draft")
                pending = client.listen(True)
                client.played(pending)
                if mode == "disconnect":
                    host.call("POST", path + "/sky", 409, {"attached": False})
                    assert host.call("POST", path + "/sky", obj={"attached": True, "consent": True})["skyAttached"]
                    client.close()
                elif mode == "local-stop":
                    client.send({"type": "stop"})
                else:
                    client.microphone(peer, mode)
                deadline = monotonic() + 3
                while monotonic() < deadline and host.call("GET", path)["phase"] != expected:
                    sleep(.01)
                assert host.call("GET", path)["phase"] == expected
                if expected != "Stopped":
                    if mode != "disconnect":
                        host.phase(path, "Resume", "active")
                    client.close()
                    with self.voice(endpoint) as again:
                        again.microphone(peer, answer(pending))
                        assert "Não confirmei" in again.listen(False)["text"]
                assert self.audit_count() == before
        for mode in ["disconnect-before-confirmation", "new-goal-before-confirmation"]:
            with self.case(f"voice-state/{mode}"), self.voice_lease() as (_, endpoint):
                before = self.audit_count()
                with self.voice(endpoint) as client:
                    client.microphone(peer, "clica em Save draft")
                    pending = client.listen(True)
                    client.played(pending)
                    if mode == "new-goal-before-confirmation":
                        client.microphone(peer, "clica em Check status")
                        replacement = client.listen(True)
                        assert "Check status" in replacement["text"] and answer(replacement) != answer(pending)
                        client.played(replacement)
                        client.microphone(peer, answer(pending))
                        assert "Não confirmei" in client.listen(False)["text"]
                if mode == "disconnect-before-confirmation":
                    with self.voice(endpoint) as again:
                        again.microphone(peer, answer(pending))
                        assert "Não confirmei" in again.listen(False)["text"]
                assert self.audit_count() == before
        with self.case("voice-state/multi-step-reject-second"), self.voice_lease() as (_, endpoint), self.voice(endpoint) as client:
            before = self.audit_count()
            client.microphone(peer, SEQ)
            first = client.listen(True)
            client.played(first)
            client.microphone(peer, answer(first))
            assert client.until("delivered")["count"] == 1
            assert "Check status" in client.listen(True)["text"]
            client.microphone(peer, "cancelar")
            assert "cancelada" in client.listen(False)["text"]
            assert self.audit_count() == before + 1


    def native_deadlines(self):
        flag = self.host.directory / "desktop-delay-inventory"
        with self.case("http/desktop-timeout-refused"), self.voice_lease(sky=False) as (path, _):
            count = self.audit_count()
            flag.touch()
            try:
                self.host.observe(path, 422)
            finally:
                flag.unlink()
            assert self.host.observe(path)["elements"] and self.audit_count() == count
        with self.case("voice-state/desktop-timeout-recoverable"), self.voice_lease() as (_, endpoint), self.voice(endpoint) as client:
            count = self.audit_count()
            flag.touch()
            try:
                client.microphone(self.host.peer, "clica em Save draft")
                assert "Verifique a interface" in client.until("unavailable")["message"]
            finally:
                flag.unlink()
            client.microphone(self.host.peer, "clica em Save draft")
            assert client.listen(True)["receipt"] and self.audit_count() == count


def main():
    if len(sys.argv) != 3 or os.name == "nt":
        raise SystemExit("usage on Unix: python3 Checks/autonomous_host_matrix.py /path/to/dotnet /path/to/Host.dll")
    dotnet, assembly = (str(Path(arg).resolve(strict=True)) for arg in sys.argv[1:])
    with tempfile.TemporaryDirectory(prefix="kelpie-control-matrix-") as temporary, ThreadingHTTPServer(("127.0.0.1", 0), VoiceFixture) as fixture:
        directory = Path(temporary)
        fixture.peer = VoicePeer()
        worker = Thread(target=fixture.serve_forever, daemon=True)
        worker.start()
        try:
            host = HostSmoke(dotnet, assembly, directory, fixture)
            config = directory / "targets.json"
            targets = json.loads(config.read_text())
            next(target for target in targets if target["id"] == "virtual")["allowVoice"] = True
            config.write_text(json.dumps(targets))
            (directory / "desktop-sequence").touch()
            host.env["KELPIE_SKY_LOCAL_VOICE"] = f"http://127.0.0.1:{fixture.server_port}"
            with host.running():
                Matrix(host).run()
        finally:
            fixture.peer.speech_release.set()
            fixture.shutdown()
            worker.join(timeout=2)


if __name__ == "__main__":
    main()
