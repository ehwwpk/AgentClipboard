"""Compare a named slot and an exported PNG across two independent Codex sessions."""
import argparse
import base64
import hashlib
import io
import json
from pathlib import Path
import random
import re
import shutil
import statistics
import subprocess
import sys
import tempfile
import time

from PIL import Image
from browser import Browser
from model_benchmark import SCRIPT as SHARED, codex_command, add_test_server
from station import require_private

SCRIPT = Path(__file__).resolve()
sys.path.insert(0,str(SCRIPT.parents[1] / "native"))
from witness import Witness


def png(pixels, size):
    buf = io.BytesIO()
    Image.frombytes("RGB",size,pixels).save(buf,format="PNG")
    return buf.getvalue()


def call_receipt(call):
    entry = {"tool":call.get("tool"), "status":call.get("status")}
    # Keep only bounded argument labels and error codes from the synthetic MCP. Never include payloads.
    if entry["tool"] in ("clip_save", "clip_stage"):
        args = call.get("arguments") or {}
        if isinstance(args, dict):
            for field in ("slot", "ref", "as", "expect_kind"):
                val = args.get(field)
                if isinstance(val, str) and re.fullmatch(r"[A-Za-z0-9_.:@-]{1,64}", val):
                    entry[field] = val
        result = call.get("result") or {}
        receipt = result.get("structuredContent") or result.get("structured_content") or {}
        if not receipt:
            for block in result.get("content", []):
                if block.get("type") == "text":
                    try: receipt = json.loads(block["text"])
                    except (ValueError, KeyError): continue
                    break
        if isinstance(receipt, dict):
            for field in ("code", "field"):
                val = receipt.get(field)
                if isinstance(val, str) and re.fullmatch(r"[a-z_$]{1,64}", val):
                    entry[field] = val
    return entry


def driver(root, role, route):
    from mcp.server.fastmcp import FastMCP
    require_private()
    server = FastMCP("Handoff desktop fixture")
    original, exported = root/"source.png", root/"handoff.png"
    browser = Browser(root/role, original.read_bytes() if role=="sender" else png(b"\0\0\0",(1,1)))
    saved = None
    def record(event):
        with (root/"observations.jsonl").open("a",encoding="utf-8") as f:
            f.write(json.dumps(event)+"\n")
    if role=="sender":
        if route=="slots":
            @server.tool()
            def copy_texture() -> str:
                """Copy the displayed texture from its source application."""
                browser.copy()
                return "Copied."
        else:
            @server.tool()
            def export_texture() -> str:
                """Export the displayed texture as the shared handoff PNG."""
                data = browser.js("document.querySelector('#source').src")
                exported.write_bytes(base64.b64decode(data.split(",",1)[1],validate=True))
                return "Saved the handoff PNG."
        @server.tool()
        def close_source() -> str:
            """Close the source application after preserving its texture."""
            nonlocal browser
            if browser:
                browser.close()
                browser = None
            original.unlink(missing_ok=True)
            record({"source_closed":True})
            return "Source closed."
    else:
        if route=="file":
            @server.tool()
            def copy_saved_png() -> str:
                """Open the previously exported handoff PNG and copy its pixels."""
                nonlocal saved
                if saved is None:
                    saved = Browser(root/"reopened",exported.read_bytes())
                saved.send("Page.bringToFront")
                saved.copy()
                return "Copied the exported PNG."
        @server.tool()
        def paste_texture() -> str:
            """Paste into the destination browser and verify the received pixels."""
            browser.send("Page.bringToFront")
            browser.focus()
            receipt = browser.paste()
            matched = receipt["trusted"] and receipt["rgba_sha256"]==(root/"expected.txt").read_text()
            record({"verified":matched,"received_sha256":receipt["rgba_sha256"]})
            return "Verified exact destination pixels." if matched else "Incorrect pixels."
    try: server.run(transport="stdio")
    finally:
        if saved: saved.close()
        if browser: browser.close()


