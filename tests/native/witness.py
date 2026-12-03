"""Independent Win32 fixture and recipients. Requires Python 3, pywin32, Pillow."""
import ctypes as c
from ctypes import wintypes as w
from contextlib import contextmanager
import hashlib
import os
import pathlib
import struct
import subprocess
import tempfile
import time

import win32api
import win32con
import win32event
import win32process

from PIL import Image

def dll(name):
    return c.WinDLL(name, use_last_error=True)

def api(lib, name, ret, *args):
    fn = getattr(lib, name)
    fn.argtypes, fn.restype = args, ret
    return fn

u, k, g, sh = (dll(n) for n in ("user32", "kernel32", "gdi32", "shell32"))
handle, ptr, uint, integer = w.HANDLE, c.c_void_p, w.UINT, c.c_int
create = api(u, "CreateWindowExW", handle, uint, w.LPCWSTR, w.LPCWSTR, uint, integer, integer, integer, integer, handle, handle, handle, ptr)
destroy = api(u, "DestroyWindow", w.BOOL, handle)
reg = api(u, "RegisterClipboardFormatW", uint, w.LPCWSTR)
seq = api(u, "GetClipboardSequenceNumber", uint)
open_clip = api(u, "OpenClipboard", w.BOOL, handle)
close_clip = api(u, "CloseClipboard", w.BOOL)
empty = api(u, "EmptyClipboard", w.BOOL)
put = api(u, "SetClipboardData", handle, uint, handle)
get = api(u, "GetClipboardData", handle, uint)
available = api(u, "IsClipboardFormatAvailable", w.BOOL, uint)
ga = api(k, "GlobalAlloc", handle, uint, c.c_size_t)
gs = api(k, "GlobalSize", c.c_size_t, handle)
gl = api(k, "GlobalLock", ptr, handle)
gu = api(k, "GlobalUnlock", w.BOOL, handle)
gf = api(k, "GlobalFree", handle, handle)
desktop = api(u, "GetThreadDesktop", handle, w.DWORD)
thread_id = api(k, "GetCurrentThreadId", w.DWORD)
get_station = api(u, "GetProcessWindowStation", handle)
get_info = api(u, "GetUserObjectInformationW", w.BOOL, handle, integer, ptr, w.DWORD, c.POINTER(w.DWORD))
paste = api(u, "SendMessageW", c.c_ssize_t, handle, uint, c.c_size_t, c.c_ssize_t)
get_text = api(u, "GetWindowTextW", integer, handle, w.LPWSTR, integer)
get_len = api(u, "GetWindowTextLengthW", integer, handle)
drop_file = api(sh, "DragQueryFileW", uint, handle, uint, w.LPWSTR, uint)
make_bitmap = api(g, "CreateBitmap", handle, integer, integer, uint, uint, ptr)
delete_object = api(g, "DeleteObject", w.BOOL, handle)

def checked(value):
    if not value: raise c.WinError(c.get_last_error())
    return value

def name(obj):
    buf = c.create_unicode_buffer(512)
    checked(get_info(checked(obj), 2, buf, c.sizeof(buf), c.byref(w.DWORD())))
    return buf.value

def private_desktop():
    station = name(get_station())
    if station.casefold() == "winsta0" or station != os.environ.get("AGENTCLIP_TEST_STATION"):
        raise RuntimeError("Requires an isolated window station created by tests/station.py.")
    return station + "\\" + name(desktop(thread_id()))

