"""Run against a private Windows window station with the independent Python MCP SDK."""
import argparse
import asyncio
import base64
import datetime as dt
import hashlib
import importlib.metadata
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import time
import uuid

from jsonschema import Draft202012Validator, Draft7Validator
from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client
from PIL import Image
import psutil
import win32api
import win32con
import win32security

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "native"))
from witness import Witness, Process, files as file_drop, text, private_desktop, seq as native_sequence
from wire import Pipe

EXPECTED = {"clip_save","clip_stage","clip_deliver","clip_list","clip_read","clip_drop","clip_status"}
MODERN = "2026-07-28"
META = {"io.modelcontextprotocol/protocolVersion":MODERN,
        "io.modelcontextprotocol/clientInfo":{"name":"fixture","version":"1.0"},
        "io.modelcontextprotocol/clientCapabilities":{}}


def token_level(process_handle):
    access = win32security.OpenProcessToken(process_handle, win32con.TOKEN_QUERY)
    try:
        elevated = win32security.GetTokenInformation(access, win32security.TokenElevation)
        level, _ = win32security.GetTokenInformation(access, win32security.TokenIntegrityLevel)
        return {"elevated": bool(elevated), "integrity_rid": level.GetSubAuthority(level.GetSubAuthorityCount()-1)}
    finally:
        access.Close()


