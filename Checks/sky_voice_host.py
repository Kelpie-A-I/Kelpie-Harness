import base64
from collections import deque
from http.server import ThreadingHTTPServer
import hashlib
import json
from math import sin, tau
import os
from pathlib import Path
import re
import secrets
import socket
import struct
import sys
import tempfile
from threading import Event, Thread
from time import monotonic, sleep

from autonomous_control_host import FixtureHandler, HostSmoke, Peer, ROOT


PCM = struct.pack("<480h", *(int(sin(tau * 240 * i / 24000) * 2000) for i in range(480)))
SEQ = "Salve o rascunho e depois verifique o status"
DIGITS = ["zero", "um", "dois", "três", "quatro", "cinco", "seis", "sete", "oito", "nove"]


def exact(stream, count):
    data = bytearray()
    while len(data) < count:
        part = stream.read(count - len(data))
        if not part:
            raise EOFError("Voice socket closed")
        data.extend(part)
    return bytes(data)


def frame(stream, opcode, data, masked=False):
    size = len(data)
    flags = 128 if masked else 0
    header = bytes([128 | opcode, flags | (size if size < 126 else 126)])
    if size >= 126:
        header += struct.pack("!H", size)
    if masked:
        mask = b"ktor"
        data = mask + bytes(value ^ mask[i % 4] for i, value in enumerate(data))
    stream.write(header + data)
    stream.flush()


def read_frame(stream, masked=False):
    first, second = exact(stream, 2)
    assert first & 128
    assert bool(second & 128) == masked
    size = second & 127
    if size == 126:
        size, = struct.unpack("!H", exact(stream, 2))
    elif size == 127:
        size, = struct.unpack("!Q", exact(stream, 8))
    assert size <= 65536
    mask = exact(stream, 4) if masked else None
    data = exact(stream, size) if size else b""
    if masked:
        data = bytes(value ^ mask[i % 4] for i, value in enumerate(data))
    return first & 15, data


def receive_json(stream, masked=False):
    while True:
        opcode, data = read_frame(stream, masked)
        if opcode == 8:
            raise EOFError("Voice socket closed")
        if opcode == 1:
            return json.loads(data)


class VoicePeer(Peer):
    def __init__(self):
        super().__init__()
        self.utterances = deque()
        self.audios = []
        self.readbacks = []
        self.plans = []
        self.block_speech = False
        self.speech_waiting = Event()
        self.speech_release = Event()
        self.final_waiting = Event()
        self.final_release = Event()

    def ollama(self, request):
        messages = request["messages"]
        if request["tools"]:
            return super().ollama(request)
        state = json.loads(messages[-1]["content"])
        if state["transcript"] == "clica em Save draft" and len(state["controls"]) == 2 and all(
            control["name"] == "Save draft" for control in state["controls"]
        ):
            self.model_calls.append(state["transcript"])
            result = {"status": "selection", "id": state["controls"][0]["id"], "verb": "activate", "more": False}
            return {"message": {"content": json.dumps(result)}, "done": True}
        if state["transcript"] != SEQ:
            return super().ollama(request)
        completed = state["completed"]
        self.plans.append(completed)
        assert len(completed) in (0, 1), completed
        expected = "Check status" if completed else "Save draft"
        item, = [c for c in state["controls"] if c["name"] == expected]
        result = {"status": "selection", "id": item["id"], "verb": "activate", "more": not completed}
        return {"message": {"content": json.dumps(result)}, "done": True}


