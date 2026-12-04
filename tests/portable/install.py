"""Verify the Windows consumer installer with disposable Codex, Claude and Ollama clients."""
import argparse
import json
import os
import shutil
from pathlib import Path
import sys
import tempfile
import time
import tomllib

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS / "interop"))
sys.path.insert(0, str(TESTS / "contract"))
from fixture import Clipboard, Process, digest, private_desktop, report
from wire import Pipe


def run(installer, archive, public_script, claude=None, endpoint=None, model=None, previous_installer=None, previous_archive=None):
    private_desktop()
    with tempfile.TemporaryDirectory(prefix="AgentClip installer ") as tmp:
        root = Path(tmp)
        profile = root / "codex"
        profile.mkdir()
        system = Path(os.environ["SystemRoot"]) / "System32"
        ps = system / "WindowsPowerShell" / "v1.0" / "powershell.exe"
        roaming = root / "roaming"
        desktop = roaming / "Claude"
        desktop.mkdir(parents=True)
        # Include nested lookalikes, escapes and a decimal that must survive byte-for-byte.
        (desktop / "claude_desktop_config.json").write_text(
            '{"prefs":{"mcpServers":"unrelated","number":12345678901234567890.123456789},'
            '"mcpServers":{"keep":{"command":"keep.exe"}}}', encoding="utf-8")
        env = dict(os.environ, CODEX_HOME=str(profile), APPDATA=str(roaming), CLAUDE_CONFIG_DIR=str(root / "claude"),
                   CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC="1", DISABLE_AUTOUPDATER="1", NO_COLOR="1")
        if claude:
            bundled = desktop / "claude-code" / "2.0.0" / "fixture" / "claude.exe"
            bundled.parent.mkdir(parents=True)
            try:
                os.link(claude, bundled)
            except OSError:
                shutil.copyfile(claude, bundled)
            env["AGENTCLIP_QA_CLAUDE"] = str(bundled)
        for key in list(env):
            if key.upper() in ("PATH", "PSMODULEPATH"):
                del env[key]
        env["Path"] = str(system)
        base = root / "Install with spaces"
        upgrade_clip = None
        if previous_installer:
            legacy = [ps,"-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",previous_installer,
                      "-Archive",previous_archive,"-InstallRoot",base,"-Workspace","interop",
                      "-DataDirectory",root/"private vault","-NoPath"]
            code, out, err = Process(legacy,env=env).result(timeout=180)
            if code:
                raise RuntimeError(f"Previous installer failed: {out[-500:]} {err[-500:]}")
            old_exe = base / "1.0.0" / "agentclip.exe"
            old_binding = tomllib.loads((profile/"config.toml").read_text())["mcp_servers"]["agentclipboard"]
            assert old_binding["command"] == str(old_exe)
            code, out, _ = Process([old_exe,"call","clip_save",*old_binding["args"][1:]],
                                   json.dumps({"slot":"upgrade_check","text":"before upgrade"}).encode(),env).result()
            assert code == 0
            upgrade_clip = json.loads(out)["id"]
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
        if upgrade_clip:
            assert exe == base/"bin"/"agentclip.exe"
            assert (base/"bin"/"current.txt").read_text() == receipt["version"]
        descriptor = Path(receipt.pop("descriptor"))
        definition = json.loads(descriptor.read_text(encoding="utf-8"))["mcpServers"]["agentclipboard"]
        assert definition["command"] == str(exe) and definition["args"] == [
            "serve", "--workspace", "interop", "--data-dir", str(root / "private vault")]
        if claude:
            from harnesses import check_claude
            receipt["claude"] = check_claude(Path(env["AGENTCLIP_QA_CLAUDE"]), root, env)
        if endpoint:
            from harnesses import check_ollama
            receipt["ollama"] = check_ollama(descriptor.parent, endpoint, model, env)
            if claude:
                from harnesses import check_claude_local_model
                receipt["claude"]["model_call"] = check_claude_local_model(Path(env["AGENTCLIP_QA_CLAUDE"]), root, env, endpoint, model)
        receipt["adapter_sha256"] = digest(descriptor.parent / "agentclip-ollama.ps1")
        if public_script:
            receipt["public_installer_url"] = public_script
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
            assert names == ["clip_deliver", "clip_drop", "clip_list", "clip_read", "clip_save", "clip_stage", "clip_status"]
            receipt["codex_discovered_tools"] = names
            receipt["codex_auth_status"] = catalog.get("authStatus")
            started = app.ask("thread/start", {"cwd": str(root), "ephemeral": True}, timeout=40)
            context = started["result"]["thread"]["id"]
            def codex_call(name, arguments):
                response = app.ask("mcpServer/tool/call", {"threadId": context, "server": "agentclipboard",
                                   "tool": name, "arguments": arguments}, timeout=30)
                result = response["result"]["structuredContent"]
                assert result["ok"], result.get("code")
                return result
            status = codex_call("clip_status", {})
            assert status["workspace"] == "interop" and status["version"] == receipt["version"]
            receipt["codex_live_version"] = status["version"]
            if upgrade_clip:
                data = codex_call("clip_read", {"ref":"upgrade_check","view":"text"})
                assert data["id"] == upgrade_clip and data["text"] == "before upgrade"
                receipt["upgrade_from_1_0_0_preserved_slot_and_clients"] = True
            receipt["codex_verified_workspace"] = "interop"
            if endpoint:
                assert codex_call("clip_read", {"ref": "model_check", "view": "text"})["text"] == "Copper 17"
                receipt["codex_read_slot_saved_by_standalone_ollama"] = True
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
        receipt["managed_sha256"] = digest(exe.parent.parent / receipt["version"] / "agentclip.dll")
        return receipt


if __name__ == "__main__":
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("installer", type=Path)
    args.add_argument("archive", type=Path)
    args.add_argument("--public-script")
    args.add_argument("--claude", type=Path)
    args.add_argument("--ollama-endpoint")
    args.add_argument("--model", default="qwen3:0.6b")
    args.add_argument("--report", type=Path)
    args.add_argument("--previous-installer", type=Path)
    args.add_argument("--previous-archive", type=Path)
    options = args.parse_args()
    if bool(options.previous_installer) != bool(options.previous_archive):
        args.error("Provide both --previous-installer and --previous-archive.")
    report(run(options.installer.resolve(), options.archive.resolve(), options.public_script,
               options.claude, options.ollama_endpoint, options.model,
               options.previous_installer.resolve() if options.previous_installer else None,
               options.previous_archive.resolve() if options.previous_archive else None), options.report)
