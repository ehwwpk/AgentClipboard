"""Run the release under a disposable AppContainer with zero network capabilities.

The only ACL grant is read/execute for one new package SID on a test-only release
copy. The test deletes its own package profile at exit. It does not touch network
settings, existing package profiles, the user's clipboard, or client registration.
Development dependency: Python 3 + pywin32.
"""
import argparse
import contextlib
import ctypes as c
from ctypes import wintypes as w
import hashlib
import json
import msvcrt
import os
import platform
import importlib.metadata
from pathlib import Path
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
import uuid

import win32api
import win32con
import win32process
import win32security

k = c.WinDLL("kernel32", use_last_error=True)
a = c.WinDLL("advapi32", use_last_error=True)
u = c.WinDLL("userenv", use_last_error=True)
ole = c.OleDLL("ole32")


def api(lib, name, result, *params):
    fn = getattr(lib, name)
    fn.restype, fn.argtypes = result, params
    return fn


P, H, D, Z = c.c_void_p, w.HANDLE, w.DWORD, c.c_size_t
make_profile = api(u, "CreateAppContainerProfile", c.c_long, w.LPCWSTR,w.LPCWSTR,w.LPCWSTR,P,D,c.POINTER(P))
delete_profile = api(u, "DeleteAppContainerProfile", c.c_long, w.LPCWSTR)
get_folder = api(u, "GetAppContainerFolderPath", c.c_long, w.LPCWSTR, c.POINTER(P))
free_sid = api(a, "FreeSid", P, P)
to_string = api(a, "ConvertSidToStringSidW", w.BOOL, P, c.POINTER(P))
local_free = api(k, "LocalFree", H, H)
co_free = api(ole,"CoTaskMemFree",None,P)
init_attr = api(k,"InitializeProcThreadAttributeList",w.BOOL,P,D,D,c.POINTER(Z))
update_attr = api(k,"UpdateProcThreadAttribute",w.BOOL,P,D,Z,P,Z,P,c.POINTER(Z))
delete_attr = api(k,"DeleteProcThreadAttributeList",None,P)
close_handle = api(k,"CloseHandle",w.BOOL,H)
terminate = api(k,"TerminateProcess",w.BOOL,H,w.UINT)
wait = api(k,"WaitForSingleObject",D,H,D)
get_exit = api(k,"GetExitCodeProcess",w.BOOL,H,c.POINTER(D))
open_token = api(a,"OpenProcessToken",w.BOOL,H,D,c.POINTER(H))
token_info = api(a,"GetTokenInformation",w.BOOL,H,c.c_int,P,D,c.POINTER(D))

class Capabilities(c.Structure):
    _fields_ = [("sid",P),("groups",P),("count",D),("reserved",D)]

class Startup(c.Structure):
    _fields_ = [("cb",D),("reserved",P),("desktop",P),("title",P),
                ("x",D),("y",D),("cx",D),("cy",D),("xc",D),("yc",D),("fill",D),
                ("flags",D),("show",w.WORD),("reservedSize",w.WORD),("reservedBytes",P),
                ("stdin",H),("stdout",H),("stderr",H),("attrs",P)]

class ProcessInfo(c.Structure):
    _fields_ = [("process",H),("thread",H),("pid",D),("tid",D)]

create = api(k, "CreateProcessW", w.BOOL, w.LPCWSTR,w.LPWSTR,P,P,w.BOOL,D,P,w.LPCWSTR,c.POINTER(Startup),c.POINTER(ProcessInfo))


def checked(value):
    if not value: raise c.WinError(c.get_last_error())
    return value


def hr(value):
    if value < 0: raise OSError(f"Windows returned HRESULT 0x{value & 0xffffffff:08x}")


def sid_string(sid):
    data = P()
    checked(to_string(sid, c.byref(data)))
    try: return c.wstring_at(data)
    finally: local_free(data)


@contextlib.contextmanager
def profile():
    name = "CopyBuddy.OfflineTest." + uuid.uuid4().hex
    sid = P()
    hr(make_profile(name, "AgentClipboard offline verification", "Temporary zero-capability test profile", None, 0, c.byref(sid)))
    try:
        sid_text = sid_string(sid)
        path = P()
        hr(get_folder(sid_text, c.byref(path)))
        try: folder = Path(c.wstring_at(path))
        finally: co_free(path)
        yield sid, sid_text, folder
    finally:
        free_sid(sid)
        hr(delete_profile(name))