class VoiceFixture(FixtureHandler):
    def do_GET(self):
        if self.path != "/v1/realtime?intent=transcription":
            return super().do_GET()
        self.close_connection = True
        assert self.headers.get("Authorization") is None
        key = self.headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
        accept = base64.b64encode(hashlib.sha1(key.encode()).digest()).decode()
        self.send_response(101)
        self.send_header("Connection", "Upgrade")
        self.send_header("Upgrade", "websocket")
        self.send_header("Sec-WebSocket-Accept", accept)
        self.end_headers()

        def emit(data):
            frame(self.wfile, 1, json.dumps(data).encode())

        try:
            emit({"type": "session.created"})
            update = receive_json(self.rfile, masked=True)
            data = update["session"]["audio"]["input"]
            assert update["type"] == "session.update" and update["session"]["type"] == "transcription"
            assert data["format"] == {"type": "audio/pcm", "rate": 24000} and data["turn_detection"] is None
            assert data["transcription"]["model"] == "gpt-live-transcribe", data
            emit({"type": "session.updated"})
            audio = bytearray()
            item_id = secrets.token_hex(6)
            queue = self.server.peer.utterances
            pending = queue[0] if queue else None
            partial = pending[2] if isinstance(pending, tuple) and len(pending) == 3 else "test"
            while True:
                item = receive_json(self.rfile, masked=True)
                if item["type"] == "input_audio_buffer.commit":
                    break
                assert item["type"] == "input_audio_buffer.append"
                frame_bytes = base64.b64decode(item["audio"], validate=True)
                assert 2 <= len(frame_bytes) <= 3840 and len(frame_bytes) % 2 == 0
                audio.extend(frame_bytes)
                if len(audio) == len(frame_bytes):
                    emit({"type": "conversation.item.input_audio_transcription.delta", "item_id": item_id, "delta": partial})
            assert 4800 <= len(audio) <= 960000
            self.server.peer.audios.append(bytes(audio))
            item = queue.popleft()
            case, transcript = item[:2] if isinstance(item, tuple) else ("normal", item)
            committed = {"type": "input_audio_buffer.committed", "item_id": item_id}
            final = {"type": "conversation.item.input_audio_transcription.completed", "item_id": item_id,
                     "transcript": transcript}
            if case == "final-before-ack":
                emit(final)
                emit(committed)
                return
            emit(committed)
            if case == "delay-final":
                self.server.peer.final_waiting.set()
                self.server.peer.final_release.wait(8)
            if case == "disconnect":
                return
            if case == "malformed":
                frame(self.wfile, 1, b"{")
                return
            if case == "server-error":
                emit({"type": "error", "error": {"message": "fixture did not transcribe"}})
                return
            if case == "turn-failed":
                emit({"type": "conversation.item.input_audio_transcription.failed", "item_id": item_id})
                return
            emit(dict(final, item_id="foreign", transcript="para"))
            emit(final)
        except (EOFError, BrokenPipeError, ConnectionResetError):
            pass

    def do_POST(self):
        if self.path != "/v1/audio/speech":
            return super().do_POST()
        assert self.headers.get("Authorization") is None
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            data = b""
            while True:
                size = int(self.rfile.readline(16).strip(), 16)
                if size == 0:
                    assert self.rfile.read(2) == b"\r\n"
                    break
                data += exact(self.rfile, size)
                assert self.rfile.read(2) == b"\r\n" and len(data) < 8192
        else:
            data = exact(self.rfile, int(self.headers["Content-Length"]))
        request = json.loads(data)
        assert request["response_format"] == "pcm" and request["stream_format"] == "audio"
        self.server.peer.readbacks.append(request["input"])
        total = 10 if self.server.peer.block_speech else 3
        self.send_response(200)
        self.send_header("Content-Type", "audio/pcm")
        self.send_header("Content-Length", str(len(PCM) * total))
        self.end_headers()
        try:
            self.wfile.write(PCM)
            self.wfile.flush()
            if self.server.peer.block_speech:
                self.server.peer.speech_waiting.set()
                self.server.peer.speech_release.wait(8)
            self.wfile.write(PCM * (total - 1))
            self.wfile.flush()
        except (BrokenPipeError, ConnectionResetError):
            pass


class Client:
    def __init__(self, path, token, expected=101):
        self.raw = socket.create_connection(("127.0.0.1", 5248), timeout=10)
        self.io = self.raw.makefile("rwb", buffering=0)
        key = base64.b64encode(os.urandom(16)).decode()
        headers = (f"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:5248\r\n"
                   f"Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\n"
                   "Sec-WebSocket-Version: 13\r\n")
        if token:
            headers += f"Authorization: Bearer {token}\r\n"
        self.io.write((headers + "\r\n").encode())
        response = self.io.readline()
        if f" {expected} ".encode() not in response:
            self.close()
            raise AssertionError(response)
        while self.io.readline().strip():
            pass

    def send(self, data):
        frame(self.io, 1, json.dumps(data).encode(), True)

    def speaking(self, peer, transcript):
        peer.utterances.append(transcript)
        self.send({"type": "begin"})
        for _ in range(6):
            frame(self.io, 2, PCM, True)

    def microphone(self, peer, transcript):
        self.speaking(peer, transcript)
        self.send({"type": "commit"})

    def until(self, kind):
        for _ in range(80):
            event = receive_json(self.io)
            if event["type"] == kind:
                return event
            if event["type"] == "unavailable":
                raise AssertionError(event)
        raise AssertionError(f"Missing {kind}")

    def listen(self, confirm):
        begin = self.until("speech_start")
        assert begin["needsConfirmation"] == confirm, begin
        audio = []
        while True:
            event = receive_json(self.io)
            if event["type"] == "audio":
                assert event["turn"] == begin["turn"]
                audio.append(base64.b64decode(event["pcm"], validate=True))
            elif event["type"] == "speech_end":
                assert event["turn"] == begin["turn"] and ("receipt" in event) == confirm
                if confirm:
                    assert isinstance(event["receipt"], str) and len(event["receipt"]) == 36
                    begin["receipt"] = event["receipt"]
                break
            else:
                raise AssertionError(event)
        assert b"".join(audio) == PCM * 3
        return begin

    def played(self, speech, turn=None, receipt=None):
        self.send({"type": "played", "turn": speech["turn"] if turn is None else turn,
                   "receipt": speech["receipt"] if receipt is None else receipt})

    def close(self):
        self.io.close()
        self.raw.close()

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()


