using System.Text.Json;
using System.Text.RegularExpressions;

namespace DevBoard.Core;

public static class Validation
{
    public static readonly string[] PlanStatuses = ["planning", "in_progress", "done", "archived"];
    public static readonly string[] PlanPriorities = ["", "P0", "P1", "P2", "P3"];
    public static readonly string[] BugSeverities = ["critical", "high", "normal", "low"];
    public static readonly string[] BugStatuses = ["open", "in_progress", "fixed", "verified", "closed", "transferred", "wont_fix", "duplicate"];
    public static readonly string[] ScriptTypes = ["unit", "e2e", "human-sim", "audit", "other"];
    public static readonly string[] ScriptGates = ["none", "confirm"];
    public static readonly string[] LinkSourceTypes = ["bug", "plan"];
    public static readonly string[] LinkRelations = ["regression", "verify", "feature", "other"];
    public static readonly string[] AttachmentOwnerTypes = ["bug", "plan", "script"];
    public static readonly string[] DocCategories = ["需求规格", "规范", "决策", "设计", "资产目录", "计划索引", "评审报告", "测试报告", "Bug 记录"];
    public static readonly string[] RequirementKinds = ["requirement", "pending", "decision", "anomaly"];
    public static readonly string[] TestRunKinds = ["script", "manual"];
    public static readonly string[] ManualResults = ["passed", "failed"];
    public static readonly string[] RunModes = ["skip", "wait"];

    private static readonly Dictionary<string, string[]> AllowedFields = new()
    {
        ["project"] = ["name", "path", "id", "client_request_id"],
        ["plan"] = ["project_id", "title", "category", "priority", "status", "requirement_ids", "config", "id", "client_request_id"],
        ["bug"] = ["project_id", "plan_id", "title", "type", "description", "steps", "actual", "expected", "code_location", "source", "related_bugs", "fix_info", "env", "severity", "status", "focus", "focus_reason", "raw_md", "id", "client_request_id"],
        ["script"] = ["project_id", "name", "type", "command", "description", "params", "timeout", "gate", "secret_params", "schedule", "retry_policy", "notify", "params_schema", "profiles", "id", "client_request_id"],
        ["link"] = ["project_id", "source_type", "source_id", "script_id", "relation_type", "id", "client_request_id"],
        ["doc"] = ["project_id", "title", "category", "path", "content", "id", "client_request_id"],
        ["acceptance"] = ["project_id", "id", "section", "must", "forbid", "method", "status", "key", "client_request_id"],
        ["requirement"] = ["project_id", "id", "kind", "section", "category", "title", "type", "status", "basis", "impl_status", "acceptance_raw", "related", "extra", "key", "client_request_id"],
    };

    private static readonly Regex CjkRe = new(@"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]", RegexOptions.Compiled);
    private static readonly Regex TripleQuestionRe = new(@"\?{3,}", RegexOptions.Compiled);

