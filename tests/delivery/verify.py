"""Deliver saved clips into folders under a delivery root through an extracted agentclip.exe.

Needs no clipboard or private window station. Exercises snapshots, references and images, replace
semantics, partial failure, and confinement against junctions, dot segments and the private vault.
"""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile
import threading

from PIL import Image

TEMPORARY = ".agentclip-"


class Suite:
    def __init__(self, exe: Path, root: Path):
        self.exe = str(exe.resolve(strict=True))
        self.root = root
        self.vault = root / "private vault"
        self.imports = root / "Art Imports"
        self.assets = root / "Game Project" / "Assets"
        # The server runs from its own folder on the same volume, so a rename resolved against the
        # working directory would succeed there instead of failing across volumes.
        self.cwd = root / "server working folder"
        for folder in (self.imports, self.assets, self.cwd):
            folder.mkdir(parents=True)
        self.tests: list[str] = []

    def check(self, label: str, condition: bool) -> None:
        if not condition:
            raise AssertionError(label)
        self.tests.append(label)

    def call(self, tool: str, args: dict, *, deliver: list[Path] | None = None, expect: bool | None = True) -> dict:
        command = [self.exe, "call", tool, "--data-dir", str(self.vault), "--workspace", "delivery",
                   "--allow-root", str(self.imports)]
        for root in [self.assets] if deliver is None else deliver:
            command += ["--deliver-root", str(root)]
        proc = subprocess.run(command, input=json.dumps(args, ensure_ascii=False).encode(), capture_output=True,
                              timeout=30, cwd=self.cwd)
        try:
            receipt = json.loads(proc.stdout)
        except (ValueError, UnicodeError) as error:
            raise AssertionError(f"{tool} did not return one JSON receipt (exit {proc.returncode})") from error
        if (proc.returncode == 0) != bool(receipt.get("ok")):
            raise AssertionError(f"{tool} exit code {proc.returncode} disagrees with its receipt")
        if expect is not None and bool(receipt.get("ok")) != expect:
            raise AssertionError(f"{tool} unexpected result {receipt.get('code', 'success')}: {receipt.get('message')}")
        return receipt

    def deliver(self, args: dict, **options) -> dict:
        return self.call("clip_deliver", args, **options)

    def leftovers(self) -> list[Path]:
        return [p for p in self.root.rglob(TEMPORARY + "*") if self.vault not in p.parents]

    def boundaries(self):
        refused = self.deliver({"ref": "absent", "folder": str(self.assets)}, deliver=[], expect=False)
        self.check("delivery without a configured root is refused before the clip is read",
                   refused["code"] == "deliver_root_required")
        status = self.call("clip_status", {})
        self.check("status advertises delivery and slot history with the delivery root count",
                   status["contract_version"] == "2" and {"delivery", "slot_history"} <= set(status["capabilities"])
                   and status["policy"]["deliver_roots"] == 1)

    def snapshots(self) -> tuple[Path, dict[str, bytes]]:
        obj, mtl = self.imports / "stone.obj", self.imports / "stone.mtl"
        obj.write_text("mtllib stone.mtl\nusemtl AgentStone\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n", encoding="utf-8")
        mtl.write_text("newmtl AgentStone\nKd 0.5 0.5 0.5\n", encoding="utf-8")
        originals = {p.name: p.read_bytes() for p in (obj, mtl)}
        saved = self.call("clip_save", {"slot": "stone", "files": [str(obj), str(mtl)], "file_mode": "snapshot"})
        obj.unlink()
        mtl.unlink()
        target = self.assets / "Imported" / "Stone"
        missing = self.deliver({"ref": "stone", "folder": str(target)}, expect=False)
        self.check("a missing folder is reported and not created", missing["code"] == "folder_missing" and not target.exists())
        receipt = self.deliver({"ref": "stone", "folder": str(target), "create_folders": True})
        self.check("a snapshot delivers byte-identical files after its sources are deleted",
                   receipt["id"] == saved["id"] and receipt["state"] == "delivered"
                   and {p.name: p.read_bytes() for p in target.iterdir()} == originals)
        self.check("delivered files are renamed in their folder, never into the server's working directory",
                   not any(self.cwd.iterdir()))
        self.check("the receipt lists name, size, SHA-256 and publication outcome in clip order without a local path",
                   [(f["name"], f["bytes"], f["sha256"], f["outcome"]) for f in receipt["files"]] ==
                   [(n, len(b), hashlib.sha256(b).hexdigest(), "created") for n, b in originals.items()]
                   and all("replaced" not in f for f in receipt["files"])
                   and str(self.root).casefold() not in json.dumps(receipt, ensure_ascii=False).casefold())
        stamps = {p.name: p.stat().st_mtime_ns for p in target.iterdir()}
        exists = self.deliver({"ref": "stone", "folder": str(target)}, expect=False)
        self.check("an existing name fails without changing either file",
                   exists["code"] == "destination_exists" and {p.name: p.stat().st_mtime_ns for p in target.iterdir()} == stamps)
        (target / "stone.obj").write_text("edited in the destination", encoding="utf-8")
        replaced = self.deliver({"ref": "stone", "folder": str(target), "if_exists": "replace"})
        self.check("replace restores content at the same paths and reports each observed collision",
                   {p.name: p.read_bytes() for p in target.iterdir()} == originals
                   and all(f["outcome"] == "delivered_after_collision" for f in replaced["files"]))
        self.check("no temporary file remains after a delivery", not self.leftovers())
        return target, originals

    def partial(self, target: Path, originals: dict[str, bytes]):
        (target / "stone.obj").write_text("stale", encoding="utf-8")
        # CPython opens without FILE_SHARE_DELETE, so no rename can replace this file while it is open.
        with open(target / "stone.mtl", "rb"):
            failed = self.deliver({"ref": "stone", "folder": str(target), "if_exists": "replace"}, expect=False)
        self.check("a held destination stops delivery and reports the files already published",
                   failed["delivered"] == ["stone.obj"] and failed["retryable"]
                   and (target / "stone.obj").read_bytes() == originals["stone.obj"])
        self.check("a failed delivery removes its temporary files", not self.leftovers())
        self.deliver({"ref": "stone", "folder": str(target), "if_exists": "replace"})
        self.check("retrying with replace completes the delivery",
                   {p.name: p.read_bytes() for p in target.iterdir()} == originals)

    def images(self):
        source = self.imports / "albedo source.png"
        Image.new("RGBA", (64, 32), (200, 120, 40, 128)).save(source)
        self.call("clip_save", {"slot": "albedo", "image_path": str(source)})
        errors = [self.deliver(dict({"ref": "albedo", "folder": str(self.assets)}, **extra), expect=False)
                  for extra in ({}, {"name": "Textures\\albedo.png"}, {"name": "albedo.jpg"})]
        self.check("an image delivery requires a plain .png name",
                   all(e["code"] == "invalid_argument" and e["field"] == "name" for e in errors))
        receipt = self.deliver({"ref": "albedo", "folder": str(self.assets), "name": "stone_albedo.png"})
        delivered = self.assets / "stone_albedo.png"
        self.check("an image clip delivers its original PNG bytes, alpha included, under the requested name",
                   delivered.read_bytes() == source.read_bytes()
                   and receipt["files"][0]["sha256"] == hashlib.sha256(source.read_bytes()).hexdigest())
        named = self.deliver({"ref": "stone", "folder": str(self.assets), "name": "x.png"}, expect=False)
        self.check("name is refused for file deliveries", named["code"] == "invalid_argument" and named["field"] == "name")
        self.call("clip_save", {"slot": "caption", "text": "not a file"})
        text = self.deliver({"ref": "caption", "folder": str(self.assets), "name": "caption.png"}, expect=False)
        self.check("text clips are not delivered as files", text["code"] == "format_unavailable")

    def references(self):
        live = self.imports / "live notes.txt"
        live.write_text("first", encoding="utf-8")
        self.call("clip_save", {"slot": "live", "files": [str(live)]})
        live.write_text("second edit", encoding="utf-8")
        self.deliver({"ref": "live", "folder": str(self.assets)})
        self.check("a reference clip delivers the file's current bytes",
                   (self.assets / "live notes.txt").read_text(encoding="utf-8") == "second edit")
        clash = self.assets / "Clash"
        (clash / "live notes.txt").mkdir(parents=True)
        blocked = self.deliver({"ref": "live", "folder": str(clash), "if_exists": "replace"}, expect=False)
        self.check("a folder with a delivered file's name is never replaced",
                   blocked["code"] == "destination_exists" and (clash / "live notes.txt").is_dir())

    def competing_writers(self):
        files = [self.imports / f"part-{i}.bin" for i in range(8)]
        for index, slot in enumerate(("first", "second")):
            for file in files:
                file.write_bytes(bytes([index]) * (256 * 1024))
            self.call("clip_save", {"slot": slot, "files": list(map(str, files)), "file_mode": "snapshot"})
        target = self.assets / "Concurrent"
        target.mkdir()
        start = threading.Barrier(2, timeout=10)

        def publish(slot):
            start.wait()
            return self.deliver({"ref": slot, "folder": str(target), "if_exists": "replace"})["files"]

        with ThreadPoolExecutor(max_workers=2) as workers:
            first, second = workers.map(publish, ("first", "second"))
        self.check("two independent writers report one creation and one collision for each new name",
                   [f["name"] for f in first] == [f["name"] for f in second] == [f.name for f in files]
                   and all({a["outcome"], b["outcome"]} == {"created", "delivered_after_collision"}
                           for a, b in zip(first, second)))
        winners = [f for f in first + second if f["outcome"] == "delivered_after_collision"]
        self.check("the destination bytes match the receipt of its last publisher",
                   all(hashlib.sha256((target / f["name"]).read_bytes()).hexdigest() == f["sha256"] for f in winners))
        self.check("both concurrent deliveries cleaned up their staging files", not self.leftovers())

    def confinement(self):
        outside = self.root / "Outside"
        outside.mkdir()
        direct = self.deliver({"ref": "stone", "folder": str(outside)}, expect=False)
        link = self.assets / "Linked"
        subprocess.run(["cmd", "/d", "/c", "mklink", "/J", str(link), str(outside)], check=True, capture_output=True)
        through = self.deliver({"ref": "stone", "folder": str(link)}, expect=False)
        beneath = self.deliver({"ref": "stone", "folder": str(link / "Deeper"), "create_folders": True}, expect=False)
        self.check("folders outside the root, at a junction or beneath one are refused without writing",
                   direct["code"] == through["code"] == beneath["code"] == "path_denied" and not any(outside.iterdir()))
        dots = self.deliver({"ref": "stone", "folder": str(self.assets) + "\\..\\Outside"}, expect=False)
        self.check("dot segments are refused", dots["code"] == "path_denied")
        vault = self.deliver({"ref": "stone", "folder": str(self.vault)}, deliver=[self.root], expect=False)
        self.check("the private vault is never a destination, even inside a delivery root",
                   vault["code"] == "path_denied" and not (self.vault / "stone.obj").exists())
        existing = self.vault / "Existing"
        existing.mkdir()

        def vault_tree():
            return {p.relative_to(self.vault): (hashlib.sha256(p.read_bytes()).digest() if p.is_file() else None)
                    for p in self.vault.rglob("*")}

        original_tree = vault_tree()
        for label, root, folder in (("overlapping root", self.root, self.vault), ("vault root", self.vault, self.vault),
                                    ("root inside the vault", existing, existing),
                                    ("case variant", self.root, self.vault.with_name(self.vault.name.upper()) / "Existing")):
            denied = self.deliver({"ref": "stone", "folder": str(folder / "New" / "Child"), "create_folders": True},
                                  deliver=[root], expect=False)
            self.check(f"denied subfolder creation preserves the entire vault ({label})",
                       denied["code"] == "path_denied" and vault_tree() == original_tree)
        sibling = self.root / (self.vault.name + " artwork") / "New"
        self.deliver({"ref": "stone", "folder": str(sibling), "create_folders": True}, deliver=[self.root])
        self.check("a sibling sharing the vault name prefix can receive new folders and files",
                   (sibling / "stone.obj").is_file() and vault_tree() == original_tree)
        gone = self.root / "Missing Root"
        missing = self.deliver({"ref": "stone", "folder": str(gone)}, deliver=[gone], expect=False)
        self.check("a missing delivery root is reported", missing["code"] == "folder_missing" and not gone.exists())


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe", type=Path)
    parser.add_argument("--evidence", type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="AgentClipboard delivery checks ") as folder:
        suite = Suite(args.exe, Path(folder))
        result = {"tier": "extracted executable folder delivery", "cases": suite.tests}
        try:
            suite.boundaries()
            target, originals = suite.snapshots()
            suite.partial(target, originals)
            suite.images()
            suite.references()
            suite.competing_writers()
            suite.confinement()
            result["status"] = "passed"
        except Exception as error:
            result.update(status="failed", error=str(error))
            raise
        finally:
            result["passed"] = len(suite.tests)
            if args.evidence:
                args.evidence.parent.mkdir(parents=True, exist_ok=True)
                args.evidence.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
            print(json.dumps({k: v for k, v in result.items() if k != "cases"}))


if __name__ == "__main__":
    main()