def answer(speech):
    result = re.search(r"deste código: ([a-zçê ]+)\.", speech["text"])
    assert result, speech
    return "confirmar " + "".join(str(DIGITS.index(word)) for word in result.group(1).split())


def exercise(host, directory):
    path = ROOT + "/" + host.start_after_drain("virtual", "alpha", allowActions=True, sky=True)["id"]
    endpoint = path + "/sky/voice"
    _, audit, cursor = host.desktop
    peer = host.peer
    start = {"type": "start", "provider": "local", "model": "fixture", "shareAudioWithProvider": True}
    with Client(endpoint, None, 401):
        pass
    with Client(endpoint, host.secret) as refused:
        refused.send(dict(start, shareAudioWithProvider=False))
        try:
            receive_json(refused.io)
        except EOFError:
            pass
        else:
            raise AssertionError("No-consent connection remained open")
    assert not peer.audios
    with Client(endpoint, host.secret) as client:
        client.send(start)
        ready = client.until("ready")
        assert ready["sampleRate"] == 24000
        with Client(endpoint, host.secret, 409):
            pass

        client.microphone(peer, "clica em Save draft")
        prompt = client.listen(True)
        assert not audit.exists() and not cursor.exists()
        client.microphone(peer, answer(prompt))
        refused = client.listen(False)
        assert "Não confirmei" in refused["text"] and not audit.exists()

        client.microphone(peer, SEQ)
        first = client.listen(True)
        client.played(first)
        client.microphone(peer, answer(first))
        assert client.until("delivered")["count"] == 1
        second = client.listen(True)
        assert "Check status" in second["text"]
        assert audit.read_text().splitlines() == ["saved synthetic draft"]
        assert len(peer.plans) == 2 and peer.plans[0] == [] and peer.plans[1][0]["Name"] == "Save draft"
        client.played(second)
        client.microphone(peer, answer(second))
        assert client.until("delivered")["count"] == 2
        assert "Enviei" in client.listen(False)["text"]
        assert audit.read_text().splitlines() == ["saved synthetic draft", "checked synthetic status"]
        client.microphone(peer, answer(second))
        assert "Não confirmei" in client.listen(False)["text"]
        assert len(audit.read_text().splitlines()) == 2

        client.microphone(peer, "Block the fixture interpreter")
        assert peer.model_waiting.wait(3), "The blocking agent model was not called"
        start = monotonic()
        client.microphone(peer, "clica em Save draft")
        assert client.until("interrupt")["turn"] > 0 and monotonic() - start < 2
        redirected = client.listen(True)
        assert "Save draft" in redirected["text"] and len(audit.read_text().splitlines()) == 2
        peer.model_release.set()

        peer.block_speech = True
        client.microphone(peer, "clica em Save draft")
        blocked = client.until("speech_start")
        assert blocked["needsConfirmation"] and peer.speech_waiting.wait(3)
        assert client.until("audio")["turn"] == blocked["turn"]
        start = monotonic()
        client.microphone(peer, "para")
        assert client.until("interrupt")["turn"] == blocked["turn"]
        assert monotonic() - start < 2
        limit = monotonic() + 3
        while monotonic() < limit and host.call("GET", path)["phase"] != "Stopped":
            sleep(.02)
        assert host.call("GET", path)["phase"] == "Stopped"
        peer.speech_release.set()
        limit = monotonic() + 3
        while monotonic() < limit and "end" not in cursor.read_text().splitlines():
            sleep(.02)
        assert audit.read_text().splitlines() == ["saved synthetic draft", "checked synthetic status"]
        assert cursor.read_text().splitlines() == ["start", "profile-sky", "click", "click", "end"]
    assert len(peer.audios) == 10


