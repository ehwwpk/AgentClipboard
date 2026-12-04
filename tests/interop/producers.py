"""Check Java AWT and VS Code's Electron clipboard on an isolated Windows station."""
import argparse
import json
import os
from pathlib import Path
import tempfile
import time
from fixture import Clipboard, Process, digest, private_desktop, report
from witness import Witness, text


JAVA = """
import java.awt.Toolkit;
import java.awt.datatransfer.StringSelection;
import java.nio.file.*;
class Producer {
    public static void main(String[] args) throws Exception {
        var folder = Path.of(args[0]);
        Toolkit.getDefaultToolkit().getSystemClipboard().setContents(new StringSelection(Files.readString(folder.resolve("source.txt"))), null);
        Files.writeString(folder.resolve("ready"), Runtime.version().toString());
        while (!Files.exists(folder.resolve("finish"))) Thread.sleep(100);
        System.exit(0);
    }
}
"""

EXTENSION = """
const vscode = require("vscode");
const fs = require("node:fs");
const path = require("node:path");
exports.activate = async function () {
    const folder = __dirname;
    await vscode.env.clipboard.writeText(process.env.AGENTCLIP_FIXTURE_TEXT);
    fs.writeFileSync(path.join(folder, "ready"), vscode.version);
    const timer = setInterval(async () => {
        if (fs.existsSync(path.join(folder, "finish"))) {
            clearInterval(timer);
            await vscode.commands.executeCommand("workbench.action.closeWindow");
        }
    }, 150);
};
"""


def check(exe, clients):
    private_desktop()
    results = []
    with tempfile.TemporaryDirectory(prefix="AgentClip producer ",ignore_cleanup_errors=True) as tmp:
        root = Path(tmp)
        clips = Clipboard(exe, root)
        for kind, program in clients:
            if not program:
                continue
            app = root / kind
            app.mkdir()
            value = f"AgentClipboard {kind} fixture 雪"
            env = dict(os.environ, AGENTCLIP_FIXTURE_TEXT=value)
            if kind == "java":
                (app/"Producer.java").write_text(JAVA,encoding="utf-8")
                (app/"source.txt").write_text(value,encoding="utf-8")
                args = [program, app/"Producer.java", app]
            else:
                (app/"extension.js").write_text(EXTENSION,encoding="utf-8")
                (app/"package.json").write_text(json.dumps({"name":"clipboard-fixture","publisher":"test",
                    "version":"1.0.0","engines":{"vscode":"^1.80.0"},"main":"./extension.js",
                    "activationEvents":["onStartupFinished"]}),encoding="utf-8")
                profile = root/"editor-profile"
                (profile/"User").mkdir(parents=True)
                (profile/"User"/"settings.json").write_text(json.dumps({"telemetry.telemetryLevel":"off",
                    "update.mode":"none","workbench.startupEditor":"none","extensions.autoUpdate":False}))
                args = [program, "--user-data-dir",profile,"--extensions-dir",root/"extensions",
                        "--extensionDevelopmentPath="+str(app),"--new-window","--disable-gpu","--skip-welcome"]
            child = Process(args,env=env)
            try:
                deadline = time.monotonic() + 50
                while not (app/"ready").exists():
                    if time.monotonic() >= deadline:
                        raise RuntimeError(f"{kind} did not publish its synthetic clipboard data")
                    time.sleep(.1)
                receipt = clips.call("clip_save",slot=kind,expect_kind="text")
                observer = Witness()
                try:
                    observer.publish([(13,text("intervening copy"))])
                    clips.call("clip_stage",ref=kind,**{"as":"text"})
                    pasted = observer.edit_paste()
                    assert pasted == value, (kind, repr(value), repr(pasted),
                                             clips.call("clip_read",ref=kind,view="text")["text"])
                finally:
                    observer.close()
                results.append({"source":kind,"version":(app/"ready").read_text(),"kinds":receipt["kinds"],
                                "verified_native_paste":True})
            finally:
                (app/"finish").touch()
                try:
                    child.result(15)
                except TimeoutError:
                    child.terminate()
                    child.result(5)
    return {"managed_sha256":digest(exe.with_suffix(".dll")),
            "separate_window_station":True, "sources":results}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe",type=Path)
    parser.add_argument("--java",type=Path)
    parser.add_argument("--vscode",type=Path)
    parser.add_argument("--report",type=Path)
    args = parser.parse_args()
    if not (args.java or args.vscode):
        parser.error("Supply at least one installed producer.")
    report(check(args.exe,[("java",args.java),("vscode",args.vscode)]),args.report)
