using System.Text.Json;
using System.Text;

namespace AgentClip;

internal sealed class Arguments(JsonObject values)
{
    public bool Has(string key) => values[key] is not null;
    public void Only(params string[] names)
    {
        foreach (var field in values)
            if (!names.Contains(field.Key, StringComparer.Ordinal))
            {
                var key = field.Key.Length <= 80 ? field.Key : field.Key[..80] + "…";
                throw ClipError.Argument($"Unknown field '{key}'.", key);
            }
    }
    public void Without(string rule, params string[] names)
    {
        foreach (string name in names)
            if (Has(name)) throw ClipError.Argument($"{name} {rule}.", name);
    }
    public string? String(string key, int max = 512)
    {
        if (!Has(key)) return null;
        if (values[key] is not JsonValue v || !v.TryGetValue<string>(out var result) || result.Length > max)
            throw ClipError.Argument($"{key} must be a string of at most {max} UTF-16 code units.", key);
        return result;
    }
    public string Required(string key, int max = 512) => String(key, max)
        ?? throw ClipError.Argument($"{key} is required.", key);
    public string? Choice(string key, params string[] options)
    {
        string? value = String(key);
        if (value != null && !options.Contains(value, StringComparer.Ordinal))
            throw ClipError.Argument($"{key} must be one of {string.Join(", ", options)}.", key);
        return value;
    }
    public bool Bool(string key, bool fallback = false)
    {
        if (!Has(key)) return fallback;
        if (values[key] is not JsonValue v || !v.TryGetValue<bool>(out var result))
            throw ClipError.Argument($"{key} must be a boolean.", key);
        return result;
    }
    public int Int(string key, int fallback, int min, int max) => checked((int)Long(key, fallback, min, max));
    public long Long(string key, long fallback, long min, long max)
    {
        if (!Has(key)) return fallback;
        if (values[key] is not JsonValue v || !v.TryGetValue<long>(out var result) || result < min || result > max)
            throw ClipError.Argument($"{key} must be an integer between {min} and {max}.", key);
        return result;
    }
    public List<string>? Strings(string key, int max)
    {
        if (!Has(key)) return null;
        if (values[key] is not JsonArray array || array.Count > max)
            throw ClipError.Argument($"{key} must be an array of at most {max} strings.", key);
        return array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var s) &&
                s.Length is > 0 and <= 32767 ? s : throw ClipError.Argument($"{key} entries must be strings of 1–32767 UTF-16 code units.", key)).ToList();
    }

    // Input objects are flat; file array order is significant. Treat JSON escapes and property order equally.
    public string Canonical()
    {
        var result = new JsonObject();
        foreach (var kv in values.OrderBy(x => x.Key, StringComparer.Ordinal))
            if (kv.Value != null) result.Add(kv.Key, kv.Value.DeepClone());
        return result.ToJsonString();
    }
}

internal static class JsonWire
{
    public static JsonElement Element(JsonNode value) => JsonSerializer.SerializeToElement(value, ClipJson.Default.JsonNode);
    public static JsonArray Strings(IEnumerable<string> values) =>
        new(values.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    public static JsonObject ParseArguments(string input)
    {
        using var parsed = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 16,
            AllowDuplicateProperties = false });
        if (parsed.RootElement.ValueKind != JsonValueKind.Object) throw ClipError.Argument("Send one JSON object.");
        return JsonObject.Create(parsed.RootElement.Clone())!;
    }
}

