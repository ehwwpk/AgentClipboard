"""File fidelity and lease acceptance against a packaged EXE. Run through tests/station.py."""
import argparse
import contextlib
import ctypes as C
from ctypes import wintypes as W
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import struct
import subprocess
import sys
import tempfile
import time

import win32clipboard
import win32api
import win32gui

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from station import require_private


class Checks:
    def __init__(self, exe, work):
        self.exe = str(exe.resolve())
        self.work = work
        self.vault = work / "private vault"
        self.root = work / "Imported source"
        self.root.mkdir()
        self.passed = []
        self.owner = win32gui.CreateWindowEx(0, "STATIC", "AgentClip file fixture", 0,
                                             0, 0, 1, 1, 0, 0, 0, None)

    def check(self, label, value):
        if not value:
            raise AssertionError(label)
        self.passed.append(label)
        print("PASS", label, flush=True)

    def call(self, tool, args, code=None, allow=True):
        command = [self.exe, "call", tool, "--data-dir", str(self.vault), "--workspace", "files"]
        if allow:
            command.extend(["--allow-root", str(self.root)])
        cp = subprocess.run(command, input=json.dumps(args, ensure_ascii=False).encode("utf-8"),
                            capture_output=True, timeout=35)
        try:
            receipt = json.loads(cp.stdout)
        except (ValueError, UnicodeError):
            raise AssertionError(f"{tool} invalid response with exit {cp.returncode}") from None
        if cp.stderr or receipt.get("ok") != (code is None) or (code and receipt.get("code") != code):
            raise AssertionError(f"{tool} expected {code or 'success'}, received {receipt.get('code')} ({cp.returncode})")
        if cp.returncode != (0 if code is None else 1):
            raise AssertionError(f"{tool} inconsistent exit code {cp.returncode}")
        return receipt

    def db(self):
        return contextlib.closing(sqlite3.connect(self.vault / "vault.sqlite3", timeout=2))

    @contextlib.contextmanager
    def clipboard(self):
        for attempt in range(15):
            try:
                win32clipboard.OpenClipboard(self.owner)
                break
            except Exception:
                if attempt == 14:
                    raise
                time.sleep(.015)
        try:
            yield
        finally:
            win32clipboard.CloseClipboard()

    def text(self, value):
        with self.clipboard():
            win32clipboard.EmptyClipboard()
            win32clipboard.SetClipboardText(value, 13)

    def read_text(self):
        with self.clipboard():
            return win32clipboard.GetClipboardData(13)

    def drop(self, paths, effect=2):
        data = struct.pack("<IiiII", 20, 0, 0, 0, 1) + ("\0".join(map(str, paths)) + "\0\0").encode("utf-16-le")
        with self.clipboard():
            win32clipboard.EmptyClipboard()
            # A raw Win32 handle is intentionally independent of the app's encoder.
            k = C.WinDLL("kernel32", use_last_error=True)
            u = C.WinDLL("user32", use_last_error=True)
            k.GlobalAlloc.argtypes = [W.UINT, C.c_size_t]
            k.GlobalAlloc.restype = W.HGLOBAL
            k.GlobalLock.argtypes = [W.HGLOBAL]
            k.GlobalLock.restype = W.LPVOID
            k.GlobalUnlock.argtypes = [W.HGLOBAL]
            k.GlobalFree.argtypes = [W.HGLOBAL]
            u.SetClipboardData.argtypes, u.SetClipboardData.restype = [W.UINT, W.HANDLE], W.HANDLE
            for fmt, payload in [(15, data), (win32clipboard.RegisterClipboardFormat("Preferred DropEffect"),
                                              struct.pack("<I", effect))]:
                handle = k.GlobalAlloc(2, len(payload))
                if not handle:
                    raise C.WinError(C.get_last_error())
                try:
                    address = k.GlobalLock(handle)
                    if not address:
                        raise C.WinError(C.get_last_error())
                    C.memmove(address, payload, len(payload))
                    k.GlobalUnlock(handle)
                    if not u.SetClipboardData(fmt, handle):
                        raise C.WinError(C.get_last_error())
                    handle = None
                finally:
                    if handle:
                        k.GlobalFree(handle)

    def read_drop(self):
        with self.clipboard():
            paths = list(map(Path, win32clipboard.GetClipboardData(15)))
            effect = win32clipboard.GetClipboardData(win32clipboard.RegisterClipboardFormat("Preferred DropEffect"))
            return paths, struct.unpack_from("<I", effect)[0]

    def verify(self):
        original = [bytes(range(251)) + b"-fixture-one-", b"-fixture-two-\0\0"]
        first, second = [self.root / parent / "星 mesh.bin" for parent in ("part one", "part two")]
        for path, value in zip((first, second), original):
            path.parent.mkdir()
            path.write_bytes(value)
        arguments = {"files": [str(first), str(second)]}
        short_file = win32api.GetShortPathName(str(first))
        alias_clip = self.call("clip_save", {"files": [short_file], "file_mode": "snapshot"})
        self.check("snapshot accepts the filesystem's DOS spelling under a trusted long root",
                   alias_clip["file_count"] == 1 and alias_clip["snapshot_bytes"] == len(original[0]))
        outside = self.work / "another export folder" / first.name
        outside.parent.mkdir()
        outside.write_bytes(b"outside fixture")
        self.call("clip_save", {"files": [win32api.GetShortPathName(str(outside))], "file_mode": "snapshot"}, "path_denied")
        self.check("DOS spelling of an unconfigured sibling stays outside the import root", True)
        self.call("clip_save", arguments, "import_root_required", allow=False)
        self.check("direct files need an allow root", True)

        # A real foreign cut (MOVE) source. No import root is required for reference capture.
        self.drop([second, first])
        captured = self.call("clip_save", {"slot": "cut_selection"}, allow=False)
        self.check("live file selection captured in reference mode", captured["file_mode"] == "reference")
        leaves = self.call("clip_read", {"ref": "cut_selection", "view": "files"}, allow=False)
        self.check("file preview returns basenames", leaves["files"] == [second.name, first.name])
        full = self.call("clip_read", {"ref": "cut_selection", "view": "files", "full_paths": True}, allow=False)
        self.check("full reference paths require explicit view", list(map(Path, full["files"])) == [second, first])
        self.text("unrelated fixture")
        self.call("clip_stage", {"ref": "cut_selection"}, allow=False)
        picked, effect = self.read_drop()
        self.check("CF_HDROP preserves Unicode and selection order", picked == [second, first])
        self.check("cut sources stage as copy and remain intact", effect == 1 and [p.read_bytes() for p in picked] == original[::-1])

        frozen = self.call("clip_save", {**arguments, "slot": "frozen", "file_mode": "snapshot"})
        self.check("snapshot count and aggregate bytes", frozen["file_count"] == 2 and frozen["snapshot_bytes"] == sum(map(len, original)))
        self.call("clip_read", {"ref": "frozen", "view": "files", "full_paths": True}, "invalid_argument")
        self.check("snapshot hides original paths", True)
        first.write_bytes(b"replacement fixture")
        self.call("clip_stage", {"ref": "cut_selection"})
        self.check("changed reference yields current bytes", self.read_drop()[0][1].read_bytes() == b"replacement fixture")

        self.text("protected previous fixture")
        before_seq = self.call("clip_status", {})["sequence"]
        first.unlink()
        self.call("clip_stage", {"ref": "cut_selection"}, "source_missing")
        self.check("missing reference keeps clipboard unchanged", self.read_text() == "protected previous fixture")
        partial = {"slot": "absent_pair", "file_mode": "snapshot", "files": [str(second), str(first)]}
        self.call("clip_save", partial, "source_missing")
        self.call("clip_read", {"ref": "absent_pair"}, "clip_not_found")
        self.check("failed multi-file snapshot never binds partial data", True)

        outside = self.work / "Imported source sibling"
        outside.mkdir()
        outsider = outside / "outside.bin"
        outsider.write_bytes(b"separate fixture")
        for label, path in [
            ("root component boundary", str(outsider)),
            ("parent traversal", str(self.root) + "\\..\\Imported source sibling\\outside.bin"),
            ("UNC", r"\\never-contacted.invalid\share\fixture"),
            ("device namespace", r"\\.\PhysicalDrive0"),
            ("alternate stream", str(second) + ":hidden"),
            ("reserved DOS device", str(self.root / "CON.txt")),
        ]:
            self.call("clip_save", {"slot": "bad", "files": [path], "file_mode": "snapshot"}, "path_denied")
            self.check(label + " rejected", True)
        self.call("clip_save", {"files": [str(second.parent)], "file_mode": "snapshot"}, "source_unavailable")
        self.check("directory snapshot rejected", True)
        self.call("clip_save", {"files": ["\\\\?\\" + str(second)], "slot": "extended"})
        self.check("extended local drive syntax accepted", True)

        # Replace an authorized directory with a local junction to a disposable sibling.
        subtree = self.root / "swap"
        subtree.mkdir()
        probe = subtree / "outside.bin"
        probe.write_bytes(b"old fixture")
        self.call("clip_save", {"files": [str(probe)], "slot": "before_swap"})
        probe.unlink()
        subtree.rmdir()
        cp = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                             "New-Item -ItemType Junction -Path $env:CLIP_TEST_LINK -Target $env:CLIP_TEST_TARGET | Out-Null"],
                            env={**os.environ, "CLIP_TEST_LINK": str(subtree), "CLIP_TEST_TARGET": str(outside)},
                            capture_output=True, timeout=15)
        if cp.returncode != 0 or not subtree.is_junction():
            raise AssertionError("Could not make the private junction fixture")
        try:
            self.call("clip_stage", {"ref": "before_swap"}, "path_denied")
            self.call("clip_save", {"files": [str(probe)], "file_mode": "snapshot"}, "path_denied")
            self.check("reparse substitution rejected at capture and restage", outsider.read_bytes() == b"separate fixture")
        finally:
            subtree.rmdir()
        self.check("all policy rejections preserved earlier clipboard", self.read_text() == "protected previous fixture")
        guard = self.call("clip_save", {"slot":"guard_text", "text":"guard fixture"})["id"]
        self.call("clip_stage", {"ref":guard, "if_sequence":before_seq})
        self.check("failure paths preserved the observed sequence", self.read_text() == "guard fixture")

        second.unlink()
        config = self.vault / "config.json"
        def budget(amount):
            config.write_text(json.dumps({"version": 1, "max_materialization_bytes": amount}), encoding="utf-8")
        byte_count = sum(map(len, original))
        budget(byte_count - 1)
        self.call("clip_stage", {"ref":"frozen"}, "quota_exceeded")
        self.check("materialization quota rejection precedes clipboard changes", self.read_text() == "guard fixture")
        budget(byte_count)
        staged = self.call("clip_stage", {"ref": "frozen"})
        managed, effect = self.read_drop()
        hashes = [hashlib.sha256(p.read_bytes()).hexdigest() for p in managed]
        self.check("snapshot materializes original bytes after source deletion",
                   hashes == [hashlib.sha256(blob).hexdigest() for blob in original])
        self.check("identical basenames reside in distinct ordered item directories", [p.name for p in managed] == [first.name,second.name] and managed[0].parent != managed[1].parent)
        expiry = dt.datetime.fromisoformat(staged["files_valid_until"])
        self.check("minimum 24-hour lease advertised", expiry > dt.datetime.now(dt.timezone.utc) + dt.timedelta(hours=24))
        self.call("clip_stage", {"ref": "frozen"})
        self.check("same lease restages at the exact materialization budget", self.read_drop()[0] == managed)
        with self.db() as db:
            row = db.execute("SELECT id,station,manifest FROM file_leases").fetchone()
            self.check("station and DPAPI manifest persisted without filenames", row and len(row[1]) > 0 and first.name.encode("utf-8") not in row[2] and first.name.encode("utf-16le") not in row[2])

        # A recipient can edit a previously staged file. A new stage must restore the frozen bytes.
        managed[0].write_bytes(b"recipient edit")
        self.call("clip_stage", {"ref":"frozen"}, "quota_exceeded")
        budget(byte_count * 3)
        self.call("clip_stage", {"ref":"frozen"})
        recovered = self.read_drop()[0]
        self.check("modified materialization gets a fresh intact copy", recovered != managed and [p.read_bytes() for p in recovered] == original)
        self.call("clip_drop", {"ref":"frozen"})
        dropped = self.call("clip_drop", {"ref":frozen["id"]})
        self.check("deleting stored clip preserves two leased handoffs", dropped["outstanding_leases"]["count"] == 2 and all(p.exists() for p in managed + recovered))

        # Drive GC by staging a different snapshot on a fresh CLI process.
        trigger_file = self.root / "trigger.bin"
        trigger_file.write_bytes(b"x")
        self.call("clip_save", {"slot":"gc_trigger", "files":[str(trigger_file)], "file_mode":"snapshot"})
        lease1, origin = row[:2]
        with self.db() as db:
            lease2 = db.execute("SELECT id FROM file_leases WHERE id<>?", (lease1,)).fetchone()[0]
            db.execute("UPDATE file_leases SET expires=0 WHERE id IN (?,?)", (lease1,lease2))
            db.execute("UPDATE file_leases SET station=? WHERE id=?", ("different-logon-station-fixture",lease1))
            db.commit()
        self.call("clip_stage", {"ref":"gc_trigger"})
        self.check("foreign station cannot retire expired files", all(p.exists() for p in managed))
        self.check("current clipboard preserves expired materialization", all(p.exists() for p in recovered))
        with self.db() as db:
            db.execute("UPDATE file_leases SET station=?, expires=0 WHERE id IN (?,?)",(origin,lease1,lease2))
            db.commit()
        self.call("clip_stage", {"ref":"gc_trigger"})
        with self.db() as db:
            count = db.execute("SELECT count(*) FROM file_leases WHERE id IN (?,?)",(lease1,lease2)).fetchone()[0]
        self.check("restart cleans expired unreferenced files and reservations", count == 0 and all(not p.exists() for p in managed + recovered))
        self.check("cleanup keeps unrelated local content intact", outsider.read_bytes() == b"separate fixture")
        # Abort the real CLI between its durable preparing reservation and final
        # ready transition. Many separately flushed small files give the test a
        # well-observed interval without modifying production timing.
        budget(16 << 20)
        pieces = []
        for index in range(64):
            fixture = self.root / f"piece-{index:03}.bin"
            fixture.write_bytes(bytes([index]) * 65536)
            pieces.append(str(fixture))
        crash_clip = self.call("clip_save", {"slot":"lease_crash","file_mode":"snapshot","files":pieces})["id"]
        self.text("before interrupted staging")
        child = subprocess.Popen([self.exe,"call","clip_stage","--data-dir",str(self.vault),"--workspace","files"],
                                 stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        child.stdin.write(b'{"ref":"lease_crash"}')
        child.stdin.close()
        interrupted = None
        try:
            deadline = time.monotonic()+20
            with self.db() as db:
                while child.poll() is None and time.monotonic()<deadline:
                    match = db.execute("SELECT id FROM file_leases WHERE clip_id=? AND state='preparing'",
                                       (crash_clip,)).fetchone()
                    if match and (self.vault/"materialized"/match[0]/"000"/"piece-000.bin").exists():
                        interrupted = match[0]
                        child.kill()
                        child.wait(timeout=5)
                        break
                    time.sleep(.001)
        finally:
            if child.poll() is None:
                child.kill()
                child.wait(timeout=5)
            child.stdout.close()
            child.stderr.close()
        with self.db() as db:
            check = db.execute("SELECT state,bytes FROM file_leases WHERE id=?",(interrupted,)).fetchone()
            self.check("killed real writer retains a recoverable partial lease", check == ("preparing",64*65536))
            db.execute("UPDATE file_leases SET expires=0 WHERE id=?",(interrupted,))
            db.commit()
        self.check("process death before publication preserves native sentinel", self.read_text()=="before interrupted staging")
        self.call("clip_stage", {"ref":"gc_trigger"})
        with self.db() as db:
            count = db.execute("SELECT count(*) FROM file_leases WHERE id=?",(interrupted,)).fetchone()[0]
        self.check("restarted process reclaims an interrupted multi-file materialization",
                   count==0 and not (self.vault/"materialized"/interrupted).exists())
        return {"tier":"published-file-handoffs","passed":len(self.passed),"failed":0,
                "checks":self.passed,"staged_sha256":hashes,
                "executable_sha256":hashlib.sha256(Path(self.exe).read_bytes()).hexdigest(),
                "managed_assembly_sha256":hashlib.sha256(Path(self.exe).with_suffix(".dll").read_bytes()).hexdigest(),
                "executable_path_contains_spaces":" " in self.exe}


def main():
    p = argparse.ArgumentParser()
    p.add_argument("exe", type=Path)
    p.add_argument("--report", type=Path)
    args = p.parse_args()
    require_private()
    with tempfile.TemporaryDirectory(prefix="AgentClip file checks ") as temp:
        checks = Checks(args.exe, Path(temp).resolve())
        try:
            report = checks.verify()
        finally:
            win32gui.DestroyWindow(checks.owner)
    if args.report:
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({"passed":report["passed"], "failed":0}), flush=True)


if __name__ == "__main__":
    main()