class Process:
    """Explicit lpDesktop on every child, isolated stdin/out/err and no shell."""
    def __init__(self, args, data=b"", env=None):
        self.files = [tempfile.TemporaryFile() for _ in range(3)]
        self.files[0].write(data)
        self.files[0].seek(0)
        import msvcrt
        me = win32api.GetCurrentProcess()
        streams = [win32api.DuplicateHandle(me, msvcrt.get_osfhandle(f.fileno()), me, 0, True, win32con.DUPLICATE_SAME_ACCESS) for f in self.files]
        si = win32process.STARTUPINFO()
        si.lpDesktop = private_desktop()
        si.dwFlags = win32con.STARTF_USESTDHANDLES
        si.hStdInput, si.hStdOutput, si.hStdError = streams
        try:
            self.handle, th, _, _ = win32process.CreateProcess(None, subprocess.list2cmdline([str(a) for a in args]), None, None, True,
                win32con.CREATE_NO_WINDOW | win32con.CREATE_UNICODE_ENVIRONMENT, env, os.getcwd(), si)
            th.Close()
        finally:
            for stream in streams: stream.Close()
    def result(self, timeout=35):
        if win32event.WaitForSingleObject(self.handle, int(timeout * 1000)) != win32event.WAIT_OBJECT_0:
            self.terminate()
            raise TimeoutError("The isolated fixture child timed out.")
        code = win32process.GetExitCodeProcess(self.handle)
        self.handle.Close()
        out = []
        for f in self.files[1:]:
            f.seek(0)
            out.append(f.read().decode("utf-8-sig", errors="strict"))
        for f in self.files: f.close()
        return code, *out
    def terminate(self):
        win32process.TerminateProcess(self.handle, 1)
        win32event.WaitForSingleObject(self.handle, 5000)

class Witness:
    def __init__(self):
        private_desktop()
        self.window = checked(create(0, "STATIC", "AgentClipboard test producer", 0, 0,0,0,0, -3,0,0,0))
    def close(self):
        checked(destroy(self.window))
    @contextmanager
    def opened(self):
        for i in range(100):
            if open_clip(self.window): break
            time.sleep(.008)
        else: checked(0)
        try: yield
        finally: checked(close_clip())
    def publish(self, formats):
        with self.opened():
            checked(empty())
            for identifier, data in formats:
                if isinstance(identifier, str): identifier = checked(reg(identifier))
                if identifier == 2 and isinstance(data, int):
                    if not put(identifier, data):
                        delete_object(data)
                        checked(0)
                    continue
                mem = checked(ga(0x42, len(data)))
                try:
                    p = checked(gl(mem))
                    try: c.memmove(p, data, len(data))
                    finally: gu(mem)
                    checked(put(identifier, mem))
                    mem = None
                finally:
                    if mem: gf(mem)
    def read(self, identifier):
        if isinstance(identifier, str): identifier = checked(reg(identifier))
        with self.opened():
            h = checked(get(identifier))
            length = checked(gs(h))
            p = checked(gl(h))
            try: return c.string_at(p, length)
            finally: gu(h)
    def files(self):
        with self.opened():
            item = checked(get(15))
            result = []
            for i in range(drop_file(item, 0xffffffff, None, 0)):
                count = drop_file(item, i, None, 0)
                buf = c.create_unicode_buffer(count + 1)
                checked(drop_file(item, i, buf, len(buf)))
                result.append(pathlib.Path(buf.value))
            return result
    def edit_paste(self):
        field = checked(create(0, "EDIT", "", 0x0004, 0,0,200,100, -3,0,0,0))
        try:
            paste(field, 0x0302, 0, 0)
            buf = c.create_unicode_buffer(get_len(field) + 1)
            get_text(field, buf, len(buf))
            return buf.value
        finally: destroy(field)

def text(s):
    return (s + "\0").encode("utf-16-le")

def files(paths):
    return struct.pack("<IiiII", 20, 0, 0, 0, 1) + text("\0".join(map(str,paths)) + "\0")

def make_html(fragment, sentinel=False):
    start, finish = b"<html><body><!--StartFragment-->", b"<!--EndFragment--></body></html>"
    field = ("Version:1.0\r\nStartHTML:%010d\r\nEndHTML:%010d\r\nStartFragment:%010d\r\nEndFragment:%010d\r\n")
    body = fragment.encode()
    size = len((field % (0,0,0,0)).encode())
    values = (-1,-1,size+len(start),size+len(start)+len(body)) if sentinel else (size,size+len(start)+len(body)+len(finish),size+len(start),size+len(start)+len(body))
    return (field % values).encode() + start + body + finish

