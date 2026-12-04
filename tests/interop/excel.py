"""Check named values and native Excel range fidelity in an isolated Excel instance."""
import argparse
from contextlib import contextmanager
import statistics
import sys
import tempfile
import time
from pathlib import Path

import pythoncom
import win32con
import win32event
import win32gui
import win32process
import win32com.client

from fixture import Clipboard, Process, TESTS, digest, private_desktop, report
from witness import Witness, available, reg, text

sys.path.insert(0, str(TESTS / "desktop"))
from verify import Client


def windows_for(pid):
    windows = []
    def collect(hwnd, _):
        if win32process.GetWindowThreadProcessId(hwnd)[1] == pid:
            windows.append(hwnd)
        return True
    win32gui.EnumWindows(collect, None)
    return windows


@contextmanager
def private_excel(program, directory):
    private_desktop()
    seed = directory / "fixture.csv"
    seed.write_text("AgentClipboard fixture\n", encoding="ascii")
    child = Process([program, "/x", "/safe", seed])
    pid = win32process.GetProcessId(child.handle)
    app = None
    try:
        deadline = time.monotonic() + 45
        while time.monotonic() < deadline:
            if win32event.WaitForSingleObject(child.handle, 0) == 0:
                raise RuntimeError("The isolated Excel process exited during startup.")
            for top in windows_for(pid):
                if win32gui.GetClassName(top) != "XLMAIN":
                    continue
                children = []
                win32gui.EnumChildWindows(top, lambda hwnd, _: children.append(hwnd) or True, None)
                for hwnd in children:
                    if win32gui.GetClassName(hwnd) != "EXCEL7":
                        continue
                    try:
                        _, result = win32gui.SendMessageTimeout(hwnd, 0x003D, 0, -16, 2, 1500)
                        native = pythoncom.ObjectFromLresult(result, pythoncom.IID_IDispatch, 0)
                        candidate = win32com.client.Dispatch(native).Application
                        if (win32process.GetWindowThreadProcessId(candidate.Hwnd)[1] == pid
                                and Path(candidate.ActiveWorkbook.FullName) == seed):
                            app = candidate
                            break
                    except (pythoncom.com_error, OSError, AttributeError, TypeError):
                        pass
                if app is not None:
                    break
            if app is not None:
                break
            time.sleep(.2)
        if app is None:
            classes = [win32gui.GetClassName(h) for h in windows_for(pid)]
            raise RuntimeError(f"No test workbook on the private desktop. Window classes: {classes}")
        app.DisplayAlerts = False
        app.EnableEvents = False
        yield app
    finally:
        if app is not None:
            try:
                app.ActiveWorkbook.Close(False)
                app.Quit()
            except pythoncom.com_error:
                pass
        if win32event.WaitForSingleObject(child.handle, 5000) == win32con.WAIT_TIMEOUT:
            child.terminate()
        child.result(5)


def compare_writes(sheet, clips, directory):
    rows = tuple(tuple(5 * row + col for col in range(5)) for row in range(20))
    block = sheet.Range("J4:N23")
    first = sheet.Range("J4")
    values = "\r\n".join("\t".join(map(str, row)) for row in rows)
    client = Client(clips.exe, directory / "vault")
    try:
        start = time.perf_counter()
        client.tool("clip_save", slot="numbers", text=values)
        save_ms = round(1000 * (time.perf_counter() - start), 2)
        client.tool("clip_stage", ref="numbers", if_sequence=clips.call("clip_status")["sequence"])
        def cellwise():
            for r, row in enumerate(rows, 1):
                for c, value in enumerate(row, 1):
                    block.Cells.Item(r, c).Value2 = value
        def direct():
            block.Value2 = rows
        def stage_and_paste():
            client.tool("clip_stage", ref="numbers", **{"as": "text"})
            sheet.Paste(Destination=first)
        methods = [("cell_by_cell", cellwise), ("bulk_range", direct), ("named_paste", stage_and_paste)]
        samples = {name: [] for name, _ in methods}
        for trial in range(6):
            shift = trial % len(methods)
            for name, write in methods[shift:] + methods[:shift]:
                block.ClearContents()
                start = time.perf_counter()
                write()
                assert block.Value2 == rows, name
                elapsed = round(1000 * (time.perf_counter() - start), 2)
                if trial:
                    samples[name].append(elapsed)
        return {"dimensions": [20, 5], "samples_ms": samples,
                "median_ms": {name: statistics.median(times) for name, times in samples.items()},
                "named_initial_save_ms": save_ms, "readback_each_trial": True,
                "driver": "Excel COM and persistent local MCP, prepared numeric inputs"}
    finally:
        client.close()


