"""Optional live Claude Code and Ollama acceptance checks with disposable profiles."""
import hashlib
import json
import os
import queue
import subprocess
import threading
import time
import urllib.request
from pathlib import Path

from fixture import Process

NAMES = {"clip_save", "clip_stage", "clip_deliver", "clip_read", "clip_list", "clip_drop", "clip_status"}


def check_claude(claude, root, env):
    config = json.loads((Path(env["CLAUDE_CONFIG_DIR"]) / ".claude.json").read_text(encoding="utf-8-sig"))
    entry = config["mcpServers"]["agentclipboard"]
    assert entry["type"] == "stdio" and entry["args"][-1] == str(root / "private vault")
    # The SDK control protocol can query live MCP tools without sending a prompt to a model.
    args = [claude, "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--no-session-persistence", "--tools", ""]
    child_env = dict(env, ANTHROPIC_BASE_URL="http://127.0.0.1:1", ANTHROPIC_AUTH_TOKEN="local-fixture")
    proc = subprocess.Popen(args, cwd=root, env=child_env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                            stderr=subprocess.DEVNULL)
    messages = queue.Queue()
    def collect():
        for line in proc.stdout:
            try:
                messages.put(json.loads(line))
            except ValueError:
                continue
        messages.put(None)
    thread = threading.Thread(target=collect, daemon=True)
    thread.start()

    def control(subtype, request_id):
        request = {"type": "control_request", "request_id": request_id, "request": {"subtype": subtype}}
        proc.stdin.write(json.dumps(request).encode() + b"\n")
        proc.stdin.flush()
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            value = messages.get(timeout=max(.1, deadline - time.monotonic()))
            if value is None:
                raise RuntimeError(f"Claude Code exited before {subtype}.")
            reply = value.get("response", {})
            if value.get("type") == "control_response" and reply.get("request_id") == request_id:
                if reply.get("subtype") != "success":
                    raise RuntimeError(f"Claude Code rejected the {subtype} control request.")
                return reply.get("response", {})
        raise TimeoutError(subtype)

    try:
        control("initialize", "start")
        deadline = time.monotonic() + 30
        attempt = 0
        while True:
            servers = control("mcp_status", str(attempt)).get("mcpServers", [])
            found = next((v for v in servers if v.get("name") == "agentclipboard"), {})
            if (found.get("status") == "connected" and found.get("tools")) or time.monotonic() >= deadline:
                break
            attempt += 1
            time.sleep(.4)
        names = {t["name"] for t in found.get("tools", [])}
        assert names == NAMES, (found.get("status"), sorted(names))
        return {"version": subprocess.check_output([claude, "--version"], env=env, cwd=root).decode().strip(),
                "user_scope_registration": True, "status": found["status"], "discovered_tools": sorted(names),
                "cloud_model_calls": 0}
    finally:
        proc.stdin.close()
        try:
            proc.wait(timeout=8)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
        thread.join(2)
        proc.stdout.close()


