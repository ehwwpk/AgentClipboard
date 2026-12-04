"""Run paired Codex trials on the same private Edge, Explorer and Win32 fixtures as verify.py."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
from typing import Literal

from verify import Fixture, REUSE, require_private

Kind = Literal["text", "image", "files"]
SCRIPT = Path(__file__).resolve()


def driver(root, exe, sequence):
    from mcp.server.fastmcp import FastMCP

    require_private()
    server = FastMCP("Desktop fixture")
    fixture = Fixture(root, exe)
    trace = root / "gui.jsonl"
    delivered = 0

    def record(action, kind, ok):
        with trace.open("a", encoding="utf-8") as stream:
            stream.write(json.dumps({"action":action, "kind":kind, "ok":ok}) + "\n")

    @server.tool()
    def copy_source(kind: Kind) -> str:
        """Visit one source in its application and copy the selected text, image or files."""
        fixture.copy(kind)
        record("copy",kind,True)
        return "Copied " + kind

    @server.tool()
    def paste_target(kind: Kind) -> str:
        """Focus the receiver for the next requested item, paste and verify its contents."""
        nonlocal delivered
        if delivered >= len(sequence) or kind != sequence[delivered]:
            record("paste",kind,False)
            return "Wrong position. Required sequence: " + ", ".join(sequence)
        try:
            fixture.focus(kind)
            fixture.paste(kind)
        except (AssertionError, RuntimeError) as exc:
            record("paste",kind,False)
            return "Destination verification failed: " + type(exc).__name__
        delivered += 1
        record("paste",kind,True)
        return f"Verified {delivered}/{len(sequence)}"

    try:
        server.run(transport="stdio")
    finally:
        fixture.close()


def codex_command(codex, root, model):
    args = [str(codex), "exec", "--ignore-user-config", "--ephemeral", "--json", "--skip-git-repo-check",
            "--sandbox", "read-only", "--disable", "shell_tool", "--disable", "unified_exec", "--disable", "plugins",
            "--disable", "apps", "--disable", "computer_use", "--disable", "remote_plugin",
            "-c", 'model_reasoning_effort="low"', "-C", str(root)]
    if model:
        args.extend(["--model", model])
    return args

def add_test_server(args, name, arguments, tools):
    # The test process exposes only these operations, on its disposable station and vault.
    settings = {"command":sys.executable, "args":list(map(str,arguments)),
                "env_vars":["AGENTCLIP_TEST_STATION","AGENTCLIP_TEST_DESKTOP","LOCALAPPDATA","PROGRAMFILES(X86)"],
                "startup_timeout_sec":30, "enabled_tools":tools}
    for tool in tools:
        settings[f"tools.{tool}.approval_mode"] = "approve"
    for key, value in settings.items():
        args.extend(["-c", f"mcp_servers.{name}.{key}=" + json.dumps(value)])

def run_trial(codex, exe, root, case, route, model):
    require_private()
    sequence = REUSE if case == "reuse" else ["text"]
    root.mkdir()
    args = codex_command(codex, root, model)
    add_test_server(args, "desktop", [SCRIPT,"driver",root,exe,case], ["copy_source","paste_target"])
    instruction = "Use desktop.copy_source immediately before each paste."
    if route == "slots":
        add_test_server(args, "agentclipboard", [SCRIPT,"private-server",exe,root / "private vault"], ["clip_save","clip_stage"])
        instruction = ("Visit each distinct source once. After each copy save its clipboard to a named slot. "
                       "Before each paste stage its slot. Use the same slot whenever that kind repeats.")
    prompt = ("Operate the synthetic GUI fixture with its tools. Deliver exactly this sequence, in order: "
              + ", ".join(sequence) + ". " + instruction +
              " desktop.paste_target focuses the correct receiving app, pastes and checks the contents. "
              "Wait for each operation to finish before issuing the next. Stop after all destinations verify.")
    start = time.monotonic()
    timed_out = False
    try:
        result = subprocess.run([*args, prompt], cwd=root, capture_output=True, timeout=240)
        output, rc = result.stdout, result.returncode
    except subprocess.TimeoutExpired as exc:
        output, rc, timed_out = exc.stdout or b"", None, True
    events = [json.loads(line) for line in output.splitlines() if line.startswith(b"{")]
    items = [e["item"] for e in events if e.get("type") == "item.completed"]
    tool_calls = [i for i in items if i.get("type") == "mcp_tool_call"]
    completed = [e for e in events if e.get("type") == "turn.completed"]
    trace = root / "gui.jsonl"
    actions = [json.loads(line) for line in trace.read_text().splitlines()] if trace.exists() else []
    copies = [a["kind"] for a in actions if a["action"] == "copy"]
    pastes = [a["kind"] for a in actions if a["action"] == "paste" and a["ok"]]
    failures = [str(e.get("message") or e.get("error",{}).get("message",""))[:180] for e in events
                if e.get("type") in ("error","turn.failed")]
    if not actions:
        diagnostic = [(i.get("type"),i.get("tool"),i.get("error") or i.get("text") or i.get("result")) for i in items]
        print("No fixture actions:",str(diagnostic)[:1200],flush=True)
    return {"scenario":case, "route":route, "seconds":round(time.monotonic()-start,2), "exit_code":rc,
            "timed_out":timed_out, "client_turns":len(completed), "usage":[e.get("usage") for e in completed],
            "tool_calls":len(tool_calls), "failed_tool_calls":sum(i.get("status") == "failed" for i in tool_calls),
            "source_visits":len(copies), "source_revisits":len(copies)-len(set(copies)), "verified_pastes":len(pastes),
            "incorrect_pastes":sum(a["action"]=="paste" and not a["ok"] for a in actions),
            "success":pastes == sequence and rc == 0 and not timed_out, "errors":failures}


def main():
    require_private()
    if sys.argv[1] == "private-server":
        exe, vault = sys.argv[2:]
        sys.exit(subprocess.call([exe,"serve","--workspace","desktop-test","--data-dir",vault]))
    if sys.argv[1] == "driver":
        root, exe, case = sys.argv[2:]
        return driver(Path(root), Path(exe), REUSE if case == "reuse" else ["text"])
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe", type=Path)
    parser.add_argument("--codex", type=Path, required=True)
    parser.add_argument("--model", required=True)
    parser.add_argument("--pairs", type=int, default=5)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    if args.pairs < 1:
        parser.error("--pairs must be positive")
    exe = args.exe.resolve(strict=True)
    data = {"client":subprocess.check_output([args.codex,"--version"],text=True).strip(), "model":args.model,
            "managed_sha256":hashlib.sha256(exe.with_suffix(".dll").read_bytes()).hexdigest(),
            "measurement":"One user turn per trial. Token usage is the Codex turn receipt. "
                          "GUI tools exercise real controls and check destination bytes. No screenshots go to the model.",
            "trials":[]}
    with tempfile.TemporaryDirectory(prefix="AgentClip model trials ", ignore_cleanup_errors=True) as tmp:
        for pair in range(args.pairs):
            for case in ("reuse","single"):
                routes = ("ordinary","slots") if (pair + (case=="single")) % 2 == 0 else ("slots","ordinary")
                for route in routes:
                    trial = run_trial(args.codex,exe,Path(tmp)/f"{pair}-{case}-{route}",case,route,args.model)
                    data["trials"].append(dict(pair=pair+1,**trial))
                    args.report.write_text(json.dumps(data,indent=2)+"\n",encoding="utf-8")
                    print(case,route,trial["success"],trial["tool_calls"],trial["errors"],flush=True)
                    if not trial["source_visits"] and not trial["verified_pastes"]:
                        raise RuntimeError("The model or host is unavailable. See the trial receipt.")


if __name__ == "__main__":
    main()
