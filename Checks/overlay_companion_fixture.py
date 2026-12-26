import json
from pathlib import Path
import sys


def run(data):
    config = json.loads(Path(data).read_text())
    events = Path(config["events"])
    leases = {}
    next_lease = 0
    for line in sys.stdin:
        args = json.loads(line)
        op, *args = args
        log = None
        if op == "hello":
            answer = [1, "kelpie-overlay-v1"]
        elif op == "open":
            next_lease += 1
            lease = "lease" + str(next_lease)
            leases[lease] = (args[2], 0)
            log, answer = ["open", args[2]], [lease]
        elif op == "bind":
            answer = ["fixturepin" if args[1] == config["pid"] and args[2] in ("Synthetic Workshop", "Synthetic Workshop Other") else ""]
        elif op == "map":
            answer = [320, 200, -5, -4] if args[1:3] == ["fixturepin", config["pid"]] and args[3] in (config["window"], config["otherWindow"]) and not (events.parent / "no-map").exists() else []
        elif op == "update":
            lease, seq, state, pin, x, y = args
            role, previous = leases[lease]
            assert seq > previous
            leases[lease] = role, seq
            if pin:
                assert [pin, x, y] == ["fixturepin", 25, 26]
            answer = ["cursor" if pin else "indicator"]
            log = ["visual", role, state, answer[0]]
        elif op == "close":
            log, answer = ["close", leases.pop(args[0])[0]], []
        else:
            raise AssertionError()
        if log:
            with events.open("a") as sink:
                sink.write(json.dumps(log) + "\n")
        print(json.dumps(["ok", *answer]), flush=True)
    return 0