def check_claude_local_model(claude, root, env, endpoint, model):
    local = dict(env, ANTHROPIC_BASE_URL=endpoint, ANTHROPIC_AUTH_TOKEN="ollama", ANTHROPIC_API_KEY="",
                 ENABLE_TOOL_SEARCH="false", CLAUDE_CODE_DISABLE_EXPERIMENTAL_BETAS="1", DISABLE_TELEMETRY="1")
    for key in ("CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY"):
        local.pop(key, None)
    args = [claude, "-p", "--output-format", "stream-json", "--verbose", "--no-session-persistence",
            "--tools", "", "--model", model, "--max-turns", "5", "--system-prompt",
            "Use the clipboard tool for clipboard facts. Report its result concisely."]
    readme = (Path(__file__).resolve().parents[2] / "README.md").read_text(encoding="utf-8")
    section = readme.split("\n## ", 2)[1]
    assert section.startswith("Agent setup\n"), "Keep the setup prompt in the first README section."
    setup_prompt = section.split("```text\n", 1)[1].split("\n```", 1)[0]
    checks = [
        ("clip_status", setup_prompt, "workspace", "interop"),
        ("clip_read", 'Call mcp__agentclipboard__clip_read with {"ref":"model_check","view":"text"}. Return the text field.',
         "text", "Copper 17"),
    ]
    verified_tools = []
    prompt_receipt = {}
    for name, prompt, field, expected in checks:
        tool = "mcp__agentclipboard__" + name
        completed = subprocess.run([*args, "--allowedTools", tool, "--", prompt], cwd=root, env=local,
                                   capture_output=True, timeout=180, check=True)
        call_ids = set()
        events = [json.loads(line) for line in completed.stdout.splitlines()]
        for event in events:
            for part in event.get("message", {}).get("content", []):
                if part.get("type") == "tool_use" and part.get("name") == tool:
                    call_ids.add(part["id"])
                if part.get("type") == "tool_result" and part.get("tool_use_id") in call_ids:
                    payload = part["content"]
                    if isinstance(payload, list):
                        payload = next(block["text"] for block in payload if block.get("type") == "text")
                    receipt = json.loads(payload)
                    if receipt.get("ok") and receipt.get(field) == expected:
                        verified_tools.append(name)
                        break
            if name in verified_tools:
                break
        assert name in verified_tools, f"Claude Code did not receive the expected {field} from {name}."
        if name == "clip_status":
            answer = next(e["result"] for e in events if e.get("type") == "result" and e.get("subtype") == "success")
            try:
                reported, _ = json.JSONDecoder().raw_decode(answer[answer.index("{"):])
            except ValueError:
                reported = None
            prompt_receipt = {"sha256": hashlib.sha256(setup_prompt.encode()).hexdigest(),
                              "workspace": receipt["workspace"], "clipboard_available": receipt["clipboard_available"],
                              "assistant_returned_matching_json": isinstance(reported, dict) and
                              reported.get("workspace") == receipt["workspace"] and
                              reported.get("clipboard_available") is receipt["clipboard_available"]}
    return {"provider": "local Ollama", "model": model, "observed_tools": verified_tools,
            "readme_setup_prompt": prompt_receipt,
            "verified_workspace": "interop", "read_slot_saved_by_standalone_ollama": True}


def check_ollama(directory, endpoint, model, env):
    powershell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    cmd = [powershell, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", directory / "agentclip-ollama.ps1",
           "-Model", model, "-Endpoint", endpoint, "-Json", "-Stdin"]
    def ask(prompt):
        code, out, err = Process(cmd, data=prompt.encode(), env=env).result(timeout=180)
        if code:
            raise RuntimeError(f"Ollama adapter exited {code}. {out[-300:]} {err[-1300:]}")
        return json.loads(out)
    answer = ask("Call clip_status exactly once. Read the workspace field from the result and reply with that name.")
    assert any(c["tool"] == "clip_status" and c["ok"] for c in answer["calls"]), answer["calls"]
    assert "interop" in answer["answer"].lower(), "The model did not use the real workspace receipt."
    save = ask('Call clip_save exactly once with arguments {"slot":"model_check","text":"Copper 17"}. Then finish.')
    assert any(c["tool"] == "clip_save" and c["ok"] for c in save["calls"]), save["calls"]
    stage = ask('Call clip_stage exactly once with arguments {"ref":"model_check","as":"text"}. Then finish.')
    assert any(c["tool"] == "clip_stage" and c["ok"] for c in stage["calls"]), stage["calls"]
    from witness import Witness
    field = Witness()
    try:
        assert field.edit_paste() == "Copper 17", "Model-issued stage did not reach the native recipient."
    finally:
        field.close()
    with urllib.request.urlopen(endpoint + "/api/version", timeout=5) as response:
        version = json.load(response)["version"]
    return {"version": version, "model": model, "transport": "Ollama /api/chat to live MCP stdio",
            "observed_calls": answer["calls"] + save["calls"] + stage["calls"],
            "answer_used_workspace": True, "native_text_paste": True}
