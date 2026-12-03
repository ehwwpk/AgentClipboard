using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;

namespace AgentClip;

internal static class ClipboardFormats
{
    private static readonly UnicodeEncoding Wide = new(false, false, true);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string Text(byte[] raw)
    {
        if (raw.Length < 2 || raw.Length % 2 != 0) throw ImageCodec.Invalid("Unicode text");
        var end = FirstWideNul(raw, 0);
        if (end < 0 || raw.AsSpan(end).IndexOfAnyExcept((byte)0) >= 0) throw ImageCodec.Invalid("Unicode text termination");
        try { return Wide.GetString(raw, 0, end); }
        catch (DecoderFallbackException) { throw ImageCodec.Invalid("UTF-16"); }
    }

    internal static byte[] Text(string text)
    {
        if (text.Contains('\0')) throw ImageCodec.Invalid("Unicode text");
        try { return Wide.GetBytes(text + "\0"); }
        catch (EncoderFallbackException) { throw ImageCodec.Invalid("UTF-16"); }
    }

    internal static byte[] Html(byte[] raw)
    {
        var end = Array.IndexOf(raw, (byte)0);
        if (end < 0) end = raw.Length;
        if (raw.AsSpan(end).IndexOfAnyExcept((byte)0) >= 0) throw ImageCodec.Invalid("HTML termination");
        try { _ = Utf8.GetCharCount(raw, 0, end); }
        catch (DecoderFallbackException) { throw ImageCodec.Invalid("HTML UTF-8"); }
        Dictionary<string, int> offsets = new(StringComparer.OrdinalIgnoreCase);
        var version = false;
        int pos = 0, headerEnd = 0;
        while (pos < end && pos < 16384)
        {
            if (offsets.TryGetValue("StartHTML", out int start) && start >= 0 && pos >= start) break;
            if (offsets.TryGetValue("StartFragment", out int fragment) && pos >= fragment) break;
            var lineEnd = raw.AsSpan(pos, Math.Min(end - pos, 16384 - pos)).IndexOfAny((byte)10, (byte)13);
            if (lineEnd < 0) break;
            var line = raw.AsSpan(pos, lineEnd);
            var colon = line.IndexOf((byte)':');
            if (colon <= 0 || colon > 32) break;
            var key = Encoding.ASCII.GetString(line[..colon]);
            if (!key.All(c => char.IsAsciiLetter(c))) break;
            if (key.Equals("Version", StringComparison.OrdinalIgnoreCase))
            {
                if (version || pos != 0) throw ImageCodec.Invalid("HTML version");
                version = true;
            }
            else if (key.StartsWith("Start", StringComparison.OrdinalIgnoreCase) || key.StartsWith("End", StringComparison.OrdinalIgnoreCase))
            {
                var value = Encoding.ASCII.GetString(line[(colon + 1)..]).Trim();
                if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number) || !offsets.TryAdd(key, number))
                    throw ImageCodec.Invalid("HTML offsets");
            }
            pos += lineEnd;
            if (raw[pos++] == 13 && pos < end && raw[pos] == 10) pos++;
            headerEnd = pos;
        }
        bool Within(int n, int first, int last) => n >= first && n <= last && (n == end || (raw[n] & 0xc0) != 0x80);
        if (!version || !offsets.TryGetValue("StartHTML", out int h0) || !offsets.TryGetValue("EndHTML", out int h1) ||
            !offsets.TryGetValue("StartFragment", out int f0) || !offsets.TryGetValue("EndFragment", out int f1))
            throw ImageCodec.Invalid("HTML header");
        if (h0 == -1 && h1 == -1) { h0 = headerEnd; h1 = end; }
        if (!Within(h0, headerEnd, end) || !Within(h1, h0, end) || !Within(f0, h0, h1) || !Within(f1, f0, h1)) throw ImageCodec.Invalid("HTML byte offsets");
        bool hasStart = offsets.TryGetValue("StartSelection", out int s0), hasEnd = offsets.TryGetValue("EndSelection", out int s1);
        if (hasStart != hasEnd || (hasStart && (!Within(s0, f0, f1) || !Within(s1, s0, f1)))) throw ImageCodec.Invalid("HTML selection bounds");
        return raw.Length == end ? raw : raw[..end];
    }

    internal static List<ClipFile> Files(byte[] raw, int limit)
    {
        if (raw.Length < 24 || BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(16)) == 0) throw ImageCodec.Invalid("Unicode DROPFILES");
        uint baseOffset = BinaryPrimitives.ReadUInt32LittleEndian(raw);
        if (baseOffset < 20 || baseOffset > raw.Length - 4 || (baseOffset & 1) != 0) throw ImageCodec.Invalid("DROPFILES offset");
        int pos = (int)baseOffset;
        var files = new List<ClipFile>();
        while (pos + 1 < raw.Length)
        {
            int end = FirstWideNul(raw, pos);
            if (end < 0 || end - pos > 65534) throw ImageCodec.Invalid("DROPFILES path length");
            if (end == pos)
            {
                if (files.Count == 0 || raw.AsSpan(pos).IndexOfAnyExcept((byte)0) >= 0) throw ImageCodec.Invalid("DROPFILES terminators");
                return files;
            }
            if (files.Count == limit) throw ImageCodec.TooLarge();
            try
            {
                string path = Wide.GetString(raw, pos, end - pos);
                files.Add(new ClipFile { Path = path, Name = Path.GetFileName(path) });
            }
            catch (DecoderFallbackException) { throw ImageCodec.Invalid("DROPFILES UTF-16"); }
            pos = end + 2;
        }
        throw ImageCodec.Invalid("DROPFILES termination");
    }

    internal static byte[] Files(List<ClipFile> files, Policy p)
    {
        if (files.Count < 1 || files.Count > p.MaxFiles) throw ImageCodec.TooLarge();
        int length = 22;
        foreach (var file in files)
        {
            if (string.IsNullOrEmpty(file.Path) || file.Path.Contains('\0') || file.Path.Length > 32767) throw ImageCodec.Invalid("file path");
            length = checked(length + (file.Path.Length + 1) * 2);
        }
        if (length > p.MaxNativeBytes) throw ImageCodec.TooLarge();
        byte[] raw = new byte[length];
        raw[0] = 20; raw[16] = 1;
        int pos = 20;
        try
        {
            foreach (var file in files) pos += Wide.GetBytes(file.Path!, raw.AsSpan(pos)) + 2;
        }
        catch (EncoderFallbackException) { throw ImageCodec.Invalid("DROPFILES UTF-16"); }
        return raw;
    }

    private static int FirstWideNul(byte[] bytes, int start)
    {
        for (int i = start; i + 1 < bytes.Length; i += 2) if (bytes[i] == 0 && bytes[i + 1] == 0) return i;
        return -1;
    }
}
