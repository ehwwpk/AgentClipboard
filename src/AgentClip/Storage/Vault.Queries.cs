using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace AgentClip;

internal sealed partial class Vault
{
    private const int TextMask = 1, HtmlMask = 2, ImageMask = 4, FilesMask = 8;
    private const string Columns = "c.k,c.id,c.created,c.mask,c.native_bytes,c.snapshot_bytes,c.width,c.height,c.file_count,c.file_mode,c.formats,c.partial,c.cloud_restricted";
    private sealed record Row(long Key, string Id, long Created, int Mask, long NativeBytes,
        long SnapshotBytes, int? Width, int? Height, int Count, string? FileMode,
        string[] Formats, bool Partial, bool CloudRestricted);

    private static int Mask(string? kind) => kind switch {
        "text" => TextMask, "html" => HtmlMask, "image" => ImageMask, "files" => FilesMask, _ => 0
    };
    private static string[] Kinds(int mask) =>
        new[] { "files", "image", "html", "text" }.Where(k => (mask & Mask(k)) != 0).ToArray();
    private static Row ReadRow(SqliteDataReader r) => new(
        r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetInt32(3),r.GetInt64(4),r.GetInt64(5),
        r.IsDBNull(6)?null:r.GetInt32(6),r.IsDBNull(7)?null:r.GetInt32(7),r.GetInt32(8),
        r.IsDBNull(9)?null:r.GetString(9),JsonSerializer.Deserialize(r.GetString(10),ClipJson.Default.StringArray) ?? throw InvalidData(),
        r.GetBoolean(11),r.GetBoolean(12));

    private static bool IdPrefix(string s) => s.StartsWith("clip_",StringComparison.OrdinalIgnoreCase);
    private static string Id(string s) => AgentClip.Names.Id(s);
    private static string Slot(string s) => AgentClip.Names.Slot(s);

    private Row Find(SqliteConnection c, SqliteTransaction? tx, string reference)
    {
        bool byId = IdPrefix(reference);
        string where = byId ? "c.id=$ref" : "c.k=(SELECT k FROM slots WHERE workspace=$w AND name=$ref)";
        using var cmd = Statement(c, tx, $"SELECT {Columns} FROM clips c WHERE workspace=$w AND {where} AND (unbound_since IS NULL OR unbound_since>$cut)",
            ("$w",policy.Workspace),("$ref",byId ? Id(reference) : Slot(reference)),("$cut",Cutoff(Now)));
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRow(r) : throw Missing();
    }

    private string[] Names(SqliteConnection c, SqliteTransaction? tx, long k)
    {
        using var cmd = Statement(c,tx,"SELECT name FROM slots WHERE workspace=$w AND k=$k ORDER BY name",
            ("$w",policy.Workspace),("$k",k));
        using var r = cmd.ExecuteReader();
        var names = new List<string>();
        while (r.Read()) names.Add(r.GetString(0));
        return names.ToArray();
    }

    private static JsonObject BaseMeta(Row row)
    {
        string[] kinds = Kinds(row.Mask);
        var meta = new JsonObject {
            ["id"]=row.Id, ["kind"]=kinds[0], ["kinds"]=JsonSerializer.SerializeToNode(kinds,ClipJson.Default.StringArray),
            ["formats"]=JsonSerializer.SerializeToNode(row.Formats,ClipJson.Default.StringArray), ["native_bytes"]=row.NativeBytes,
            ["partial"]=row.Partial
        };
        if (row.Width != null) { meta["width"]=row.Width.Value; meta["height"]=row.Height; }
        if (row.Count > 0)
        {
            meta["file_count"]=row.Count;
            meta["file_mode"]=row.FileMode;
            if (row.FileMode=="snapshot") meta["snapshot_bytes"]=row.SnapshotBytes;
        }
        if (row.CloudRestricted) meta["cloud_restricted"]=true;
        return meta;
    }

    private static JsonObject ListMeta(Row row, string[] aliases)
    {
        var meta = BaseMeta(row);
        meta["slots"]=JsonSerializer.SerializeToNode(aliases,ClipJson.Default.StringArray);
        meta["created"]=Iso(row.Created);
        return meta;
    }

    internal JsonObject Metadata(string reference) => Guard(() => {
        using var c=Open();
        using var tx=c.BeginTransaction(deferred:true);
        var row=Find(c,tx,reference);
        var meta=ListMeta(row,Names(c,tx,row.Key));
        if (policy.RecordSourceApp && Details(c,tx,row.Key)?["source"] is JsonObject source)
            meta["source"] = source.DeepClone();
        meta["ok"]=true;
        tx.Commit();
        return meta;
    });

    private string Cursor(long key, string filters)
    {
        var data = key.ToString("x",CultureInfo.InvariantCulture);
        return data+"."+Convert.ToHexString(Mac("cursor",data+"\n"+filters).AsSpan(0,16));
    }

    private long CursorKey(string? cursor,string filters)
    {
        if (cursor == null) return long.MaxValue;
        var parts = cursor.Length <= 50 ? cursor.Split('.') : [];
        if (parts.Length == 2 && parts[1].Length == 32 &&
            long.TryParse(parts[0],NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out long k) && k>0 &&
            CryptographicOperations.FixedTimeEquals(Utf8.GetBytes(Cursor(k,filters)),Utf8.GetBytes(cursor))) return k;
        throw new ClipError("invalid_cursor","The continuation does not match this workspace or filter.","Restart the list or reuse its exact filters and returned cursor.");
    }