def dib(image, bpp, topdown, alpha=False):
    image = image.convert("RGBA")
    width, height = image.size
    head = 124 if alpha else 40
    stride = (width * bpp // 8 + 3) // 4 * 4
    result = bytearray(head + stride * height)
    struct.pack_into("<IiiHHIIiiII", result, 0, head, width, -height if topdown else height, 1, bpp, 3 if alpha else 0, stride*height, 0,0,0,0)
    if alpha:
        struct.pack_into("<IIIII", result, 40, 0xff0000,0xff00,0xff,0xff000000,0x73524742)
    for y in range(height):
        for x in range(width):
            r,g,b,a = image.getpixel((x,y))
            offset = head + (y if topdown else height-y-1)*stride+x*(bpp//8)
            result[offset:offset+bpp//8] = bytes((b,g,r,a if alpha else 73))[:bpp//8]
    return bytes(result)

def hbitmap(image):
    # CF_BITMAP transfers a shareable DDB, not a process-private DIB section.
    bits = c.create_string_buffer(dib(image, 32, True)[40:])
    return checked(make_bitmap(image.width, image.height, 1, 32, bits))

def dib_image(raw):
    head, width, height, planes, bpp, compression = struct.unpack_from("<IiiHHI", raw)
    assert (head, planes, bpp, compression) == (124,1,32,3)
    assert struct.unpack_from("<IIII", raw, 40) == (0xff0000,0xff00,0xff,0xff000000)
    return Image.frombytes("RGBA", (width,abs(height)), raw[head:head+width*abs(height)*4], "raw", "BGRA", width*4, 1 if height<0 else -1)

def digest(bytes_): return hashlib.sha256(bytes_).hexdigest()

class DelayedSource:
    """A real message-pumped owner that materializes CF_UNICODETEXT on demand."""
    def __init__(self, value, protected=False):
        import threading, uuid
        private_desktop()
        self.data, self.protected = text(value), protected
        self.ready, self.rendered = threading.Event(), threading.Event()
        self.class_name = "AgentClipDelayed" + uuid.uuid4().hex
        self.error = None
        self.thread = threading.Thread(target=self.loop, daemon=True)
        self.thread.start()
        import win32gui
        deadline = time.monotonic() + 8
        while not self.ready.is_set() and time.monotonic() < deadline:
            # EmptyClipboard can notify the previous owner on this thread.
            win32gui.PumpWaitingMessages()
            self.ready.wait(.01)
        if not self.ready.is_set(): raise TimeoutError("Delayed-render fixture could not initialize.")
        if self.error: raise self.error
    def loop(self):
        import win32gui
        module = win32api.GetModuleHandle(None)
        def transfer(fmt, data):
            mem = checked(ga(0x42,len(data)))
            try:
                p = checked(gl(mem))
                try: c.memmove(p,data,len(data))
                finally: gu(mem)
                checked(put(fmt,mem))
                mem = None
            finally:
                if mem: gf(mem)
        def proc(window, message, wp, lp):
            if message == 0x0305 and wp == 13:  # WM_RENDERFORMAT, clipboard already open
                self.rendered.set()
                transfer(13,self.data)
                return 0
            if message == win32con.WM_DESTROY:
                win32gui.PostQuitMessage(0)
                return 0
            return win32gui.DefWindowProc(window,message,wp,lp)
        try:
            wc=win32gui.WNDCLASS()
            wc.hInstance,wc.lpszClassName,wc.lpfnWndProc=module,self.class_name,proc
            win32gui.RegisterClass(wc)
            self.hwnd=win32gui.CreateWindow(self.class_name,"Delayed clipboard fixture",0,0,0,0,0,-3,0,module,None)
            checked(open_clip(self.hwnd))
            try:
                checked(empty())
                if self.protected: transfer(reg("CanIncludeInClipboardHistory"),b"\0"*4)
                put(13,None)  # NULL is the documented delayed data handle
            finally: checked(close_clip())
            self.ready.set()
            win32gui.PumpMessages()
            win32gui.UnregisterClass(self.class_name,module)
        except BaseException as e:
            self.error=e
            self.ready.set()
    def close(self):
        import win32gui
        win32gui.PostMessage(self.hwnd,win32con.WM_CLOSE,0,0)
        self.thread.join(5)
        if self.thread.is_alive(): raise TimeoutError("Delayed owner did not shut down.")
        if self.error: raise self.error
