"""Verify the consumer installer on stock Windows PowerShell and a clean desktop Codex profile."""
import argparse
import json
import os
from pathlib import Path
import sys
import tempfile
import time

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS / "interop"))
sys.path.insert(0, str(TESTS / "contract"))
from fixture import Clipboard, Process, digest, private_desktop, report
from wire import Pipe


def run(installer, archive, public_script):
    private_desktop()
    with tempfile.TemporaryDirectory(prefix="AgentClip installer ") as tmp:
        root = Path(tmp)
        profile = root / "codex"
        profile.mkdir()
        system = Path(os.environ["SystemRoot"]) / "System32"
        ps = system / "WindowsPowerShell" / "v1.0" / "powershell.exe"
        env = dict(os.environ, CODEX_HOME=str(profile))
        for key in list(env):
            if key.upper() in ("PATH", "PSMODULEPATH"):
                del env[key]
        env["Path"] = str(system)
        cmd = [ps, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
               Path(__file__).with_name("install-check.ps1"), "-Root", root, "-Installer", installer,
               "-Archive", archive]
        extra = ["-PublicScript", public_script] if public_script else []
        for args in (extra, ["-PathProbe"]):
            code, out, err = Process([*cmd, *args], env=env).result(timeout=200)
            if code:
                raise RuntimeError(f"Windows PowerShell exited {code}\n{out[-1200:]}\n{err[-1800:]}")
        receipt = json.loads((root / "result.json").read_text(encoding="utf-8-sig"))
        exe, codex = Path(receipt.pop("exe")), Path(receipt.pop("codex"))
        receipt["user_path_checked_in_private_registry"] = True
        app = Pipe([codex, "app-server", "--listen", "stdio://"], env=env, cwd=root, strict=False)
        try:
            reply = app.ask("initialize", {"clientInfo": {"name": "agentclip-install", "version": "1.0"},
                                          "capabilities": {"experimentalApi": True}}, timeout=30)
            assert "result" in reply
            app.notify("initialized", {})
            for _ in range(6):
                response = app.ask("mcpServerStatus/list", {"serverName": "agentclipboard",
                                   "detail": "toolsAndAuthOnly", "limit": 10}, timeout=35)
                catalog = next((s for s in response["result"]["data"] if s["name"] == "agentclipboard"), {})
                if catalog.get("tools"):
                    break
                time.sleep(.3)
            names = sorted(v["name"] for v in catalog["tools"].values())
            assert names == ["clip_drop", "clip_list", "clip_read", "clip_save", "clip_stage", "clip_status"]
            receipt["codex_discovered_tools"] = names
            receipt["codex_auth_status"] = catalog.get("authStatus")
        finally:
            app.shutdown(timeout=15)
        clip = Clipboard(exe, root)
        clip.call("clip_save", slot="label", text="installed from GitHub")
        clip.call("clip_stage", ref="label")
        from witness import Witness
        recipient = Witness()
        try:
            assert recipient.edit_paste() == "installed from GitHub"
        finally:
            recipient.close()
        receipt["downloaded_install_native_text_paste"] = True
        receipt["executable_sha256"] = digest(exe)
        receipt["managed_sha256"] = digest(exe.with_suffix(".dll"))
        return receipt


if __name__ == "__main__":
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("installer", type=Path)
    args.add_argument("archive", type=Path)
    args.add_argument("--public-script")
    args.add_argument("--report", type=Path)
    options = args.parse_args()
    report(run(options.installer.resolve(), options.archive.resolve(), options.public_script), options.report)
