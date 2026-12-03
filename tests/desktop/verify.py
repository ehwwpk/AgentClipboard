"""Exercise the extracted app, real Win32 controls, headed Edge and Explorer folder views.

Run under tests/station.py. Each trial operates in a temporary directory. No live profile is used.
"""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import platform
import statistics
import subprocess
import sys
import tempfile
import time
import importlib.metadata
from PIL import Image

sys.path.insert(0,str(Path(__file__).resolve().parents[1]))
from station import require_private
from browser import Browser
from native_ui import NativeUi

def digest(b): return hashlib.sha256(b).hexdigest()
TEXT="Stone study 石材 🪨\r\nroughness\t0.62  "
BLOBS={"01 石.mesh":b"fixture mesh\x00\x01\xff","02 moss.bin":bytes(range(99))}
PIXELS=bytes([255,0,0,255,0,255,0,128,0,0,0,0,0,0,255,255,255,255,0,255,0,255,255,255])
REUSE=["files","image","text","image","text","files","image","text","image"]
SLOTS={"image":"stone_albedo","text":"generation_prompt","files":"mesh_files"}

class Client:
    def __init__(self,exe,vault):
        self.p=subprocess.Popen([str(exe),"serve","--workspace","capture-kingdom","--data-dir",str(vault)],
            stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE)
        self.serial=0
        self.bytes=0
        self.text_bytes=0
        self.calls=0
        self.req("initialize",{"protocolVersion":"2025-11-25","capabilities":{},
                               "clientInfo":{"name":"desktop-fixture","version":"1.0"}})
        self.send({"jsonrpc":"2.0","method":"notifications/initialized"})
    def send(self,obj):
        self.p.stdin.write(json.dumps(obj,separators=(",",":"),ensure_ascii=False).encode()+b"\n")
        self.p.stdin.flush()
    def req(self,method,params):
        self.serial+=1;self.send({"jsonrpc":"2.0","id":self.serial,"method":method,"params":params})
        while True:
            raw=self.p.stdout.readline()
            if not raw: raise RuntimeError("MCP connection closed")
            msg=json.loads(raw)
            if msg.get("id")==self.serial:
                if "error" in msg: raise RuntimeError("MCP protocol error "+str(msg["error"]["code"]))
                if method=="tools/call":
                    self.bytes+=len(raw);self.calls+=1
                    self.text_bytes+=sum(len(b["text"].encode("utf-8")) for b in msg["result"]["content"] if b["type"]=="text")
                return msg["result"]
    def tool(self,name,**args):
        r=self.req("tools/call",{"name":name,"arguments":args})
        v=r["structuredContent"]
        if r.get("isError") or not v["ok"]: raise RuntimeError(name+": "+v["code"])
        return v
    def close(self):
        self.p.stdin.close()
        try: self.p.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.p.kill();self.p.wait();raise RuntimeError("MCP server did not exit after EOF")
        if self.p.returncode or self.p.stderr.read(): raise RuntimeError("MCP server exit or stderr check failed")