    internal JsonObject List(string? prefix,string? kind,string scope,string? query,int limit,string? cursor) => Guard(() => {
        if (scope is not ("named" or "history" or "all")) throw ClipError.Argument("scope accepts named, history or all.","scope");
        if (kind != null && Mask(kind)==0) throw ClipError.Argument("kind accepts text, html, image or files.","kind");
        if (limit is < 1 or > 100) throw ClipError.Argument("limit must be between 1 and 100.","limit");
        if (prefix?.Length > 64) throw ClipError.Argument("prefix accepts at most 64 characters.","prefix");
        if (query?.Length > 256) throw ClipError.Argument("query accepts at most 256 characters.","query");
        prefix = prefix?.ToLowerInvariant();
        string filters=new JsonObject { ["prefix"]=prefix, ["kind"]=kind, ["scope"]=scope, ["query"]=query }.ToJsonString();
        long before = CursorKey(cursor,filters);
        var conditions=new List<string> { "c.workspace=$w","c.k<$before","(c.unbound_since IS NULL OR c.unbound_since>$cut)" };
        if (scope=="named") conditions.Add("c.unbound_since IS NULL");
        if (scope=="history") conditions.Add("c.unbound_since IS NOT NULL");
        if (kind!=null) conditions.Add("(c.mask & $kind)!=0");
        if (!string.IsNullOrEmpty(prefix))
            conditions.Add("c.k IN (SELECT k FROM slots WHERE workspace=$w AND name >= $prefix AND name < $upper)");
        bool search = !string.IsNullOrEmpty(query);
        int scan = search ? Math.Min(128,Math.Max(24,limit*2)) : limit;
        using var c=Open();
        using var tx=c.BeginTransaction(deferred:true);
        string where = string.Join(" AND ",conditions);
        (string Name, object? Value)[] parameters = [("$w",policy.Workspace),("$before",before),("$cut",Cutoff(Now)),
            ("$kind",Mask(kind)),("$prefix",prefix),("$upper",prefix+"\u007f")];
        using var find=Statement(c,tx,$"SELECT {Columns} FROM clips c WHERE {where} ORDER BY c.k DESC LIMIT $count",
            [.. parameters, ("$count",scan+1)]);
        List<Row> candidates=[];
        using (var reader=find.ExecuteReader())
            while (reader.Read()) candidates.Add(ReadRow(reader));
        JsonArray matches=[];
        int consumed=0;
        long inspected=0;
        while (consumed<Math.Min(scan,candidates.Count) && matches.Count<limit && inspected<8L*1024*1024)
        {
            var row=candidates[consumed++];
            var aliases=Names(c,tx,row.Key);
            bool hit=!search || aliases.Any(s=>s.Contains(query!,StringComparison.OrdinalIgnoreCase));
            if (!hit && row.Count>0)
            {
                var bytes=ReadParts(c,tx,row.Key,"names",4_194_304) ?? throw InvalidData();
                inspected+=bytes.Length;
                hit=StringArray(bytes).Any(s=>s.Contains(query!,StringComparison.OrdinalIgnoreCase));
            }
            if (!hit && (row.Mask & TextMask)!=0)
            {
                var bytes=ReadParts(c,tx,row.Key,"text",2L*policy.MaxNativeBytes) ?? throw InvalidData();
                inspected+=bytes.Length;
                hit=Utf8.GetString(bytes).Contains(query!,StringComparison.OrdinalIgnoreCase);
            }
            if (hit) matches.Add((JsonNode)ListMeta(row,aliases));
        }
        var result=new JsonObject { ["ok"]=true,["items"]=matches };
        if (search)
        {
            result["scanned"] = consumed;
            result["candidates"] = Number(c,tx,$"SELECT count(*) FROM clips c WHERE {where}",parameters);
            result["search_complete"] = consumed == candidates.Count;
        }
        if (consumed<candidates.Count) result["next_cursor"]=Cursor(candidates[consumed-1].Key,filters);
        tx.Commit();
        return result;
    });

    internal JsonObject Status() => Guard(() => {
        using var c=Open();
        using var tx=c.BeginTransaction(deferred:true);
        long now=Now;
        long total=Number(c,tx,"SELECT coalesce(sum(native_bytes+snapshot_bytes),0) FROM clips");
        var status=new JsonObject {
            ["schema_version"]=Version,["used_bytes"]=total,["max_bytes"]=policy.MaxVaultBytes,
            ["workspace_bytes"]=Number(c,tx,"SELECT coalesce(sum(native_bytes+snapshot_bytes),0) FROM clips WHERE workspace=$w",("$w",policy.Workspace)),
            ["named_clips"]=Number(c,tx,"SELECT count(*) FROM clips WHERE workspace=$w AND unbound_since IS NULL",("$w",policy.Workspace)),
            ["history_clips"]=Number(c,tx,"SELECT count(*) FROM clips WHERE workspace=$w AND unbound_since>$cut",("$w",policy.Workspace),("$cut",Cutoff(now))),
            ["expired_pending_cleanup"]=Number(c,tx,"SELECT count(*) FROM clips WHERE workspace=$w AND unbound_since<=$cut",("$w",policy.Workspace),("$cut",Cutoff(now))),
            ["materialized_bytes"]=Number(c,tx,"SELECT coalesce(sum(bytes),0) FROM file_leases"),
            ["materialization_limit_bytes"]=policy.MaxMaterializationBytes,["protection"]="DPAPI CurrentUser"
        };
        tx.Commit();
        return status;
    });
}
