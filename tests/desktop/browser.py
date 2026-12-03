"""Headed Chromium fixture. Clipboard bytes enter through a trusted paste event."""
import base64
import ctypes
import json
import os
from pathlib import Path
import subprocess
import time
from urllib.request import urlopen
import websocket

PAGE = """<!doctype html><meta charset=utf-8><title>AgentClipboard handoff fixture</title>
<style>body{font:18px system-ui;margin:24px}img{width:96px;image-rendering:pixelated}textarea{display:block}</style>
<img id="source" alt="Test texture" src="fixture.png"><button id="copy">Copy texture</button>
<label>Image destination<textarea id="destination"></textarea></label><output id="receipt"></output>
<script>
const hex = a=>Array.from(new Uint8Array(a),v=>v.toString(16).padStart(2,'0')).join('');
window.copies=0;window.receipts=[];
copy.onclick=async()=>{
  try {
    const source=document.querySelector('#source');
    const c=document.createElement('canvas');c.width=source.naturalWidth;c.height=source.naturalHeight;
    c.getContext('2d').drawImage(source,0,0);
    const png=await new Promise(resolve=>c.toBlob(resolve,'image/png'));
    await navigator.clipboard.write([new ClipboardItem({'image/png':png})]);window.copies++;
  } catch(e){window.fixtureError=e.name}
};
destination.onpaste=async event=>{
  if(!event.isTrusted) return;
  const image=[...event.clipboardData.files].find(f=>f.type==='image/png'); if(!image)return;
  event.preventDefault();
  const bytes=await image.arrayBuffer(), bitmap=await createImageBitmap(image);
  const c=document.createElement('canvas');c.width=bitmap.width;c.height=bitmap.height;
  const ctx=c.getContext('2d');ctx.drawImage(bitmap,0,0);
  const pixels=ctx.getImageData(0,0,c.width,c.height).data;
  const record={trusted:event.isTrusted,width:c.width,height:c.height,bytes:bytes.byteLength,
    png_sha256:hex(await crypto.subtle.digest('SHA-256',bytes)),rgba_sha256:hex(await crypto.subtle.digest('SHA-256',pixels))};
  receipts.push(record);receipt.textContent=JSON.stringify(record);
};
</script>"""

class Browser:
    def __init__(self, folder, png, executable=None):
        self.exe=Path(executable or os.path.join(os.environ["ProgramFiles(x86)"],"Microsoft","Edge","Application","msedge.exe"))
        self.root=Path(folder)
        self.root.mkdir(parents=True)
        (self.root/"fixture.png").write_bytes(png)
        html=self.root/"page.html"
        data_url="data:image/png;base64,"+base64.b64encode(png).decode("ascii")
        html.write_text(PAGE.replace('src="fixture.png"',f'src="{data_url}"'),encoding="utf-8")
        profile=self.root/"profile"
        self.ws=None
        flags=[str(self.exe),"--user-data-dir="+str(profile),"--no-first-run","--no-default-browser-check",
               "--disable-background-networking","--disable-component-update","--disable-sync","--disable-gpu",
               "--disable-extensions","--disable-features=msEdgeFirstRunExperience,msEdgeSignin",
               "--remote-debugging-address=127.0.0.1","--remote-debugging-port=0",html.as_uri()]
        self.proc=subprocess.Popen(flags,stdin=subprocess.DEVNULL,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        try:
            deadline=time.monotonic()+25
            while time.monotonic()<deadline:
                if self.proc.poll() is not None: raise RuntimeError("The headed browser exited during launch")
                try:
                    port=int((profile/"DevToolsActivePort").read_text().splitlines()[0])
                    tabs=json.load(urlopen(f"http://127.0.0.1:{port}/json",timeout=1))
                    tab=next(t for t in tabs if t.get("type")=="page" and t.get("url","").startswith("file:"))
                    break
                except (OSError,ValueError,StopIteration): time.sleep(.12)
            else: raise RuntimeError("A headed fixture page did not become available")
            self.ws=websocket.create_connection(tab["webSocketDebuggerUrl"],suppress_origin=True,timeout=6)
            self.serial=0
            self.version=self.send("Browser.getVersion")["product"]
            self.send("Page.bringToFront")
            self.send("Emulation.setFocusEmulationEnabled", enabled=True)
            self.send("Browser.grantPermissions",permissions=["clipboardReadWrite","clipboardSanitizedWrite"])
            self.until("document.querySelector('#source')?.naturalWidth>0")
        except BaseException:
            self.close()
            raise

    def send(self, method, **args):
        self.serial+=1
        serial=self.serial
        self.ws.send(json.dumps({"id":serial,"method":method,"params":args}))
        while True:
            response=json.loads(self.ws.recv())
            if response.get("id")==serial:
                if "error" in response: raise RuntimeError(method+" "+response["error"]["message"])
                return response.get("result",{})
    def js(self, expr):
        return self.send("Runtime.evaluate",expression=expr,returnByValue=True,awaitPromise=True)["result"].get("value")
    def until(self, expression, timeout=5):
        limit=time.monotonic()+timeout
        while time.monotonic()<limit:
            value=self.js(expression)
            if value: return value
            error=self.js("window.fixtureError")
            if error: raise RuntimeError("Browser fixture: "+error)
            time.sleep(.02)
        raise RuntimeError("Browser UI did not confirm: "+expression)
    def click(self, selector):
        x,y=self.js(f"(()=>{{let r=document.querySelector({json.dumps(selector)}).getBoundingClientRect();return [r.x+r.width/2,r.y+r.height/2]}})()")
        self.send("Input.dispatchMouseEvent",type="mousePressed",x=x,y=y,button="left",clickCount=1)
        self.send("Input.dispatchMouseEvent",type="mouseReleased",x=x,y=y,button="left",clickCount=1)
    def copy(self):
        count=self.js("copies");self.click("#copy")
        self.until(f"copies>{count}")
    def focus(self):
        self.click("#destination")
    def paste(self):
        count=self.js("receipts.length")
        self.send("Input.dispatchKeyEvent",type="rawKeyDown",key="Control",code="ControlLeft",windowsVirtualKeyCode=17,modifiers=2)
        self.send("Input.dispatchKeyEvent",type="rawKeyDown",key="v",code="KeyV",windowsVirtualKeyCode=86,modifiers=2)
        self.send("Input.dispatchKeyEvent",type="keyUp",key="v",code="KeyV",windowsVirtualKeyCode=86,modifiers=2)
        self.send("Input.dispatchKeyEvent",type="keyUp",key="Control",code="ControlLeft",windowsVirtualKeyCode=17,modifiers=0)
        return self.until(f"receipts[{count}]")
    def close(self):
        if self.ws:
            try: self.ws.send(json.dumps({"id":90000,"method":"Browser.close"}));self.ws.close()
            except OSError: pass
        try: self.proc.wait(timeout=4)
        except subprocess.TimeoutExpired:
            self.proc.terminate()
            self.proc.wait(timeout=5)

