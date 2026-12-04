using System.Text.Json;

namespace AgentClip;

public sealed class Policy
{
    public string Workspace { get; set; } = "default";
    public string DataDir { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentClipboard");
    public List<string> AllowRoots { get; set; } = [];
    public List<string> DeliverRoots { get; set; } = [];
    public int MaxNativeBytes { get; set; } = 64 << 20;
    public int MaxPixels { get; set; } = 32_000_000;
    public int MaxDecodedBytes { get; set; } = 128 << 20;
    public int MaxNativeWorkingBytes { get; set; } = 384 << 20;
    public int MaxFiles { get; set; } = 64;
    public int MaxThumbnailSide { get; set; } = 256;
    public int MaxThumbnailBytes { get; set; } = 128 << 10;
    public long MaxSnapshotBytes { get; set; } = 128L << 20;
    public long MaxVaultBytes { get; set; } = 512L << 20;
    public long MaxMaterializationBytes { get; set; } = 512L << 20;
    public int MaxHistoryEntries { get; set; } = 200;
    public int HistoryDays { get; set; } = 7;
    public bool RecordSourceApp { get; set; }
    public const int MaxTextInput = 1 << 20;
    public const int MaxReadBytes = 16 << 10;
    public const int MaxEnvelopeBytes = 8 << 20;

    public static Policy Load(string? dataDir, string? workspace, List<string> roots, List<string> deliverRoots)
    {
        var p = new Policy();
        if (dataDir != null) p.DataDir = LocalAbsolute(dataDir);
        string config = Path.Combine(p.DataDir, "config.json");
        if (File.Exists(config))
        {
            if (new FileInfo(config).Length > 32_768) throw ClipError.Argument("The policy file exceeds 32 KiB.");
            var json = JsonNode.Parse(File.ReadAllBytes(config)) as JsonObject
                ?? throw ClipError.Argument("The policy must be a JSON object.");
            var a = new Arguments(json);
            a.Only("version","allow_roots","deliver_roots","max_native_bytes","max_pixels","max_decoded_bytes","max_files",
                "max_snapshot_bytes","max_vault_bytes","max_materialization_bytes","history_days",
                "max_history_entries","thumbnail_side","max_thumbnail_bytes","max_native_working_bytes","record_source_app");
            if (a.Int("version", 0, 1, 1) != 1) throw ClipError.Argument("Use policy version 1.");
            p.AllowRoots = a.Strings("allow_roots", 64)?.Select(LocalAbsolute).ToList() ?? [];
            p.DeliverRoots = a.Strings("deliver_roots", 64)?.Select(LocalAbsolute).ToList() ?? [];
            p.RecordSourceApp = a.Bool("record_source_app");
            p.MaxNativeBytes = a.Int("max_native_bytes", p.MaxNativeBytes, 1, 64 << 20);
            p.MaxPixels = a.Int("max_pixels", p.MaxPixels, 1, 32_000_000);
            p.MaxDecodedBytes = a.Int("max_decoded_bytes", p.MaxDecodedBytes, 4, 128 << 20);
            p.MaxNativeWorkingBytes = a.Int("max_native_working_bytes", p.MaxNativeWorkingBytes, 4, 384 << 20);
            p.MaxFiles = a.Int("max_files", p.MaxFiles, 1, 64);
            p.MaxSnapshotBytes = a.Int("max_snapshot_bytes", (int)p.MaxSnapshotBytes, 1, 128 << 20);
            p.MaxVaultBytes = a.Long("max_vault_bytes", p.MaxVaultBytes, 1, 8L << 30);
            p.MaxMaterializationBytes = a.Long("max_materialization_bytes", p.MaxMaterializationBytes, 1, 8L << 30);
            p.MaxHistoryEntries = a.Int("max_history_entries", p.MaxHistoryEntries, 1, 4096);
            p.HistoryDays = a.Int("history_days", p.HistoryDays, 1, 365);
            p.MaxThumbnailSide = a.Int("thumbnail_side", p.MaxThumbnailSide, 1, 256);
            p.MaxThumbnailBytes = a.Int("max_thumbnail_bytes", p.MaxThumbnailBytes, 128, 128 << 10);
        }
        p.Workspace = Names.Slot(workspace ?? "default");
        p.AllowRoots.AddRange(roots.Select(LocalAbsolute));
        p.AllowRoots = p.AllowRoots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (p.AllowRoots.Count > 64) throw ClipError.Argument("Configure at most 64 import roots.");
        p.DeliverRoots.AddRange(deliverRoots.Select(LocalAbsolute));
        p.DeliverRoots = p.DeliverRoots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (p.DeliverRoots.Count > 64) throw ClipError.Argument("Configure at most 64 delivery roots.");
        return p;
    }

    private static string LocalAbsolute(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' || path.AsSpan(2).Contains(':') || path.Contains('\0'))
            throw ClipError.Argument("The launch path must use an absolute local drive path.");
        var drive = new DriveInfo(path[..3]);
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw ClipError.Argument("Choose a local disk for the vault, import roots and delivery roots.");
        return Path.GetFullPath(path);
    }

    public JsonObject Describe() => new()
    {
        ["max_native_bytes"] = MaxNativeBytes, ["max_pixels"] = MaxPixels, ["max_decoded_bytes"] = MaxDecodedBytes,
        ["max_native_working_bytes"] = MaxNativeWorkingBytes,
        ["max_files"] = MaxFiles, ["max_snapshot_bytes"] = MaxSnapshotBytes, ["max_vault_bytes"] = MaxVaultBytes,
        ["max_materialization_bytes"] = MaxMaterializationBytes, ["max_history_entries"] = MaxHistoryEntries,
        ["history_days"] = HistoryDays, ["thumbnail_side"] = MaxThumbnailSide, ["max_thumbnail_bytes"] = MaxThumbnailBytes,
        ["direct_text_utf8_bytes"] = MaxTextInput, ["read_utf8_bytes"] = MaxReadBytes,
        ["transport_line_bytes"] = MaxEnvelopeBytes, ["import_roots"] = AllowRoots.Count, ["deliver_roots"] = DeliverRoots.Count, ["record_source_app"] = RecordSourceApp
    };
}

