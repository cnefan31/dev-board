using System.Text.Json;

namespace DevBoard.Core;

/// <summary>JSON Schema 录入模板（与 Validation 字段规则一致）。</summary>
public static class Schemas
{
    private static readonly string[] PlanStatuses = Validation.PlanStatuses;
    private static readonly string[] BugSeverities = Validation.BugSeverities;
    private static readonly string[] BugStatuses = Validation.BugStatuses;
    private static readonly string[] DocCategories = Validation.DocCategories;

    private static object Str(string desc, int? max = null, string[]? enums = null)
    {
        var d = new Dictionary<string, object> { ["type"] = "string", ["description"] = desc };
        if (max.HasValue) d["maxLength"] = max.Value;
        if (enums != null) d["enum"] = enums;
        return d;
    }

    private static object Obj(string desc, Dictionary<string, object>? props = null)
    {
        var d = new Dictionary<string, object> { ["type"] = "object", ["description"] = desc };
        if (props != null) d["properties"] = props;
        return d;
    }

    private static object Arr(string desc, object? items = null)
    {
        var d = new Dictionary<string, object> { ["type"] = "array", ["description"] = desc };
        if (items != null) d["items"] = items;
        return d;
    }

    private static Dictionary<string, object> Schema(string title, Dictionary<string, object> props, string[] required, string? desc = null)
    {
        var d = new Dictionary<string, object>
        {
            ["$id"] = "https://dev-board.local/schemas/" + title + ".json",
            ["title"] = title,
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = required,
            ["additionalProperties"] = false,
        };
        if (desc != null) d["description"] = desc;
        return d;
    }

    public static Dictionary<string, object> All()
    {
        var dict = new Dictionary<string, object>();
        dict["project"] = Schema("项目", new()
        {
            ["name"] = Str("项目名称", 128),
            ["path"] = Str("项目根目录绝对路径（数据存到 <path>/.dev-board/）", 512),
            ["client_request_id"] = Str("幂等键，AI 重试时保持不变"),
        }, ["name", "path"]);

        dict["plan"] = Schema("计划", new()
        {
            ["project_id"] = Str("所属项目 id"),
            ["title"] = Str("计划名称", 256),
            ["category"] = Str("分类（如 01-世界地图与NPC）", 64),
            ["priority"] = Str("优先级", 16, ["", "P0", "P1", "P2", "P3"]),
            ["status"] = Str("状态", 32, PlanStatuses),
            ["requirement_ids"] = Arr("关联需求编号（至少 1 条）。创建计划时必填，服务端自动写回需求台账。", Str("需求编号")),
            ["config"] = Obj("动态配置：summary 概述；acceptance 验收标准；checklist 进度记录；test_cases 测试用例；linked_bugs 关联 Bug；fields 自定义字段", new()
            {
                ["summary"] = Str("概述"), ["acceptance"] = Str("验收标准"),
                ["checklist"] = Arr("进度记录"), ["test_cases"] = Arr("测试用例（完成计划前必须非空）"),
                ["linked_bugs"] = Arr("关联 Bug", Str("Bug 编号")),
            }),
            ["client_request_id"] = Str("幂等键"),
        }, ["project_id", "title"]);

        dict["bug"] = Schema("Bug", new()
        {
            ["project_id"] = Str("所属项目 id"),
            ["plan_id"] = Str("关联计划 id（转需求时必填）"),
            ["title"] = Str("Bug 标题", 256),
            ["type"] = Str("分类/类型，如 界面/地图/NPC/战斗/其他", 32),
            ["description"] = Str("问题描述"), ["steps"] = Str("复现步骤"),
            ["actual"] = Str("实际行为"), ["expected"] = Str("预期行为"),
            ["code_location"] = Str("代码定位"), ["source"] = Str("来源"),
            ["related_bugs"] = Arr("关联 Bug 编号", Str("Bug 编号")),
            ["fix_info"] = Obj("修复信息"), ["env"] = Str("环境信息"),
            ["severity"] = Str("严重度", 32, BugSeverities),
            ["status"] = Str("状态", 32, BugStatuses),
            ["focus"] = Obj("是否重点关注"),
            ["focus_reason"] = Str("重点关注原因", 500),
            ["raw_md"] = Str("原始 Markdown 章节原文", 60000),
            ["client_request_id"] = Str("幂等键"),
        }, ["project_id", "title"]);

        dict["script"] = Schema("测试脚本", new()
        {
            ["project_id"] = Str("所属项目 id"),
            ["name"] = Str("脚本名称", 128),
            ["type"] = Str("脚本类型", 32, Validation.ScriptTypes),
            ["command"] = Str("调用命令（在项目目录执行，支持带引号的参数）", 1024),
            ["description"] = Str("脚本功能详细说明", 8000),
            ["params"] = Obj("追加参数（key=value）"),
            ["timeout"] = new Dictionary<string, object> { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 7200 },
            ["gate"] = Str("执行门控", 32, Validation.ScriptGates),
            ["secret_params"] = Arr("敏感参数名列表", Str("参数名")),
            ["client_request_id"] = Str("幂等键"),
        }, ["project_id", "name", "type", "command"]);

        dict["link"] = Schema("脚本关联", new()
        {
            ["project_id"] = Str("所属项目 id"),
            ["source_type"] = Str("关联对象类型", 32, Validation.LinkSourceTypes),
            ["source_id"] = Str("关联对象 id"),
            ["script_id"] = Str("脚本 id"),
            ["relation_type"] = Str("关联类型", 32, Validation.LinkRelations),
            ["client_request_id"] = Str("幂等键"),
        }, ["project_id", "source_type", "source_id", "script_id"]);

        dict["doc"] = Schema("资料-文档", new()
        {
            ["project_id"] = Str("所属项目 id"),
            ["title"] = Str("文档标题", 160),
            ["category"] = Str("分类，推荐：" + string.Join(" / ", DocCategories), 32),
            ["path"] = Str("项目内相对路径（.md 结尾）", 500),
            ["content"] = Str("Markdown 正文（写入源文件）", 800000),
            ["client_request_id"] = Str("幂等键"),
        }, ["project_id", "content"]);

        dict["acceptance"] = Schema("资料-验收清单条目", new()
        {
            ["project_id"] = Str("所属项目 id"),
            ["id"] = Str("验收编号（如 A22、ELEM-1）", 32),
            ["section"] = Str("目标章节标题", 200),
            ["must"] = Str("必须项 / 验收项内容", 10000),
            ["forbid"] = Str("禁止项 / 边界", 10000),
            ["method"] = Str("验收方式", 10000),
            ["status"] = Str("状态", 2000),
            ["client_request_id"] = Str("幂等键"),
        }, ["project_id", "id", "must"]);

        dict["requirement"] = Schema("资料-需求台账条目", new()
        {
            ["project_id"] = Str("所属项目 id"),
            ["id"] = Str("台账编号", 64),
            ["kind"] = Str("条目类型", 32, Validation.RequirementKinds),
            ["section"] = Str("目标章节标题", 200),
            ["title"] = Str("标题", 2000),
            ["type"] = Str("异常类型（仅 anomaly）", 100),
            ["status"] = Str("状态", 200),
            ["basis"] = Str("依据文档", 10000),
            ["impl_status"] = Str("实现状态 / 建议", 10000),
            ["acceptance_raw"] = Str("关联验收编号原文，支持区间与列表", 2000),
            ["related"] = Str("关联 bug/计划", 5000),
            ["client_request_id"] = Str("幂等键"),
        }, ["project_id", "id", "title"]);
        return dict;
    }