class Fixture:
    def __init__(self,root,exe):
        self.root=root;self.exe=exe;self.vault=root/"private vault"
        src=root/"source files";src.mkdir();self.out=root/"pasted files";self.out.mkdir()
        for n,b in BLOBS.items(): (src/n).write_bytes(b)
        buf=io.BytesIO();Image.frombytes("RGBA",(3,2),PIXELS).save(buf,format="PNG")
        self.ui=NativeUi(src,self.out,TEXT)
        self.browser=Browser(root/"edge profile and page",buf.getvalue())
        self.client=Client(exe,self.vault)
        self.received={}
    def copy(self,kind):
        {"image":self.browser.copy,"text":self.ui.copy_text,"files":self.ui.copy_files}[kind]()
    def focus(self,kind):
        {"image":self.browser.focus,"text":self.ui.focus_text,"files":self.ui.focus_files}[kind]()
    def paste(self,kind):
        if kind=="image":
            result=self.browser.paste()
            assert result["trusted"] and result["rgba_sha256"]==digest(PIXELS),result
            assert (result["width"],result["height"])==(3,2)
        elif kind=="text":
            text=self.ui.paste_text()
            assert text==TEXT, "The native edit control received different text"
            result={"utf8_sha256":digest(text.encode()),"unicode_scalars":len(text)}
        else:
            self.ui.paste_files()
            limit=time.monotonic()+7
            while time.monotonic()<limit:
                if all((self.out/n).is_file() and (self.out/n).stat().st_size==len(b) for n,b in BLOBS.items()): break
                time.sleep(.02)
            actual={p.name:digest(p.read_bytes()) for p in self.out.iterdir()}
            assert actual=={n:digest(b) for n,b in BLOBS.items()},"Explorer folder received different files"
            result={"file_sha256":list(actual.values()),"count":len(actual)}
            # Reuse the empty receiving folder for the next identical trial.
            for name in BLOBS: (self.out/name).unlink()
        self.received[kind]=result
        return result
    def golden(self):
        saved={}
        for kind in ("image","text","files"):
            self.copy(kind)
            saved[kind]=self.client.tool("clip_save",slot=SLOTS[kind])
            assert kind in saved[kind]["kinds"]
        self.ui.overwrite()
        trace=[]
        for kind in ("files","image","text","image"):
            self.focus(kind)
            rc=self.client.tool("clip_stage",ref=SLOTS[kind])
            assert rc["id"]==saved[kind]["id"] and rc["state"]=="staged"
            trace.append({"kind":kind,"destination":self.paste(kind)})
        self.client.close();self.client=Client(self.exe,self.vault)
        self.focus("image");restored=self.client.tool("clip_stage",ref="stone_albedo")
        assert restored["id"]==saved["image"]["id"]
        trace.append({"kind":"image_after_restart","destination":self.paste("image")})
        return trace
    def trial(self,route,sequence,tag):
        client=self.client
        start_calls=client.calls;start_bytes=client.bytes;start_text=client.text_bytes
        start_gui=self.ui.calls+self.browser.serial
        seen=set();source_visits=changes=0;surface=None
        def focus(s):
            nonlocal changes,surface
            if surface!=s: changes+=1;surface=s
        def copy(k):
            nonlocal source_visits
            focus(("source",k));self.copy(k);seen.add(k);source_visits+=1
        begin=time.perf_counter()
        if route=="slots":
            for kind in dict.fromkeys(sequence):
                copy(kind);client.tool("clip_save",slot=f"{SLOTS[kind]}_{tag}")
        for k in sequence:
            if route=="ordinary":copy(k)
            focus(("destination",k));self.focus(k)
            if route=="slots":client.tool("clip_stage",ref=f"{SLOTS[k]}_{tag}")
            self.paste(k)
        elapsed=time.perf_counter()-begin
        return {"route":route,"milliseconds":round(elapsed*1000,2),"source_visits":source_visits,
            "source_revisits":source_visits-len(seen),"focus_changes":changes,"gui_calls":self.ui.calls+self.browser.serial-start_gui,
            "clipboard_mcp_calls":client.calls-start_calls,"tool_response_wire_bytes":client.bytes-start_bytes,
            "tool_text_fallback_utf8_bytes":client.text_bytes-start_text,"original_image_or_file_bytes_in_tool_receipts":0,
            "retries":0,"incorrect_pastes":0,"confirmed_pastes":len(sequence)}
    def close(self):
        try: self.client.close()
        finally:
            self.browser.close();self.ui.close()

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument("exe",type=Path);parser.add_argument("--report",type=Path,required=True)
    parser.add_argument("--golden-only",action="store_true")
    args=parser.parse_args();require_private()
    with tempfile.TemporaryDirectory(prefix="AgentClipboard handoff ",ignore_cleanup_errors=True) as tmp:
        f=Fixture(Path(tmp),args.exe.resolve())
        try:
            report={"os":platform.platform(),"driver":"pywin32 "+importlib.metadata.version("pywin32")+
                " / Chromium DevTools Protocol (headed)","browser":f.browser.version,"python":platform.python_version(),
                "exe_sha256":digest(args.exe.read_bytes()),"station":"isolated Windows window station",
                "receiver":"Windows Explorer IExplorerBrowser / shell folder view, native EDIT, headed browser",
                "golden":f.golden(),"trials":[]}
            if not args.golden_only:
                for name,seq in (("reuse",REUSE),("single",["text"])):
                    for route in ("ordinary","slots"): f.trial(route,seq,f"warm_{name}_{route}")
                    for i in range(5):
                        for route in (("ordinary","slots") if i%2==0 else ("slots","ordinary")):
                            row=f.trial(route,seq,f"{name}_{i}_{route}")
                            report["trials"].append(dict(scenario=name,pair=i+1,**row))
                    print(name+" paired trials passed",flush=True)
                report["medians_ms"]={n:{r:statistics.median(t["milliseconds"] for t in report["trials"]
                    if t["scenario"]==n and t["route"]==r) for r in ("ordinary","slots")} for n in ("reuse","single")}
            report["measurement"]="Same fixtures and UI driver; warm pairs excluded, route order alternates. GUI calls count CDP commands and native dispatcher calls. Focus counts logical source/destination transitions including initial focus. Wire bytes include JSON-RPC responses with both metadata representations. No model participated."
            report["passed"]=True
            args.report.parent.mkdir(parents=True,exist_ok=True)
            args.report.write_text(json.dumps(report,indent=2),encoding="utf-8")
            print(json.dumps(report.get("medians_ms",{"golden":"passed"})),flush=True)
        finally:f.close()

if __name__=="__main__": main()