def prepared_voice(host, directory):
    path = ROOT + "/" + host.start_after_drain("virtual", "alpha", allowActions=True, sky=True)["id"]
    _, audit, cursor = host.desktop
    peer = host.peer
    start = {"type": "start", "provider": "local", "model": "fixture", "shareAudioWithProvider": True}
    peer.block_speech = False
    initial = (audit.read_text(), cursor.read_text(), len(peer.decision_calls), len(peer.model_calls), len(peer.readbacks))
    with Client(path + "/sky/voice", host.secret) as client:
        client.send(start)
        client.until("ready")
        for transcript, reused, changed in [
            ("clica em Save draft", True, False),
            ("clica em Check status", False, False),
            ("clica em Save draft", False, True),
        ]:
            client.speaking(peer, ("normal", transcript, "clica em Save draft"))
            client.until("preparation_ready")
            assert len(peer.decision_calls) == initial[2] and len(peer.model_calls) == initial[3]
            assert audit.read_text() == initial[0] and cursor.read_text() == initial[1]
            if changed:
                (directory / "desktop-sequence").unlink()
            client.send({"type": "commit"})
            result = client.listen(True)
            assert result["preparedIntent"] is reused and transcript[9:] in result["text"], result
            assert audit.read_text() == initial[0]

        (directory / "desktop-sequence").touch()
        client.speaking(peer, ("delay-final", "clica em Check status", "clica em Check status"))
        abandoned = client.until("preparation_ready")["turn"]
        client.send({"type": "commit"})
        assert peer.final_waiting.wait(3)
        client.speaking(peer, ("normal", "clica em Save draft", "clica em Save draft"))
        assert client.until("interrupt")["turn"] == abandoned
        current = client.until("preparation_ready")["turn"]
        peer.final_release.set()
        client.send({"type": "commit"})
        result = client.listen(True)
        assert current != abandoned and result["turn"] == current and "Save draft" in result["text"] and result["preparedIntent"], result

        client.speaking(peer, ("normal", "clica em Save draft", "clica em Save draft"))
        client.until("preparation_ready")
        client.send({"type": "stop"})
        try:
            while True:
                event = receive_json(client.io)
                assert event["type"] in ("interrupt", "transcript_delta"), event
        except EOFError:
            pass
        assert host.call("GET", path)["phase"] == "Stopped"
    assert audit.read_text() == initial[0] and cursor.read_text() == initial[1]
    assert (len(peer.decision_calls), len(peer.model_calls), len(peer.readbacks)) == (initial[2], initial[3], initial[4] + 4)
    print("PASS live voice draft: matching reuse, wording/view invalidation, barge-in with late ASR final, no pre-final provider/effect, Stop while listening")


def main():
    if len(sys.argv) != 3 or os.name == "nt":
        raise SystemExit("usage on Unix: python3 Checks/sky_voice_host.py /path/to/dotnet /path/to/Host.dll")
    dotnet, assembly = (str(Path(arg).resolve(strict=True)) for arg in sys.argv[1:])
    with tempfile.TemporaryDirectory(prefix="kelpie-sky-audio-") as tmp, ThreadingHTTPServer(("127.0.0.1", 0), VoiceFixture) as fixture:
        directory = Path(tmp)
        fixture.peer = VoicePeer()
        worker = Thread(target=fixture.serve_forever, daemon=True)
        worker.start()
        try:
            host = HostSmoke(dotnet, assembly, directory, fixture)
            target_file = directory / "targets.json"
            targets = json.loads(target_file.read_text())
            next(target for target in targets if target["id"] == "virtual")["allowVoice"] = True
            target_file.write_text(json.dumps(targets))
            (directory / "desktop-sequence").touch()
            host.env["KELPIE_SKY_LOCAL_VOICE"] = f"http://127.0.0.1:{fixture.server_port}"
            with host.running():
                exercise(host, directory)
                prepared_voice(host, directory)
            print("PASS authenticated Sky PCM duplex, provider ASR/TTS wire contracts, spoken one-shot confirmations, two-step goal, barge-in and Sky cursor")
        finally:
            fixture.peer.speech_release.set()
            fixture.peer.final_release.set()
            fixture.shutdown()
            worker.join(timeout=2)


if __name__ == "__main__":
    main()
