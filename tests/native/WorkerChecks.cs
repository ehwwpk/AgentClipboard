using System.Diagnostics;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using AgentClip;

internal static class WorkerChecks
{
    private static void Check(bool result, string test)
    {
        if (!result) throw new Exception(test);
        Console.WriteLine($"PASS {test}");
    }

    public static async Task<int> Main(string[] args)
    {
        // This binary only writes on a disposable station created by tests/station.py.
        var station = new StringBuilder(256);
        Win32.GetUserObjectInformation(Win32.GetProcessWindowStation(), 2, station, station.Capacity * 2, out _);
        if (args.Length != 1 || args[0] != "--private-station" || station.ToString().Equals("WinSta0", StringComparison.OrdinalIgnoreCase) ||
            station.Length == 0 || !string.Equals(station.ToString(), Environment.GetEnvironmentVariable("AGENTCLIP_TEST_STATION"), StringComparison.Ordinal)) return 2;

        var policy = new Policy();
        using var normal = new NativeClipboard(policy);
        var sample = new ClipData { Text = "Native baseline 🎨\r\n雪 " };
        Check(normal.Status()["clipboard_available"]!.GetValue<bool>(), "private HWND available");
        var staged = await normal.StageAsync(sample, "auto", null, default);
        Check(staged["state"]!.GetValue<string>() == "staged", "native eager publication");
        Check(await IndependentlyRead() == sample.Text, "independent UTF-16 recipient");
        string? token = staged["sequence"]?.GetValue<string>();
        Check(token is not null, "published sequence available");
        Check((await normal.StageAsync(sample, "text", token, default))["state"]!.GetValue<string>() == "staged", "post-stage sequence accepted");

        string current = normal.Status()["sequence"]!.GetValue<string>();
        foreach (string cause in new[] { "expired", "future", "foreign station", "zero counter" })
        {
            var fields = Convert.FromBase64String(current.Replace('-', '+').Replace('_', '/') + "==");
            switch (cause)
            {
                case "expired": BinaryPrimitives.WriteInt64LittleEndian(fields.AsSpan(16), Environment.TickCount64 - 130000); break;
                case "future": BinaryPrimitives.WriteInt64LittleEndian(fields.AsSpan(16), Environment.TickCount64 + 60000); break;
                case "foreign station": fields[0] ^= 0xff; break;
                case "zero counter": BinaryPrimitives.WriteUInt32LittleEndian(fields.AsSpan(24), 0); break;
            }
            string altered = Convert.ToBase64String(fields).TrimEnd('=').Replace('+','-').Replace('/','_');
            try { await normal.StageAsync(sample, "text", altered, default); throw new Exception("Expected invalid observation."); }
            catch (ClipError e) when (e.Code == "stale_sequence") { }
            Check(await IndependentlyRead() == sample.Text, cause + " token cannot mutate the clipboard");
        }
        foreach (int failAt in new[] { 1, 2, 3, 4, 5 })
        {
            int count = 0;
            using var faulty = new NativeClipboard(policy, (id, handle) => ++count == failAt ? 0 : Win32.SetClipboardData(id, handle));
            try { await faulty.StageAsync(sample, "auto", null, default); throw new Exception("Partial write was reported as successful."); }
            catch (ClipError e) when (e.Code == "clipboard_write_incomplete")
            {
                var record = e.ToJson();
                Check((bool)record["clipboard_changed"]! && record["formats"]!.AsArray().Count == failAt - 1, $"partial publication at write {failAt}");
                Check(Win32.IsClipboardFormatAvailable(Win32.Text) == 0, $"content withheld at write {failAt}");
            }
        }
        // A failure on a later content format reports the first content actually published.
        int later = 0;
        using (var two = new NativeClipboard(policy, (id,h) => ++later == 6 ? 0 : Win32.SetClipboardData(id,h)))
        {
            try { await two.StageAsync(new ClipData { Html = "inert"u8.ToArray(), Text = "text" }, "auto", null, default); throw new Exception("Expected partial write."); }
            catch (ClipError e) when (e.Code == "clipboard_write_incomplete")
            { Check(e.ToJson()["formats"]!.AsArray().Last()!.GetValue<string>() == "HTML Format", "second content format partial receipt"); }
        }

        var baseline = (await normal.StageAsync(sample, "auto", null, default))["sequence"]!.GetValue<string>();
        using var cancelled = new CancellationTokenSource();
        var observing = normal.CaptureAsync(baseline, 240, null, false, default);
        var queued = normal.StageAsync(new ClipData { Text = "must never appear" }, "auto", null, cancelled.Token);
        cancelled.Cancel();
        try { await queued; throw new Exception("Expected cancellation."); }
        catch (OperationCanceledException) { }
        try { await observing; throw new Exception("Expected unchanged clipboard."); }
        catch (ClipError e) when (e.Code == "clipboard_unchanged") { }
        Check(await IndependentlyRead() == sample.Text, "cancelled queued mutation never runs");

        using (var limited = new NativeClipboard(new Policy { MaxNativeWorkingBytes = 256 }))
        {
            try { await limited.StageAsync(new ClipData { Text = new string('x', 240) }, "auto", null, default); throw new Exception("Expected working-memory preflight rejection."); }
            catch (ClipError e) when (e.Code == "payload_too_large") { }
            Check(await IndependentlyRead() == sample.Text, "aggregate native preflight preserves clipboard");
        }

        // Repeating real eager transfers catches GDI/USER handle growth after disposal.
        using var process = Process.GetCurrentProcess();
        int before = process.HandleCount;
        for (int i = 0; i < 75; i++) await normal.StageAsync(sample, "auto", null, default);
        process.Refresh();
        Check(process.HandleCount - before < 15, "bounded handle count over 75 stages");
        uint userBefore = GetGuiResources(process.Handle, 1), gdiBefore = GetGuiResources(process.Handle, 0);
        for (int i = 0; i < 24; i++)
        {
            using var shortLived = new NativeClipboard(policy);
            await shortLived.StageAsync(sample, "auto", null, default);
        }
        Check(GetGuiResources(process.Handle, 1) <= userBefore + 2 && GetGuiResources(process.Handle, 0) <= gdiBefore + 2,
            "GDI and USER counts bounded over 24 HWND lifetimes");
        return 0;
    }

    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint process, uint kind);

    private static async Task<string?> IndependentlyRead()
    {
        for (int i = 0; i < 20; i++)
        {
            if (Win32.OpenClipboard(0) != 0)
            {
                try
                {
                    var data = Win32.GetClipboardData(13);
                    if (data == 0) return null;
                    nint pointer = Win32.GlobalLock(data);
                    try { return System.Runtime.InteropServices.Marshal.PtrToStringUni(pointer); }
                    finally { Win32.GlobalUnlock(data); }
                }
                finally { Win32.CloseClipboard(); }
            }
            await Task.Delay(10);
        }
        throw new Exception("Independent witness was busy.");
    }
}