def allow_read_execute(path, sid):
    descriptor = win32security.GetNamedSecurityInfo(str(path), win32security.SE_FILE_OBJECT, win32security.DACL_SECURITY_INFORMATION)
    acl = descriptor.GetSecurityDescriptorDacl()
    acl.AddAccessAllowedAceEx(win32security.ACL_REVISION,
        win32con.OBJECT_INHERIT_ACE | win32con.CONTAINER_INHERIT_ACE,
        0x1200a9, win32security.ConvertStringSidToSid(sid))
    win32security.SetNamedSecurityInfo(str(path), win32security.SE_FILE_OBJECT, win32security.DACL_SECURITY_INFORMATION,None,None,acl,None)


def isolation(process, expected_sid):
    token = H()
    checked(open_token(process, 8, c.byref(token)))
    def query(kind):
        length = D()
        token_info(token, kind, None, 0, c.byref(length))
        data = c.create_string_buffer(length.value)
        checked(token_info(token, kind, data, length, c.byref(length)))
        return data
    try:
        # TOKEN_INFORMATION_CLASS: TokenIsAppContainer = 29, TokenCapabilities = 30, TokenAppContainerSid = 31.
        lowbox = D.from_buffer(query(29)).value
        count = D.from_buffer(query(30)).value
        identifier = query(31)
        exact = sid_string(P.from_buffer(identifier).value) == expected_sid
        if lowbox != 1 or count != 0 or not exact: raise RuntimeError("The child was not isolated with the requested zero-capability profile.")
        return {"token_is_appcontainer":True, "capability_count":count, "profile_sid_verified":exact}
    finally: close_handle(token)


class Server:
    def __init__(self, exe, vault, sid, sid_text):
        self.process = None
        self.files = []
        pairs = [os.pipe() for _ in range(3)]
        child_fds = [pairs[0][0], pairs[1][1], pairs[2][1]]
        parent_fds = [pairs[0][1], pairs[1][0], pairs[2][0]]
        try:
            for fd in child_fds: os.set_inheritable(fd, True)
            handles = (H * 3)(*(msvcrt.get_osfhandle(fd) for fd in child_fds))
            size = Z()
            init_attr(None, 2, 0, c.byref(size))
            storage = c.create_string_buffer(size.value)
            checked(init_attr(storage, 2, 0, c.byref(size)))
            try:
                capabilities = Capabilities(sid,None,0,0)
                checked(update_attr(storage, 0, 0x20009, c.byref(capabilities), c.sizeof(capabilities), None, None))
                checked(update_attr(storage, 0, 0x20002, handles, c.sizeof(handles), None, None))
                startup = Startup()
                startup.cb, startup.flags = c.sizeof(startup), 0x100
                startup.stdin, startup.stdout, startup.stderr = handles
                startup.attrs = c.addressof(storage)
                result = ProcessInfo()
                # Allow only Windows system binaries as PATH. Suppress global
                # runtime fallback and isolate test data under the new package.
                env = {"SystemRoot":os.environ["SystemRoot"], "WINDIR":os.environ["WINDIR"],
                       "PATH":str(Path(os.environ["SystemRoot"])/"System32"),
                       "TEMP":str(vault.parent), "TMP":str(vault.parent), "LOCALAPPDATA":str(vault.parent),
                       "DOTNET_MULTILEVEL_LOOKUP":"0", "DOTNET_EnableDiagnostics":"0"}
                values = "\0".join(f"{name}={value}" for name,value in sorted(env.items(),key=lambda kv:kv[0].upper())) + "\0\0"
                environment = c.create_unicode_buffer(values)
                cmd = c.create_unicode_buffer(subprocess.list2cmdline([str(exe),"serve","--workspace","offline-check","--data-dir",str(vault)]))
                checked(create(str(exe),cmd,None,None,True,0x08080400,environment,str(exe.parent),c.byref(startup),c.byref(result)))
                self.process = result.process
                close_handle(result.thread)
            finally: delete_attr(storage)
            self.token = isolation(self.process, sid_text)
            self.stdin, self.stdout, self.stderr = (os.fdopen(fd, mode, buffering=0) for fd,mode in zip(parent_fds,("wb","rb","rb")))
            self.files = [self.stdin,self.stdout,self.stderr]
            self.messages = queue.Queue()
            self.errors = []
            def read_stdout():
                try:
                    for line in self.stdout: self.messages.put(line)
                finally: self.messages.put(None)
            def read_stderr():
                for line in self.stderr: self.errors.append(line)
            self.pumps = [threading.Thread(target=f,daemon=True) for f in (read_stdout,read_stderr)]
            for thread in self.pumps: thread.start()
        except Exception:
            if self.process: terminate(self.process,1); close_handle(self.process)
            for fd in parent_fds:
                try: os.close(fd)
                except OSError: pass
            raise
        finally:
            for fd in child_fds: os.close(fd)

    def send(self, method, params, id_=None):
        message = {"jsonrpc":"2.0","method":method,"params":params}
        if id_ is not None: message["id"] = id_
        self.stdin.write(json.dumps(message).encode()+b"\n")
        if id_ is None: return None
        while True:
            line = self.messages.get(timeout=20)
            if line is None: raise RuntimeError("The isolated executable exited before answering.")
            response = json.loads(line)
            if response.get("id") == id_: return response["result"]

    def modules(self, exe):
        found = {}
        for module in win32process.EnumProcessModulesEx(self.process, win32process.LIST_MODULES_ALL):
            path = Path(win32process.GetModuleFileNameEx(self.process,module))
            if path.name.lower() in {"coreclr.dll","hostfxr.dll","hostpolicy.dll","agentclip.dll","e_sqlite3.dll"}:
                found[path.name.lower()] = path.parent == exe.parent
        return found

    def close(self):
        self.stdin.close()
        if wait(self.process,10000) != 0: terminate(self.process,1); wait(self.process,5000)
        for thread in self.pumps: thread.join(2)
        rc = D()
        checked(get_exit(self.process,c.byref(rc)))
        close_handle(self.process)
        self.stdout.close()
        self.stderr.close()
        return rc.value


