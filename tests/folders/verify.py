"""Exercise folder grants on a separate, never-displayed Windows desktop. No clipboard mutations."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time

import win32api
import win32gui
import win32process

TESTS = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(TESTS), str(TESTS / "contract")]
from station import api, launch, object_name, W
from wire import Pipe


def check(condition, message):
    if not condition:
        raise AssertionError(message)
    print("PASS", message, flush=True)


def decide(pid, allow):
    desktop = api("GetThreadDesktop", W.HANDLE, W.DWORD)(win32api.GetCurrentThreadId())
    name = object_name(desktop)
    if not name.startswith("AgentClipTest_") or not os.environ["AGENTCLIP_TEST_DESKTOP"].endswith("\\" + name):
        raise RuntimeError("A folder decision may only be tested on the fixture's own hidden desktop")
    end = time.monotonic() + 9
    while time.monotonic() < end:
        windows = []
        def inspect(hwnd, _):
            if win32process.GetWindowThreadProcessId(hwnd)[1] == pid and win32gui.GetWindowText(hwnd) == "AgentClipboard folder approval":
                windows.append(hwnd)
        win32gui.EnumWindows(inspect, None)
        if windows:
            win32gui.PostMessage(windows[0], 0x400 + 102, 6 if allow else 7, 0)
            return True
        time.sleep(.04)
    return False


def run(exe):
    installed = subprocess.check_output([exe,"--version"],text=True).strip()
    def versions(*args):
        return json.loads(subprocess.check_output([exe,"version-check",*args]))
    check(versions(installed,installed)["connection_state"]=="current" and
          versions(installed,"1.0.0")["connection_state"]=="reconnect_required","release and live process versions are compared separately")
    check(versions("9.0.0")["install_state"]=="update_available" and versions(installed)["live_version"] is None
          and versions("1.0.0")["install_state"]=="ahead_of_release","missing observations and newer installations retain distinct states")
    with tempfile.TemporaryDirectory(prefix="AgentClipboard folder checks ", dir=Path.home()) as folder:
        root = Path(folder)
        vault, source, output = (root / x for x in ("vault", "source", "delivery"))
        source.mkdir()
        output.mkdir()
        item = source / "object.obj"
        item.write_bytes(b"synthetic geometry")
        flags = ["--workspace", "qa", "--data-dir", str(vault)]
        def cli(*args, workspace="qa"):
            proc = subprocess.run([exe,*args,"--workspace",workspace,"--data-dir",vault],capture_output=True,timeout=12)
            return json.loads(proc.stdout)
        def invoke(server, tool, args, decision=None):
            seq = server.request("tools/call", {"name":tool,"arguments":args})
            if decision is not None:
                observed = decide(server.proc.pid, decision)
            response = server.receive(seq, 12)["result"]["structuredContent"]
            if decision is not None and not observed and response.get("code") != "approval_unavailable":
                raise AssertionError(("Expected native confirmation",response))
            return response
        def start():
            server = Pipe([exe,"serve",*flags])
            server.ask("initialize",{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"folder-fixture","version":"1"}})
            server.notify("notifications/initialized",{})
            return server
        first, second = start(), start()
        try:
            save = {"slot":"asset","files":[str(item)],"file_mode":"snapshot","approve_as":"sources"}
            check(invoke(first,"clip_save",dict(save, approve_as=None))["code"]=="import_root_required", "ordinary requests cannot grant a folder")
            accepted = invoke(first,"clip_save",save,True)
            if accepted.get("code")=="approval_unavailable":
                check(cli("roots","list")["folders"]==[], "headless Windows session refuses a grant")
                return
            check(accepted["ok"], "Windows approval continues the original file save")
            req = {"ref":"asset","folder":str(output),"approve_as":"art"}
            denied = invoke(second,"clip_deliver",req,False)
            check(denied["code"]=="path_denied" and not any(output.iterdir()), "declined delivery creates nothing")
            check(invoke(second,"clip_deliver",req)["code"]=="path_denied","declined folder does not prompt again in the same session")
            check(invoke(first,"clip_deliver",req,True)["ok"],"Windows approval resumes delivery")
            report = invoke(second,"clip_status",{})
            check(report["folders"]==[{"name":"art","access":"deliver"},{"name":"sources","access":"import"}]
                  and root.name not in json.dumps(report), "two live processes see scoped names without paths")
            check(cli("roots","list",workspace="other")["folders"]==[], "another workspace cannot discover the grant")
            check(invoke(second,"clip_save",{"slot":"reference","files":["@sources/object.obj"]})["ok"],"named import retains a reference")
            check(invoke(second,"clip_save",{"files":["@art/object.obj"]})["code"]=="folder_not_approved","delivery permission cannot import")
            check(invoke(second,"clip_deliver",{"ref":"asset","folder":"@art/deeper","create_folders":True})["ok"]
                  and (output/"deeper"/item.name).read_bytes()==item.read_bytes(), "named subfolder receives identical bytes")
            check(invoke(second,"clip_read",{"ref":"reference","view":"files","full_paths":True})["files"]==[str(item)],
                  "an explicit full-path reference view resolves the valid grant")
            delivery = {"ref":"reference","folder":"@art/reference-copy","create_folders":True}
            check(invoke(second,"clip_deliver",delivery)["ok"] and (output/"reference-copy"/item.name).read_bytes()==item.read_bytes(),
                  "a named file reference delivers its original bytes")
            check(invoke(second,"clip_deliver",{"ref":"asset","folder":"@art/../escape","create_folders":True})["code"]=="path_denied",
                  "alias subpaths enforce the component guard")
            check(cli("roots","allow","deliver","blocked",str(vault))["code"]=="path_denied" and
                  cli("roots","allow","deliver","blocked",str(root))["code"]=="path_denied" and
                  cli("roots","allow","deliver","blocked",str(Path.home()))["code"]=="path_denied","vault, ancestor and profile root refused before prompting")
            check(cli("roots","allow","deliver","art",str(source))["code"]=="folder_name_conflict", "an alias cannot silently change directories")
            moved = root/"prior output"
            output.rename(moved)
            output.mkdir()
            check(invoke(second,"clip_deliver",{"ref":"asset","folder":"@art"})["code"]=="folder_changed" and not any(output.iterdir()),
                  "directory replacement requires fresh consent")
            check(cli("roots","remove","import","sources")["removed"],"user can revoke a grant")
            check(invoke(second,"clip_read",{"ref":"reference","view":"files","full_paths":True})["code"]=="folder_not_approved",
                  "a previously connected client observes revocation")
            check(invoke(second,"clip_deliver",delivery)["code"]=="folder_not_approved",
                  "a revoked reference cannot deliver file bytes")
            check(invoke(first,"clip_save",dict(save,slot="repeat"),True)["ok"],"a later grant can reuse the same name")
            check(invoke(second,"clip_read",{"ref":"reference","view":"files","full_paths":True})["code"]=="folder_not_approved",
                  "regranting a name cannot revive an old file reference")
        finally:
            first.shutdown()
            second.shutdown()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe",type=Path)
    parser.add_argument("--child",action="store_true")
    args = parser.parse_args()
    app = args.exe.resolve(strict=True)
    if not args.child:
        sys.exit(launch([sys.executable,"-B",str(Path(__file__).resolve()),str(app),"--child"],private_station=False))
    run(app)
