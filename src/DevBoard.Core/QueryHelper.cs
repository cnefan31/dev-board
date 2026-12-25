using System.Text.Json;
using PicoDB;

namespace DevBoard.Core;

/// <summary>内存过滤与分页辅助（PicoDB 查询表达式之上统一执行，保证跨项目分页一致）。</summary>
public static class QueryHelper
{
    public static (int? page, int? limit) Paging(JsonElement q)
    {
        int? page = null, limit = null;
        if (q.TryGetProperty("page", out var p) && p.ValueKind != JsonValueKind.Null && int.TryParse(p.ToString(), out var pn) && pn > 0) page = pn;
        if (q.TryGetProperty("limit", out var l) && l.ValueKind != JsonValueKind.Null && int.TryParse(l.ToString(), out var ln) && ln > 0) limit = ln;
        return (page, limit);
    }

    public static string? Str(JsonElement q, string key)
    {
        if (!q.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        var s = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public static bool? Bool(JsonElement q, string key)
    {
        if (!q.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        if (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b)) return b;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n != 0;
        return null;
    }

    /// <summary>多关键词 AND，每个词命中任一列（字符串模糊，大小写不敏感）。</summary>
    public static bool MatchesQ(string? q, params string?[] columns)
    {
        if (string.IsNullOrWhiteSpace(q)) return true;
        var terms = q.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(8).ToArray();
        foreach (var term in terms)
        {
            if (!columns.Any(c => c != null && c.Contains(term, StringComparison.OrdinalIgnoreCase)))
                return false;
        }
        return true;
    }

    public static PagedResult<T> Page<T>(IEnumerable<T> source, int? page, int? limit, Func<T, string>? orderKey = null, bool desc = true)
    {
        var list = source.ToList();
        if (orderKey != null)
            list = desc
                ? list.OrderByDescending(orderKey, StringComparer.Ordinal).ToList()
                : list.OrderBy(orderKey, StringComparer.Ordinal).ToList();
        return PagedResult<T>.Make(list, list.Count, page, limit);
    }

    public static List<T> ApplyPage<T>(List<T> all, int? page, int? limit)
    {
        if (!page.HasValue && !limit.HasValue) return all;
        var p = Math.Max(1, page ?? 1);
        var l = Math.Max(1, limit ?? 10);
        return all.Skip((p - 1) * l).Take(l).ToList();
    }
}
