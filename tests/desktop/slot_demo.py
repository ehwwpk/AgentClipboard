"""Record the README animation from a real MCP save and two verified pastes in headed Edge."""
import argparse
import base64
import io
import json
from pathlib import Path
import tempfile
from PIL import Image
from verify import Browser, Client, require_private

PAGE = """
<style>
*{box-sizing:border-box}body{margin:0;color:#152b33;background:#f5f5f0;font:17px 'Segoe UI',sans-serif}
main{padding:22px 28px}header{display:flex;justify-content:space-between;align-items:center}
h1{font-size:25px;letter-spacing:-.7px;margin:0}output{font:15px Consolas,monospace;color:#006559}
section{display:grid;grid-template-columns:1fr 1fr;gap:20px;margin:18px 0}
label,small{display:block;font-size:13px;font-weight:600;color:#45575c;margin-bottom:6px}
button,input{width:100%;padding:9px 12px;background:white;border:1px solid #afc1bd;border-radius:5px;
color:inherit;font:16px 'Segoe UI',sans-serif;text-align:left}button:focus,input:focus{outline:2px solid #007a6b}
aside{border-top:1px solid #c9d4ce;padding-top:14px}footer{margin-top:18px;font-size:14px;color:#254f4b}
</style>
<main><header><h1>Copy once, paste twice</h1><output id="slot">No saved slot</output></header>
<section><div><small>Brief</small><button id="source">Winter field notes</button></div>
<div><small>Another source</small><button id="other">Invoice total</button></div></section>
<aside><section><label>Project title<input id="first"></label><label>Export title<input id="second"></label></section></aside>
<footer id="caption">Copy the title from the brief.</footer></main>
"""


def record(exe, destination):
    require_private()
    with tempfile.TemporaryDirectory(prefix="AgentClip visual demo ",ignore_cleanup_errors=True) as tmp:
        root = Path(tmp)
        blank = io.BytesIO()
        Image.new("RGB",(1,1),"white").save(blank,format="PNG")
        browser = Browser(root/"edge",blank.getvalue())
        client = Client(exe,root/"vault")
        frames = []
        try:
            browser.send("Emulation.setDeviceMetricsOverride",width=660,height=320,deviceScaleFactor=1,mobile=False)
            browser.js("document.head.querySelectorAll('style').forEach(s=>s.remove())")
            browser.js("document.body.innerHTML="+json.dumps(PAGE))
            browser.js("""window.demoCopies=0; window.demoPastes=0;
                for(const b of document.querySelectorAll('button')) b.onclick=async()=>{
                    await navigator.clipboard.writeText(b.textContent); window.demoCopies++ };
                for(const e of document.querySelectorAll('input')) e.onpaste=event=>{if(event.isTrusted)window.demoPastes++}""")

            def frame(caption):
                browser.js("document.getElementById('caption').textContent="+json.dumps(caption))
                data = browser.send("Page.captureScreenshot",format="png",captureBeyondViewport=False)["data"]
                frames.append(Image.open(io.BytesIO(base64.b64decode(data))).convert("RGB"))

            browser.click("#source")
            browser.until("window.demoCopies===1")
            saved = client.tool("clip_save",slot="project_title")
            assert saved["kinds"] == ["text"]
            browser.js("document.getElementById('slot').textContent="+json.dumps("slot · "+saved["slot"]))
            frame("Saved the brief’s title in project_title.")
            browser.click("#other")
            browser.until("window.demoCopies===2")
            frame("Copied “Invoice total”. The saved title is still available.")
            for index, selector in enumerate(("#first","#second"),1):
                browser.click(selector)
                assert client.tool("clip_stage",ref="project_title")["id"] == saved["id"]
                browser.send("Input.dispatchKeyEvent",type="rawKeyDown",key="v",code="KeyV",windowsVirtualKeyCode=86,modifiers=2)
                browser.send("Input.dispatchKeyEvent",type="keyUp",key="v",code="KeyV",windowsVirtualKeyCode=86)
                browser.until(f"window.demoPastes==={index} && document.querySelector('{selector}').value==='Winter field notes'")
                frame(["Staged project_title and pasted it into Project title.",
                       "Pasted the same slot into Export title without revisiting the brief."][index-1])
            frames[0].save(destination,save_all=True,append_images=frames[1:],duration=[1800,2200,2200,3200],
                           loop=0,optimize=True,disposal=2)
        finally:
            client.close()
            browser.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe",type=Path)
    parser.add_argument("output",type=Path)
    args = parser.parse_args()
    record(args.exe.resolve(strict=True),args.output)