def check(exe, excel):
    with tempfile.TemporaryDirectory(prefix="AgentClip Excel ") as tmp:
        directory = Path(tmp)
        clips = Clipboard(exe, directory)
        with private_excel(excel, directory) as app:
            sheet = app.ActiveSheet
            rows = (("Material", "Qty", "UnitCost"), ("Stone", 2, 7.5), ("Clay", 3, 4))
            tsv = "\r\n".join("\t".join(map(str, row)) for row in rows)
            clips.call("clip_save", slot="price_block", text=tsv)
            clips.call("clip_save", slot="interruption", text="other clipboard work")
            for anchor, target in [("B4", "B4:D6"), ("F4", "F4:H6")]:
                clips.call("clip_stage", ref="interruption")
                clips.call("clip_stage", ref="price_block", **{"as": "text"})
                sheet.Paste(Destination=sheet.Range(anchor))
                assert sheet.Range(target).Value2 == rows, target
            assert sheet.Range("E4:E6").Value2 == ((None,), (None,), (None,))
            sheet.Range("B8").Formula = "=SUMPRODUCT(C5:C6,D5:D6)"
            assert sheet.Range("B8").Value2 == 27

            # Determine what an actual range's representations preserve after another copy.
            sheet.Range("A12").Value2 = 6
            sheet.Range("B12").Value2 = 7
            sheet.Range("C12").Formula = "=A12*B12"
            sheet.Range("C12").NumberFormat = "0.00"
            sheet.Range("C12").Font.Bold = True
            sheet.Range("A12:C12").Copy(Destination=sheet.Range("A14"))
            assert sheet.Range("C14").HasFormula and sheet.Range("C14").Value2 == 42
            witness = Witness()
            try:
                witness.publish([(13, text("independent fixture"))])
            finally:
                witness.close()
            initial = clips.call("clip_status")["sequence"]
            sheet.Range("A12:C12").Copy()
            receipt = clips.call("clip_save", slot="native_range", after_sequence=initial,
                                 allowed_errors=("protected_clip",))
            # Inspect only the documented privacy markers on our synthetic range, independently of the server.
            marker_values = {}
            probe = Witness()
            try:
                for marker in ("ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory"):
                    if not available(reg(marker)):
                        marker_values[marker] = "absent"
                    elif marker.startswith("Exclude"):
                        marker_values[marker] = "present"
                    else:
                        try:
                            data = probe.read(marker)
                            marker_values[marker] = int.from_bytes(data[:4], "little") if len(data) >= 4 else "malformed"
                        except OSError:
                            marker_values[marker] = "unavailable"
            finally:
                probe.close()
            if receipt.get("code") == "protected_clip":
                state = marker_values[receipt["marker"]]
                assert state == {"present":"present", "disabled":0, "unavailable":"unavailable", "malformed":"malformed"}.get(receipt["marker_state"]) or (
                    receipt["marker_state"] == "malformed" and isinstance(state, int) and state not in (0, 1)), (receipt, marker_values)
            app.CutCopyMode = False
            observed = {}
            targets = [("text", "A16", "C16"), ("auto", "A20", "C20")]
            for kind, start, end in targets if receipt["ok"] else []:
                clips.call("clip_stage", ref="interruption")
                staged = clips.call("clip_stage", ref="native_range", **{"as": kind})
                sheet.Paste(Destination=sheet.Range(start))
                cell = sheet.Range(end)
                observed[kind] = {"value": cell.Value2, "has_formula": bool(cell.HasFormula),
                                  "number_format": cell.NumberFormat, "bold": bool(cell.Font.Bold),
                                  "staged_formats": staged.get("published_formats", staged.get("formats"))}
                assert cell.Value2 == 42, kind
            clips.call("clip_save", slot="identifiers", text="00123\t00456")
            sheet.Range("A25").NumberFormat = "@"
            clips.call("clip_stage", ref="identifiers", **{"as": "text"})
            sheet.Paste(Destination=sheet.Range("A25"))
            ids = list(sheet.Range("A25:B25").Value2[0])
            assert ids == ["00123", 456], ids
            benchmark = compare_writes(sheet, clips, directory)
            return {"app": "Microsoft Excel", "version": app.Version, "build": str(app.Build),
                    "agentclip_sha256": digest(clips.exe), "managed_sha256": digest(clips.exe.with_suffix(".dll")),
                    "separate_window_station": True,
                    "named_tsv": {"dimensions": [3, 3], "verified_targets": ["B4:D6", "F4:H6"],
                                  "outside_column_blank": True, "calculated_sumproduct": 27},
                    "source_formula": "=A12*B12", "source_format": "0.00", "source_bold": True,
                    "native_excel_copy_preserves_formula": True,
                    "native_range_capture": receipt.get("code", "ok"),
                    "privacy_markers": marker_values, "blocking_marker": receipt.get("marker"),
                    "blocking_marker_state": receipt.get("marker_state"),
                    "source_kinds": receipt.get("kinds"), "native_range_paste": observed,
                    "tsv_id_paste": {"text_column": ids[0], "general_column": ids[1]},
                    "range_writes": benchmark}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("exe", type=Path)
    parser.add_argument("excel", type=Path)
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    report(check(args.exe, args.excel), args.report)
