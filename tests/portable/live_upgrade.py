"""Upgrade a disposable install with an MCP client still connected to the old executable."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "contract"))
from wire import Pipe


def verify(old_installer, old_archive, installer, archive):
    powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    with tempfile.TemporaryDirectory(prefix="AgentClipboard live upgrade ") as tmp:
        root = Path(tmp)
        install = root / "portable app"
        launcher = install / "bin/agentclip.exe"

        def activate(script, zip_path):
            subprocess.run([powershell, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                            "-Archive", zip_path, "-InstallRoot", install, "-NoRegister", "-NoPath"],
                           check=True, capture_output=True, timeout=90)
            return subprocess.check_output([launcher, "--version"], text=True).strip()

        def connect():
            server = Pipe([launcher, "serve", "--workspace", "handoff", "--data-dir", root / "vault"])
            server.ask("initialize", {"protocolVersion":"2025-11-25", "capabilities":{},
                                      "clientInfo":{"name":"live-upgrade-test", "version":"1"}})
            server.notify("notifications/initialized", {})
            return server

        def call(server, tool, args):
            value = server.ask("tools/call", {"name":tool, "arguments":args})["result"]["structuredContent"]
            assert value["ok"], value
            return value

        old = activate(old_installer, old_archive)
        first = connect()
        try:
            text = "A slot from before the upgrade"
            clip = call(first, "clip_save", {"slot":"proof", "text":text})["id"]
            current = activate(installer, archive)
            stale = call(first, "clip_status", {})["version"]
            assert stale == old and old != current
            comparison = json.loads(subprocess.check_output([launcher, "version-check", current, stale]))
            assert comparison["connection_state"] == "reconnect_required" and comparison["install_state"] == "current"
            fresh = connect()
            try:
                status = call(fresh, "clip_status", {})
                restored = call(fresh, "clip_read", {"ref":"proof", "view":"text"})
                assert status["version"] == current and status["workspace"] == "handoff"
                assert restored["id"] == clip and restored["text"] == text
                assert json.loads(subprocess.check_output([launcher,"version-check",current,status["version"]]))["connection_state"] == "current"
            finally:
                fresh.shutdown()
        finally:
            first.shutdown()
    return {"status":"passed", "old_connection":stale, "installed":current, "fresh_connection":status["version"],
            "stale_connection_detected":True, "slot_id_and_text_preserved":True}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("old_installer", "old_archive", "installer", "archive"):
        parser.add_argument(option, type=Path)
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    data = verify(args.old_installer.resolve(), args.old_archive.resolve(), args.installer.resolve(), args.archive.resolve())
    print(json.dumps(data))
    if args.report:
        args.report.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
