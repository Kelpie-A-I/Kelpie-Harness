import json
import os
from pathlib import Path
import sys
import time


def agent(config):
    source = json.loads(Path(config).read_text())
    out = Path(source["events"])
    pid, window = source["pid"], source["window"]
    args = sys.argv[1:]
    scope = args[0].split("=", 1)[1]
    command = args[1]
    title = source.get("title", "Synthetic Workshop")
    if command == "list-windows":
        data = [{"id": window, "app_name": "Workshop", "pid": pid, "process_instance": "fixture", "title": title, "accessible": True}]
    elif command == "snapshot":
        sid = "s" + str(time.monotonic_ns())
        entry = {"pid": pid, "process_instance": "fixture", "source_app": "Workshop", "source_window_id": window,
                 "source_window_title": title, "source_surface": "window", "role": "button",
                 "native_id": {"kind": "fixture", "value": "test-button"}, "available_actions": ["Click"], "states": []}
        if "--include-bounds" in args:
            entry.update(bounds_space="window", bounds={"x": 20, "y": 25, "width": 20, "height": 10})
        path = Path(os.environ["AGENT_DESKTOP_HOME"], "sessions", scope, "snapshots", sid)
        path.mkdir(parents=True)
        (path / "refmap.json").write_text(json.dumps({"inner": {"@e1": entry}}))
        data = {"app": "Workshop", "snapshot_id": sid, "complete": True, "window": {"id": window, "title": title},
                "tree": {"role": "window", "children": [{"role": "button", "name": "Accept", "ref_id": "@" + sid + ":e1",
                                                         "available_actions": ["Click"], "states": []}]}}
    elif command == "click":
        with out.open("a") as sink:
            sink.write(json.dumps(["input"]) + "\n")
        data = {"action": "click", "disposition": {"delivery": "delivered_unverified", "retry": "unsafe"}}
    else:
        return 1
    print(json.dumps({"version": "2.7", "ok": True, "command": command, "data": data}))
    return 0
