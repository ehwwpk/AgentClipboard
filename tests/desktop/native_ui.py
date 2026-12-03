"""Real Windows EDIT controls and Explorer folder views, driven on a pumping STA."""
from concurrent.futures import Future
from pathlib import Path
import queue
import threading
import time
import pythoncom
import win32con as wc
import win32gui as gui
from win32com.shell import shell, shellcon

class NativeUi:
    def __init__(self, source, output, text):
        self.calls=0
        self.commands=queue.Queue()
        self.ready=Future()
        self.thread=threading.Thread(target=self._run,args=(source,output,text),daemon=True)
        self.thread.start()
        self.ready.result(timeout=12)

    def _run(self,source,output,text):
        pythoncom.OleInitialize()
        try:
            self.parent=gui.CreateWindow("STATIC","AgentClipboard fixture",wc.WS_OVERLAPPEDWINDOW|wc.WS_VISIBLE,
                0,0,760,600,0,0,0,None)
            edit=wc.WS_VISIBLE|wc.WS_CHILD|wc.ES_MULTILINE
            self.src=gui.CreateWindow("EDIT",text,edit,0,0,740,45,self.parent,0,0,None)
            self.dst=gui.CreateWindow("EDIT","",edit,0,50,740,45,self.parent,0,0,None)
            self.source=self.folder(source,(0,110,365,540))
            self.target=self.folder(output,(375,110,745,540))
            self.ready.set_result(True)
            while True:
                pythoncom.PumpWaitingMessages()
                try: func, future=self.commands.get(timeout=.005)
                except queue.Empty: continue
                if func is None: break
                try: future.set_result(func())
                except Exception as ex: future.set_exception(ex)
            self.target.Destroy(); self.source.Destroy()
            gui.DestroyWindow(self.parent)
        except BaseException as e:
            if not self.ready.done(): self.ready.set_exception(e)
            else: raise
        finally: pythoncom.CoUninitialize()

    def folder(self,path,rect):
        browser=pythoncom.CoCreateInstance("{71F96385-DDD6-48D3-A0C1-AE06E8B055FB}",None,
            pythoncom.CLSCTX_INPROC_SERVER,shell.IID_IExplorerBrowser)
        browser.SetOptions(0x80)  # EBO_NOPERSISTVIEWSTATE
        browser.Initialize(self.parent,rect,(4,0))
        pidl,_=shell.SHParseDisplayName(str(path),0)
        browser.BrowseToIDList(pidl,0)
        deadline=time.monotonic()+6
        while time.monotonic()<deadline:
            pythoncom.PumpWaitingMessages()
            try: browser.GetCurrentView(shell.IID_IShellView); return browser
            except pythoncom.com_error: time.sleep(.01)
        raise RuntimeError("Explorer folder view could not display the fixture folder.")

    def call(self, fn):
        self.calls+=1
        f=Future();self.commands.put((fn,f));return f.result(timeout=12)

    def focus_text(self):
        def op():
            gui.SetFocus(self.dst)
            gui.SendMessage(self.dst,wc.EM_SETSEL,0,-1)
        self.call(op)

    def copy_text(self):
        def op():
            gui.SetFocus(self.src)
            gui.SendMessage(self.src,wc.EM_SETSEL,0,-1)
            gui.SendMessage(self.src,wc.WM_COPY,0,0)
        self.call(op)

    def overwrite(self):
        def op():
            gui.SetWindowText(self.dst,"unrelated clipboard fixture")
            gui.SendMessage(self.dst,wc.EM_SETSEL,0,-1)
            gui.SendMessage(self.dst,wc.WM_COPY,0,0)
        self.call(op)

    def paste_text(self):
        def op():
            gui.SendMessage(self.dst,wc.WM_PASTE,0,0)
            return gui.GetWindowText(self.dst)
        return self.call(op)

    def _command(self,view,selection,verb):
        menu=view.GetItemObject(selection,shell.IID_IContextMenu)
        hm=gui.CreatePopupMenu()
        try:
            count=menu.QueryContextMenu(hm,0,1,0x7fff,0)
            for offset in range(min(count,2048)):
                try: name=menu.GetCommandString(offset,shellcon.GCS_VERBW)
                except pythoncom.com_error: continue
                if name and name.lower()==verb:
                    menu.InvokeCommand((shellcon.CMIC_MASK_FLAG_NO_UI,self.parent,offset,None,None,wc.SW_SHOWNORMAL,0,None))
                    return
            raise RuntimeError("Explorer did not offer "+verb)
        finally: gui.DestroyMenu(hm)
    def copy_files(self):
        def op():
            view=self.source.GetCurrentView(shell.IID_IShellView)
            folder=self.source.GetCurrentView(shell.IID_IFolderView)
            view.UIActivate(2)
            limit=time.monotonic()+4
            while folder.ItemCount(shellcon.SVGIO_ALLVIEW)!=2 and time.monotonic()<limit:
                pythoncom.PumpWaitingMessages(); time.sleep(.02)
            if folder.ItemCount(shellcon.SVGIO_ALLVIEW)!=2: raise RuntimeError("Source view did not show the two fixture files")
            folder.SelectItem(0,0x1|0x4|0x10)
            folder.SelectItem(1,0x1)
            self._command(view,shellcon.SVGIO_SELECTION,"copy")
        self.call(op)

    def focus_files(self):
        self.call(lambda:self.target.GetCurrentView(shell.IID_IShellView).UIActivate(2))

    def paste_files(self):
        self.call(lambda:self._command(self.target.GetCurrentView(shell.IID_IShellView),shellcon.SVGIO_BACKGROUND,"paste"))
    def close(self):
        self.commands.put((None,None));self.thread.join(timeout=8)

