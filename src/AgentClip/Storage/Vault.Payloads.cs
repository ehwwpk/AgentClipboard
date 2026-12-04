using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace AgentClip;

internal sealed partial class Vault
{
    private const int ChunkSize = 1024 * 1024;
    private const int PartsPerFile = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record Part(string Kind, int Ordinal, byte[] Cipher);

    private static List<Part> ProtectParts(ClipData d, CancellationToken ct)
    {
        List<Part> result = [];
        void Add(string kind, byte[] bytes, int start = 0)
        {
            // Independent DPAPI chunks keep each native protection operation bounded.
            int offset = 0, ordinal = start;
            do
            {
                ct.ThrowIfCancellationRequested();
                var chunk = bytes.AsSpan(offset, Math.Min(ChunkSize, bytes.Length - offset));
                result.Add(new(kind, ordinal++, Wrap(chunk.ToArray())));
                offset += chunk.Length;
            } while (offset < bytes.Length);
        }
        if (d.Text != null) Add("text", Utf8.GetBytes(d.Text));
        if (d.Html != null) Add("html", d.Html);
        if (d.Png != null) Add("image", d.Png);
        if (d.Files.Count > 0)
        {
            Add("names", JsonSerializer.SerializeToUtf8Bytes(d.Files.Select(f => f.Name).ToArray(), ClipJson.Default.StringArray));
            if (d.FileMode == "reference")
                Add("paths", JsonSerializer.SerializeToUtf8Bytes(d.Files.Select(f => f.Path ?? throw InvalidData()).ToArray(), ClipJson.Default.StringArray));
            if (d.FileMode == "snapshot")
                for (int i = 0; i < d.Files.Count; i++)
                    Add("file", d.Files[i].Bytes ?? throw InvalidData(), checked(i * PartsPerFile));
        }
        if (d.Omitted.Count != 0 || d.Transformations.Count != 0 || d.Source != null)
            Add("details", JsonSerializer.SerializeToUtf8Bytes(new JsonObject {
                ["omitted"] = JsonSerializer.SerializeToNode(d.Omitted, ClipJson.Default.ListString),
                ["transformations"] = JsonSerializer.SerializeToNode(d.Transformations, ClipJson.Default.ListString),
                ["source"] = d.Source?.DeepClone() }, ClipJson.Default.JsonObject));
        return result;
    }

    private static ClipError InvalidData() => new("vault_corrupt", "The protected representation could not be validated.", "Inspect the original vault backup before attempting recovery.");

    private static byte[]? ReadParts(SqliteConnection c, SqliteTransaction? tx, long k, string kind,
        long max, int start = 0, int end = int.MaxValue)
    {
        using var cmd = Statement(c, tx, """
            SELECT ordinal,value FROM parts WHERE k=$k AND kind=$kind AND ordinal>=$start AND ordinal<$end ORDER BY ordinal
            """, ("$k", k), ("$kind", kind), ("$start", start), ("$end", end));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        int expected = start;
        byte[]? first = null;
        using var stream = new MemoryStream();
        do
        {
            if (reader.GetInt32(0) != expected++ || reader.GetBytes(1,0,null,0,0) > ChunkSize + 65_536)
                throw InvalidData();
            var plain = Unwrap((byte[])reader.GetValue(1));
            if (plain.Length > ChunkSize || stream.Length + (first?.Length ?? 0) + plain.LongLength > max)
                throw new ClipError("payload_limit", "The retained representation exceeds the active read limit.", "Check the clip metadata and the configured resource limits.");
            if (first == null && stream.Length == 0) first = plain;
            else
            {
                if (first != null) { stream.Write(first); first = null; }
                stream.Write(plain);
            }
        } while (reader.Read());
        return first ?? stream.ToArray();
    }

    private static string[] StringArray(byte[] bytes)
    {
        try { return JsonSerializer.Deserialize(bytes, ClipJson.Default.StringArray) ?? throw InvalidData(); }
        catch (JsonException) { throw InvalidData(); }
    }

    private static JsonObject? Details(SqliteConnection c, SqliteTransaction? tx, long k)
    {
        var data = ReadParts(c, tx, k, "details", 256 * 1024);
        if (data == null) return null;
        try { return JsonNode.Parse(data)?.AsObject() ?? throw InvalidData(); }
        catch (JsonException) { throw InvalidData(); }
    }

    internal ClipData Load(string reference, string view = "all") => Guard(() => {
        using var c = Open();
        using var tx = c.BeginTransaction(deferred: true);
        var row = Find(c, tx, reference);
        bool all = view is "all" or "auto";
        var d = new ClipData {
            Width = row.Width, Height = row.Height, FileMode = row.FileMode, CloudRestricted = row.CloudRestricted
        };
        if (policy.RecordSourceApp) d.Source = Details(c,tx,row.Key)?["source"] as JsonObject;
        if ((all || view == "text") && (row.Mask & TextMask) != 0)
            d.Text = Utf8.GetString(ReadParts(c, tx, row.Key, "text", 2L * policy.MaxNativeBytes) ?? throw InvalidData());
        if ((all || view == "html") && (row.Mask & HtmlMask) != 0)
            d.Html = ReadParts(c, tx, row.Key, "html", policy.MaxNativeBytes) ?? throw InvalidData();
        if ((all || view is "thumbnail" or "image") && (row.Mask & ImageMask) != 0)
            d.Png = ReadParts(c, tx, row.Key, "image", policy.MaxNativeBytes) ?? throw InvalidData();
        if ((all || view is "files" or "file_names" or "file_paths") && row.Count > 0)
        {
            if (row.Count > policy.MaxFiles) throw Limit("The clip exceeds the active file count limit.");
            var names = StringArray(ReadParts(c, tx, row.Key, "names", 4_194_304) ?? throw InvalidData());
            if (names.Length != row.Count) throw InvalidData();
            bool pathsNeeded = view != "file_names" && row.FileMode == "reference";
            var paths = pathsNeeded ? StringArray(ReadParts(c, tx, row.Key, "paths", 16_777_216) ?? throw InvalidData()) : null;
            if (paths != null && paths.Length != names.Length) throw InvalidData();
            long remaining = policy.MaxSnapshotBytes;
            for (int i = 0; i < names.Length; i++)
            {
                byte[]? content = null;
                if ((all || view == "files") && row.FileMode == "snapshot")
                {
                    content = ReadParts(c, tx, row.Key, "file", remaining,
                        checked(i * PartsPerFile), checked((i + 1) * PartsPerFile)) ?? throw InvalidData();
                    remaining -= content.LongLength;
                }
                d.Files.Add(new ClipFile { Name = names[i], Path = paths?[i], Bytes = content });
            }
            if ((all || view=="files") && row.FileMode=="snapshot" && d.SnapshotBytes!=row.SnapshotBytes)
                throw InvalidData();
        }
        if ((all || Mask(view)==row.Mask) && d.NativeBytes!=row.NativeBytes)
            throw InvalidData();
        tx.Commit();
        return d;
    });
}