    public static bool LooksEncodingDamaged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (text.Length < 6 || CjkRe.IsMatch(text)) return false;
        if (TripleQuestionRe.IsMatch(text)) return true;
        var marks = text.Count(c => c == '?');
        return marks >= 4 && marks / (double)text.Length >= 0.5;
    }

    public static List<FieldError> Validate(string entity, JsonElement body, bool partial = false)
    {
        var errors = new List<FieldError>();
        _sink = errors;
        if (body.ValueKind != JsonValueKind.Object)
            return [new FieldError("body", "请求体必须为 JSON 对象")];

        if (AllowedFields.TryGetValue(entity, out var allowed))
        {
            foreach (var p in body.EnumerateObject())
                if (!allowed.Contains(p.Name))
                    errors.Add(new FieldError(p.Name, $"{p.Name} 不是允许的字段（允许：{string.Join(" / ", allowed)}）"));
        }

        void ReqStr(string field, int maxLen, bool required, string[]? enums = null)
        {
            var has = body.TryGetProperty(field, out var v);
            if (!has || v.ValueKind == JsonValueKind.Null)
            {
                if (!partial && required) errors.Add(new FieldError(field, $"{field} 为必填项"));
                return;
            }
            if (v.ValueKind != JsonValueKind.String)
            {
                errors.Add(new FieldError(field, $"{field} 必须为字符串"));
                return;
            }
            var s = v.GetString() ?? "";
            if (required && string.IsNullOrWhiteSpace(s)) errors.Add(new FieldError(field, $"{field} 不能为空"));
            if (s.Length > maxLen) errors.Add(new FieldError(field, $"{field} 长度不能超过 {maxLen}"));
            if (enums != null && !enums.Contains(s)) errors.Add(new FieldError(field, $"{field} 取值非法，允许：{string.Join(" / ", enums)}"));
        }

        void OptStr(string field, int maxLen, string[]? enums = null) => ReqStr(field, maxLen, false, enums);

        void OptInt(string field, int min, int max)
        {
            if (!body.TryGetProperty(field, out var v) || v.ValueKind == JsonValueKind.Null) return;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n))
                errors.Add(new FieldError(field, $"{field} 必须为整数"));
            else if (n < min || n > max)
                errors.Add(new FieldError(field, $"{field} 必须在 {min} ~ {max} 之间"));
        }

        void OptObj(string field)
        {
            if (!body.TryGetProperty(field, out var v) || v.ValueKind == JsonValueKind.Null) return;
            if (v.ValueKind != JsonValueKind.Object) errors.Add(new FieldError(field, $"{field} 必须为对象"));
        }

        void OptStrArray(string field)
        {
            if (!body.TryGetProperty(field, out var v) || v.ValueKind == JsonValueKind.Null) return;
            if (v.ValueKind != JsonValueKind.Array || v.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                errors.Add(new FieldError(field, $"{field} 必须为字符串数组"));
        }

        void OptArray(string field)
        {
            if (!body.TryGetProperty(field, out var v) || v.ValueKind == JsonValueKind.Null) return;
            if (v.ValueKind != JsonValueKind.Array) errors.Add(new FieldError(field, $"{field} 必须为数组"));
        }

        void Encoding(params string[] fields)
        {
            foreach (var f in fields)
                if (body.TryGetProperty(f, out var v) && v.ValueKind == JsonValueKind.String && LooksEncodingDamaged(v.GetString()))
                    errors.Add(new FieldError(f, $"{f} 疑似编码损坏：中文被替换成了 \"?\"。写入方没有按 UTF-8 提交，请改用 UTF-8 后重试"));
        }

        switch (entity)
        {
            case "project":
                ReqStr("name", 128, true);
                ReqStr("path", 512, true);
                break;
            case "plan":
                ReqStr("project_id", 128, true);
                ReqStr("title", 256, true);
                OptStr("category", 64);
                OptStr("priority", 16, PlanPriorities);
                OptStr("status", 32, PlanStatuses);
                OptObj("config");
                OptArray("requirement_ids");
                OptStrArray("requirement_ids");
                Encoding("title");
                if (body.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
                {
                    OptJsonString(cfg, "summary"); OptJsonString(cfg, "acceptance");
                    OptJsonArray(cfg, "checklist"); OptJsonArray(cfg, "test_cases");
                    OptJsonArray(cfg, "linked_bugs"); OptJsonArray(cfg, "fields");
                }
                break;
            case "bug":
                ReqStr("project_id", 128, true);
                ReqStr("title", 256, true);
                OptStr("plan_id", 128); OptStr("type", 32);
                OptStr("description", 20000); OptStr("steps", 10000);
                OptStr("actual", 10000); OptStr("expected", 10000);
                OptStr("code_location", 2000); OptStr("source", 500);
                OptStr("env", 500); OptStr("focus_reason", 500);
                OptStr("raw_md", 60000);
                OptStr("severity", 32, BugSeverities);
                OptStr("status", 32, BugStatuses);
                OptObj("fix_info"); OptStrArray("related_bugs");
                if (body.TryGetProperty("focus", out var foc) && foc.ValueKind != JsonValueKind.True && foc.ValueKind != JsonValueKind.False)
                    errors.Add(new FieldError("focus", "focus 必须为布尔值"));
                Encoding("title", "description", "steps", "actual", "expected", "source", "env", "raw_md");
                if (body.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String && st.GetString() == "transferred" && (!body.TryGetProperty("plan_id", out var pl) || pl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pl.GetString())))
                    errors.Add(new FieldError("plan_id", "status 为 transferred 时 plan_id 必填"));
                break;
            case "script":
                ReqStr("project_id", 128, true);
                ReqStr("name", 128, true);
                ReqStr("type", 32, true, ScriptTypes);
                ReqStr("command", 1024, true);
                OptStr("description", 8000);
                OptStr("gate", 32, ScriptGates);
                OptInt("timeout", 1, 7200);
                OptObj("params"); OptObj("retry_policy"); OptObj("notify");
                ValidateParamValues(body, "params", errors, allowNull: false);
                OptStrArray("secret_params"); OptArray("params_schema"); OptArray("profiles");
                break;
            case "link":
                ReqStr("project_id", 128, true);
                ReqStr("source_type", 32, true, LinkSourceTypes);
                ReqStr("source_id", 128, true);
                ReqStr("script_id", 128, true);
                OptStr("relation_type", 32, LinkRelations);
                break;
            case "doc":
                ReqStr("project_id", 128, true);
                ReqStr("title", 160, false);
                OptStr("category", 32); OptStr("path", 500);
                ReqStr("content", 800000, true);
                Encoding("title", "content");
                break;
            case "acceptance":
                ReqStr("project_id", 128, true);
                if (body.TryGetProperty("id", out var aid) && aid.ValueKind == JsonValueKind.String)
                {
                    var id = aid.GetString() ?? "";
                    if (id.Length > 32 || !Regex.IsMatch(id, "^[A-Za-z0-9.-]+$"))
                        errors.Add(new FieldError("id", "id 只允许字母数字点横线，最长 32"));
                }
                else if (!partial) errors.Add(new FieldError("id", "id 为必填项"));
                else if (body.TryGetProperty("id", out _)) errors.Add(new FieldError("id", "id 必须为字符串"));
                ReqStr("must", 10000, true);
                OptStr("section", 200); OptStr("forbid", 10000); OptStr("method", 10000); OptStr("status", 2000);
                Encoding("must", "forbid", "method");
                break;
            case "requirement":
                ReqStr("project_id", 128, true);
                ReqStr("id", 64, true);
                ReqStr("title", 2000, true);
                OptStr("kind", 32, RequirementKinds);
                OptStr("section", 200); OptStr("type", 100); OptStr("status", 200);
                OptStr("basis", 10000); OptStr("impl_status", 10000);
                OptStr("acceptance_raw", 2000); OptStr("related", 5000);
                OptObj("extra");
                Encoding("title", "basis", "impl_status", "related");
                break;
        }
        return errors;
    }

    private static void OptJsonString(JsonElement obj, string field)
    {
        if (obj.TryGetProperty(field, out var v) && v.ValueKind != JsonValueKind.String)
            ErrorsSink.Add(new FieldError($"config.{field}", $"config.{field} 必须为字符串"));
    }
    private static void ValidateParamValues(JsonElement body, string field, List<FieldError> errors, bool allowNull)
    {
        if (!body.TryGetProperty(field, out var v) || v.ValueKind != JsonValueKind.Object) return;
        foreach (var p in v.EnumerateObject())
        {
            if (!Regex.IsMatch(p.Name, @"^[A-Za-z0-9_.-]+$"))
                errors.Add(new FieldError($"{field}.{p.Name}", "参数名只允许字母、数字、下划线、点、短横线"));
            if (p.Value.ValueKind == JsonValueKind.Null && allowNull) continue;
            if (p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
                errors.Add(new FieldError($"{field}.{p.Name}", allowNull ? "参数值只允许字符串/数字/布尔（传 null 可移除该静态参数）" : "参数值只允许字符串/数字/布尔"));
        }
    }

    private static void OptJsonArray(JsonElement obj, string field)
    {
        if (obj.TryGetProperty(field, out var v) && v.ValueKind != JsonValueKind.Array)
            ErrorsSink.Add(new FieldError($"config.{field}", $"config.{field} 必须为数组"));
    }
    // 供上面的 config 子字段校验收集错误（每次 Validate 前重置）
    [ThreadStatic] private static List<FieldError>? _sink;
    private static List<FieldError> ErrorsSink => _sink ??= new List<FieldError>();

    public static List<FieldError> ValidateScriptRunOptions(JsonElement body)
    {
        var errors = new List<FieldError>();
        _sink = errors;
        if (body.ValueKind != JsonValueKind.Object) return errors;
        if (body.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String && !RunModes.Contains(m.GetString()))
            errors.Add(new FieldError("mode", "mode 只能是 skip / wait"));
        if (body.TryGetProperty("confirm", out var c) && c.ValueKind != JsonValueKind.True && c.ValueKind != JsonValueKind.False)
            errors.Add(new FieldError("confirm", "confirm 必须为布尔值"));
        ValidateParamValues(body, "params", errors, allowNull: true);
        return errors;
    }

    public static bool IsValidId(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 128;
}