class Contract:
    def __init__(self, exe, base, compare_host_token):
        self.exe = exe.resolve(strict=True)
        self.base = base
        self.compare_host_token = compare_host_token
        self.vault = base / "private vault"
        self.deliveries = base / "Game Assets"
        self.argv = [str(self.exe),"serve","--workspace","contract-test","--data-dir",str(self.vault),
                     "--deliver-root",str(self.deliveries)]
        self.witness = Witness()
        self.passed = []
        self.details = {}
        self.calls = 0
        self.marks = {}

    def check(self,label,condition):
        if not condition:
            raise AssertionError(label)
        self.passed.append(label)
        print("PASS", label, flush=True)

    def validate(self, tool, args, result, error=None):
        schema = self.schemas[tool]
        if error is None:
            Draft202012Validator(schema.inputSchema).validate(args)
        obj = result.structuredContent
        assert isinstance(obj, dict) and bool(result.isError) == (error is not None) and obj["ok"] == (error is None)
        if error:
            assert obj["code"] == error and isinstance(obj["retryable"],bool) and all(isinstance(obj[k],str) and obj[k] for k in ("message","next"))
        Draft202012Validator(schema.outputSchema).validate(obj)
        texts = [b.text for b in result.content if b.type == "text"]
        assert len(texts) == 1 and json.loads(texts[0]) == obj and "\n" not in texts[0]
        def strings(node):
            if isinstance(node,str): yield node.casefold()
            elif isinstance(node,dict):
                for value in node.values(): yield from strings(value)
            elif isinstance(node,list):
                for value in node: yield from strings(value)
        assert all(str(self.base).casefold() not in value for value in strings(obj))
        self.calls += 1
        return obj

    async def run_sdk(self):
        # Independent, unfaked cross-station check: cut a token from a CLI started
        # with an explicit lpDesktop. Passing it with no copy must fail unchanged
        # before the SDK server is allowed to request any clipboard payload.
        self.witness.publish([(13,text("pair-" + uuid.uuid4().hex))])
        source_seq = native_sequence()
        result = Process([self.exe,"doctor","--json","--data-dir",self.vault]).result()
        token = json.loads(result[1])["sequence"]
        self.check("doctor preserves the external clipboard sequence", bool(token) and source_seq == native_sequence())
        params = StdioServerParameters(command=str(self.exe), args=self.argv[1:],
                                       env={"AGENTCLIP_TEST_STATION":os.environ["AGENTCLIP_TEST_STATION"],
                                            "PATH":str(self.base / "empty executable path")})
        with tempfile.TemporaryFile(mode="w+", encoding="utf-8") as logs:
            async with stdio_client(params,errlog=logs) as (recv,send):
                async with ClientSession(recv,send,read_timeout_seconds=dt.timedelta(seconds=15)) as client:
                    hello = await client.initialize()
                    self.details["python_sdk_version"] = importlib.metadata.version("mcp")
                    self.details["python_sdk_protocol"] = hello.protocolVersion
                    self.check("independent Python SDK negotiated a supported handshake", hello.protocolVersion == "2025-11-25")
                    self.check("server instructions teach save, stage and external paste", all(s in (hello.instructions or "") for s in ("clip_save","clip_stage","UI driver")))
                    tools = (await client.list_tools()).tools
                    self.schemas = {t.name:t for t in tools}
                    self.check("exactly seven documented tools", {t.name for t in tools} == EXPECTED and len(tools)==7)
                    for t in tools:
                        for schema in (t.inputSchema, t.outputSchema):
                            assert isinstance(schema,dict) and schema["type"] == "object"
                            Draft202012Validator.check_schema(schema)
                            Draft7Validator.check_schema(schema)
                        assert not t.inputSchema["additionalProperties"]
                        assert bool(t.annotations.readOnlyHint) == (t.name in {"clip_list","clip_read","clip_status"})
                    self.check("all input and output schemas validate in both dialects", True)
                    self.check("server startup and discovery preserve native clipboard", source_seq == native_sequence())
                    async def call(name,args,error=None):
                        obj = await client.call_tool(name,args)
                        return self.validate(name,args,obj,error)
                    phrase = "setup-check-" + uuid.uuid4().hex
                    fresh = await call("clip_save", {"text": phrase})
                    try:
                        readback = await call("clip_read", {"ref": fresh["id"], "view": "text"})
                        assert readback["text"] == phrase
                    finally:
                        await call("clip_drop", {"ref": fresh["id"]})
                    self.check("agent setup text round-trip preserves the current clipboard", source_seq == native_sequence())
                    create = await call("clip_save", {"slot":"api_review","text":"one","replace":None,"request_id":"null-test"})
                    replay = await call("clip_save", {"slot":"api_review","text":"one","request_id":"null-test"})
                    assert replay["replayed"] and replay["id"] == create["id"]
                    conflict = await call("clip_save", {"slot":"api_review","after_sequence":token,"wait_ms":0}, "slot_conflict")
                    assert conflict["current_id"] == create["id"]
                    change = await call("clip_save", {"slot":"api_review","text":"two","replace":True})
                    assert change["previous_id"] == create["id"]
                    await call("clip_save", {"slot":"another_name","from_id":change["id"]})
                    detached = await call("clip_drop", {"ref":"api_review","purge":True})
                    assert detached["state"] == "detached" and detached["remaining_slots"] == ["another_name"]
                    removed = await call("clip_drop", {"ref":"another_name","purge":True,"if_current":change["id"]})
                    assert removed["state"] == "deleted"
                    await call("clip_read", {"ref":change["id"]}, "clip_not_found")
                    await call("clip_drop", {"ref":create["id"]})
                    for tool, args, field in [
                        ("clip_save", {"wait_ms":10}, "wait_ms"),
                        ("clip_save", {"slot":"a","text":"x","files":["unused"]}, "files"),
                        ("clip_save", {"text":"x","replace":True}, "replace"),
                        ("clip_save", {"slot":"a","replace":True,"if_current":create["id"]}, "replace"),
                        ("clip_read", {"ref":"a","offset":1}, "offset"),
                        ("clip_read", {"ref":None}, "ref"),
                        ("clip_save", {"unexpected":None}, "unexpected"),
                    ]:
                        assert not Draft202012Validator(self.schemas[tool].inputSchema).is_valid(args)
                        fault = await call(tool,args,"invalid_argument")
                        assert fault["field"] == field and field in fault["message"], fault
                    self.check("single-call overwrite and purge, aliases, early conflict, nullable replay and schema dependencies", True)
                    await call("clip_save",{"after_sequence":token,"wait_ms":0},"clipboard_unchanged")
                    self.check("SDK server and the independent fixture share one private station", True)

                    child = next(p for p in psutil.Process().children(recursive=True)
                                 if p.name().casefold() == self.exe.name.casefold())
                    process_handle=win32api.OpenProcess(win32con.PROCESS_QUERY_LIMITED_INFORMATION,False,child.pid)
                    try:
                        token = token_level(process_handle)
                    finally: process_handle.Close()
                    self.details["server_token"] = token
                    if self.compare_host_token:
                        self.check("server inherits the CI host's elevation and integrity level",
                                   token == token_level(win32api.GetCurrentProcess()))
                    else:
                        self.check("packaged server runs with non-elevated standard user rights",
                                   not token["elevated"] and token["integrity_rid"] <= 0x2000)
                    runtime_modules={"coreclr.dll","hostfxr.dll","hostpolicy.dll"}
                    loaded={Path(m.path).name.lower():Path(m.path).resolve() for m in child.memory_maps()
                            if Path(m.path).name.lower() in runtime_modules}
                    self.check("all CLR host libraries load from the portable directory",
                               set(loaded)==runtime_modules and all(path.parent==self.exe.parent for path in loaded.values()))
                    stop = threading.Event()
                    observations = {"samples":0,"endpoints":0,"remote_endpoints":0,"listener_samples":0}
                    def monitor():
                        while not stop.is_set():
                            try:
                                sockets = child.net_connections(kind="inet")
                                observations["samples"] += 1
                                observations["endpoints"] += len(sockets)
                                observations["remote_endpoints"] += sum(bool(s.raddr) for s in sockets)
                                observations["listener_samples"] += sum(s.status == psutil.CONN_LISTEN for s in sockets)
                            except psutil.NoSuchProcess:
                                break
                            stop.wait(.025)
                    sampling = threading.Thread(target=monitor,daemon=True)
                    sampling.start()
                    try:
                        await call("clip_status",{})
                        await call("clip_status",{"unknown":1},"invalid_argument")
                        self.check("domain errors carry isError, structured code and matching text fallback", True)
                        pixels = Image.new("RGBA",(512,320),(152,67,81,128))
                        pixels.putpixel((0,0),(12,55,84,0))
                        pixels.putpixel((511,319),(245,208,61,255))
                        with io.BytesIO() as buf:
                            pixels.save(buf,format="PNG")
                            png = buf.getvalue()
                        self.witness.publish([("PNG",png)])
                        image = await call("clip_save",{"slot":"stone_albedo"})
                        self.check("README image capture returns dimensions without image bytes", image["width"]==512 and image["height"]==320 and len(json.dumps(image))<1024)
                        # The README promises two independently addressable textures.
                        with io.BytesIO() as other:
                            Image.new("RGB", (512,320), (128,128,255)).save(other,format="PNG")
                            normal_png = other.getvalue()
                        self.witness.publish([("PNG",normal_png)])
                        normal = await call("clip_save",{"slot":"stone_normal"})
                        assert normal["id"] != image["id"]
                        self.witness.publish([(13,text("Unicode fixture 雪 🎨\r\n  "))])
                        prompt = await call("clip_save",{"slot":"generation_prompt"})
                        selected = [self.base/"one source.bin", self.base/"二号.bin"]
                        for i,path in enumerate(selected):
                            path.write_bytes(bytes([i,0,255-i]))
                        self.witness.publish([(15,file_drop(selected))])
                        meshes = await call("clip_save",{"slot":"mesh_files"})
                        self.check("README ordinary saves accept just a slot name", meshes["file_count"]==2 and prompt["kinds"]==["text"])
                        self.witness.publish([(13,text("unrelated"))])
                        for ref in ("mesh_files","stone_albedo","generation_prompt","stone_albedo"):
                            receipt = await call("clip_stage",{"ref":ref})
                            assert receipt["state"]=="staged" and len(json.dumps(receipt))<1024
                            if ref=="mesh_files":
                                delivered = self.witness.files()
                                assert len(delivered) == len(selected) and all(actual.samefile(original)
                                    for actual, original in zip(delivered, selected))
                            elif ref=="generation_prompt":
                                assert self.witness.edit_paste()=="Unicode fixture 雪 🎨\r\n  "
                            else:
                                assert self.witness.read("PNG")[:len(png)] == png
                        self.marks["original_png_sha256"] = hashlib.sha256(png).hexdigest()
                        self.check("README stage received ordered files, PNG, Unicode, and PNG again", True)
                        self.deliveries.mkdir()
                        delivery = await call("clip_deliver",{"ref":"mesh_files","folder":str(self.deliveries)})
                        self.check("clip_deliver writes saved files into a delivery root and returns no local path",
                                   [f["name"] for f in delivery["files"]] == [p.name for p in selected]
                                   and all((self.deliveries/p.name).read_bytes() == p.read_bytes() for p in selected))
                        self.check("new delivery receipts report creation", all(f["outcome"] == "created" for f in delivery["files"]))
                        repeated = await call("clip_deliver",{"ref":"mesh_files","folder":str(self.deliveries),"if_exists":"replace"})
                        self.check("repeated delivery reports a collision for each published file",
                                   all(f["outcome"] == "delivered_after_collision" for f in repeated["files"]))
                        await call("clip_stage",{"ref":"stone_normal"})
                        self.check("a second same-size named texture stages its own original PNG",
                                   self.witness.read("PNG")[:len(normal_png)]==normal_png)
                        await call("clip_save",{"slot":"stone_tinted","from_id":image["id"]})
                        await call("clip_save",{"slot":"generation_prompt","text":"replacement"},"slot_conflict")
                        replaced=await call("clip_save",{"slot":"generation_prompt","text":"replacement","if_current":prompt["id"]})
                        self.check("replacement using current immutable ID", replaced["id"]!=prompt["id"])
                        await call("clip_read",{"ref":"generation_prompt"})
                        page=await call("clip_list",{"prefix":"stone"})
                        assert len(page["items"])>=1
                        prev=await client.call_tool("clip_read",{"ref":"stone_albedo","view":"thumbnail"})
                        meta=self.validate("clip_read",{"ref":"stone_albedo","view":"thumbnail"},prev)
                        images=[v for v in prev.content if v.type=="image"]
                        assert len(images)==1 and images[0].mimeType=="image/png"
                        reduced=base64.b64decode(images[0].data,validate=True)
                        with Image.open(io.BytesIO(reduced)) as preview:
                            preview.load()
                            assert max(preview.size)<=256 and preview.size != (512,320)
                        assert meta["bytes"]==len(reduced)<=128*1024 and images[0].data not in json.dumps(meta)
                        self.check("preview is a single bounded real MCP image without duplicated base64", True)
                        await call("clip_drop",{"ref":"stone_tinted"})
                        await call("clip_drop",{"ref":image["id"]},"slot_in_use")
                        self.check("all seven services return schema-valid structured success and compact JSON fallback", True)
                        self.check("portable executable served SDK with no runtime or SDK on PATH", True)
                    finally:
                        stop.set()
                        sampling.join(timeout=4)
                    self.check("no TCP listener, remote endpoint or UDP binding observed during ordinary use",
                               observations["samples"]>0 and observations["endpoints"]==0)
                    self.details["network_sampling"] = observations
            logs.seek(0)
            self.check("SDK server stderr empty after ordinary use", logs.read()=="")
        self.details["validated_tool_results"] = self.calls

    def run_wire(self):
        wire = Pipe(self.argv)
        try:
            discovery=wire.ask("server/discover",{"_meta":META})["result"]
            self.details["modern_protocol"] = MODERN
            assert MODERN in discovery["supportedVersions"]
            self.check("current stateless MCP discovery without initialize handshake", "tools" in discovery["capabilities"])
            modern=wire.ask("tools/list",{"_meta":META})["result"]
            self.check("current revision lists all seven tools", {t["name"] for t in modern["tools"]}==EXPECTED)
            status=wire.ask("tools/call",{"_meta":META,"name":"clip_status","arguments":{}})["result"]["structuredContent"]
            self.check("current revision invokes real structured tools", status["ok"] and status["workspace"]=="contract-test")
            # Fresh process sees the immutable slot saved by the prior SDK server.
            got=wire.ask("tools/call",{"_meta":META,"name":"clip_read","arguments":{"ref":"stone_albedo"}})["result"]
            self.check("another transport process resolves retained PNG metadata", got["structuredContent"]["width"]==512)
            watching=wire.request("tools/call",{"_meta":META,"name":"clip_save","arguments":{"slot":"cancelled_fixture",
                "after_sequence":status["sequence"],"wait_ms":4900}})
            responsive=wire.ask("tools/call",{"_meta":META,"name":"clip_status","arguments":{}})
            assert responsive["result"]["structuredContent"]["ok"]
            try:
                wire.receive(watching, timeout=.12)
            except TimeoutError:
                self.check("metadata remains available while a clipboard capture waits", True)
            else:
                raise AssertionError("The pending capture finished before its cancellation test")
            wire.notify("notifications/cancelled",{"requestId":watching,"reason":"fixture cancellation"})
            # A changed clipboard can satisfy the wait. A properly cancelled call
            # must never create a persistent entry even after that change arrives.
            time.sleep(.15)
            self.witness.publish([(13,text("after cancelled request"))])
            time.sleep(.15)
            lookup=wire.ask("tools/call",{"_meta":META,"name":"clip_read","arguments":{"ref":"cancelled_fixture"}})["result"]
            self.check("cancelled MCP request cannot save a later clipboard payload", lookup["isError"] and lookup["structuredContent"]["code"]=="clip_not_found")
        finally:
            code=wire.shutdown()
        self.check("current transport EOF cleanly releases the server", code==0 and wire.invalid==0 and wire.lines>=5 and not wire.errors)
        lite = Pipe([*self.argv,"--profile","lite"])
        try:
            catalog = lite.ask("tools/list",{"_meta":META})["result"]["tools"]
            assert {t["name"] for t in catalog} == {"clip_save","clip_stage","clip_list"}
            def lite_call(tool, args):
                return lite.ask("tools/call",{"_meta":META,"name":tool,"arguments":args})["result"]["structuredContent"]
            self.witness.publish([(13,text("first"))])
            first = lite_call("clip_save",{"slot":"lite_check"})
            self.witness.publish([(13,text("second"))])
            second = lite_call("clip_save",{"slot":"lite_check"})
            assert second["previous_id"] == first["id"]
            assert lite_call("clip_stage",{"ref":"lite_check"})["ok"] and self.witness.edit_paste() == "second"
            assert lite_call("clip_save",{"slot":"lite_check","text":"unused"})["field"] == "text"
            assert not lite_call("clip_drop",{"ref":"lite_check"})["ok"]
            self.check("lite lists and enforces three tools and replaces a named clipboard in one call", True)
        finally:
            lite.shutdown()
        old=Pipe(self.argv)
        try:
            rev="2025-03-26"
            init=old.ask("initialize",{"protocolVersion":rev,"capabilities":{},"clientInfo":{"name":"legacy-fixture","version":"1"}})
            assert init["result"]["protocolVersion"]==rev
            old.notify("notifications/initialized",{})
            catalog=old.ask("tools/list",{})["result"]
            assert {v["name"] for v in catalog["tools"]}==EXPECTED
            error=old.ask("tools/call",{"name":"clip_stage","arguments":{"ref":"no_such_slot"}})["result"]
            self.details["legacy_protocol"]=rev
            self.check("legacy 2025-03-26 client discovers and reads text-fallback domain errors",
                       error["isError"] and json.loads(error["content"][0]["text"])["code"]=="clip_not_found")
        finally:
            code=old.shutdown()
        self.check("legacy stdout is only JSON-RPC and stderr stays empty at EOF", code==0 and old.invalid==0 and not old.errors)


def main():
    p=argparse.ArgumentParser()
    p.add_argument("exe",type=Path)
    p.add_argument("--report",type=Path)
    p.add_argument("--compare-host-token",action="store_true",
                   help="Check token inheritance on a CI host that runs elevated. Release checks require a standard user.")
    args=p.parse_args()
    private_desktop()
    with tempfile.TemporaryDirectory(prefix="AgentClip contract fixtures ") as temp:
        c=Contract(args.exe,Path(temp).resolve(),args.compare_host_token)
        try:
            asyncio.run(c.run_sdk())
            c.run_wire()
        finally:
            c.witness.close()
        report={"tier":"mcp-contract","passed":len(c.passed),"failed":0,"checks":c.passed,
                "executable_sha256":hashlib.sha256(c.exe.read_bytes()).hexdigest(),
                "managed_assembly_sha256":hashlib.sha256(c.exe.with_suffix(".dll").read_bytes()).hexdigest(),
                "executable_path_contains_spaces":" " in str(c.exe),**c.details,**c.marks}
    if args.report: args.report.write_text(json.dumps(report,indent=2)+"\n",encoding="utf-8")
    print(f"{len(c.passed)} passed, 0 failed",flush=True)


if __name__=="__main__": main()
