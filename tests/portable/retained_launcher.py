"""Verify a stable launcher retained across two real release layouts using a disposable install root."""
import argparse
import hashlib
from io import BytesIO
import os
from pathlib import Path
import re
import subprocess
import tempfile
from urllib.request import urlopen
from zipfile import ZipFile


def published_launcher(version, digest, directory):
    name = f"AgentClipboard-{version}-win-x64.zip"
    if directory and (directory / name).is_file():
        data = (directory / name).read_bytes()
    else:
        url = f"https://github.com/ehwwpk/AgentClipboard/releases/download/v{version}/{name}"
        with urlopen(url, timeout=60) as response:
            data = response.read(20 << 20)
    if hashlib.sha256(data).hexdigest() != digest:
        raise ValueError(f"Historical fixture checksum mismatch for {name}")
    with ZipFile(BytesIO(data)) as archive:
        return archive.read("AgentClipboard/agentclip-launcher.exe")


def verify(installer, archive, directory):
    name = re.fullmatch(r"AgentClipboard-(\d+\.\d+\.\d+)-win-x64\.zip", archive.name)
    if not name:
        raise ValueError("Use the Windows ZIP with its published release filename.")
    version = name.group(1)
    first = published_launcher("1.1.0", "9a1dc210c421cfa7ee148e5455b771c78d784278126a7dc6d2e4c39c1f2e3a69", directory)
    second = published_launcher("1.2.0", "32310bd2704d52f84b706924c883f39c5bee891e15ee0b95de3b83c184840488", directory)
    ps = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
    with tempfile.TemporaryDirectory(prefix="AgentClip retained launcher ") as folder:
        root = Path(folder)
        stable = root / "bin/agentclip.exe"
        pointer = stable.with_name("current.txt")
        stable.parent.mkdir()
        stable.write_bytes(first)
        previous = root / "1.2.0/agentclip-launcher.exe"
        previous.parent.mkdir()
        previous.write_bytes(second)
        pointer.write_text("1.2.0", encoding="ascii")
        run = [ps, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", installer,
               "-Archive", archive, "-InstallRoot", root, "-NoRegister", "-NoPath"]
        # The retained launcher must start the selected release after an upgrade and after a repeat install.
        for _ in range(2):
            subprocess.run(run, cwd=root, check=True, stdout=subprocess.DEVNULL, timeout=60)
            if pointer.read_text() != version or subprocess.check_output([stable, "--version"], text=True).strip() != version:
                raise RuntimeError("The retained launcher failed to activate the requested version.")
        stable.write_bytes(b"unrecognized launcher fixture")
        pointer.write_text("1.2.0", encoding="ascii")
        rejected = subprocess.run(run, cwd=root, capture_output=True, timeout=60)
        if (not rejected.returncode or b"differs from its versioned copy" not in rejected.stderr
                or pointer.read_text() != "1.2.0"):
            raise RuntimeError("An unrecognized launcher was not refused before changing the active version.")
    print("PASS retained 1.1 launcher across 1.2 upgrade, repeat install, and rejection of an unknown launcher")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("installer", type=Path)
    parser.add_argument("archive", type=Path)
    parser.add_argument("--archive-directory", type=Path)
    args = parser.parse_args()
    verify(args.installer.resolve(strict=True), args.archive.resolve(strict=True), args.archive_directory)
