"""Offline test of the real PowerShell/MCP adapter. Only the Ollama inference endpoint is scripted."""
import argparse
import hashlib
import json
import re
import shutil
import subprocess
import tempfile
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

TOOLS = {"clip_save", "clip_stage", "clip_read", "clip_list", "clip_drop", "clip_status"}
VALUE = "fixture \u77f3 \U0001f9f0"
ROOT = Path(__file__).resolve().parents[2]


class InferenceFixture(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        try:
            req = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            code, body = self.answer(req)
        except Exception as exc:
            self.server.errors.append(str(exc) or type(exc).__name__)
            code, body = 500, {"error": "unexpected tool contract"}
        payload = json.dumps(body, ensure_ascii=False).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def answer(self, req):
        model = req["model"]
        if self.path == "/api/show":
            if model == "missing":
                return 404, {"error": "model not found"}
            if model == "no-tools":
                return 200, {"capabilities": ["completion"]}
            return 200, {"capabilities": ["tools"], "remote_host": "elsewhere" if model == "remote" else ""}
        assert self.path == "/api/chat" and req["stream"] is False
        assert {t["function"]["name"] for t in req["tools"]} == TOOLS
        assert all(t["function"]["parameters"]["type"] == "object" for t in req["tools"])
        assert "clip_save" in req["messages"][0]["content"] and "clip_stage" in req["messages"][0]["content"]
        assert req["messages"][1]["content"] == VALUE
        responses = [m for m in req["messages"] if m["role"] == "tool"]
        msg = {"role": "assistant", "content": ""}
        if model == "unknown":
            name, args = "run_shell", {}
        elif model == "loop":
            name, args = "clip_list", {}
        elif not responses:
            name, args = "clip_save", {"slot": "unicode-proof", "text": VALUE}
        elif len(responses) == 1:
            assert responses[-1]["tool_name"] == "clip_save" and json.loads(responses[-1]["content"])["ok"]
            name, args = "clip_read", {"ref": "unicode-proof", "view": "text"}
        else:
            assert responses[-1]["tool_name"] == "clip_read" and json.loads(responses[-1]["content"])["text"] == VALUE
            msg["content"] = VALUE
            return 200, {"message": msg}
        msg["tool_calls"] = [{"function": {"name": name, "arguments": args}}]
        return 200, {"message": msg}


def verify(exe):
    source = (ROOT / "clients" / "ollama.ps1").read_bytes()
    setup = (ROOT / "install.ps1").read_text(encoding="utf-8")
    assert re.search(r"raw\.githubusercontent\.com/ehwwpk/AgentClipboard/[0-9a-f]{40}/clients/ollama\.ps1'", setup)
    assert hashlib.sha256(source).hexdigest() in setup, "Refresh the adapter source revision and SHA-256."
    with tempfile.TemporaryDirectory(prefix="AgentClipboard adapter ") as work:
        directory = Path(work)
        script = directory / "ollama.ps1"
        shutil.copyfile(ROOT / "clients" / "ollama.ps1", script)
        descriptor = {"mcpServers": {"agentclipboard": {"command": str(exe.resolve(strict=True)),
                      "args": ["serve", "--workspace", "offline-check", "--data-dir", str(directory / "test vault")]}}}
        (directory / "agentclipboard.mcp.json").write_text(json.dumps(descriptor), encoding="utf-8")
        with ThreadingHTTPServer(("127.0.0.1", 0), InferenceFixture) as http:
            http.errors = []
            thread = threading.Thread(target=http.serve_forever, daemon=True)
            thread.start()
            try:
                host = "http://127.0.0.1:" + str(http.server_port)
                for model, error in [("test", None), ("missing", "unavailable"), ("remote", "locally"), ("no-tools", "tool calling"),
                                     ("unknown", "unknown clipboard tool"), ("loop", "ten tool calls")]:
                    cmd = ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(script),
                           "-Model", model, "-Stdin", "-Endpoint", host, "-Json"]
                    result = subprocess.run(cmd, cwd=directory, input=VALUE.encode(), capture_output=True, timeout=60)
                    if error:
                        assert result.returncode and error in result.stderr.decode(errors="replace"), model
                    else:
                        assert result.returncode == 0, result.stderr.decode(errors="replace")
                        output = json.loads(result.stdout)
                        assert output["answer"] == VALUE and [c["tool"] for c in output["calls"]] == ["clip_save", "clip_read"]
                assert not http.errors, http.errors
            finally:
                http.shutdown()
                thread.join(5)
    print("Ollama adapter passed live MCP discovery, Unicode save/read, missing/remote model, unknown tool and call limit.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe", type=Path)
    verify(parser.parse_args().exe)
