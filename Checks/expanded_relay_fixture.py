import argparse
import base64
import concurrent.futures
import json
import os
import re
import subprocess
import threading
import time
from pathlib import Path

def encode(x):
    return json.dumps(x, separators=(",", ":"), ensure_ascii=False).encode()

def judge(data, cases):
    state = json.loads(data)
    target = cases[state["query"]]
    matches = {d["key"]: d["text"].split("\n", 1)[0] in target for d in state["candidates"]}
    return {"exists": any(matches.values()), **matches}

def fixture(packet, body, cases, faults):
    path = packet["path"]
    if faults:
        return faults, "application/json", b'{"error":{"type":"assay_stop"}}'
    if path == "/v1/systemone":
        assert body["model"] == "subq-snap-1.3"
        truth = judge(body["state"], cases)
        answers = {}
        for name, question in body["questions"].items():
            m = re.search(r"candidate-\d+", question["instructions"])
            answers[name] = {"noul": .99 if truth[m.group(0) if m else "exists"] else .01}
        return 200, "application/json", encode({"answers": answers, "usage": {"input_tokens": 120, "output_tokens": 14}})
    assert path == "/v1/chat/completions" and body["model"] == "subq-savant-1.5"
    messages = body["messages"]
    last = messages[-1]
    if "tools" not in body:
        request = json.loads(last["content"])
        truth = judge(request["state"], cases)
        answer = [{"id": q["id"], "index": int(truth[q["id"]]), "confidence": .99} for q in request["questions"]]
        delta = {"content": encode(answer).decode()}
    elif packet["child"] is None:
        if last["role"] == "user":
            assignments = re.findall(r"\d+\. Profile (\w+)\. (Use read on [^\n]+)", last["content"])
            assert assignments
            delta = {"tool_calls": [{"index": i, "id": "work"+str(i), "type": "function",
                "function": {"name": "subagent", "arguments": encode({"profile": profile, "task": task}).decode()}}
                for i,(profile,task) in enumerate(assignments)]}
        else:
            reports = [json.loads(json.loads(row["content"])["Text"])["report"] for row in messages if row["role"] == "tool"]
            delta = {"content": " ".join(reports)}
    elif last["role"] == "user":
        key = re.search(r"record_[0-9_]+", last["content"])[0]
        delta = {"tool_calls": [{"index": 0, "id": "read1", "type": "function",
            "function": {"name": "read", "arguments": encode({"resource": key}).decode()}}]}
    else:
        result = json.loads(last["content"])
        if not result["Success"]:
            value = "UNAVAILABLE"
        elif not result["Text"].startswith("{"):
            value = result["Text"]
        else:
            record = json.loads(result["Text"])
            if "current" in record:value = record["current"]
            elif "level" in record:value = record["overflowRoute" if record["level"]>=record["threshold"] else "routineRoute"]
            elif "tickets" in record:value = min((t for t in record["tickets"] if t["approved"]),key=lambda t:t["priority"])["id"]
            else:value = f'{record["bin"]}:{record["onHand"]-record["held"]}'
        delta = {"content": value}
    chunks = [{"model":body["model"],"choices":[{"index":0,"delta":delta,"finish_reason":"tool_calls" if "tool_calls" in delta else "stop"}]},
              {"model":body["model"],"choices":[],"usage":{"prompt_tokens":120,"completion_tokens":14,"total_tokens":134}}]
    return 200, "text/event-stream", b"".join(b"data: "+encode(chunk)+b"\n\n" for chunk in chunks)+b"data: [DONE]\n\n"

def run(dotnet, dll, cases, args, fault=0):
    in_r,in_w=os.pipe()
    out_r,out_w=os.pipe()
    env = {"PATH":os.environ.get("PATH","/usr/bin:/bin"), "HOME":"/tmp", "DOTNET_CLI_TELEMETRY_OPTOUT":"1",
           "ASSAY_SLOT":"fixture-slot", "ASSAY_REQUEST_FD":str(in_w), "ASSAY_RESPONSE_FD":str(out_r)}
    child = subprocess.Popen([dotnet,dll,*args],stdin=subprocess.DEVNULL,stdout=subprocess.PIPE,stderr=subprocess.PIPE,
                             env=env,pass_fds=(in_w,out_r),text=True)
    os.close(in_w);os.close(out_r)
    calls=[];errors=[];out_lock=threading.Lock();group_states={};peak=0
    def answer(line,w):
        nonlocal peak
        try:
            envelope=json.loads(line);raw=base64.b64decode(envelope["body"],validate=True);body=json.loads(raw)
            assert set(envelope)=={"id","slot","parent","child","path","body"} and envelope["slot"]=="fixture-slot" and len(raw)<=65536
            assert envelope["child"] is None or re.fullmatch("[0-9a-f]{32}",envelope["child"])
            ident=(envelope["parent"],envelope["child"])
            with out_lock:
                calls.append((ident,envelope["path"]));group_states[ident]=group_states.get(ident,0)+1
                peak=max(peak,sum(1 for (_,owner),n in group_states.items() if owner and n))
            time.sleep(.012)
            status,kind,data=fixture(envelope,body,cases,fault)
            with out_lock:
                group_states[ident]-=1
                w.write(encode(dict(id=envelope["id"],status=status,kind=kind,body=base64.b64encode(data).decode()))+b"\n");w.flush()
        except BaseException as e:
            with out_lock: errors.append(type(e).__name__)
            child.kill()
    with os.fdopen(in_r,"rb") as r,os.fdopen(out_w,"wb") as w,concurrent.futures.ThreadPoolExecutor(max_workers=12) as pool:
        futures=[pool.submit(answer,line,w) for line in r]
        for task in futures:task.result()
    output,err=child.communicate(timeout=15)
    rows=[json.loads(x) for x in output.splitlines()]
    assert not errors and not err and child.returncode==(1 if fault else 0), (args,errors,err,rows)
    if fault:assert len(calls)==1 and not rows[0]["correct"]
    elif args[0]=="--expanded-semantic":assert rows[0]["correct"] and rows[0]["bounds"]
    else:assert all(row["strict"] and row["functional"] and row["receiptReconciled"] for row in rows) and peak>1
    print(json.dumps(dict(args=args,fault=fault,requests=len(calls),children=len({i for i,p in calls if i[1]}),
        decision=sum(1 for _,p in calls if p.endswith("systemone")),peakParallelChildFixture=peak,passed=True)))

def main():
    p=argparse.ArgumentParser();p.add_argument("dotnet");p.add_argument("dll");a=p.parse_args()
    dotnet=str(Path(a.dotnet).resolve());dll=str(Path(a.dll).resolve())
    manifest=subprocess.run([dotnet,dll,"--expanded-semantic-manifest"],capture_output=True,text=True,check=True)
    rows=[json.loads(x) for x in manifest.stdout.splitlines()];cases={x["query"]:set(x["expectedGlobal"]) for x in rows}
    assert len(cases)==128
    for i,route in ((0,"session"),(3,"decision"),(4,"session"),(7,"decision"),(126,"session"),(127,"decision")):
        run(dotnet,dll,cases,["--expanded-semantic",str(i),route,"relay"])
    for group in (0,2,7):run(dotnet,dll,cases,["--expanded-delegates",str(group),"relay"])
    for code in (429,502,503,504):run(dotnet,dll,cases,["--expanded-semantic","0","session","relay"],code)

if __name__=="__main__":main()
