"""Run an explicitly requested Windows test on a fresh window station and desktop.

The child and all inheriting applications see the station's independent clipboard.
No switching the user's visible desktop, clearing their clipboard, or restoring it later.
Development dependency: pywin32. The portable application does not use Python.
"""
import argparse
import ctypes as C
from ctypes import wintypes as W
import os
import subprocess
import sys
import uuid

u = C.WinDLL("user32", use_last_error=True)

def api(name, result, *params):
    fn = getattr(u, name)
    fn.argtypes, fn.restype = params, result
    return fn

get_station = api("GetProcessWindowStation", W.HANDLE)
make_station = api("CreateWindowStationW", W.HANDLE, W.LPCWSTR, W.DWORD, W.DWORD, W.LPVOID)
set_station = api("SetProcessWindowStation", W.BOOL, W.HANDLE)
make_desktop = api("CreateDesktopW", W.HANDLE, W.LPCWSTR, W.LPCWSTR, W.LPVOID, W.DWORD, W.DWORD, W.LPVOID)
close_desktop = api("CloseDesktop", W.BOOL, W.HANDLE)
close_station = api("CloseWindowStation", W.BOOL, W.HANDLE)
get_info = api("GetUserObjectInformationW", W.BOOL, W.HANDLE, C.c_int, W.LPVOID, W.DWORD, C.POINTER(W.DWORD))

def checked(value):
    if not value:
        raise C.WinError(C.get_last_error())
    return value

def station_name():
    return object_name(checked(get_station()))

def object_name(handle):
    buf = C.create_unicode_buffer(512)
    checked(get_info(handle, 2, buf, C.sizeof(buf), C.byref(W.DWORD())))
    return buf.value

def require_private():
    station = station_name()
    if station.lower() == "winsta0" or station != os.environ.get("AGENTCLIP_TEST_STATION"):
        raise RuntimeError("The clipboard-changing suite requires tests/station.py and its private window station.")
    return station

def launch(command, *, private_station=True):
    import win32security
    desktop = "AgentClipTest_" + uuid.uuid4().hex
    original = checked(get_station())
    # A fresh local logon identifier gives the implicit station a unique name.
    # No account is created and the random network-only identity is unused.
    station = original
    if private_station:
        identity = win32security.LogonUser("AgentClipFixture", ".", uuid.uuid4().hex, 9, 3)
        win32security.ImpersonateLoggedOnUser(identity)
        try:
            station = checked(make_station(None, 1, 0x02000000, None))  # CWF_CREATE_ONLY
        finally:
            win32security.RevertToSelf()
            identity.Close()
    name = object_name(station)
    desk = None
    try:
        checked(set_station(station))
        try:
            desk = checked(make_desktop(desktop, None, None, 0, 0xF01FF, None))
        finally:
            checked(set_station(original))
        # pywin32 exposes STARTUPINFO.lpDesktop, which subprocess omits on Windows.
        import win32process, win32event, win32con, win32api
        si = win32process.STARTUPINFO()
        si.lpDesktop = name + "\\" + desktop
        si.dwFlags = win32con.STARTF_USESTDHANDLES
        handles = [win32api.GetStdHandle(which) for which in (-10,-11,-12)]
        duplicates = [win32api.DuplicateHandle(win32api.GetCurrentProcess(), h, win32api.GetCurrentProcess(),
            0, True, win32con.DUPLICATE_SAME_ACCESS) if h else None for h in handles]
        si.hStdInput, si.hStdOutput, si.hStdError = duplicates
        env = dict(os.environ, AGENTCLIP_TEST_STATION=name, AGENTCLIP_TEST_DESKTOP=si.lpDesktop)
        ph, th, _, _ = win32process.CreateProcess(None, subprocess.list2cmdline(command),
            None, None, True, win32con.CREATE_NO_WINDOW | win32con.CREATE_UNICODE_ENVIRONMENT, env,
            os.getcwd(), si)
        try:
            win32event.WaitForSingleObject(ph, win32event.INFINITE)
            return win32process.GetExitCodeProcess(ph)
        finally:
            ph.Close()
            th.Close()
            for handle in duplicates:
                if handle: handle.Close()
    finally:
        if desk: close_desktop(desk)
        if private_station: close_station(station)

if __name__ == "__main__":
    args = sys.argv[1:]
    if args and args[0] == "--": args = args[1:]
    if not args: sys.exit("Usage: python tests/station.py -- <test program> <arguments>")
    sys.exit(launch(args))

