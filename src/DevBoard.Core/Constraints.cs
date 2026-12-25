using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DevBoard.Core.Entities;

namespace DevBoard.Core;

/// <summary>项目注册时自动写入硬约束到 AGENTS.md + 创建需求台账/验收清单骨架。</summary>
public static class Constraints
{
    public const string Start = "<!-- dev-board:constraints:start -->";
    public const string End = "<!-- dev-board:constraints:end -->";

    private const string RequirementLedgerTemplate = """
# 需求台账

> 本文件由 dev-board 项目注册时自动创建。需求录入走 dev-board「需求」页或 REST/MCP 接口。

## 需求

| 编号 | 标题 | 分类 | 依据文档 | 实现状态 | 验收编号 | 关联 bug/计划 |
| --- | --- | --- | --- | --- | --- | --- |
""";

    private const string AcceptanceChecklistTemplate = """
# 验收清单

> 本文件由 dev-board 项目注册时自动创建。验收条目录入走 dev-board REST/MCP 接口。

## 1. 基础验收

| 编号 | 必须项 | 禁止项 | 验收方式 |
|---|---|---|---|
""";

    private static readonly string HardConstraintsMarkdown = """
## 一、门禁互斥：先查是否已有门禁在跑，有就等待或跳过

**门禁**指一切会长时间占用 CPU / 引擎 / 端口 / 日志目录的检查及 dev-board 注册的测试脚本。

1. 通过 dev-board 触发（`run_script` / `POST /api/test-runs/run/:scriptId`）时服务端已内置互斥：同一脚本已在运行或排队 → 返回 `status=skipped`；同项目有别的脚本在跑 → 返回 `status=queued` 进入 FIFO 队列。拿到 `skipped` / `queued` 必须照实记录，禁止绕过再手动起一份。
2. 直接跑命令前先查 `GET /api/test-runs?status=running` 或项目锁文件，有则等待或跳过并写明原因。
3. 禁止并发跑门禁、门禁运行期间重启服务或清理产物目录、无提示 kill 别人的进程。

## 二、调试排队：多会话禁止同时启动程序

同一时间、同一项目只允许一个会话启动程序类操作；已在运行就复用，被占用就排队或跳过；需要独占时用 `.dev-board/locks/<用途>.lock`（用完即删，超 6 小时视为残留）。禁止同时起两个 dev server、同时跑无头浏览器冒烟。

## 三、检查清单（跑门禁 / 启动程序前逐条过）

- [ ] 是否已有门禁/程序在跑？（锁文件、running 记录、进程、端口）
- [ ] 在跑的是我自己刚起的还是别人的？（别人的 → 排队或跳过）
- [ ] 端口 / 引擎实例是否被占用？
- [ ] 结果里是否写清了“排队 / 跳过 / 等待了多久”？

## 四、需求 → 计划 → 测试记录闭环（强制）

**没有需求不建计划；没有测试用例与通过的测试记录，计划不得标记完成。**

1. 需求先行：创建计划必须关联至少 1 条来自需求台账的需求编号（`requirement_ids`）。
2. 计划承接：通过 dev-board 创建计划时服务端自动写回需求台账「关联 bug/计划」列。
3. 测试用例：计划 `config.test_cases` 至少 1 条。
4. 测试记录：跑测试脚本或记录计划级人工验证，落一条 `test_run`（`plan_id` 指向该计划）。计划标记 `done` 前必须有至少 1 条 `status=passed` 的记录。
5. 如实记录：被跳过 / 排队 / 等待的检查不得写成通过；不得手工修改 `test_run.status`。
6. 闭环查询：`GET /api/requirements?gap=...`、`GET /api/plans?gap=...`；需求实现状态由关联计划状态 + 测试记录派生；最近一次测试失败即判「测试未通过」，人工归档固定为「已归档」。
7. 一致性：删除计划必须同时清理需求台账里对该计划的引用。

## 五、问题 / 评审 / 修复必须录入 Bug 台账（强制）

任何评审、安全评估、用户反馈、验收或回归发现的问题，只要形成可验证的问题项，就必须在项目 dev-board 的 Bug 台账里有记录：未修复记 `open`，修复并验证通过后更新为 `fixed`。必填 `title / type / severity / status / description / source`，已修复项在 `fix_info` 写清修复日期、涉及文件、验证命令与真实结果。

## 六、约束规则变更同步（强制）

唯一权威为 dev-board `docs/项目硬约束.md`；变更后执行 `POST /api/projects/sync-constraints` 或 MCP `sync_project_constraints` 同步到已登记项目，只替换托管块，保留块外自定义内容。

## 七、需求变更必须留痕并联动（强制）

需求内容或验收口径变更时先留痕到 `change_log` 表，再联动计划测试用例与验收口径，最后重跑测试；派生状态自动反映，不得手工掩盖。
""";

