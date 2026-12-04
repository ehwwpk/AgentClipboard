"""Run private-vault, cross-process acceptance checks against an extracted agentclip.exe."""
from __future__ import annotations

import argparse
import concurrent.futures
import contextlib
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time
import uuid


class Suite:
    def __init__(self, exe: Path, root: Path):
        self.exe = str(exe.resolve(strict=True))
        self.root = root
        self.vault = root / "private vault"
        self.tests: list[str] = []

    def check(self, label: str, condition: bool) -> None:
        if not condition:
            raise AssertionError(label)
        self.tests.append(label)

    def call(self, tool: str, args=None, *, ws="test", vault=None, expect=True):
        command = [self.exe, "call", tool, "--data-dir", str(vault or self.vault), "--workspace", ws]
        env = dict(os.environ, PATH=str(Path(os.environ["SystemRoot"]) / "System32"),
                   DOTNET_ROOT=str(self.root / "absent runtime"))
        proc = subprocess.run(command, input=json.dumps(args or {}, ensure_ascii=False).encode(),
                              capture_output=True, env=env, timeout=25)
        try:
            receipt = json.loads(proc.stdout)
        except (ValueError, UnicodeError) as error:
            raise AssertionError(f"{tool} did not return one JSON receipt (exit {proc.returncode})") from error
        if expect is not None and bool(receipt.get("ok")) != expect:
            raise AssertionError(f"{tool} unexpected result {receipt.get('code', 'success')}")
        return receipt

    def db(self, vault=None) -> sqlite3.Connection:
        return sqlite3.connect((vault or self.vault) / "vault.sqlite3", timeout=4)

    def races(self):
        data = [{"slot": "Race", "text": f"version {i}"} for i in range(6)]
        with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
            results = list(pool.map(lambda a: self.call("clip_save", a, expect=None), data))
        ids = [r["id"] for r in results if r["ok"]]
        self.check("concurrent first-use migration and single initial binding",
                   len(ids) == 1 and all(r["ok"] or r.get("code") == "slot_conflict" for r in results))
        first = ids[0]
        for a in data:
            a["if_current"] = first
        with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
            results = list(pool.map(lambda a: self.call("clip_save", a, expect=None), data))
        ids = [r["id"] for r in results if r["ok"]]
        self.check("concurrent guarded replacement has one winner",
                   len(ids) == 1 and ids[0] != first and all(r["ok"] or r["current_id"] == ids[0] for r in results))
        self.check("previous immutable value remains available", self.call("clip_read", {"ref": first})["id"] == first)
        args = {"slot": "once", "text": str(uuid.uuid4()), "request_id": str(uuid.uuid4())}
        with concurrent.futures.ThreadPoolExecutor(max_workers=5) as pool:
            results = list(pool.map(lambda _: self.call("clip_save", args), range(5)))
        self.check("concurrent first use of retry key converges on original receipt",
                   len({r["id"] for r in results}) == 1 and sum(r.get("replayed", False) for r in results) == 4)
        replay = self.call("clip_save", dict(reversed(list(args.items()))))
        self.check("canonical object key order replays", replay["id"] == results[0]["id"] and replay["replayed"])
        conflict = self.call("clip_save", dict(args, text="changed"), expect=False)
        self.check("retry key rejects different arguments", conflict["code"] == "request_id_conflict")
        self.call("clip_drop", {"ref": "once"})
        self.call("clip_drop", {"ref": replay["id"]})
        deleted = self.call("clip_save", args)
        self.check("lost-reply replay after deletion is honest", deleted["replayed"] and not deleted["available"])
        other = self.call("clip_save", args, ws="other")
        self.check("same request key scoped to workspace", other["id"] != replay["id"])
        for name, args in [
            ("clip_read", {"ref": first}), ("clip_drop", {"ref": first}),
            ("clip_save", {"from_id": first, "slot": "stolen"}), ("clip_stage", {"ref": first}),
        ]:
            self.check(name + " rejects another workspace's immutable ID",
                       self.call(name, args, ws="other", expect=False)["code"] == "clip_not_found")
        self.call("clip_save", {"from_id": ids[0], "slot": "alias"})
        self.check("idempotent same-ID binding", self.call("clip_save", {"from_id": ids[0], "slot": "ALIAS"})["id"] == ids[0])
        blocked = self.call("clip_drop", {"ref": ids[0]}, expect=False)
        self.check("ID deletion returns attached names", blocked["code"] == "slot_in_use" and blocked["slots"] == ["alias", "race"])
        self.check("stale removal guard rejects", self.call("clip_drop", {"ref": "alias", "if_current": first}, expect=False)["code"] == "slot_conflict")
        partial = self.call("clip_drop", {"ref": "alias", "if_current": ids[0]})
        self.check("detaching alias retains first name", partial["remaining_slots"] == ["race"])

    def privacy_and_pages(self):
        text = "Private-Ω-" + str(uuid.uuid4())
        body = "a" * 16383 + "🌙" + text + "中  "
        key = "r-" + str(uuid.uuid4())
        saved = self.call("clip_save", {"slot": "page", "text": body, "request_id": key})
        page = self.call("clip_read", {"ref": "page", "view": "text", "limit": 16384})
        second = self.call("clip_read", {"ref": "page", "view": "text", "offset": page["next_offset"]})
        self.check("scalar pagination respects UTF-8 byte ceiling and surrogate pair",
                   page["text"] == "a"*16383 and page["next_offset"] == 16383 and second["text"] == "🌙"+text+"中  ")
        portable = json.dumps(saved, ensure_ascii=False) + json.dumps(self.call("clip_list"), ensure_ascii=False)
        self.check("save and list receipts are metadata only", text not in portable and key not in portable)
        secrets = [text.encode(), text.encode("utf-16-le"), key.encode(), key.encode("utf-16-le")]
        for file in self.vault.glob("vault.sqlite3*"):
            raw = file.read_bytes()
            self.check("SQLite payload and request identifier encryption ("+file.suffix+")", all(s not in raw for s in secrets))
        terms = [("text", "PaGe"), ("text", text.lower())]
        for i, (kind, query) in enumerate(terms):
            hits = self.call("clip_list", {"query": query, "kind": kind})
            self.check(["search matches label case-insensitively", "search matches encrypted text case-insensitively"][i],
                       any(item["id"] == saved["id"] for item in hits["items"]))
        for i in range(30):
            self.call("clip_save", {"text": f"ordinary {i}"}, ws="sparse")
        with contextlib.closing(self.db()) as c, c:
            # Put the sole match at the oldest position by naming an existing item.
            k = c.execute("SELECT min(k) FROM clips WHERE workspace='sparse'").fetchone()[0]
            chosen = c.execute("SELECT id FROM clips WHERE k=?", (k,)).fetchone()[0]
        self.call("clip_save", {"slot": "needle", "from_id": chosen}, ws="sparse")
        query = {"scope": "all", "query": "needle", "limit": 1}
        first = self.call("clip_list", query, ws="sparse")
        last = self.call("clip_list", dict(query, cursor=first["next_cursor"]), ws="sparse")
        self.check("empty sparse page advertises progress to later match",
                   not first["items"] and [x["id"] for x in last["items"]] == [chosen]
                   and first["scanned"] < first["candidates"] and not first["search_complete"]
                   and last["scanned"] == last["candidates"] and last["search_complete"])
        invalid = self.call("clip_list", dict(query, cursor=first["next_cursor"]), ws="other", expect=False)
        changed = self.call("clip_list", dict(query, query="different", cursor=first["next_cursor"]), ws="sparse", expect=False)
        self.check("cursor cannot cross workspace or filters", invalid["code"] == changed["code"] == "invalid_cursor")
        with contextlib.closing(self.db()) as c, c:
            c.execute("UPDATE parts SET value=x'0102' WHERE k=(SELECT k FROM clips WHERE id=?) AND kind='text'",(saved["id"],))
        self.check("metadata does not decrypt damaged payload", self.call("clip_read", {"ref":"page"})["id"] == saved["id"])
        self.check("label match avoids damaged text decrypt", len(self.call("clip_list", {"prefix":"page", "query":"PAGE"})["items"]) == 1)
        self.check("explicit payload read reports DPAPI failure", self.call("clip_read", {"ref":"page","view":"text"}, expect=False)["code"] == "key_unavailable")

    def slot_history(self):
        ws = "history"
        ids = [self.call("clip_save", {"slot": "rock", "text": f"rock v{i}", "replace": True}, ws=ws)["id"] for i in range(3)]
        items = self.call("clip_list", {"slot": "Rock"}, ws=ws)["items"]
        self.check("slot history lists every binding newest first with one current version",
                   [x["id"] for x in items] == ids[::-1] and [x["current"] for x in items] == [True, False, False]
                   and all("bound_at" in x for x in items) and "unbound_at" not in items[0]
                   and all("unbound_at" in x for x in items[1:]))
        restored = self.call("clip_save", {"slot": "rock", "from_id": ids[0], "replace": True}, ws=ws)
        after = self.call("clip_list", {"slot": "rock"}, ws=ws)["items"]
        self.check("restoring an earlier version rebinds it and records the rollback",
                   restored["id"] == ids[0] and restored["previous_id"] == ids[2] and len(after) == 4
                   and after[0]["id"] == ids[0] and after[0]["current"] and not any(x["current"] for x in after[1:]))
        first = self.call("clip_list", {"slot": "rock", "limit": 2}, ws=ws)
        rest = self.call("clip_list", {"slot": "rock", "limit": 2, "cursor": first["next_cursor"]}, ws=ws)
        self.check("slot history pages with a cursor",
                   [x["id"] for x in first["items"] + rest["items"]] == [x["id"] for x in after] and "next_cursor" not in rest)
        crossed = self.call("clip_list", {"slot": "tree", "cursor": first["next_cursor"]}, ws=ws, expect=False)
        plain = self.call("clip_list", {"cursor": first["next_cursor"]}, ws=ws, expect=False)
        self.check("a history cursor is refused for another slot and for a plain listing",
                   crossed["code"] == plain["code"] == "invalid_cursor")
        mixed = self.call("clip_list", {"slot": "rock", "query": "rock"}, ws=ws, expect=False)
        self.check("slot history rejects listing filters and names the field",
                   mixed["code"] == "invalid_argument" and mixed["field"] == "query")
        self.check("slot history is scoped to its workspace", self.call("clip_list", {"slot": "rock"}, ws="other")["items"] == [])
        legacy = self.call("clip_save", {"slot": "tree", "text": "tree v1"}, ws=ws)["id"]
        with contextlib.closing(self.db()) as c, c:
            # Bindings written by 1.1.0 and earlier have no history row.
            c.execute("DELETE FROM slot_history WHERE workspace=? AND name='tree'", (ws,))
        newer = self.call("clip_save", {"slot": "tree", "text": "tree v2", "replace": True}, ws=ws)["id"]
        items = self.call("clip_list", {"slot": "tree"}, ws=ws)["items"]
        self.check("a binding made by an earlier release is recorded when it is displaced",
                   [x["id"] for x in items] == [newer, legacy] and "bound_at" not in items[1] and "unbound_at" in items[1])
        self.call("clip_drop", {"ref": "tree"}, ws=ws)
        items = self.call("clip_list", {"slot": "tree"}, ws=ws)["items"]
        self.check("detaching a slot closes its open version",
                   len(items) == 2 and not any(x["current"] for x in items) and all("unbound_at" in x for x in items))
        self.call("clip_drop", {"ref": newer}, ws=ws)
        self.check("deleting a clip removes it from slot history",
                   [x["id"] for x in self.call("clip_list", {"slot": "tree"}, ws=ws)["items"]] == [legacy])
        with contextlib.closing(self.db()) as c, c:
            c.execute("UPDATE clips SET unbound_since=1 WHERE id=?", (legacy,))
        self.check("expired versions leave slot history", self.call("clip_list", {"slot": "tree"}, ws=ws)["items"] == [])
        with contextlib.closing(self.db()) as c:
            version = c.execute("PRAGMA user_version").fetchone()[0]
            cascades = [row for row in c.execute("PRAGMA foreign_key_list(slot_history)") if row[2] == "clips" and row[6] == "CASCADE"]
        self.check("slot history keeps schema version 1 for older clients and cascades with clips",
                   version == 1 and len(cascades) == 2)

    def quotas(self):
        vault = self.root / "quota"
        pinned = self.call("clip_save", {"slot":"pin","text":"0123456789"},vault=vault)["id"]
        (vault/"config.json").write_text(json.dumps({"version":1,"max_history_entries":2,"max_vault_bytes":80}))
        hist = [self.call("clip_save",{"text":"abc"+str(i)},vault=vault)["id"] for i in range(3)]
        self.check("count budget evicts oldest anonymous capture", self.call("clip_read",{"ref":hist[0]},vault=vault,expect=False)["code"]=="clip_not_found")
        self.check("named slot survives history eviction", self.call("clip_read",{"ref":"pin"},vault=vault)["id"]==pinned)
        self.call("clip_save",{"slot":"second","text":"1"*22},vault=vault)
        full = self.call("clip_save",{"slot":"third","text":"2"*10},vault=vault,expect=False)
        self.check("named quota failure keeps existing binding and rolls back attempted insert",
                   full["code"]=="quota_exceeded" and self.call("clip_read",{"ref":"third"},vault=vault,expect=False)["code"]=="clip_not_found")
        retained = self.call("clip_list",{"scope":"history"},vault=vault)["items"]
        if retained:
            oid = retained[-1]["id"]
            with contextlib.closing(self.db(vault)) as c,c:
                c.execute("UPDATE clips SET unbound_since=1 WHERE id=?",(oid,))
            self.check("unnamed expiry enforced without intervening writer",self.call("clip_read",{"ref":oid},vault=vault,expect=False)["code"]=="clip_not_found")
            self.call("clip_drop",{"ref":"second"},vault=vault)
            with contextlib.closing(self.db(vault)) as c:
                self.check("expired data removed on mutation",not c.execute("SELECT 1 FROM clips WHERE id=?",(oid,)).fetchone())
        before = self.call("clip_read",{"ref":"pin"},vault=vault)
        with contextlib.closing(self.db(vault)) as lock:
            lock.execute("BEGIN IMMEDIATE")
            blocked = self.call("clip_save",{"text":"x"},vault=vault,expect=False)
            self.check("held writer lock produces bounded storage_busy",blocked["code"]=="storage_busy" and blocked["retryable"])
            lock.rollback()
        self.check("locked transaction preserves slot",self.call("clip_read",{"ref":"pin"},vault=vault)["id"]==before["id"])

    def recovery(self):
        vault = self.root / "recover"
        saved=self.call("clip_save",{"slot":"safe","text":"safe fixture"},vault=vault)
        with contextlib.closing(self.db(vault)) as c:
            assert c.execute("PRAGMA journal_mode=DELETE").fetchone() == ("delete",)
        assert self.call("clip_read",{"ref":"safe"},vault=vault)["id"] == saved["id"]
        with contextlib.closing(self.db(vault)) as reader:
            assert reader.execute("PRAGMA journal_mode").fetchone() == ("wal",)
            reader.execute("BEGIN")
            prior = reader.execute("SELECT count(*) FROM slots").fetchone()
            self.call("clip_save",{"slot":"parallel","text":"another process"},vault=vault)
            assert reader.execute("SELECT count(*) FROM slots").fetchone() == prior
            reader.rollback()
            self.check("existing vault migrates to WAL and an active reader permits a separate writer",
                       reader.execute("SELECT count(*) FROM slots").fetchone()[0] == prior[0] + 1)
        self.call("clip_drop", {"ref":"parallel","purge":True}, vault=vault)
        code=("import sqlite3,sys,time; c=sqlite3.connect(sys.argv[1]); c.execute('BEGIN IMMEDIATE'); "
              "c.execute(\"DELETE FROM slots WHERE name='safe'\"); print('ready',flush=True); time.sleep(45)")
        with subprocess.Popen([sys.executable,"-c",code,str(vault/"vault.sqlite3")],stdout=subprocess.PIPE,text=True) as child:
            try:
                assert child.stdout.readline().strip()=="ready"
            finally:
                child.kill()
                child.wait(timeout=5)
        self.check("killed SQLite writer leaves committed slot intact",self.call("clip_read",{"ref":"safe"},vault=vault)["id"]==saved["id"])
        with contextlib.closing(self.db(vault)) as c,c:
            c.execute("PRAGMA user_version=999")
        future = self.call("clip_read",{"ref":"safe"},vault=vault,expect=False)
        with contextlib.closing(self.db(vault)) as c,c:
            self.check("future schema rejected intact",future["code"]=="vault_version" and c.execute("PRAGMA user_version").fetchone()[0]==999)
            c.execute("PRAGMA user_version=1")
            c.execute("UPDATE settings SET value=x'010203' WHERE name='auth_key'")
        self.check("bad key fails closed", self.call("clip_read",{"ref":"safe"},vault=vault,expect=False)["code"]=="key_unavailable")
        with contextlib.closing(self.db(vault)) as c:
            self.check("key failure preserves existing payload records",c.execute("SELECT count(*) FROM parts").fetchone()[0]==1)
        if (self.vault/"vault.sqlite3").exists():
            with contextlib.closing(self.db()) as c:
                self.check("SQLite integrity and foreign keys",c.execute("PRAGMA integrity_check").fetchone()==("ok",)
                           and not c.execute("PRAGMA foreign_key_check").fetchall())


def main():
    ap=argparse.ArgumentParser(description=__doc__)
    ap.add_argument("exe",type=Path)
    ap.add_argument("--evidence",type=Path)
    args=ap.parse_args()
    with tempfile.TemporaryDirectory(prefix="AgentClipboard storage checks ") as folder:
        suite=Suite(args.exe,Path(folder))
        result={"tier":"extracted cross-process vault","cases":suite.tests}
        try:
            for run in [suite.races,suite.privacy_and_pages,suite.slot_history,suite.quotas,suite.recovery]:
                run()
            result["status"]="passed"
        except Exception as error:
            result.update(status="failed",error=str(error))
            raise
        finally:
            result["passed"]=len(suite.tests)
            if args.evidence:
                args.evidence.parent.mkdir(parents=True,exist_ok=True)
                args.evidence.write_text(json.dumps(result,indent=2)+"\n",encoding="utf-8")
            print(json.dumps({k:v for k,v in result.items() if k!="cases"}))


if __name__=="__main__":
    main()