    public static Dictionary<string, object> Examples()
    {
        return new Dictionary<string, object>
        {
            ["project"] = new Dictionary<string, object> { ["name"] = "我的传奇", ["path"] = "/path/to/project", ["client_request_id"] = "ai-req-001" },
            ["plan"] = new Dictionary<string, object> { ["project_id"] = "proj_xxx", ["title"] = "K6 地图接入", ["category"] = "01-世界地图与NPC", ["priority"] = "P1", ["status"] = "in_progress", ["requirement_ids"] = new[] { "REQ-001" } },
            ["bug"] = new Dictionary<string, object> { ["project_id"] = "proj_xxx", ["title"] = "BOSS 不掉血", ["type"] = "战斗", ["severity"] = "critical", ["status"] = "open" },
            ["script"] = new Dictionary<string, object> { ["project_id"] = "proj_xxx", ["name"] = "GUT 全量单测", ["type"] = "unit", ["command"] = "dotnet test" },
            ["link"] = new Dictionary<string, object> { ["project_id"] = "proj_xxx", ["source_type"] = "bug", ["source_id"] = "bug_xxx", ["script_id"] = "script_xxx", ["relation_type"] = "regression" },
            ["doc"] = new Dictionary<string, object> { ["project_id"] = "proj_xxx", ["title"] = "背包交互补充规范", ["content"] = "# 背包交互补充规范\n\n## 范围\n" },
            ["acceptance"] = new Dictionary<string, object> { ["project_id"] = "proj_xxx", ["id"] = "A100", ["must"] = "背包满时拾取物品弹出提示" },
            ["requirement"] = new Dictionary<string, object> { ["project_id"] = "proj_xxx", ["id"] = "REQ-DEMO-001", ["title"] = "背包满提示补充需求", ["status"] = "有效" },
        };
    }

    public static object? GetTemplate(string entity)
    {
        if (!All().TryGetValue(entity, out var schema)) return null;
        return new Dictionary<string, object>
        {
            ["entity"] = entity,
            ["schema"] = schema,
            ["example"] = Examples().GetValueOrDefault(entity, new Dictionary<string, object>()),
        };
    }
}
