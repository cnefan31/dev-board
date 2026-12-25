using System.Text.Json;
using PicoDB;
using DevBoard.Core.Entities;

namespace DevBoard.Core;

/// <summary>基于 PicoDB 编译期源生成转换器的实体 → snake_case JSON 序列化（零反射、AOT 安全）。</summary>
public static class EntityJson
{
    public static Dictionary<string, object> Serialize(object entity)
    {
        var doc = new BsonDocument();
        WriteBson(entity, doc);
        var d = new Dictionary<string, object>();
        // 需求 / 验收实体同时有主键 Key（_id）与业务编号 Id：此时 _id 输出为 key，避免与 id 冲突（对齐上游 key/id 双字段）。
        var hasBusinessId = doc.ContainsKey("Id");
        // PicoDB 源生成器在本项目启用 SnakeCaseLower 时给 BSON 字段加了前导下划线（如 _Name / _project_id），
        // 统一去掉前导下划线并保留 _id→id 映射。
        foreach (var kv in doc)
        {
            if (kv.Key == "_id" && hasBusinessId) { d["key"] = ConvertValue(kv.Value); continue; }
            var raw = kv.Key == "_id" ? "id" : kv.Key.TrimStart('_');
            var key = raw == "id" ? "id" : ToSnake(raw);
            d[key] = ConvertValue(kv.Value);
        }
        return d;
    }

    private static void WriteBson(object entity, BsonDocument doc)
    {
        switch (entity)
        {
            case ProjectEntity x: ProjectEntitySchema.Instance.Converter.Write(x, doc); break;
            case PlanEntity x: PlanEntitySchema.Instance.Converter.Write(x, doc); break;
            case BugEntity x: BugEntitySchema.Instance.Converter.Write(x, doc); break;
            case ScriptEntity x: ScriptEntitySchema.Instance.Converter.Write(x, doc); break;
            case LinkEntity x: LinkEntitySchema.Instance.Converter.Write(x, doc); break;
            case TestRunEntity x: TestRunEntitySchema.Instance.Converter.Write(x, doc); break;
            case AttachmentEntity x: AttachmentEntitySchema.Instance.Converter.Write(x, doc); break;
            case DocEntity x: DocEntitySchema.Instance.Converter.Write(x, doc); break;
            case AcceptanceEntity x: AcceptanceEntitySchema.Instance.Converter.Write(x, doc); break;
            case RequirementEntity x: RequirementEntitySchema.Instance.Converter.Write(x, doc); break;
            case ChangeLogEntity x: ChangeLogEntitySchema.Instance.Converter.Write(x, doc); break;
            case ApprovalEntity x: ApprovalEntitySchema.Instance.Converter.Write(x, doc); break;
        }
    }

    private static object ConvertValue(BsonValue v)
    {
        if (v.IsNull) return null!;
        if (v.IsString) return v.AsString;
        if (v.IsBoolean) return v.AsBoolean;
        if (v.IsInt32) return v.AsInt32;
        if (v.IsInt64) return v.AsInt64;
        if (v.IsDouble) return v.AsDouble;
        if (v.IsDateTime) return v.AsDateTime.ToUniversalTime().ToString("O");
        if (v.IsArray) return v.AsArray.Select(ConvertValue).ToList();
        if (v.IsDocument) return v.AsDocument.ToDictionary(kv => ToSnake(kv.Key), kv => ConvertValue(kv.Value));
        return v.ToString();
    }

    private static string ToSnake(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 4);
        for (int i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsUpper(c))
            {
                if (i > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }
}
