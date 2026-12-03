global using System.IO;
global using System.Text.Json.Nodes;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentClip;

public sealed class ClipFile
{
    public string Name { get; set; } = "";
    public string? Path { get; set; }
    public byte[]? Bytes { get; set; }
}

public sealed class ClipData
{
    public string? Text { get; set; }
    public byte[]? Html { get; set; }
    public byte[]? Png { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public List<ClipFile> Files { get; set; } = [];
    public string? FileMode { get; set; }
    public List<string> Omitted { get; set; } = [];
    public List<string> Transformations { get; set; } = [];
    public bool CloudRestricted { get; set; }
    public string[] Kinds => [.. EnumerateKinds()];
    public string[] Formats => [.. EnumerateFormats()];
    public long SnapshotBytes => Files.Sum(f => f.Bytes?.LongLength ?? 0L);
    public long NativeBytes => (Text is null ? 0L : 2L * (Text.Length + 1))
        + (Html?.LongLength ?? 0L) + (Png?.LongLength ?? 0L)
        + (Files.Count == 0 ? 0L : 22L + Files.Sum(f => 2L * ((f.Path ?? f.Name).Length + 1)));

    private IEnumerable<string> EnumerateKinds()
    {
        if (Files.Count != 0) yield return "files";
        if (Png != null) yield return "image";
        if (Html != null) yield return "html";
        if (Text != null) yield return "text";
    }

    private IEnumerable<string> EnumerateFormats()
    {
        if (Png != null) { yield return "PNG"; yield return "CF_DIBV5"; }
        if (Html != null) yield return "HTML Format";
        if (Text != null) yield return "CF_UNICODETEXT";
        if (Files.Count != 0) { yield return "CF_HDROP"; yield return "Preferred DropEffect"; }
    }
}

public sealed class ClipError(string code, string message, string next, bool retryable = false,
    JsonObject? details = null) : Exception(message)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
    public string Next { get; } = next;
    public JsonObject ToJson()
    {
        var result = new JsonObject { ["ok"] = false, ["code"] = Code, ["message"] = Message,
            ["retryable"] = Retryable, ["next"] = Next };
        if (details != null)
            foreach (var (key, value) in details)
                if (!result.ContainsKey(key)) result[key] = value?.DeepClone();
        return result;
    }
    public static ClipError Argument(string message) => new("invalid_argument", message,
        "Check the tool schema and send supported argument names and values.");
}

internal static partial class Names
{
    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
    public static string Slot(string value)
    {
        if (!NamePattern().IsMatch(value) || value.StartsWith("clip_", StringComparison.OrdinalIgnoreCase))
            throw ClipError.Argument("Use 1–64 ASCII letters, digits, dots, underscores or hyphens, starting with a letter or digit. The clip_ prefix is reserved.");
        return value.ToLowerInvariant();
    }

    public static string Id(string value)
    {
        if (!value.StartsWith("clip_", StringComparison.OrdinalIgnoreCase) || value.Length != 41 ||
            !Guid.TryParseExact(value.AsSpan(5), "D", out var id))
            throw ClipError.Argument("An immutable clip ID has the form clip_<UUID>.");
        return "clip_" + id.ToString("D");
    }

    public static string Reference(string value) => value.StartsWith("clip_", StringComparison.OrdinalIgnoreCase)
        ? Id(value) : Slot(value);
}

