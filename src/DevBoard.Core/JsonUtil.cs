using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevBoard.Core;

[JsonSerializable(typeof(string))]
internal partial class StringJsonContext : JsonSerializerContext { }

public static class JsonUtil
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public static string Stringify(object? value)
    {
        if (value == null) return "null";
        if (value is string s) return JsonSerializer.Serialize(s, StringJsonContext.Default.String);
        if (value is JsonElement je) return WriteElement(je);
        if (value is bool b) return b ? "true" : "false";
        if (value is int or long or double or decimal or float) return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null";
        if (value is Dictionary<string, object> d) return WriteDict(d);
        if (value is Dictionary<string, object?> dn) return WriteDictNull(dn);
        if (value is System.Collections.IDictionary dict)
        {
            var parts = new List<string>();
            foreach (System.Collections.DictionaryEntry entry in dict)
                parts.Add(WriteKey(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? "") + ":" + Stringify(entry.Value));
            return "{" + string.Join(",", parts) + "}";
        }
        if (value is IEnumerable<object> list) return "[" + string.Join(",", list.Select(Stringify)) + "]";
        if (value is System.Collections.IEnumerable seq)
        {
            var items = new List<string>();
            foreach (var item in seq) items.Add(Stringify(item));
            return "[" + string.Join(",", items) + "]";
        }
        if (value is Result<Dictionary<string, object>> r) return Stringify(r.ToResponse());
        if (value is PagedResult<Dictionary<string, object>> p) return Stringify(p.ToResponse());
        return Stringify(EntityJson.Serialize(value));
    }

    private static string WriteElement(JsonElement je)
    {
        try { return je.GetRawText(); }
        catch (InvalidOperationException) { return "null"; }
    }

    private static string WriteKey(string key) => JsonSerializer.Serialize(key, StringJsonContext.Default.String);

    private static string WriteDict(Dictionary<string, object> d) =>
        "{" + string.Join(",", d.Select(kv => WriteKey(kv.Key) + ":" + Stringify(kv.Value))) + "}";

    private static string WriteDictNull(Dictionary<string, object?> d) =>
        "{" + string.Join(",", d.Select(kv => WriteKey(kv.Key) + ":" + Stringify(kv.Value))) + "}";

    public static JsonElement Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return default;
        try { return JsonDocument.Parse(json).RootElement.Clone(); }
        catch { return default; }
    }

    public static JsonElement ToElement(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static Dictionary<string, object> ParseObject(string? json)
    {
        var el = Parse(json);
        if (el.ValueKind != JsonValueKind.Object) return new Dictionary<string, object>();
        var d = new Dictionary<string, object>();
        foreach (var p in el.EnumerateObject()) d[p.Name] = p.Value.Clone();
        return d;
    }

    public static Dictionary<string, object?> ParseObjectNull(string? json)
    {
        var el = Parse(json);
        if (el.ValueKind != JsonValueKind.Object) return new Dictionary<string, object?>();
        var d = new Dictionary<string, object?>();
        foreach (var p in el.EnumerateObject()) d[p.Name] = p.Value.Clone();
        return d;
    }

    public static string? GetStr(JsonElement el, string key)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v)) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Null ? null : v.ToString();
    }

    public static int GetInt(JsonElement el, string key, int fallback = 0)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(v.GetString(), out var n) => n,
            _ => fallback,
        };
    }

    public static bool GetBool(JsonElement el, string key, bool fallback = false)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(v.GetString(), out var b) ? b : fallback,
            _ => fallback,
        };
    }

    public static List<string> GetStringList(JsonElement el, string key)
    {
        var result = new List<string>();
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in v.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) result.Add(item.GetString()!);
        return result;
    }

    public static List<string> ParseStringList(string? json)
    {
        var el = Parse(json);
        return el.ValueKind == JsonValueKind.Array
            ? el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : new List<string>();
    }

    public static JsonElement Merge(JsonElement original, params (string Key, object? Value)[] extras)
    {
        var d = original.ValueKind == JsonValueKind.Object ? ParseObjectNull(original.GetRawText()) : new Dictionary<string, object?>();
        foreach (var (k, v) in extras) d[k] = v;
        return ToElement(Stringify(d));
    }

    private static string ToBase36(long value)
    {
        const string chars = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (value == 0) return "0";
        var sb = new System.Text.StringBuilder();
        while (value > 0) { sb.Insert(0, chars[(int)(value % 36)]); value /= 36; }
        return sb.ToString();
    }

    public static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    public static string GenId(string prefix) => $"{prefix}_{ToBase36(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())}{Guid.NewGuid().ToString("N").Substring(0, 6)}";
}
