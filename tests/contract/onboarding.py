"""Check the installed Codex registration and live tool catalog in an empty client profile."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time
import tomllib

from wire import Pipe


EXPECTED = {"clip_save","clip_stage","clip_deliver","clip_list","clip_read","clip_drop","clip_status"}


def run(exe, codex, base):
    home=base/"isolated Codex home"
    home.mkdir()
    # The app-server status call needs no model, credentials or external accounts.
    allowed={"SYSTEMROOT","WINDIR","COMSPEC","PATHEXT","PATH","PROGRAMFILES","PROGRAMFILES(X86)",
             "PROGRAMDATA","USERPROFILE","TEMP","TMP","LOCALAPPDATA","APPDATA","HOMEDRIVE","HOMEPATH",
             "PROCESSOR_ARCHITECTURE","NUMBER_OF_PROCESSORS"}
    env={k:v for k,v in os.environ.items() if k.upper() in allowed}
    env["CODEX_HOME"]=str(home)
    def cli(*args,json_output=False):
        result=subprocess.run([codex,*args],cwd=base,env=env,capture_output=True,timeout=25)
        if result.returncode:
            raise RuntimeError(f"Codex command failed with status {result.returncode}")
        return json.loads(result.stdout) if json_output else result.stdout.decode("utf-8").strip()
    passed=[]
    def check(name,condition):
        if not condition: raise AssertionError(name)
        passed.append(name)
        print("PASS",name,flush=True)
    version=cli("--version")
    check("isolated temporary Codex profile initially has no external MCP registrations",
          not any(r.get("name")=="agentclipboard" for r in cli("mcp","list","--json",json_output=True)))
    args=["serve","--data-dir",str(base/"private vault")]
    cli("mcp","add","agentclipboard","--",str(exe),*args)
    try:
        got=cli("mcp","get","agentclipboard","--json",json_output=True)
        listed=cli("mcp","list","--json",json_output=True)
        check("installed Codex CLI registers the portable stdio command",got["name"]=="agentclipboard" and got["enabled"]
              and Path(got["transport"]["command"])==exe and got["transport"]["args"]==args)
        check("Codex list returns the registered executable",any(v["name"]=="agentclipboard" and v["transport"]["type"]=="stdio" for v in listed))
        config=tomllib.loads((home/"config.toml").read_text(encoding="utf-8"))
        check("generated Windows-path TOML round-trips the exact command and arguments",
              Path(config["mcp_servers"]["agentclipboard"]["command"])==exe and config["mcp_servers"]["agentclipboard"]["args"]==args)
        # This local rpc performs real tools/list discovery, independently of the
        # static get/list commands. A thread and model request are unnecessary.
        app=Pipe([codex,"app-server","--listen","stdio://"],env=env,cwd=base,strict=False)
        try:
            boot=app.ask("initialize",{"clientInfo":{"name":"agentclip-acceptance","version":"1.0"},
                                       "capabilities":{"experimentalApi":True}},timeout=35)
            if "result" not in boot: raise RuntimeError("Codex app-server failed to initialize")
            app.notify("initialized",{})
            catalog={}
            for attempt in range(6):
                result=app.ask("mcpServerStatus/list",{"serverName":"agentclipboard","detail":"toolsAndAuthOnly","limit":10},timeout=40)
                if "error" in result: raise RuntimeError(f"Codex discovery RPC error {result['error'].get('code')}")
                matches=[v for v in result["result"]["data"] if v["name"]=="agentclipboard"]
                if matches:
                    catalog=matches[0]
                    if catalog.get("tools"): break
                time.sleep(.25*(attempt+1))
            tool_values=catalog.get("tools",{}).values()
            check("actual Codex app-server discovers exactly seven tools over stdio",
                  not catalog.get("toolsError") and {v["name"] for v in tool_values}==EXPECTED and len(catalog["tools"])==7)
            check("Codex preserves input schema type for every tool",
                  all(v["inputSchema"]["type"]=="object" for v in tool_values))
            discovery={"registered_name":got["name"],"tools":sorted(v["name"] for v in tool_values),
                       "registration_enabled":got["enabled"],"transport":got["transport"]["type"],
                       "returned_tool_keys":sorted(catalog["tools"])}
            if catalog.get("runtimeStatus"): discovery["runtime_state"]=catalog["runtimeStatus"]
        finally:
            app.shutdown(timeout=12)
    finally:
        cli("mcp","remove","agentclipboard")
    check("unregister removes only the isolated test registration",
          not any(v["name"]=="agentclipboard" for v in cli("mcp","list","--json",json_output=True)))
    return {"tier":"codex-onboarding","passed":len(passed),"failed":0,"checks":passed,"client":version,
            "registered_command":"codex mcp add agentclipboard -- <extracted-agentclip.exe> serve --data-dir <temporary-vault>",
            "discovery_method":"mcpServerStatus/list","model_requests":0,
            "disposable_client_profile":True,"observed":discovery,
            "executable_sha256":hashlib.sha256(exe.read_bytes()).hexdigest(),
            "managed_assembly_sha256":hashlib.sha256(exe.with_suffix(".dll").read_bytes()).hexdigest(),
            "executable_path_contains_spaces":" " in str(exe)}


def main():
    p=argparse.ArgumentParser()
    p.add_argument("exe",type=Path)
    p.add_argument("--report",type=Path)
    args=p.parse_args()
    codex=shutil.which("codex")
    if not codex: raise SystemExit("This check requires the installed Codex CLI on PATH.")
    with tempfile.TemporaryDirectory(prefix="AgentClip onboarding ") as root:
        report=run(args.exe.resolve(strict=True),codex,Path(root))
    if args.report: args.report.write_text(json.dumps(report,indent=2)+"\n",encoding="utf-8")
    print(f"{report['passed']} passed, 0 failed",flush=True)


if __name__=="__main__": main()
