"""Independent Windows producer/recipient tests against the extracted agentclip.exe.

python tests/station.py -- <python> tests/native/verify.py --exe <absolute agentclip.exe>
"""
import argparse
import base64
import io
import json
import os
import platform
import importlib.metadata
import pathlib
import struct
import tempfile
import time
import zlib

from PIL import Image, ImageChops
from witness import Witness, DelayedSource, Process, available, dib, dib_image, digest, files, hbitmap, make_html, private_desktop, reg, seq, text


def png(image):
    stream = io.BytesIO()
    image.save(stream, "PNG", compress_level=3)
    return stream.getvalue()


def equal_pixels(expected, actual, opaque=False):
    if expected.size != actual.size:
        return False
    expected = expected.convert("RGBA").copy()
    if opaque:
        expected.putalpha(255)
    if expected.getchannel("A").tobytes() != actual.getchannel("A").tobytes():
        return False
    difference = ImageChops.difference(expected.convert("RGB"), actual.convert("RGB"))
    difference.paste(0, (0, 0), expected.getchannel("A").point(lambda a: 255 if a == 0 else 0))
    return difference.getbbox() is None


def run(exe, folder, report):
    private_desktop()
    vault, roots = folder / "private db", folder / "allowed input"
    roots.mkdir()
    args = [exe, "--data-dir", vault, "--workspace", "native-tests", "--allow-root", roots]
    env = dict(os.environ, PATH=str(pathlib.Path(os.environ["SystemRoot"]) / "System32"))
    env.pop("DOTNET_ROOT", None)
    env.pop("DOTNET_ROOT_X64", None)
    witness = Witness()
    results = {"passed": [], "hashes": {}, "failed": [],
        "exe_sha256": digest(exe.read_bytes()), "managed_sha256": digest((exe.parent / "agentclip.dll").read_bytes()),
        "os": platform.platform(), "python": platform.python_version(),
        "pywin32": importlib.metadata.version("pywin32"), "Pillow": importlib.metadata.version("Pillow"),
        "station": "private Windows window station and disposable desktop",
        "child_path": "Windows System32 only"}

    def check(value, name):
        if not value:
            raise AssertionError(name)
        results["passed"].append(name)
        print("PASS", name, flush=True)

    def call(tool, data=None, code=None):
        rc, out, err = Process([*args, "call", tool], json.dumps(data or {}, ensure_ascii=False).encode(), env).result()
        value = json.loads(out)
        if err or ((rc == 0) != (code is None)) or (code and value.get("code") != code):
            raise RuntimeError(f"{tool} expected {code or 'success'}, got {value.get('code')} and exit {rc}")
        return value

    def save(slot, **opts): return call("clip_save", dict(slot=slot, **opts))
    def stage(slot, **opts): return call("clip_stage", {"ref": slot, **opts})
    def observe(): return call("clip_status")["sequence"]

    def image_handoff(slot, formats, expected, original=None, opaque=False):
        witness.publish(formats)
        saved = save(slot, expect_kind="image")
        check((saved["width"], saved["height"]) == expected.size, slot + " source dimensions")
        witness.publish([(13, text("overwritten"))])
        stage(slot, **{"as": "image"})
        raw = witness.read("PNG")
        actual = Image.open(io.BytesIO(raw)).convert("RGBA")
        check(equal_pixels(expected, actual, opaque), slot + " PNG recipient pixels")
        fallback = dib_image(witness.read(17))
        check(equal_pixels(expected, fallback, opaque), slot + " DIBV5 recipient pixels")
        if original:
            check(raw[:len(original)] == original and not any(raw[len(original):]), slot + " original PNG hash")
        results["hashes"][slot] = {
            "png_sha256": digest(raw[:len(original)] if original else raw),
            "dib_rgba_sha256": digest(fallback.tobytes())
        }

    try:
        source_text = "AgentClipboard 設計 🎨\r\n\tα  "
        witness.publish([(13, text(source_text))])
        observed = seq()
        status = call("clip_status")
        check(status["clipboard_available"] and seq() == observed, "status leaves clipboard sequence untouched")
        rc, _, errors = Process([*args, "doctor", "--json"], env=env).result()
        check(rc == 0 and not errors and seq() == observed, "doctor leaves clipboard sequence untouched")
        check("source" not in save("original", expect_kind="text"), "source owner metadata is off by default")
        (vault / "config.json").write_text(json.dumps({"version":1, "record_source_app":True}), encoding="utf-8")
        origin = save("owner_check").get("source", {})
        check(origin.get("app","").lower().startswith("python") and set(origin)=={"app","window_class"},
              "opt-in capture identifies the owning process and window class")
        check(call("clip_read",{"ref":"owner_check"})["source"] == origin and stage("owner_check")["source"] == origin,
              "persisted owner metadata reaches read and stage receipts")
        (vault / "config.json").unlink()
        witness.publish([(13, text("changed"))])
        staged = stage("original")
        check(witness.edit_paste() == source_text, "real WM_PASTE native edit after writer exit, Unicode CRLF spaces")
        results["hashes"]["edit_utf8_sha256"] = digest(witness.edit_paste().encode())
        check(staged.get("sequence") is not None, "post-stage observation returned")
        stage("original", if_sequence=staged["sequence"])
        check(witness.edit_paste() == source_text, "post-close sequence accepted by a new process")
        call("clip_save", {}, "protected_clip")
        check(True, "explicit recapture of staged item rejected")
        for f in ("CanUploadToCloudClipboard", "CanIncludeInClipboardHistory"):
            check(struct.unpack_from("<I", witness.read(f))[0] == 0, "zero " + f)
        check(bool(available(reg("ExcludeClipboardContentFromMonitorProcessing"))), "history exclusion marker")
        prior = observe()
        call("clip_save", {"after_sequence": prior, "wait_ms": 35}, "clipboard_unchanged")
        witness.publish([(13, text(""))])
        save("empty", after_sequence=prior)
        stage("empty")
        check(witness.read(13).startswith(b"\0\0") and witness.edit_paste() == "", "empty Unicode text")
        old = observe()
        witness.publish([(13, text("new sentinel"))])
        call("clip_stage", {"ref": "original", "if_sequence": old}, "sequence_conflict")
        check(witness.edit_paste() == "new sentinel", "stale stage preserves clipboard")
        call("clip_save", {"expect_kind": "files"}, "wrong_kind")
        with witness.opened():
            call("clip_save", {}, "clipboard_busy")
        check(True, "clipboard contention distinguished from no-change")
        witness.publish([(13, text("A") + b"\xff\xeeB")])
        save("padded_text")
        stage("padded_text")
        check(witness.edit_paste() == "A", "Unicode stops at its aligned terminator before nonzero allocation slack")
        witness.publish([("Fixture Unhandled", b"unrecognized")])
        call("clip_save", {}, "unsupported_format")
        check(True, "unknown-only rejected")
        witness.publish([(13, text(source_text)), ("Fixture Unhandled", b"unrecognized")])
        call("clip_save", {"require_all_supported": True}, "unsupported_format")
        check(save("partial").get("partial") is True, "mixed unknown strict rejection and partial receipt")
        for marker in ("CanIncludeInClipboardHistory", "ExcludeClipboardContentFromMonitorProcessing"):
            witness.publish([(13, b"\x00\xd8\x00\x00"), (marker, b"\0"*4)])
            call("clip_save", {}, "protected_clip")
            check(True, marker + " checked before invalid source text")
        delayed = DelayedSource("private test input", protected=True)
        try:
            call("clip_save", {}, "protected_clip")
            check(not delayed.rendered.is_set(), "protected delayed owner never receives WM_RENDERFORMAT")
        finally: delayed.close()
        delayed = DelayedSource("on demand 雪")
        try:
            before = observe()
            call("clip_save", {"after_sequence": before, "wait_ms": 25}, "clipboard_unchanged")
            check(not delayed.rendered.is_set(), "unobservable change returns without forcing delayed data")
            save("delayed")
            check(delayed.rendered.is_set(), "unprotected source receives a real WM_RENDERFORMAT")
        finally: delayed.close()
        stage("delayed")
        check(witness.edit_paste() == "on demand 雪", "delayed-render capture survives producer exit")
        witness.publish([(13, text("cloud restricted")), ("CanUploadToCloudClipboard", b"\0"*4)])
        save("restricted")
        stage("restricted")
        check(witness.read("CanUploadToCloudClipboard")[:4] == b"\0"*4, "independent cloud-only source allowed and re-staged restricted")

        html = make_html("雪🎨 &amp; α")
        witness.publish([("HTML Format", html+b"\0\xff\xfe"), (13, text(source_text))])
        save("rich")
        stage("rich")
        check(witness.read("HTML Format").rstrip(b"\0") == html and witness.edit_paste() == source_text, "UTF-8 HTML exact bytes and plain-text companion")
        stage("rich", **{"as": "html"})
        check(not available(13) and available(reg("HTML Format")), "HTML-only narrowing")
        stage("rich", **{"as": "text"})
        check(available(13) and not available(reg("HTML Format")), "text-only narrowing")
        no_context = make_html("雪", sentinel=True)
        witness.publish([("HTML Format", no_context)])
        save("fragment")
        stage("fragment")
        check(witness.read("HTML Format").rstrip(b"\0") == no_context, "HTML -1 context offsets")
        begin = html.index("雪".encode())
        corrupt = html.replace(f"StartFragment:{begin:010d}".encode(), f"StartFragment:{begin+1:010d}".encode())
        witness.publish([("HTML Format", corrupt)])
        call("clip_save", {}, "invalid_format")
        check(True, "HTML byte offset in multibyte character rejected")

        small = Image.new("RGBA", (3, 2))
        small.putdata([(24,40,180,0),(202,30,70,128),(0,200,60,255),(255,0,0,255),(80,20,255,255),(3,19,88,128)])
        independent_png = png(small)
        image_handoff("png_only", [("PNG", independent_png)], small, independent_png)
        image_handoff("mixed_pixels", [("PNG", independent_png), (13, text(source_text)), ("HTML Format", html)], small, independent_png)
        stage("mixed_pixels")
        check(witness.edit_paste() == source_text and witness.read("HTML Format").rstrip(b"\0") == html, "mixed pixels text HTML retained in same capture")
        for topdown in (False, True):
            image_handoff("padded24_"+("down" if topdown else "up"), [(8, dib(small,24,topdown))], small, opaque=True)
            image_handoff("bgra_"+("down" if topdown else "up"), [(17, dib(small,32,topdown,True))], small)
        image_handoff("legacy_bgrx", [(8, dib(small,32,False))], small, opaque=True)
        image_handoff("hbitmap_only", [(2, hbitmap(small))], small, opaque=True)
        large = Image.new("RGBA",(3840,2160),(35,84,190,255))
        large.putpixel((0,0), (100,75,19,128))
        large.putpixel((3839,2159), (9,177,98,255))
        large_png = png(large)
        image_handoff("four_k", [("PNG",large_png)], large, large_png)
        config = vault / "config.json"
        config.write_text(json.dumps({"version":1,"max_native_working_bytes":100 * 1024 * 1024}), encoding="utf-8")
        try:
            witness.publish([(13, text("working-memory sentinel"))])
            call("clip_stage", {"ref":"four_k"}, "payload_too_large")
            check(witness.edit_paste() == "working-memory sentinel", "4K composite memory preflight rejects before replacing the clipboard")
        finally: config.unlink()
        thumb = call("clip_read", {"ref":"four_k","view":"thumbnail"})
        thumbs = base64.b64decode(thumb["content"][0]["data"])
        with Image.open(io.BytesIO(thumbs)) as bitmap:
            check(max(bitmap.size) <= 256 and len(thumbs) <= 128 * 1024, "bounded real PNG thumbnail")
        broken = bytearray(independent_png)
        struct.pack_into(">I", broken, 16, 0x7fffffff)
        struct.pack_into(">I", broken, 29, zlib.crc32(broken[12:29]))
        witness.publish([("PNG", bytes(broken))])
        call("clip_save", {}, "payload_too_large")
        check(True, "bomb-sized PNG dimension rejected")
        witness.publish([(8, b"\x28\0\0\0"+b"\x7f"*36)])
        call("clip_save", {}, "payload_too_large")
        check(True, "oversize DIB geometry rejected")

        a, b = roots/"α place"/"mesh.obj", roots/"雪 place"/"mesh.obj"
        for idx, p in enumerate((a, b)):
            p.parent.mkdir()
            p.write_bytes(bytes([20+idx])*13)
        witness.publish([(15, files([b,a])+b"\x81\xf1\x03"), ("Preferred DropEffect", struct.pack("<I",2))])
        save("meshes")
        witness.publish([(13, text("unrelated"))])
        stage("meshes")
        received = witness.files()
        check(len(received) == 2 and all(path.name == original.name and path.samefile(original)
                                         for path, original in zip(received, (b, a))),
              "DragQueryFileW order and same basenames")
        check(witness.read("Preferred DropEffect")[:4] == struct.pack("<I",1) and a.exists() and b.exists(), "cut source stages copy with originals retained")
        a.write_bytes(b"new byte values")
        stage("meshes")
        check(witness.files()[1].read_bytes() == b"new byte values", "reference follows current file")
        witness.publish([(15, files([b,a]))])
        save("frozen", file_mode="snapshot")
        expected = [b.read_bytes(), a.read_bytes()]
        a.unlink()
        b.unlink()
        witness.publish([(13, text("files sentinel"))])
        call("clip_stage", {"ref":"meshes"}, "source_missing")
        check(witness.edit_paste() == "files sentinel", "missing reference leaves current clipboard intact")
        staged = stage("frozen")
        materialized = witness.files()
        check("files_valid_until" in staged and [p.read_bytes() for p in materialized] == expected and materialized[0] != materialized[1],
              "snapshot bytes and order after originals deleted")
        results["hashes"]["snapshot_files_sha256"] = [digest(p.read_bytes()) for p in materialized]
        id_ = call("clip_drop",{"ref":"frozen"})["id"]
        call("clip_drop",{"ref":id_})
        check(all(p.is_file() for p in materialized), "logical deletion preserves live materialization")
        witness.publish([(13,text("retry A"))])
        first = call("clip_save", {"slot":"retry_clip","request_id":"retry-native"})
        witness.publish([(13,text("retry B"))])
        second = call("clip_save", {"slot":"retry_clip","request_id":"retry-native"})
        stage("retry_clip")
        check(first["id"] == second["id"] and witness.edit_paste() == "retry A", "lost-reply replay after clipboard change")
        for slot in ("png_only","original","png_only"):
            stage(slot)
            if slot == "original": check(witness.edit_paste() == source_text, "restart golden text paste")
            else: check(witness.read("PNG")[:len(independent_png)] == independent_png, "restart golden image bytes")

        wargs = [exe, "--data-dir", folder/"watch db", "--workspace", "watch-fixture"]
        def watched_status():
            rc,out,err = Process([*wargs,"call","clip_status"], b"{}",env).result()
            assert rc == 0 and not err
            return json.loads(out)["watcher"]
        def history():
            rc,out,err = Process([*wargs,"call","clip_list"], b'{"scope":"history","limit":100}',env).result()
            assert rc == 0 and not err
            return json.loads(out)["items"]
        witness.publish([(13,text("watch off"))])
        check(len(history()) == 0, "watcher off captures nothing")
        watcher = Process([*wargs, "watch"], env=env)
        try:
            for _ in range(30):
                status = watched_status()
                if status.get("running") or status.get("state") == "running": break
                time.sleep(.06)
            time.sleep(.3)
            witness.publish([(13,text("watch on"))])
            for _ in range(30):
                if history(): break
                time.sleep(.06)
            check(len(history()) == 1, "WM_CLIPBOARDUPDATE stores an allowed copy once")
            witness.publish([(13,text("no persist")),("CanIncludeInClipboardHistory",b"\0"*4)])
            time.sleep(.15)
            stage("original")
            time.sleep(.35)
            check(len(history()) == 1, "watcher skips history-protected and sibling-process stages")
            for i in range(10): witness.publish([(13,text("rapid"+str(i)))])
            time.sleep(.35)
            check(1 < len(history()) <= 11, "rapid notifications stay coalesced and bounded")
        finally:
            watcher.terminate()
            watcher.result()
    except Exception as e:
        results["failed"].append(str(e))
        raise
    finally:
        witness.close()
        if report: pathlib.Path(report).write_text(json.dumps(results, indent=2)+"\n", encoding="utf-8")
    print(json.dumps({"passed": len(results["passed"]), "failed": len(results["failed"]), "hashes": results["hashes"]}), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", required=True, type=pathlib.Path)
    parser.add_argument("--report", type=pathlib.Path)
    options = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="AgentClip native tests ") as folder:
        run(options.exe.resolve(), pathlib.Path(folder), options.report)
