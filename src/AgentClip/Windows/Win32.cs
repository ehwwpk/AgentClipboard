using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentClip;

internal static class Win32
{
    internal const uint Text = 13, Bitmap = 2, Dib = 8, DibV5 = 17, HDrop = 15;
    internal const uint ClipboardUpdate = 0x031d;
    [DllImport("user32.dll", SetLastError = true)] internal static extern int OpenClipboard(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)] internal static extern int CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] internal static extern int EmptyClipboard();
    [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] internal static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder name, int size);

    // The owner is advisory. Brokers and hidden windows can publish on behalf of another app.
    internal static JsonObject? SourceApp()
    {
        nint owner = GetClipboardOwner();
        if (owner == 0 || GetWindowThreadProcessId(owner, out uint pid) == 0 || pid > int.MaxValue) return null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            var result = new JsonObject { ["app"] = process.ProcessName };
            var name = new StringBuilder(256);
            if (GetClassName(owner, name, name.Capacity) > 0) result["window_class"] = name.ToString();
            return result;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        { return null; }
    }
    [DllImport("user32.dll", SetLastError = true)] internal static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true)] internal static extern nint SetClipboardData(uint format, nint hmem);
    [DllImport("user32.dll", SetLastError = true)] internal static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll")] internal static extern int IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] internal static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetClipboardFormatName(uint format, StringBuilder name, int len);
    [DllImport("user32.dll", SetLastError = true)] internal static extern int AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] internal static extern int RemoveClipboardFormatListener(nint hwnd);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern nint GlobalAlloc(uint flags, nuint length);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern int GlobalUnlock(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern nint GlobalFree(nint handle);
    [DllImport("user32.dll")] internal static extern nint GetProcessWindowStation();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern int GetUserObjectInformation(nint handle, int index, StringBuilder buffer, int bytes, out int length);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern int GetTokenInformation(SafeAccessTokenHandle token, int kind, [Out] byte[] output, int capacity, out int used);

    internal static (string Station, bool Session) Identity()
    {
        using var process = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        var token = new byte[128];
        var name = new StringBuilder(256);
        if (process.SessionId == 0 || GetTokenInformation(identity.AccessToken, 10, token, token.Length, out var count) == 0 || count < 16 ||
            GetUserObjectInformation(GetProcessWindowStation(), 2, name, name.Capacity * 2, out _) == 0)
            return ("unavailable-" + Guid.NewGuid().ToString("N"), false);
        var identityBytes = Encoding.UTF8.GetBytes($"{process.SessionId}/{Convert.ToHexString(token.AsSpan(8, 8))}/{name.ToString().ToUpperInvariant()}");
        return (Convert.ToHexString(SHA256.HashData(identityBytes)[..16]), true);
    }

    internal static ClipError Unavailable() => new("clipboard_unavailable", "Windows clipboard access is unavailable in this session.", "Start the executable in the same signed-in Windows session as the source and destination.");

    internal static List<uint> Enumerate()
    {
        var found = new List<uint>();
        for (uint id = 0; ; )
        {
            id = EnumClipboardFormats(id);
            if (id == 0)
            {
                if (Marshal.GetLastPInvokeError() != 0) throw Unavailable();
                return found;
            }
            if (found.Count == 128) throw ImageCodec.TooLarge();
            found.Add(id);
        }
    }

    internal static byte[] Read(uint format, int maximum)
    {
        var handle = GetClipboardData(format);
        if (handle == 0) throw ImageCodec.Invalid("clipboard handle");
        var size = GlobalSize(handle);
        if (size == 0) throw ImageCodec.Invalid("clipboard memory");
        if (size > (nuint)Math.Max(0, maximum)) throw ImageCodec.TooLarge();
        var pointer = GlobalLock(handle);
        if (pointer == 0) throw ImageCodec.Invalid("clipboard memory");
        try
        {
            var result = new byte[(int)size];
            Marshal.Copy(pointer, result, 0, result.Length);
            return result;
        }
        finally { GlobalUnlock(handle); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Type, Width, Height, WidthBytes;
        public ushort Planes, BitsPixel;
        public nint Bits;
    }
    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")] private static extern int GetBitmapObject(nint bitmap, int size, out BitmapInfo info);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint reference);
    [DllImport("gdi32.dll")] private static extern int DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint dc, nint bitmap, uint startLine, uint lineCount, nint bits, nint info, uint colorUse);

    // CF_BITMAP is a GDI object. Windows sometimes advertises a synthesized
    // DIB that it cannot return across processes, particularly on private stations.
    internal static byte[] ReadBitmap(int remaining, Policy p)
    {
        var bitmap = GetClipboardData(Bitmap); // borrowed; never DeleteObject
        if (bitmap == 0 || GetBitmapObject(bitmap, Marshal.SizeOf<BitmapInfo>(), out var info) == 0 || info.Width <= 0 || info.Height <= 0)
            throw ImageCodec.Invalid("HBITMAP");
        long pixels = (long)info.Width * info.Height;
        if (pixels > p.MaxPixels || pixels > p.MaxDecodedBytes / 4 || pixels > (remaining - 40L) / 4) throw ImageCodec.TooLarge();
        int bytes = checked((int)(pixels * 4));
        var result = new byte[40 + bytes];
        BinaryPrimitives.WriteInt32LittleEndian(result, 40);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), info.Width);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), -info.Height);
        result[12] = 1; result[14] = 32;
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(20), bytes);
        var dc = CreateCompatibleDC(0);
        if (dc == 0) throw ImageCodec.Invalid("bitmap device context");
        try
        {
            var pin = GCHandle.Alloc(result, GCHandleType.Pinned);
            try
            {
                nint header = pin.AddrOfPinnedObject();
                if (GetDIBits(dc, bitmap, 0, (uint)info.Height, header + 40, header, 0) != info.Height) throw ImageCodec.Invalid("HBITMAP rows");
            }
            finally { pin.Free(); }
        }
        finally { DeleteDC(dc); }
        return result;
    }

    // Privacy markers have a DWORD payload. A malformed marker fails closed.
    internal static string MarkerState(uint format)
    {
        var handle = GetClipboardData(format);
        if (handle == 0) return "unavailable";
        if (GlobalSize(handle) < 4) return "malformed";
        var ptr = GlobalLock(handle);
        if (ptr == 0) return "unavailable";
        try { return Marshal.ReadInt32(ptr) switch { 0 => "disabled", 1 => "allowed", _ => "malformed" }; }
        finally { GlobalUnlock(handle); }
    }

    internal sealed class Buffer : IDisposable
    {
        internal uint Format { get; }
        internal string Name { get; }
        internal nint Handle { get; private set; }
        internal Buffer(uint format, string name, byte[] bytes)
        {
            Format = format;
            Name = name;
            Handle = GlobalAlloc(0x42, (nuint)bytes.Length); // GHND = MOVEABLE | ZEROINIT
            if (Handle == 0) throw ImageCodec.TooLarge();
            var address = GlobalLock(Handle);
            if (address == 0) { Dispose(); throw Unavailable(); }
            try { Marshal.Copy(bytes, 0, address, bytes.Length); }
            catch { GlobalUnlock(Handle); Dispose(); throw; }
            GlobalUnlock(Handle);
        }
        internal void Transfer() => Handle = 0;
        public void Dispose()
        {
            if (Handle != 0) { GlobalFree(Handle); Handle = 0; }
        }
    }
}