def verify(exe, report):
    output = {"passed":[], "failures":[], "storage":None,
              "os":platform.platform(), "python":platform.python_version(), "pywin32":importlib.metadata.version("pywin32"),
              "child_path":"Windows System32 only", "input":"portable directory copied into a fresh path containing spaces"}
    def check(value,name):
        if not value: raise AssertionError(name)
        output["passed"].append(name)
        print("PASS",name,flush=True)
    try:
        with profile() as (sid, sid_text, private), tempfile.TemporaryDirectory(prefix="AgentClip offline release ") as directory:
            root = Path(directory).resolve()
            if root.parent != Path(tempfile.gettempdir()).resolve() or not root.name.startswith("AgentClip offline release "):
                raise RuntimeError("Unexpected temporary release root.")
            allow_read_execute(root, sid_text)
            app = root/"Portable Release"
            shutil.copytree(exe.parent,app)
            copy = app/exe.name
            output["exe_sha256"] = hashlib.sha256(exe.read_bytes()).hexdigest()
            output["managed_sha256"] = hashlib.sha256((exe.parent/"agentclip.dll").read_bytes()).hexdigest()
            server = Server(copy,private/"LocalState"/"Offline vault",sid,sid_text)
            try:
                output["token"] = server.token
                check(server.token["capability_count"] == 0,"OS-verified AppContainer token with zero network capabilities")
                hello = server.send("initialize",{"protocolVersion":"2025-11-25","clientInfo":{"name":"offline-test","version":"1"},"capabilities":{}},1)
                server.send("notifications/initialized",{})
                check(hello["serverInfo"]["name"]=="agentclipboard","stdio startup in network-isolated process")
                catalog = server.send("tools/list",{},2)
                expected = {"clip_save","clip_stage","clip_deliver","clip_read","clip_drop","clip_list","clip_status"}
                check({t["name"] for t in catalog["tools"]} == expected and len(catalog["tools"])==7,"all seven tools discovered offline")
                modules=server.modules(copy)
                output["package_native_modules"] = modules
                check(modules.get("coreclr.dll") is True and all(modules.values()),"loaded CoreCLR and host modules resolve inside the extracted release")
                sent = "fixture-direct-" + uuid.uuid4().hex
                saved = server.send("tools/call", {"name":"clip_save","arguments":{"slot":"offline_fixture","text":sent}},3)
                data=saved["structuredContent"]
                if data.get("ok") is True:
                    reply=server.send("tools/call", {"name":"clip_read","arguments":{"ref":"offline_fixture","view":"text"}},4)
                    check(reply["structuredContent"].get("text")==sent,"direct text save/read inside network isolation")
                    output["storage"]={"status":"passed"}
                else:
                    output["storage"]={"status":"unavailable_in_appcontainer","code":data.get("code")}
                    if data.get("code") not in {"vault_unavailable","key_unavailable","access_denied","storage_io","storage_unavailable"}:
                        raise RuntimeError("Unexpected result for the AppContainer private vault.")
            finally:
                rc=server.close()
            check(rc==0 and not server.errors,"clean EOF and silent stderr")
        check(True,"disposable AppContainer profile and release copy removed")
    except Exception as e:
        output["failures"].append(str(e))
        raise
    finally:
        if report: Path(report).write_text(json.dumps(output,indent=2)+"\n",encoding="utf-8")
    print(json.dumps(output),flush=True)


if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument("--exe",required=True,type=Path)
    parser.add_argument("--report",type=Path)
    options=parser.parse_args()
    verify(options.exe.resolve(),options.report)
