using System.Text;
using System.Text.Json;
using DevBoard.Core;

namespace DevBoard.Server;

public sealed record AiModelInfo(string Id, string Name, string BaseUrl, string ApiKey, string Model);
public sealed record AiStoreData(string Active, List<AiModelInfo> Models);

/// <summary>
/// AI 模型配置直接读写根目录 appsettings.json 的 AI 节（Active + Models），
/// 写回时只替换这两个值，保留文件中的注释与其它配置。
/// </summary>
public sealed class AiStore
{
    private readonly string _file;
    public AiStore(string file) { _file = file; }

    public AiStoreData Load()
    {
        var raw = ReadRaw();
        try
        {
            using var doc = JsonDocument.Parse(Jsonc.Strip(raw));
            var root = doc.RootElement;
            var active = "";
            var models = new List<AiModelInfo>();
            if (root.TryGetProperty("AI", out var ai) && ai.ValueKind == JsonValueKind.Object)
            {
                if (ai.TryGetProperty("Active", out var a) && a.ValueKind == JsonValueKind.String) active = a.GetString() ?? "";
                if (ai.TryGetProperty("Models", out var ms) && ms.ValueKind == JsonValueKind.Array)
                    foreach (var m in ms.EnumerateArray())
                    {
                        if (m.ValueKind != JsonValueKind.Object) continue;
                        models.Add(new AiModelInfo(
                            Str(m, "id"), Str(m, "name"), Str(m, "base_url"), Str(m, "api_key"), Str(m, "model")));
                    }
            }
            if (string.IsNullOrEmpty(active)) active = models.FirstOrDefault()?.Id ?? "";
            return new AiStoreData(active, models);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("appsettings.json 解析失败：" + ex.Message);
        }
    }

    /// <summary>写回 AI.Active 与 AI.Models（保留注释与其余配置）。返回写回后的数据。</summary>
    public AiStoreData Save(string active, List<AiModelInfo> models)
    {
        var raw = ReadRaw();
        var stripped = Jsonc.Strip(raw);
        var aiStart = Jsonc.FindObjectStart(stripped, "AI");
        if (aiStart < 0) throw new InvalidOperationException("appsettings.json 缺少 AI 节");
        var modelsRange = Jsonc.FindValueRange(stripped, aiStart, "Models");
        var activeRange = Jsonc.FindValueRange(stripped, aiStart, "Active");
        if (modelsRange.Start < 0) throw new InvalidOperationException("appsettings.json 的 AI 节缺少 Models 数组");
        // 在原始带注释文本上按去注释后的偏移替换（去注释只删字符不改换行，偏移需映射）
        var map = BuildIndexMap(raw, stripped);
        var next = raw;
        // 先替换 Active（字符串），再替换 Models（数组）；按偏移从后往前替换避免偏移错位
        var edits = new List<(int Start, int End, string Text)>();
        var modelsJson = "[" + string.Join(",", models.Select(m =>
            $"{{\"id\":\"{Jsonc.Escape(m.Id)}\",\"name\":\"{Jsonc.Escape(m.Name)}\",\"base_url\":\"{Jsonc.Escape(m.BaseUrl)}\",\"api_key\":\"{Jsonc.Escape(m.ApiKey)}\",\"model\":\"{Jsonc.Escape(m.Model)}\"}}")) + "]";
        edits.Add((map[modelsRange.Start], map[modelsRange.End - 1], modelsJson));
        if (activeRange.Start >= 0 && activeRange.End > activeRange.Start)
            edits.Add((map[activeRange.Start], map[activeRange.End - 1], "\"" + Jsonc.Escape(active) + "\""));
        foreach (var (start, end, text) in edits.OrderByDescending(e => e.Start))
            next = next.Substring(0, start) + text + next.Substring(end + 1);
        File.WriteAllText(_file, next, new UTF8Encoding(false));
        return new AiStoreData(active, models);
    }

    /// <summary>去注释后的下标 → 原始文本下标。</summary>
    private static int[] BuildIndexMap(string raw, string stripped)
    {
        var map = new List<int>();
        int r = 0;
        foreach (var ch in stripped)
        {
            while (r < raw.Length && raw[r] != ch) r++;
            map.Add(Math.Min(r, raw.Length - 1));
            r++;
        }
        return map.ToArray();
    }

    private string ReadRaw()
    {
        if (!File.Exists(_file)) throw new InvalidOperationException($"找不到配置文件：{_file}");
        return File.ReadAllText(_file);
    }

    private static string Str(JsonElement el, string key) => el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
