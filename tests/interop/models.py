"""Move an OBJ and MTL through Explorer, then open the delivered model in installed editors."""
import argparse
from contextlib import contextmanager
import json
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

from fixture import Clipboard, TESTS, digest, report

OBJ = """mtllib stone.mtl
o AgentStone
v 0 0 0
v 1 0 0
v 0 1 0
v 0 0 1
usemtl AgentStone
s 1
f 1 3 2
f 1 2 4
f 2 3 4
f 3 1 4
"""
MTL = "newmtl AgentStone\nKd 0.4 0.6 0.8\n"


@contextmanager
def temporary_project():
    directory = tempfile.TemporaryDirectory(prefix="AgentClip model ")
    try:
        yield Path(directory.name)
    finally:
        # Unity's child workers may hold the project directory briefly after editor exit.
        for _ in range(60):
            try:
                directory.cleanup()
                break
            except PermissionError:
                time.sleep(.25)
        else:
            directory.cleanup()


def transfer(exe, root):
    # Invoked only on a genuinely independent Windows clipboard.
    from witness import private_desktop
    private_desktop()
    sys.path.insert(0, str(TESTS / "desktop"))
    from native_ui import NativeUi
    source = root / "exports"
    source.mkdir()
    assets = root / "project" / "Assets"
    (source / "stone.obj").write_text(OBJ, encoding="ascii")
    (source / "stone.mtl").write_text(MTL, encoding="ascii")
    originals = {path.name: digest(path) for path in source.iterdir()}
    clips = Clipboard(exe, root, source)
    ui = NativeUi(source, assets, "fixture")
    try:
        ui.overwrite()
        seq = clips.call("clip_status")["sequence"]
        ui.copy_files()
        save = clips.call("clip_save", slot="stone", expect_kind="files", file_mode="snapshot",
                          after_sequence=seq)
        assert "files" in save["kinds"]
        ui.overwrite()
        for name in originals:
            (source / name).unlink()
        clips.call("clip_stage", ref="stone", **{"as": "files"})
        ui.focus_files()
        ui.paste_files()
        deadline = time.monotonic() + 12
        while not all((assets / n).is_file() for n in originals) and time.monotonic() < deadline:
            time.sleep(.05)
        assert {n: digest(assets / n) for n in originals} == originals
    finally:
        ui.close()
    (root / "transfer.json").write_text(json.dumps(originals), encoding="ascii")


def run(exe, blender, unity, unity_version):
    if not (blender or unity):
        raise ValueError("Choose at least one installed editor.")
    with temporary_project() as root:
        project = root / "project"
        assets = project / "Assets"
        assets.mkdir(parents=True)
        subprocess.run([sys.executable, TESTS / "station.py", "--", sys.executable,
                        Path(__file__).resolve(), exe, "--transfer", root], check=True, timeout=90)
        result = {"agentclip_sha256": digest(exe), "managed_sha256": digest(exe.with_suffix(".dll")),
                  "transport": "Explorer copy / snapshot / Explorer paste",
                  "source_removed_before_stage": True,
                  "equal_file_sha256": json.loads((root / "transfer.json").read_text())}
        if blender:
            blender_output = root / "blender.json"
            check_script = Path(__file__).with_name("blender_mesh.py")
            proc = subprocess.run([blender, "--background", "--factory-startup", "--disable-autoexec",
                                   "--python-exit-code", "1", "--python", check_script, "--",
                                   assets / "stone.obj", blender_output], capture_output=True, timeout=100)
            if proc.returncode or not blender_output.is_file():
                raise RuntimeError(proc.stdout.decode(errors="replace")[-2200:])
            result["blender"] = json.loads(blender_output.read_text())
            print("Blender mesh and material verified", flush=True)
        if unity:
            packages = project / "Packages"
            packages.mkdir()
            (packages / "manifest.json").write_text('{"dependencies":{}}\n')
            settings = project / "ProjectSettings"
            settings.mkdir()
            (settings / "ProjectVersion.txt").write_text("m_EditorVersion: " + unity_version + "\n")
            editor = assets / "Editor"
            editor.mkdir()
            shutil.copyfile(Path(__file__).with_name("MeshReceipt.cs"), editor / "MeshReceipt.cs")
            logfile = root / "unity.log"
            proc = subprocess.run([unity, "-batchmode", "-nographics", "-quit", "-projectPath", project,
                                   "-executeMethod", "MeshReceipt.Check", "-logFile", logfile], timeout=240)
            unity_output = project / "mesh-check.json"
            if proc.returncode or not unity_output.is_file():
                errors = [s for s in logfile.read_text(errors="replace").splitlines()
                          if any(k in s.lower() for k in ("error", "failed", "exception", "license"))]
                raise RuntimeError("Unity import failed: " + "\n".join(errors[-12:]))
            result["unity"] = json.loads(unity_output.read_text(encoding="utf-8-sig"))
            print("Unity imported mesh verified", flush=True)
        return result


if __name__ == "__main__":
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("exe", type=Path)
    args.add_argument("--transfer", type=Path, help=argparse.SUPPRESS)
    args.add_argument("--blender", type=Path)
    args.add_argument("--unity", type=Path)
    args.add_argument("--unity-version", default="6000.3.8f1")
    args.add_argument("--report", type=Path)
    options = args.parse_args()
    if options.transfer:
        transfer(options.exe.resolve(strict=True), options.transfer)
    else:
        report(run(options.exe.resolve(strict=True), options.blender, options.unity, options.unity_version),
               options.report)
