"""Shared support for optional tests against separately installed desktop applications."""
import hashlib
import json
from pathlib import Path
import sys

TESTS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TESTS / "native"))
from witness import Process, private_desktop


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


class Clipboard:
    def __init__(self, exe, temporary, imports=None):
        private_desktop()
        self.exe = Path(exe).resolve(strict=True)
        self.args = ["--workspace", "interop", "--data-dir", temporary / "vault"]
        if imports:
            self.args.extend(["--allow-root", imports])

    def call(self, tool, allowed_errors=(), **params):
        rc, stdout, stderr = Process(
            [self.exe, "call", tool, *self.args], json.dumps(params).encode()
        ).result()
        receipt = json.loads(stdout)
        if rc == 1 and receipt.get("code") in allowed_errors:
            return receipt
        if rc or not receipt["ok"]:
            raise RuntimeError(f"{tool} failed: {receipt.get('code', rc)} {receipt.get('message', '')}")
        return receipt


def report(data, destination):
    out = json.dumps(data, indent=2) + "\n"
    if destination:
        Path(destination).write_text(out, encoding="utf-8")
    print(out, flush=True)
