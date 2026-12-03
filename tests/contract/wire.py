"""Small independent newline JSON-RPC witness for current MCP and Codex discovery."""
import json
import queue
import subprocess
import threading
import time


class Pipe:
    def __init__(self, argv, env=None, cwd=None, strict=True):
        self.proc = subprocess.Popen(argv, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                     stderr=subprocess.PIPE, env=env, cwd=cwd)
        self.messages = queue.Queue()
        self.replies = {}
        self.next_id = 0
        self.invalid = 0
        self.lines = 0
        self.errors = bytearray()
        self.strict = strict
        def reader():
            for line in self.proc.stdout:
                self.lines += 1
                try:
                    value = json.loads(line.decode("utf-8", errors="strict"))
                    if not isinstance(value, dict) or (strict and value.get("jsonrpc") != "2.0"):
                        raise ValueError("invalid envelope")
                    self.messages.put(value)
                except (ValueError, UnicodeError):
                    self.invalid += 1
            self.messages.put(None)
        def stderr():
            for line in self.proc.stderr:
                if len(self.errors) < 64 * 1024:
                    self.errors.extend(line[:65536 - len(self.errors)])
        self.reader = threading.Thread(target=reader, daemon=True)
        self.logger = threading.Thread(target=stderr, daemon=True)
        self.reader.start()
        self.logger.start()

    def send(self, obj):
        self.proc.stdin.write((json.dumps({"jsonrpc":"2.0", **obj}, separators=(",",":")) + "\n").encode("utf-8"))
        self.proc.stdin.flush()

    def request(self, method, params):
        self.next_id += 1
        self.send({"id":self.next_id, "method":method, "params":params})
        return self.next_id

    def notify(self, method, params):
        self.send({"method":method, "params":params})

    def receive(self, seq, timeout=12):
        end = time.monotonic() + timeout
        while seq not in self.replies:
            try:
                response = self.messages.get(timeout=max(.01, end-time.monotonic()))
            except queue.Empty:
                raise TimeoutError("No response to a local RPC") from None
            if response is None:
                raise RuntimeError(f"Peer exited before response {seq}")
            if "id" in response and "method" not in response:
                self.replies[response["id"]] = response
            if time.monotonic() > end:
                raise TimeoutError("No matching RPC reply")
        return self.replies.pop(seq)

    def ask(self, method, params, timeout=12):
        return self.receive(self.request(method,params),timeout)

    def shutdown(self, timeout=8):
        self.proc.stdin.close()
        try:
            status = self.proc.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait(timeout=4)
            raise
        finally:
            self.reader.join(timeout=1)
            self.logger.join(timeout=1)
            self.proc.stdout.close()
            self.proc.stderr.close()
        return status