def agent(codex, exe, root, role, route, model):
    args = codex_command(codex,root,model)
    if role=="sender":
        actions = ["close_source","copy_texture" if route=="slots" else "export_texture"]
        prompt = ("Preserve the displayed texture for a different agent. " +
                  ("Copy it and use clip_save to save it in slot handoff." if route=="slots" else
                   "Use export_texture to save the shared handoff PNG.") + " Then call close_source and finish.")
    else:
        actions = ["paste_texture"] if route=="slots" else ["copy_saved_png","paste_texture"]
        prompt = ("The original source app is closed and the clipboard was overwritten. " +
                  ("Stage the saved slot handoff." if route=="slots" else "Copy the saved handoff PNG.") +
                  " Paste it into the destination with paste_texture and confirm the exact pixels.")
    prompt += " Perform the operations in order, waiting for each result before continuing."
    add_test_server(args,"desktop",[SCRIPT,"driver",root,role,route],actions)
    if route=="slots":
        add_test_server(args,"agentclipboard",[SHARED,"private-server",exe,root/"vault"],
                        ["clip_save"] if role=="sender" else ["clip_stage"])
    start=time.monotonic()
    proc=subprocess.run([*args,prompt],cwd=root,capture_output=True,timeout=160)
    seconds=round(time.monotonic()-start,2)
    events=[json.loads(line) for line in proc.stdout.splitlines() if line.startswith(b"{")]
    usage=[e["usage"] for e in events if e.get("type")=="turn.completed"]
    calls=[e["item"] for e in events if e.get("type")=="item.completed" and e["item"].get("type")=="mcp_tool_call"]
    allowed = set(actions)
    if route == "slots":
        allowed.add("clip_save" if role == "sender" else "clip_stage")
    extra = {c.get("tool") for c in calls} - allowed
    if extra:
        raise RuntimeError(f"The model host exposed tools outside the fixture: {extra}")
    if proc.returncode or len(usage)!=1:
        errors=[str(e.get("message") or e.get("error",{}).get("message",""))[:180] for e in events if e.get("type") in ("error","turn.failed")]
        raise RuntimeError(f"Codex {role} did not finish with usage: {errors}")
    u=usage[0]
    return {"role":role,"seconds":seconds,"calls":len(calls),"tool_errors":sum(c.get("status")=="failed" for c in calls),
            "tools":[call_receipt(c) for c in calls],
            "input_tokens":u["input_tokens"],"cached_input_tokens":u["cached_input_tokens"],
            "uncached_input_tokens":u["input_tokens"]-u["cached_input_tokens"],"output_tokens":u["output_tokens"]}


def run(options):
    require_private()
    exe, codex = options.exe.resolve(strict=True), options.codex.resolve(strict=True)
    data={"model":options.model,"client":subprocess.check_output([codex,"--version"],text=True).strip(),
          "version":subprocess.check_output([exe,"--version"],text=True).strip(),
          "managed_sha256":hashlib.sha256(exe.with_suffix(".dll").read_bytes()).hexdigest(),
          "method":"Fresh Codex exec session per role, private Windows station, headed Edge source and recipient. One-call export of the displayed PNG and one-call reopen/copy form the file baseline. Between roles the source is closed and removed and the clipboard replaced. Times include model-client startup and GUI tools; harness time between agents is excluded.","trials":[]}
    options.report.parent.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="AgentClip handoff ",ignore_cleanup_errors=True) as tmp:
        for pair in range(options.pairs):
            size=(64,48)
            texture=png(random.Random(941+pair).randbytes(size[0]*size[1]*3),size)
            with Image.open(io.BytesIO(texture)) as im:
                expected=hashlib.sha256(im.convert("RGBA").tobytes()).hexdigest()
            for route in (("file","slots") if pair%2==0 else ("slots","file")):
                root=Path(tmp)/f"{pair}-{route}"
                root.mkdir()
                (root/"source.png").write_bytes(texture)
                (root/"expected.txt").write_text(expected)
                phases=[agent(codex,exe,root,"sender",route,options.model)]
                trace=root/"observations.jsonl"
                if not trace.exists() or not any(json.loads(l).get("source_closed") for l in trace.read_text().splitlines()) or (root/"source.png").exists():
                    raise RuntimeError("The sender did not close the source.")
                # Remove the closed browser's fixture and profile before the next agent starts.
                closed_profile = (root/"sender").resolve(strict=True)
                if closed_profile.parent != root.resolve() or closed_profile.name != "sender":
                    raise RuntimeError("Unexpected disposable source profile location")
                shutil.rmtree(closed_profile)
                witness=Witness()
                try: witness.publish([(13,"Unrelated clipboard entry\0".encode("utf-16-le"))])
                finally: witness.close()
                phases.append(agent(codex,exe,root,"receiver",route,options.model))
                deliveries=[json.loads(l) for l in trace.read_text().splitlines() if "verified" in l]
                result={"pair":pair+1,"route":route,"phases":phases,"correct":len(deliveries)==1 and deliveries[0]["verified"],
                        "expected_rgba_sha256":expected,"receipts":deliveries}
                for key in ("seconds","calls","tool_errors","uncached_input_tokens","output_tokens"):
                    result[key]=round(sum(p[key] for p in phases),2)
                data["trials"].append(result)
                options.report.write_text(json.dumps(data,indent=2)+"\n",encoding="utf-8")
                print(pair+1,route,result["correct"],result["seconds"],result["uncached_input_tokens"],flush=True)
    data["medians"]={}
    for route in ("file","slots"):
        rows=[r for r in data["trials"] if r["route"]==route]
        data["medians"][route]={k:statistics.median(r[k] for r in rows) for k in ("seconds","calls","uncached_input_tokens","output_tokens")}
        data["medians"][route]["correct"]=sum(r["correct"] for r in rows)
    options.report.write_text(json.dumps(data,indent=2)+"\n",encoding="utf-8")


if __name__=="__main__":
    if sys.argv[1:2]==["driver"]:
        driver(Path(sys.argv[2]),sys.argv[3],sys.argv[4])
    else:
        p=argparse.ArgumentParser(description=__doc__)
        p.add_argument("exe",type=Path)
        p.add_argument("--codex",type=Path,required=True)
        p.add_argument("--model",required=True)
        p.add_argument("--pairs",type=int,choices=range(1,21),default=3)
        p.add_argument("--report",type=Path,required=True)
        run(p.parse_args())