    public static string GetConstraintsVersion()
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(HardConstraintsMarkdown));
        return Convert.ToHexString(hash).ToLowerInvariant()[..12];
    }

    private static string BuildManagedBlock(string version) => string.Join("\n",
        Start,
        "## 通用硬约束（dev-board 自动写入，请勿手改本块）",
        "",
        $"Version: {version}",
        "",
        HardConstraintsMarkdown.TrimEnd(),
        "",
        End);

    public static Dictionary<string, object> InitProjectConstraints(string projectPath)
    {
        if (!Directory.Exists(projectPath))
            return new Dictionary<string, object> { ["errors"] = new[] { new Dictionary<string, object> { ["field"] = "path", ["message"] = $"项目目录不存在：{projectPath}" } } };

        var version = GetConstraintsVersion();
        var block = BuildManagedBlock(version);
        var agentsPath = System.IO.Path.Combine(projectPath, "AGENTS.md");
        var fileExisted = File.Exists(agentsPath);
        var existing = fileExisted ? File.ReadAllText(agentsPath) : "";
        var blockRe = new Regex(Regex.Escape(Start) + @"[\s\S]*?" + Regex.Escape(End));
        string next;
        string action;
        if (blockRe.IsMatch(existing))
        {
            next = blockRe.Replace(existing, block);
            action = next == existing ? "unchanged" : "updated";
        }
        else if (fileExisted)
        {
            next = existing.TrimEnd() + "\n\n---\n\n" + block + "\n";
            action = "appended";
        }
        else
        {
            next = $"# AGENTS.md — {System.IO.Path.GetFileName(projectPath)} 项目约定\n\n> 适用范围：本仓库内所有人类与 AI 会话。开工前先读完本文件。\n\n---\n\n{block}\n";
            action = "created";
        }
        if (next != existing) File.WriteAllText(agentsPath, next, new UTF8Encoding(false));

        var docsDir = System.IO.Path.Combine(projectPath, "docs");
        Directory.CreateDirectory(docsDir);
        var ledger = System.IO.Path.Combine(docsDir, "需求台账.md");
        var checklist = System.IO.Path.Combine(docsDir, "验收清单.md");
        var ledgerCreated = !File.Exists(ledger);
        if (ledgerCreated) File.WriteAllText(ledger, RequirementLedgerTemplate, new UTF8Encoding(false));
        var checklistCreated = !File.Exists(checklist);
        if (checklistCreated) File.WriteAllText(checklist, AcceptanceChecklistTemplate, new UTF8Encoding(false));

        return new Dictionary<string, object>
        {
            ["agents_md"] = new Dictionary<string, object> { ["action"] = action, ["path"] = agentsPath, ["version"] = version },
            ["requirement_ledger"] = new Dictionary<string, object> { ["created"] = ledgerCreated, ["path"] = ledger },
            ["acceptance_checklist"] = new Dictionary<string, object> { ["created"] = checklistCreated, ["path"] = checklist },
        };
    }

    public static Dictionary<string, object> SyncConstraintsToRegisteredProjects(Workspace ws, List<string>? projectIds = null, bool dryRun = false)
    {
        var version = GetConstraintsVersion();
        var results = new List<Dictionary<string, object>>();
        foreach (var p in ws.ListProjectsRaw())
        {
            if (projectIds != null && projectIds.Count > 0 && !projectIds.Contains(p.Id)) continue;
            if (!Directory.Exists(p.Path))
            {
                results.Add(new Dictionary<string, object> { ["project_id"] = p.Id, ["name"] = p.Name, ["action"] = "skipped", ["reason"] = "项目目录不存在" });
                continue;
            }
            if (dryRun)
            {
                var agentsPath = System.IO.Path.Combine(p.Path, "AGENTS.md");
                var existing = File.Exists(agentsPath) ? File.ReadAllText(agentsPath) : "";
                var blockRe = new Regex(Regex.Escape(Start) + @"[\s\S]*?" + Regex.Escape(End));
                var has = blockRe.IsMatch(existing);
                results.Add(new Dictionary<string, object> { ["project_id"] = p.Id, ["name"] = p.Name, ["action"] = has && blockRe.Replace(existing, BuildManagedBlock(version)) == existing ? "unchanged" : "would_update", ["version"] = version });
                continue;
            }
            var r = InitProjectConstraints(p.Path);
            results.Add(new Dictionary<string, object> { ["project_id"] = p.Id, ["name"] = p.Name, ["action"] = "synced", ["version"] = version });
        }
        return new Dictionary<string, object>
        {
            ["version"] = version, ["dry_run"] = dryRun, ["total"] = results.Count,
            ["changed"] = results.Count(r => r.GetValueOrDefault("action")?.ToString()?.StartsWith("would_") == true),
            ["results"] = results,
        };
    }
}
