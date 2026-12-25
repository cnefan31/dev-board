using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevBoard.Core.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PicoDB;

namespace DevBoard.Core;

public sealed partial class Manager
{
    public Workspace Ws { get; }
    public ILogger Log { get; }
    public Manager(Workspace ws, ILogger? logger = null)
    {
        Ws = ws;
        Log = logger ?? NullLogger.Instance;
    }

    // ─── 通用定位 ───
    private static JsonElement B(object? o) => o is JsonElement el ? el : JsonUtil.ToElement(JsonUtil.Stringify(o ?? new Dictionary<string, object>()));

    public (ProjectDb? Entry, Result<T>? Error) Locate<T>(string table, string id, string? projectId)
    {
        string field = table == "acceptance" || table == "requirement" ? "key" : "id";
        if (!string.IsNullOrEmpty(projectId))
        {
            var entry = Ws.GetProjectDb(projectId);
            if (entry == null) return (null, Result<T>.Fail("project_id", "项目不存在"));
            bool found = Exists(entry, table, field, id);
            return found ? (entry, null) : (null, Result<T>.Fail("id", "记录不存在", notFound: true));
        }
        var matches = Ws.ListProjectDbs().Where(e => Exists(e, table, field, id)).ToList();
        if (matches.Count == 1) return (matches[0], null);
        if (matches.Count > 1)
            return (null, Result<T>.Fail("project_id", $"记录在多个项目中存在（{string.Join("、", matches.Select(m => m.Project.Name))}），请指定 project_id", ambiguous: true));
        return (null, Result<T>.Fail("id", "记录不存在", notFound: true));
    }

    private static bool Exists(ProjectDb entry, string table, string field, string id) => table switch
    {
        "plan" => entry.Plans.FindById(id) != null,
        "bug" => entry.Bugs.FindById(id) != null,
        "script" => entry.Scripts.FindById(id) != null,
        "link" => entry.Links.FindById(id) != null,
        "test_run" => entry.TestRuns.FindById(id) != null,
        "attachment" => entry.Attachments.FindById(id) != null,
        "doc" => entry.Docs.FindById(id) != null,
        "acceptance" => entry.Acceptances.FindById(id) != null,
        "requirement" => entry.Requirements.FindById(id) != null,
        "approval" => entry.Approvals.FindById(id) != null,
        _ => false,
    };

    private static void RecordChangeLog(ProjectDb entry, string entity, string entityKey, string entityId, string action, List<Dictionary<string, object>>? changes = null)
    {
        entry.ChangeLogs.Insert(new ChangeLogEntity
        {
            Id = JsonUtil.GenId("cl"),
            ProjectId = entry.Project.Id,
            Entity = entity,
            EntityKey = entityKey,
            EntityId = entityId,
            Action = action,
            Changes = JsonUtil.Stringify(changes ?? new List<Dictionary<string, object>>()),
            CreatedAt = JsonUtil.Now(),
        });
    }

    // 注意：Query.Eq 的 field 是 BSON 字段名（不是 C# 属性名）。一律用源生成器产出的 XxxEntityFields.* 常量，
    // 不要手写字符串 —— 写错（如 "OwnerType" 而非 "owner_type"）不会报错，只会静默返回 0 条。
    private static PicoQuery QAnd(PicoQuery a, PicoQuery b) => new PicoQuery(BsonExpression.Create("(" + a.ToExpressionSource() + ") AND (" + b.ToExpressionSource() + ")"));

    public static Dictionary<string, object> Serialize(object o) => EntityJson.Serialize(o);

    // ─── project ───
    private Dictionary<string, object> WithCounts(ProjectEntity p)
    {
        var d = Serialize(p);
        int planCount = 0, bugCount = 0, scriptCount = 0;
        var planStatusCounts = new Dictionary<string, int>();
        var bugStatusCounts = new Dictionary<string, int>();
        try
        {
            var entry = Ws.GetProjectDb(p.Id);
            if (entry != null)
            {
                var plans = entry.Plans.Find().ToList();
                var bugs = entry.Bugs.Find().ToList();
                planCount = plans.Count; bugCount = bugs.Count; scriptCount = (int)entry.Scripts.Count();
                foreach (var x in plans) planStatusCounts[x.Status] = planStatusCounts.GetValueOrDefault(x.Status) + 1;
                foreach (var x in bugs) bugStatusCounts[x.Status] = bugStatusCounts.GetValueOrDefault(x.Status) + 1;
            }
        }
        catch { /* 项目目录不可用时不阻塞列表 */ }
        d["planCount"] = planCount; d["bugCount"] = bugCount; d["scriptCount"] = scriptCount;
        d["planStatusCounts"] = planStatusCounts; d["bugStatusCounts"] = bugStatusCounts;
        return d;
    }

    public object ListProjects(JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var all = Ws.ListProjectsRaw().Select(WithCounts).ToList();
        return PagedResult<Dictionary<string, object>>.Make(all, all.Count, page, limit).ToResponse();
    }

    public Result<Dictionary<string, object>> GetProject(string id)
    {
        var p = Ws.GetProjectRaw(id);
        return p == null ? Result<Dictionary<string, object>>.Fail("id", "项目不存在", notFound: true)
            : Result<Dictionary<string, object>>.OkResult(WithCounts(p));
    }

    public Result<Dictionary<string, object>> CreateProject(JsonElement body)
    {
        var errors = Validation.Validate("project", body);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var name = JsonUtil.GetStr(body, "name")!;
        var path = System.IO.Path.GetFullPath(JsonUtil.GetStr(body, "path")!);
        var clientRequestId = JsonUtil.GetStr(body, "client_request_id");

        if (!string.IsNullOrEmpty(clientRequestId))
        {
            var existing = Ws.Projects.Find(Query.Eq(ProjectEntityFields.ClientRequestId, clientRequestId)).FirstOrDefault();
            if (existing != null)
            {
                var c = Constraints.InitProjectConstraints(existing.Path);
                var data = WithCounts(existing);
                data["constraints"] = c;
                return Result<Dictionary<string, object>>.OkResult(data);
            }
        }
        if (!Directory.Exists(path))
            return Result<Dictionary<string, object>>.Fail("path", "项目目录不存在或不是目录");
        var dup = Ws.Projects.Find(Query.Eq(ProjectEntityFields.Path, path)).FirstOrDefault();
        if (dup != null)
            return Result<Dictionary<string, object>>.Fail("path", $"该目录已登记为项目「{dup.Name}」");
        var id = JsonUtil.GenId("proj");
        Ws.Projects.Insert(new ProjectEntity { Id = id, Name = name, Path = path, CreatedAt = JsonUtil.Now(), ClientRequestId = clientRequestId });
        var entry = Ws.GetProjectDb(id); // 立即创建 .dev-board/
        var constraints = Constraints.InitProjectConstraints(path);
        var data2 = WithCounts(Ws.GetProjectRaw(id)!);
        data2["constraints"] = constraints;
        return Result<Dictionary<string, object>>.OkResult(data2);
    }

    public Result<Dictionary<string, object>> UpdateProject(string id, JsonElement body)
    {
        var errors = Validation.Validate("project", body, partial: true);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var existing = Ws.GetProjectRaw(id);
        if (existing == null) return Result<Dictionary<string, object>>.Fail("id", "项目不存在");
        var nextPath = existing.Path;
        if (body.TryGetProperty("path", out _))
        {
            nextPath = System.IO.Path.GetFullPath(JsonUtil.GetStr(body, "path") ?? "");
            if (!Directory.Exists(nextPath)) return Result<Dictionary<string, object>>.Fail("path", "项目目录不存在或不是目录");
            var dup = Ws.Projects.Find(Query.Eq(ProjectEntityFields.Path, nextPath)).FirstOrDefault();
            if (dup != null && dup.Id != id) return Result<Dictionary<string, object>>.Fail("path", $"该目录已登记为项目「{dup.Name}」");
        }
        existing.Name = JsonUtil.GetStr(body, "name") ?? existing.Name;
        existing.Path = nextPath;
        Ws.Projects.Update(existing);
        Ws.CloseProjectDbs(id);
        var data = WithCounts(Ws.GetProjectRaw(id)!);
        if (nextPath != existing.Path) data["constraints"] = Constraints.InitProjectConstraints(nextPath);
        return Result<Dictionary<string, object>>.OkResult(data);
    }

    public Result<Dictionary<string, object>> DeleteProject(string id)
    {
        var existing = Ws.GetProjectRaw(id);
        if (existing == null) return Result<Dictionary<string, object>>.Fail("id", "项目不存在");
        Ws.Projects.Delete(id);
        Ws.CloseProjectDbs(id);
        var dataDir = System.IO.Path.Combine(existing.Path, Workspace.ProjectDataDirName);
        return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["deleted"] = true, ["dataDir"] = dataDir });
    }

    // ─── plan ───
    private List<PlanEntity> PlanEntries(string? projectId) =>
        string.IsNullOrEmpty(projectId) ? Ws.ListProjectDbs().SelectMany(e => e.Plans.Find().ToList()).ToList()
        : (Ws.GetProjectDb(projectId)?.Plans.Find().ToList() ?? new List<PlanEntity>());

    private static Dictionary<string, object> SlimPlan(PlanEntity row, int transferredBugCount, List<string> requirementIds, TestStat? testStat)
    {
        var d = Serialize(row);
        var cfg = JsonUtil.Parse(row.Config);
        var testRunTotal = testStat?.Total ?? 0;
        var testPassedTotal = testStat?.Passed ?? 0;
        var testCaseCount = Closure.PlanTestCaseTotal(row.Config);
        var gaps = new List<string>();
        if (requirementIds.Count == 0) gaps.Add("no_requirement");
        if (testCaseCount == 0) gaps.Add("no_test_case");
        if (testRunTotal == 0) gaps.Add("no_test_record");
        if (testRunTotal > 0 && testPassedTotal == 0) gaps.Add("no_pass");
        if (row.Status == "done" && testStat?.LastStatus == "failed") gaps.Add("last_run_failed");
        d["config"] = new Dictionary<string, object>
        {
            ["summary"] = QueryHelper.Str(cfg, "summary") ?? "",
            ["acceptance"] = QueryHelper.Str(cfg, "acceptance") ?? "",
            ["linked_bugs"] = cfg.ValueKind == JsonValueKind.Object && cfg.TryGetProperty("linked_bugs", out var lb) && lb.ValueKind == JsonValueKind.Array ? lb.Clone() : new List<string>(),
            ["fields"] = cfg.ValueKind == JsonValueKind.Object && cfg.TryGetProperty("fields", out var fl) && fl.ValueKind == JsonValueKind.Array ? fl.Clone() : new List<object>(),
        };
        d["checklist_count"] = cfg.ValueKind == JsonValueKind.Object && cfg.TryGetProperty("checklist", out var cl) && cl.ValueKind == JsonValueKind.Array ? cl.GetArrayLength() : 0;
        d["test_case_count"] = testCaseCount;
        d["config_count"] = cfg.ValueKind == JsonValueKind.Object && cfg.TryGetProperty("configs", out var cfgs) && cfgs.TryGetProperty("tables", out var tbl) && tbl.ValueKind == JsonValueKind.Array ? tbl.GetArrayLength() : 0;
        d["doc_count"] = cfg.ValueKind == JsonValueKind.Object && cfg.TryGetProperty("docs", out var docs) && docs.ValueKind == JsonValueKind.Object ? docs.EnumerateObject().Count() : 0;
        d["transferred_bug_count"] = transferredBugCount;
        d["requirement_ids"] = requirementIds;
        d["requirement_count"] = requirementIds.Count;
        d["test_run_total"] = testRunTotal;
        d["test_passed_total"] = testPassedTotal;
        d["last_test_status"] = testStat?.LastStatus ?? "";
        d["last_test_at"] = testStat?.LastAt ?? "";
        d["closure_gaps"] = gaps;
        return d;
    }

    public static bool PlanHasGap(PlanEntity p, string? gap, ProjectDb entry, List<string> reqIds, TestStat stat)
    {
        if (string.IsNullOrEmpty(gap)) return true;
        return gap.Split(',').Select(s => s.Trim()).Any(g => g switch
        {
            "no_requirement" => reqIds.Count == 0,
            "no_test_case" => Closure.PlanTestCaseTotal(p.Config) == 0,
            "no_test_record" => stat.Total == 0,
            "no_pass" => stat.Total > 0 && stat.Passed == 0,
            "last_run_failed" => p.Status == "done" && stat.LastStatus == "failed",
            _ => false,
        });
    }

    public object ListPlans(JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var pid = QueryHelper.Str(q, "project_id");
        var qTerm = QueryHelper.Str(q, "q");
        var category = QueryHelper.Str(q, "category");
        var status = QueryHelper.Str(q, "status");
        var priority = QueryHelper.Str(q, "priority");
        var gap = QueryHelper.Str(q, "gap");
        var planIds = new HashSet<string>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && entry.Project.Id != pid) continue;
            var stats = Closure.PlanTestStats(entry);
            var reqMap = Closure.PlanRequirementMap(entry);
            foreach (var p in entry.Plans.Find().ToList())
            {
                if (category != null && p.Category != category) continue;
                if (status != null && p.Status != status) continue;
                if (priority != null && p.Priority != priority) continue;
                if (!QueryHelper.MatchesQ(qTerm, p.Id, p.Title, p.Category, p.Config)) continue;
                var reqs = reqMap.GetValueOrDefault(p.Id, new List<string>());
                var stat = stats.GetValueOrDefault(p.Id, new TestStat());
                if (!PlanHasGap(p, gap, entry, reqs, stat)) continue;
                planIds.Add(p.Id);
            }
        }
        var all = new List<Dictionary<string, object>>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && entry.Project.Id != pid) continue;
            var stats = Closure.PlanTestStats(entry);
            var reqMap = Closure.PlanRequirementMap(entry);
            var transferred = entry.Bugs.Find(Query.Eq(BugEntityFields.Status, "transferred")).ToList()
                .Where(b => !string.IsNullOrEmpty(b.PlanId))
                .GroupBy(b => b.PlanId!).ToDictionary(g => g.Key, g => g.Count());
            foreach (var p in entry.Plans.Find().ToList())
            {
                if (!planIds.Contains(p.Id)) continue;
                all.Add(SlimPlan(p, transferred.GetValueOrDefault(p.Id), reqMap.GetValueOrDefault(p.Id, new List<string>()), stats.GetValueOrDefault(p.Id)));
            }
        }
        all = all.OrderByDescending(d => d.GetValueOrDefault("CreatedAt")?.ToString() ?? "").ThenBy(d => d.GetValueOrDefault("Id")?.ToString() ?? "").ToList();
        return PagedResult<Dictionary<string, object>>.Make(all, all.Count, page, limit).ToResponse();
    }

    public object GetPlanCategories(string? projectId)
    {
        var set = new HashSet<string>();
        foreach (var p in PlanEntries(projectId)) if (!string.IsNullOrEmpty(p.Category)) set.Add(p.Category);
        return new Dictionary<string, object> { ["success"] = true, ["data"] = set.OrderBy(x => x).ToArray() };
    }

    public object GetPlanStatusCounts(JsonElement q)
    {
        var (pid, qTerm, category, priority) = (QueryHelper.Str(q, "project_id"), QueryHelper.Str(q, "q"), QueryHelper.Str(q, "category"), QueryHelper.Str(q, "priority"));
        var counts = new Dictionary<string, int>();
        int total = 0;
        foreach (var p in PlanEntries(pid))
        {
            if (category != null && p.Category != category) continue;
            if (priority != null && p.Priority != priority) continue;
            if (!QueryHelper.MatchesQ(qTerm, p.Id, p.Title, p.Category, p.Config)) continue;
            counts[p.Status] = counts.GetValueOrDefault(p.Status) + 1;
            total++;
        }
        return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["total"] = total, ["counts"] = counts } };
    }

    public Result<Dictionary<string, object>> GetPlan(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("plan", id, projectId);
        if (err != null) return err;
        var p = entry!.Plans.FindById(id)!;
        var data = SlimPlan(p, entry.Bugs.Find(QAnd(Query.Eq(BugEntityFields.Status, "transferred"), Query.Eq(BugEntityFields.PlanId, id))).Count(),
            Closure.PlanRequirementMap(entry).GetValueOrDefault(id, new List<string>()),
            Closure.PlanTestStats(entry).GetValueOrDefault(id));
        var reqMap = Closure.PlanRequirementMap(entry);
        var stats = Closure.PlanTestStats(entry);
        var planMap = entry.Plans.Find().ToList().ToDictionary(x => x.Id);
        var requirements = (reqMap.GetValueOrDefault(id, new List<string>())).Select(rid =>
        {
            var r = entry.Requirements.Find(Query.Eq(RequirementEntityFields.Id, rid)).FirstOrDefault();
            if (r == null) return new Dictionary<string, object> { ["id"] = rid, ["derived_status"] = "unplanned", ["derived_label"] = "未承接" };
            var closure = Closure.RequirementClosure(r, planMap, stats);
            var d = Serialize(r);
            foreach (var kv in closure) d[kv.Key] = kv.Value;
            return d;
        }).ToList();
        var runs = entry.TestRuns.Find(Query.Eq(TestRunEntityFields.PlanId, id)).OrderByDescending(r => r.StartedAt).Take(20)
            .Select(r => new Dictionary<string, object> { ["id"] = r.Id, ["kind"] = r.Kind, ["status"] = r.Status, ["exit_code"] = r.ExitCode, ["duration_ms"] = r.DurationMs, ["started_at"] = r.StartedAt, ["finished_at"] = r.FinishedAt ?? "" }).ToList();
        var stat = stats.GetValueOrDefault(id, new TestStat());
        var testCaseCount = Closure.PlanTestCaseTotal(p.Config);
        var gaps = new List<string>();
        if (requirements.Count == 0) gaps.Add("no_requirement");
        if (testCaseCount == 0) gaps.Add("no_test_case");
        if (stat.Total == 0) gaps.Add("no_test_record");
        if (stat.Total > 0 && stat.Passed == 0) gaps.Add("no_pass");
        if (p.Status == "done" && stat.LastStatus == "failed") gaps.Add("last_run_failed");
        data["requirements"] = requirements;
        data["requirement_ids"] = requirements.Select(r => r.GetValueOrDefault("id") ?? "").ToArray();
        data["test_case_count"] = testCaseCount;
        data["test_run_total"] = stat.Total;
        data["test_passed_total"] = stat.Passed;
        data["test_runs"] = runs;
        data["closure_gaps"] = gaps;
        return Result<Dictionary<string, object>>.OkResult(data);
    }

    public Result<Dictionary<string, object>> CreatePlan(JsonElement body)
    {
        var errors = Validation.Validate("plan", body);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var entry = Ws.GetProjectDb(JsonUtil.GetStr(body, "project_id")!);
        if (entry == null) return Result<Dictionary<string, object>>.Fail("project_id", "项目不存在");
        var reqIds = JsonUtil.GetStringList(body, "requirement_ids").Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        if (reqIds.Count == 0) return Result<Dictionary<string, object>>.Fail("requirement_ids", "新计划必须先关联需求：请先在「需求」页登记需求，再按需求制定计划");
        var status = JsonUtil.GetStr(body, "status") ?? "planning";
        if (status == "done") return Result<Dictionary<string, object>>.Fail("status", "新计划不能直接标记完成：先补充测试用例并跑通测试记录");
        foreach (var rid in reqIds)
            if (entry.Requirements.Find(Query.Eq(RequirementEntityFields.Id, rid)).FirstOrDefault() == null)
                return Result<Dictionary<string, object>>.Fail("requirement_ids", $"需求不存在：{rid}");
        var crid = JsonUtil.GetStr(body, "client_request_id");
        if (!string.IsNullOrEmpty(crid))
        {
            var dup = entry.Plans.Find(Query.Eq(PlanEntityFields.ClientRequestId, crid)).FirstOrDefault();
            if (dup != null) return Result<Dictionary<string, object>>.OkResult(Serialize(dup));
        }
        var id = JsonUtil.GenId("plan");
        var now = JsonUtil.Now();
        entry.Plans.Insert(new PlanEntity
        {
            Id = id, ProjectId = entry.Project.Id, Title = JsonUtil.GetStr(body, "title")!,
            Category = JsonUtil.GetStr(body, "category") ?? "", Priority = JsonUtil.GetStr(body, "priority") ?? "",
            Status = status, Config = body.TryGetProperty("config", out var cfg) ? cfg.GetRawText() : "{}",
            CreatedAt = now, UpdatedAt = now, ClientRequestId = crid,
        });
        var linkErr = LinkPlanRequirements(id, reqIds, entry.Project.Id);
        if (linkErr != null) { entry.Plans.Delete(id); return Result<Dictionary<string, object>>.Fail(linkErr); }
        return GetPlan(id, entry.Project.Id);
    }

    public Result<Dictionary<string, object>> UpdatePlan(string id, JsonElement body)
    {
        var errors = Validation.Validate("plan", body, partial: true);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var (entry, err) = Locate<Dictionary<string, object>>("plan", id, JsonUtil.GetStr(body, "project_id"));
        if (err != null) return err;
        var existing = entry!.Plans.FindById(id)!;
        var prevStatus = existing.Status;
        if (body.TryGetProperty("title", out _)) existing.Title = JsonUtil.GetStr(body, "title")!;
        if (body.TryGetProperty("status", out _)) existing.Status = JsonUtil.GetStr(body, "status")!;
        if (body.TryGetProperty("category", out _)) existing.Category = JsonUtil.GetStr(body, "category") ?? "";
        if (body.TryGetProperty("priority", out _)) existing.Priority = JsonUtil.GetStr(body, "priority") ?? "";
        if (body.TryGetProperty("config", out var cfg))
        {
            var merged = JsonUtil.ParseObject(existing.Config);
            foreach (var p in cfg.EnumerateObject()) merged[p.Name] = p.Value.Clone();
            existing.Config = JsonUtil.Stringify(merged);
        }
        if (body.TryGetProperty("status", out _) && existing.Status == "done" && prevStatus != "done")
        {
            var gate = new List<FieldError>();
            if (Closure.PlanTestCaseTotal(existing.Config) == 0) gate.Add(new FieldError("config.test_cases", "完成计划前必须补充至少 1 条测试用例（config.test_cases）"));
            var reqMap = Closure.PlanRequirementMap(entry);
            if (!reqMap.TryGetValue(id, out var reqs) || reqs.Count == 0) gate.Add(new FieldError("requirement_ids", "完成计划前必须先关联至少 1 条需求（需求台账 → 计划）"));
            if (!entry.TestRuns.Find().Any(r => r.PlanId == id && r.Status == "passed")) gate.Add(new FieldError("test_runs", "完成计划前必须录入至少 1 条通过的测试记录（跑测试/门禁，或人工验证）"));
            if (gate.Count > 0) return Result<Dictionary<string, object>>.Fail(gate);
        }
        existing.UpdatedAt = JsonUtil.Now();
        entry.Plans.Update(existing);
        return Result<Dictionary<string, object>>.OkResult(Serialize(existing));
    }

    public Result<Dictionary<string, object>> DeletePlan(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("plan", id, projectId);
        if (err != null) return err;
        var released = new List<string>();
        foreach (var b in entry!.Bugs.Find(QAnd(Query.Eq(BugEntityFields.PlanId, id), Query.Eq(BugEntityFields.Status, "transferred"))).ToList())
        {
            b.Status = "open"; b.PlanId = null; b.UpdatedAt = JsonUtil.Now();
            entry.Bugs.Update(b); released.Add(b.Id);
        }
        foreach (var b in entry.Bugs.Find(Query.Eq(BugEntityFields.PlanId, id)).ToList()) { b.PlanId = null; entry.Bugs.Update(b); }
        foreach (var tr in entry.TestRuns.Find(Query.Eq(TestRunEntityFields.PlanId, id)).ToList()) { tr.PlanId = null; entry.TestRuns.Update(tr); }
        foreach (var l in entry.Links.Find(QAnd(Query.Eq(LinkEntityFields.SourceType, "plan"), Query.Eq(LinkEntityFields.SourceId, id))).ToList()) entry.Links.Delete(l.Id);
        entry.Plans.Delete(id);
        var unlink = UnlinkPlanFromRequirements(id, entry.Project.Id);
        var data = new Dictionary<string, object> { ["deleted"] = true, ["released_bugs"] = released, ["unlink"] = unlink };
        return Result<Dictionary<string, object>>.OkResult(data);
    }

    public List<FieldError>? LinkPlanRequirements(string planId, List<string> requirementIds, string projectId)
    {
        var entry = Ws.GetProjectDb(projectId);
        if (entry == null) return [new FieldError("project_id", "项目不存在")];
        if (entry.Plans.FindById(planId) == null) return [new FieldError("plan_id", "计划不存在")];
        var wanted = requirementIds.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        var rows = entry.Requirements.Find(Query.Eq(RequirementEntityFields.Kind, "requirement")).ToList();
        foreach (var rid in wanted)
            if (!rows.Any(r => r.Id == rid)) return [new FieldError("requirement_ids", $"需求不存在：{rid}")];
        var current = rows.Where(r => JsonUtil.ParseStringList(r.PlanIds).Contains(planId)).Select(r => r.Id).ToHashSet();
        foreach (var rid in wanted.Union(current))
        {
            var row = rows.First(r => r.Id == rid);
            var related = wanted.Contains(rid)
                ? Closure.AddRelatedToken(row.Related, planId)
                : Closure.RemoveRelatedToken(row.Related, planId);
            var errors = UpdateRequirementInternal(row.Key, entry, new Dictionary<string, object?> { ["related"] = related }, checkKind: false);
            if (errors.Count > 0) return errors;
        }
        return null;
    }

    private object? UnlinkPlanFromRequirements(string planId, string projectId)
    {
        var entry = Ws.GetProjectDb(projectId);
        if (entry == null) return null;
        var removed = new List<string>();
        foreach (var r in entry.Requirements.Find(Query.Eq(RequirementEntityFields.Kind, "requirement")).ToList())
        {
            if (!JsonUtil.ParseStringList(r.PlanIds).Contains(planId)) continue;
            var related = Closure.RemoveRelatedToken(r.Related, planId);
            var errors = UpdateRequirementInternal(r.Key, entry, new Dictionary<string, object?> { ["related"] = related }, checkKind: false);
            if (errors.Count > 0) return new Dictionary<string, object> { ["errors"] = errors, ["removed"] = removed };
            removed.Add(r.Id);
        }
        return new Dictionary<string, object> { ["plan_id"] = planId, ["removed"] = removed };
    }

    // ─── bug ───
    private static readonly Regex ImageFileRe = new(@"\.(png|jpe?g|gif|webp|bmp)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MdLinkRe = new(@"!?\[[^\]]*\]\(([^)\s]+)(?:\s+""[^""]*"")?\)", RegexOptions.Compiled);

    private Dictionary<string, object> SerializeBug(BugEntity b, ProjectDb? entry = null)
    {
        var d = Serialize(b);
        d["related_bugs"] = JsonUtil.ParseStringList(b.RelatedBugs);
        d["fix_info"] = JsonUtil.ParseObject(b.FixInfo);
        d["focus"] = b.Focus != 0;
        d["archived"] = b.Archived != 0;
        d["verified_at"] = b.VerifiedAt;
        d["ai_opinion"] = b.AiOpinion ?? "";
        if (entry != null)
        {
            var atts = entry.Attachments.Find(QAnd(Query.Eq(AttachmentEntityFields.OwnerType, "bug"), Query.Eq(AttachmentEntityFields.OwnerId, b.Id))).ToList();
            d["attachments"] = atts.Select(a => new Dictionary<string, object>
            {
                ["id"] = a.Id, ["name"] = a.Filename, ["size"] = a.Size,
                ["is_image"] = ImageFileRe.IsMatch(a.Filename),
                ["url"] = $"/api/attachments/{a.Id}/file",
                ["download_url"] = $"/api/attachments/{a.Id}/download",
            }).ToArray();
            d["attachment_count"] = atts.Count;
            var images = new List<Dictionary<string, object>>();
            var text = string.Join("\n", b.Steps, b.Description, b.Actual, b.Expected, b.RawMd);
            var root = System.IO.Path.GetFullPath(entry.Project.Path);
            foreach (Match m in MdLinkRe.Matches(text))
            {
                var reference = m.Groups[1].Value.Trim();
                if (!ImageFileRe.IsMatch(reference) || reference.StartsWith("http", StringComparison.OrdinalIgnoreCase) || images.Any(x => (string)x["ref"] == reference)) continue;
                var candidates = new[] { System.IO.Path.GetFullPath(System.IO.Path.Combine(root, "docs", "bugs", b.Type, reference)), System.IO.Path.GetFullPath(System.IO.Path.Combine(root, reference)) };
                var abs = candidates.FirstOrDefault(p => p.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) && ImageFileRe.IsMatch(p) && File.Exists(p));
                if (abs == null) continue;
                var rel = System.IO.Path.GetRelativePath(root, abs).Replace(System.IO.Path.DirectorySeparatorChar, '/');
                images.Add(new Dictionary<string, object> { ["ref"] = reference, ["name"] = System.IO.Path.GetFileName(abs), ["is_image"] = true, ["url"] = $"/api/files/raw?project_id={Uri.EscapeDataString(entry.Project.Id)}&path={Uri.EscapeDataString(rel)}" });
            }
            d["images"] = images;
        }
        return d;
    }

    public object ListBugs(JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var (pid, planId, qTerm, category, status, severity, focus) = (
            QueryHelper.Str(q, "project_id"), QueryHelper.Str(q, "plan_id"), QueryHelper.Str(q, "q"),
            QueryHelper.Str(q, "category"), QueryHelper.Str(q, "status"), QueryHelper.Str(q, "severity"), QueryHelper.Bool(q, "focus"));
        var result = new List<Dictionary<string, object>>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && entry.Project.Id != pid) continue;
            foreach (var b in entry.Bugs.Find().ToList())
            {
                if (planId != null && b.PlanId != planId) continue;
                if (category != null && b.Type != category) continue;
                if (status != null && b.Status != status) continue;
                if (severity != null && b.Severity != severity) continue;
                if (focus.HasValue && (b.Focus != 0) != focus.Value) continue;
                if (!QueryHelper.MatchesQ(qTerm, b.Id, b.Title, b.Description, b.Actual, b.Expected, b.CodeLocation, b.Source, b.Steps, b.Type, b.RawMd)) continue;
                var d = SerializeBug(b, entry);
                if (!string.IsNullOrEmpty(b.PlanId))
                {
                    var plan = entry.Plans.FindById(b.PlanId);
                    if (plan != null) d["linked_plan"] = new Dictionary<string, object> { ["id"] = plan.Id, ["title"] = plan.Title, ["status"] = plan.Status };
                }
                result.Add(d);
            }
        }
        result = result.OrderByDescending(d => d.GetValueOrDefault("CreatedAt")?.ToString() ?? "").ThenBy(d => d.GetValueOrDefault("Id")?.ToString() ?? "").ToList();
        return PagedResult<Dictionary<string, object>>.Make(result, result.Count, page, limit).ToResponse();
    }

    public object GetBugCategories(string? projectId)
    {
        var set = new HashSet<string>();
        foreach (var e in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(projectId) && e.Project.Id != projectId) continue;
            foreach (var b in e.Bugs.Find().ToList()) if (!string.IsNullOrEmpty(b.Type)) set.Add(b.Type);
        }
        return new Dictionary<string, object> { ["success"] = true, ["data"] = set.OrderBy(x => x).ToArray() };
    }

    public object GetBugStatusCounts(JsonElement q)
    {
        var (pid, planId, qTerm, category, severity, focus) = (
            QueryHelper.Str(q, "project_id"), QueryHelper.Str(q, "plan_id"), QueryHelper.Str(q, "q"),
            QueryHelper.Str(q, "category"), QueryHelper.Str(q, "severity"), QueryHelper.Bool(q, "focus"));
        var counts = new Dictionary<string, int>();
        int total = 0;
        foreach (var e in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && e.Project.Id != pid) continue;
            foreach (var b in e.Bugs.Find().ToList())
            {
                if (planId != null && b.PlanId != planId) continue;
                if (category != null && b.Type != category) continue;
                if (severity != null && b.Severity != severity) continue;
                if (focus.HasValue && (b.Focus != 0) != focus.Value) continue;
                if (!QueryHelper.MatchesQ(qTerm, b.Id, b.Title, b.Description, b.Actual, b.Expected, b.CodeLocation, b.Source, b.Steps, b.Type, b.RawMd)) continue;
                counts[b.Status] = counts.GetValueOrDefault(b.Status) + 1; total++;
            }
        }
        return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["total"] = total, ["counts"] = counts } };
    }

    public Result<Dictionary<string, object>> GetBug(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("bug", id, projectId);
        if (err != null) return err;
        var b = entry!.Bugs.FindById(id)!;
        var d = SerializeBug(b, entry);
        if (!string.IsNullOrEmpty(b.PlanId))
        {
            var plan = entry.Plans.FindById(b.PlanId);
            if (plan != null) d["linked_plan"] = new Dictionary<string, object> { ["id"] = plan.Id, ["title"] = plan.Title, ["status"] = plan.Status };
        }
        return Result<Dictionary<string, object>>.OkResult(d);
    }

    public Result<Dictionary<string, object>> CreateBug(JsonElement body)
    {
        var errors = Validation.Validate("bug", body);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var entry = Ws.GetProjectDb(JsonUtil.GetStr(body, "project_id")!);
        if (entry == null) return Result<Dictionary<string, object>>.Fail("project_id", "项目不存在");
        var planId = JsonUtil.GetStr(body, "plan_id");
        if (!string.IsNullOrEmpty(planId) && entry.Plans.FindById(planId) == null) return Result<Dictionary<string, object>>.Fail("plan_id", "关联计划不存在");
        var crid = JsonUtil.GetStr(body, "client_request_id");
        if (!string.IsNullOrEmpty(crid))
        {
            var dup = entry.Bugs.Find(Query.Eq(BugEntityFields.ClientRequestId, crid)).FirstOrDefault();
            if (dup != null) return Result<Dictionary<string, object>>.OkResult(SerializeBug(dup, entry));
        }
        var id = JsonUtil.GenId("bug");
        var now = JsonUtil.Now();
        var b = new BugEntity
        {
            Id = id, ProjectId = entry.Project.Id, PlanId = planId,
            Title = JsonUtil.GetStr(body, "title")!, Type = JsonUtil.GetStr(body, "type") ?? "",
            Description = JsonUtil.GetStr(body, "description") ?? "", Steps = JsonUtil.GetStr(body, "steps") ?? "",
            Actual = JsonUtil.GetStr(body, "actual") ?? "", Expected = JsonUtil.GetStr(body, "expected") ?? "",
            CodeLocation = JsonUtil.GetStr(body, "code_location") ?? "", Source = JsonUtil.GetStr(body, "source") ?? "",
            RelatedBugs = body.TryGetProperty("related_bugs", out var rb) && rb.ValueKind == JsonValueKind.Array ? rb.GetRawText() : "[]",
            FixInfo = body.TryGetProperty("fix_info", out var fi) && fi.ValueKind == JsonValueKind.Object ? fi.GetRawText() : "{}",
            Env = JsonUtil.GetStr(body, "env") ?? "", Severity = JsonUtil.GetStr(body, "severity") ?? "normal",
            Status = JsonUtil.GetStr(body, "status") ?? "open", Focus = QueryHelper.Bool(body, "focus") == true ? 1 : 0,
            FocusReason = JsonUtil.GetStr(body, "focus_reason") ?? "", RawMd = JsonUtil.GetStr(body, "raw_md") ?? "",
            CreatedAt = now, UpdatedAt = now, ClientRequestId = crid,
        };
        entry.Bugs.Insert(b);
        Log.LogInformation("创建 Bug {BugId}（{Title}）项目 {ProjectId}", id, b.Title, entry.Project.Id);
        return Result<Dictionary<string, object>>.OkResult(SerializeBug(entry.Bugs.FindById(id)!, entry));
    }

    public Result<Dictionary<string, object>> UpdateBug(string id, JsonElement body)
    {
        var errors = Validation.Validate("bug", body, partial: true);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var (entry, err) = Locate<Dictionary<string, object>>("bug", id, JsonUtil.GetStr(body, "project_id"));
        if (err != null) return err;
        var existing = entry!.Bugs.FindById(id)!;
        foreach (var k in new[] { "title", "type", "description", "steps", "actual", "expected", "code_location", "source", "env", "severity", "status", "focus_reason", "raw_md" })
            if (body.TryGetProperty(k, out _)) SetProp(existing, k, JsonUtil.GetStr(body, k) ?? "");
        if (body.TryGetProperty("plan_id", out _)) existing.PlanId = JsonUtil.GetStr(body, "plan_id");
        if (body.TryGetProperty("focus", out _)) existing.Focus = QueryHelper.Bool(body, "focus") == true ? 1 : 0;
        if (body.TryGetProperty("related_bugs", out var rb) && rb.ValueKind == JsonValueKind.Array) existing.RelatedBugs = rb.GetRawText();
        if (body.TryGetProperty("fix_info", out var fi) && fi.ValueKind == JsonValueKind.Object) existing.FixInfo = fi.GetRawText();
        if (!string.IsNullOrEmpty(existing.PlanId) && entry.Plans.FindById(existing.PlanId) == null)
            return Result<Dictionary<string, object>>.Fail("plan_id", "关联计划不存在");
        var entersTransferred = QueryHelper.Str(body, "status") == "transferred" && existing.Status != "transferred";
        var clearsPlan = body.TryGetProperty("plan_id", out _) && string.IsNullOrEmpty(existing.PlanId) &&
            (QueryHelper.Str(body, "status") == "transferred" || (!body.TryGetProperty("status", out _) && existing.Status == "transferred"));
        if ((entersTransferred || clearsPlan) && string.IsNullOrEmpty(existing.PlanId))
            return Result<Dictionary<string, object>>.Fail("plan_id", "status 为 transferred 时 plan_id 必填");
        existing.UpdatedAt = JsonUtil.Now();
        entry.Bugs.Update(existing);
        Log.LogInformation("更新 Bug {BugId} 状态={Status}", id, existing.Status);
        return Result<Dictionary<string, object>>.OkResult(SerializeBug(entry.Bugs.FindById(id)!, entry));
    }

    private static void SetProp(object target, string camel, string value)
    {
        if (target is BugEntity b) SetBugProp(b, camel, value);
        else if (target is ScriptEntity s) SetScriptProp(s, camel, value);
        else if (target is TestRunEntity t) SetRunProp(t, camel, value);
    }
    private static void SetBugProp(BugEntity b, string k, string v)
    {
        switch (k)
        {
            case "title": b.Title = v; break; case "type": b.Type = v; break;
            case "description": b.Description = v; break; case "steps": b.Steps = v; break;
            case "actual": b.Actual = v; break; case "expected": b.Expected = v; break;
            case "code_location": b.CodeLocation = v; break; case "source": b.Source = v; break;
            case "env": b.Env = v; break; case "severity": b.Severity = v; break;
            case "status": b.Status = v; break; case "focus_reason": b.FocusReason = v; break;
            case "raw_md": b.RawMd = v; break;
        }
    }
    private static void SetScriptProp(ScriptEntity s, string k, string v)
    {
        switch (k)
        {
            case "name": s.Name = v; break; case "type": s.Type = v; break;
            case "command": s.Command = v; break; case "description": s.Description = v; break;
            case "gate": s.Gate = v; break;
        }
    }
    private static void SetRunProp(TestRunEntity t, string k, string v)
    {
        switch (k)
        {
            case "status": t.Status = v; break; case "output": t.Output = v; break;
        }
    }

    public Result<Dictionary<string, object>> DeleteBug(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("bug", id, projectId);
        if (err != null) return err;
        var atts = entry!.Attachments.Find(QAnd(Query.Eq(AttachmentEntityFields.OwnerType, "bug"), Query.Eq(AttachmentEntityFields.OwnerId, id))).ToList();
        foreach (var l in entry.Links.Find(QAnd(Query.Eq(LinkEntityFields.SourceType, "bug"), Query.Eq(LinkEntityFields.SourceId, id))).ToList()) entry.Links.Delete(l.Id);
        foreach (var tr in entry.TestRuns.Find(Query.Eq(TestRunEntityFields.BugId, id)).ToList()) entry.TestRuns.Delete(tr.Id);
        foreach (var a in atts) { entry.Attachments.Delete(a.Id); TryDeleteFile(a.Path); }
        entry.Bugs.Delete(id);
        Log.LogWarning("删除 Bug {BugId}（连带附件 {Attachments} 个）", id, atts.Count);
        return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["deleted"] = true });
    }

    private static void TryDeleteFile(string? path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
    }

    public Result<Dictionary<string, object>> SetBugArchived(string id, bool archived, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("bug", id, projectId);
        if (err != null) return err;
        var b = entry!.Bugs.FindById(id)!;
        b.Archived = archived ? 1 : 0; b.UpdatedAt = JsonUtil.Now(); entry.Bugs.Update(b);
        return Result<Dictionary<string, object>>.OkResult(SerializeBug(b, entry));
    }

    public Result<Dictionary<string, object>> VerifyBug(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("bug", id, projectId);
        if (err != null) return err;
        var b = entry!.Bugs.FindById(id)!;
        b.VerifiedAt = JsonUtil.Now(); b.UpdatedAt = b.VerifiedAt; entry.Bugs.Update(b);
        return Result<Dictionary<string, object>>.OkResult(SerializeBug(b, entry));
    }

    public Result<Dictionary<string, object>> SetBugAiOpinion(string id, string? opinion, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("bug", id, projectId);
        if (err != null) return err;
        var b = entry!.Bugs.FindById(id)!;
        b.AiOpinion = opinion ?? ""; b.UpdatedAt = JsonUtil.Now(); entry.Bugs.Update(b);
        return Result<Dictionary<string, object>>.OkResult(SerializeBug(b, entry));
    }

    // ─── script ───
    private static Dictionary<string, object> SerializeScript(ScriptEntity s)
    {
        var d = Serialize(s);
        d["params"] = JsonUtil.ParseObject(s.Params);
        d["secret_params"] = JsonUtil.ParseStringList(s.SecretParams);
        d["retry_policy"] = JsonUtil.ParseObject(s.RetryPolicy);
        d["notify"] = JsonUtil.ParseObject(s.Notify);
        d["params_schema"] = JsonUtil.Parse(s.ParamsSchema).ValueKind == JsonValueKind.Array ? JsonUtil.Parse(s.ParamsSchema) : new List<object>();
        d["profiles"] = JsonUtil.Parse(s.Profiles).ValueKind == JsonValueKind.Array ? JsonUtil.Parse(s.Profiles) : new List<object>();
        return d;
    }

    public object ListScripts(JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var (pid, qTerm, type, regex) = (QueryHelper.Str(q, "project_id"), QueryHelper.Str(q, "q"), QueryHelper.Str(q, "type"), QueryHelper.Str(q, "regex"));
        Regex? re = null;
        if (!string.IsNullOrEmpty(regex)) { try { re = new Regex(regex, RegexOptions.IgnoreCase); } catch { return PagedResult<Dictionary<string, object>>.Make(new List<Dictionary<string, object>>(), 0, page, limit).ToResponse(); } }
        var all = new List<Dictionary<string, object>>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && entry.Project.Id != pid) continue;
            foreach (var s in entry.Scripts.Find().ToList())
            {
                if (type != null && s.Type != type) continue;
                if (!QueryHelper.MatchesQ(qTerm, s.Name, s.Command, s.Type, s.Description)) continue;
                var d = SerializeScript(s);
                if (re != null && !new[] { s.Name, s.Command, s.Description, s.Type }.Any(x => re.IsMatch(x ?? ""))) continue;
                all.Add(d);
            }
        }
        all = all.OrderByDescending(d => d.GetValueOrDefault("CreatedAt")?.ToString() ?? "").ThenBy(d => d.GetValueOrDefault("Id")?.ToString() ?? "").ToList();
        return PagedResult<Dictionary<string, object>>.Make(all, all.Count, page, limit).ToResponse();
    }

    public Result<Dictionary<string, object>> GetScript(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("script", id, projectId);
        return err != null ? err : Result<Dictionary<string, object>>.OkResult(SerializeScript(entry!.Scripts.FindById(id)!));
    }

    public Result<Dictionary<string, object>> CreateScript(JsonElement body)
    {
        var errors = Validation.Validate("script", body);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var entry = Ws.GetProjectDb(JsonUtil.GetStr(body, "project_id")!);
        if (entry == null) return Result<Dictionary<string, object>>.Fail("project_id", "项目不存在");
        var crid = JsonUtil.GetStr(body, "client_request_id");
        if (!string.IsNullOrEmpty(crid))
        {
            var dup = entry.Scripts.Find(Query.Eq(ScriptEntityFields.ClientRequestId, crid)).FirstOrDefault();
            if (dup != null) return Result<Dictionary<string, object>>.OkResult(SerializeScript(dup));
        }
        var id = JsonUtil.GenId("script");
        var now = JsonUtil.Now();
        var s = new ScriptEntity
        {
            Id = id, ProjectId = entry.Project.Id, Name = JsonUtil.GetStr(body, "name")!,
            Type = JsonUtil.GetStr(body, "type")!, Command = JsonUtil.GetStr(body, "command")!,
            Description = JsonUtil.GetStr(body, "description") ?? "",
            Params = body.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p.GetRawText() : "{}",
            Timeout = JsonUtil.GetInt(body, "timeout", 300), Gate = JsonUtil.GetStr(body, "gate") ?? "none",
            SecretParams = body.TryGetProperty("secret_params", out var sp) && sp.ValueKind == JsonValueKind.Array ? sp.GetRawText() : "[]",
            Schedule = body.TryGetProperty("schedule", out var sched) ? (sched.ValueKind == JsonValueKind.String ? sched.GetString() ?? "" : sched.GetRawText()) : "",
            RetryPolicy = body.TryGetProperty("retry_policy", out var rp) && rp.ValueKind == JsonValueKind.Object ? rp.GetRawText() : "{}",
            Notify = body.TryGetProperty("notify", out var n) && n.ValueKind == JsonValueKind.Object ? n.GetRawText() : "{}",
            ParamsSchema = body.TryGetProperty("params_schema", out var ps) && ps.ValueKind == JsonValueKind.Array ? ps.GetRawText() : "[]",
            Profiles = body.TryGetProperty("profiles", out var pr) && pr.ValueKind == JsonValueKind.Array ? pr.GetRawText() : "[]",
            CreatedAt = now, UpdatedAt = now, ClientRequestId = crid,
        };
        entry.Scripts.Insert(s);
        return Result<Dictionary<string, object>>.OkResult(SerializeScript(entry.Scripts.FindById(id)!));
    }

    public Result<Dictionary<string, object>> UpdateScript(string id, JsonElement body)
    {
        var errors = Validation.Validate("script", body, partial: true);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var (entry, err) = Locate<Dictionary<string, object>>("script", id, JsonUtil.GetStr(body, "project_id"));
        if (err != null) return err;
        var s = entry!.Scripts.FindById(id)!;
        foreach (var k in new[] { "name", "type", "command", "description", "gate" })
            if (body.TryGetProperty(k, out _)) SetProp(s, k, JsonUtil.GetStr(body, k) ?? "");
        if (body.TryGetProperty("timeout", out _)) s.Timeout = JsonUtil.GetInt(body, "timeout", s.Timeout);
        if (body.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object) s.Params = p.GetRawText();
        if (body.TryGetProperty("secret_params", out var sp) && sp.ValueKind == JsonValueKind.Array) s.SecretParams = sp.GetRawText();
        if (body.TryGetProperty("schedule", out var sched)) s.Schedule = sched.ValueKind == JsonValueKind.String ? sched.GetString() ?? "" : sched.GetRawText();
        if (body.TryGetProperty("retry_policy", out var rp) && rp.ValueKind == JsonValueKind.Object) s.RetryPolicy = rp.GetRawText();
        if (body.TryGetProperty("notify", out var n) && n.ValueKind == JsonValueKind.Object) s.Notify = n.GetRawText();
        if (body.TryGetProperty("params_schema", out var ps) && ps.ValueKind == JsonValueKind.Array) s.ParamsSchema = ps.GetRawText();
        if (body.TryGetProperty("profiles", out var pr) && pr.ValueKind == JsonValueKind.Array) s.Profiles = pr.GetRawText();
        s.UpdatedAt = JsonUtil.Now();
        entry.Scripts.Update(s);
        return Result<Dictionary<string, object>>.OkResult(SerializeScript(s));
    }

    public Result<Dictionary<string, object>> DeleteScript(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("script", id, projectId);
        if (err != null) return err;
        foreach (var l in entry!.Links.Find(Query.Eq(LinkEntityFields.ScriptId, id)).ToList()) entry.Links.Delete(l.Id);
        foreach (var tr in entry.TestRuns.Find(Query.Eq(TestRunEntityFields.ScriptId, id)).ToList()) entry.TestRuns.Delete(tr.Id);
        entry.Scripts.Delete(id);
        return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["deleted"] = true });
    }

    // ─── link ───
    private static Dictionary<string, object> EnrichLink(ProjectDb entry, LinkEntity l)
    {
        var d = Serialize(l);
        d["script_name"] = entry.Scripts.FindById(l.ScriptId)?.Name ?? "";
        d["source_title"] = l.SourceType switch
        {
            "bug" => entry.Bugs.FindById(l.SourceId)?.Title ?? "",
            "plan" => entry.Plans.FindById(l.SourceId)?.Title ?? "",
            _ => "",
        };
        return d;
    }

    public object ListLinks(JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var (pid, scriptId, sourceType, sourceId) = (QueryHelper.Str(q, "project_id"), QueryHelper.Str(q, "script_id"), QueryHelper.Str(q, "source_type"), QueryHelper.Str(q, "source_id"));
        var all = new List<Dictionary<string, object>>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && entry.Project.Id != pid) continue;
            foreach (var l in entry.Links.Find().ToList())
            {
                if (scriptId != null && l.ScriptId != scriptId) continue;
                if (sourceType != null && l.SourceType != sourceType) continue;
                if (sourceId != null && l.SourceId != sourceId) continue;
                all.Add(EnrichLink(entry, l));
            }
        }
        all = all.OrderByDescending(d => d.GetValueOrDefault("CreatedAt")?.ToString() ?? "").ToList();
        return PagedResult<Dictionary<string, object>>.Make(all, all.Count, page, limit).ToResponse();
    }

    public Result<Dictionary<string, object>> CreateLink(JsonElement body)
    {
        var errors = Validation.Validate("link", body);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var entry = Ws.GetProjectDb(JsonUtil.GetStr(body, "project_id")!);
        if (entry == null) return Result<Dictionary<string, object>>.Fail("project_id", "项目不存在");
        var scriptId = JsonUtil.GetStr(body, "script_id")!;
        var sourceType = JsonUtil.GetStr(body, "source_type")!;
        var sourceId = JsonUtil.GetStr(body, "source_id")!;
        if (entry.Scripts.FindById(scriptId) == null) return Result<Dictionary<string, object>>.Fail("script_id", "脚本不存在");
        var exists = sourceType == "bug" ? entry.Bugs.FindById(sourceId) != null : entry.Plans.FindById(sourceId) != null;
        if (!exists) return Result<Dictionary<string, object>>.Fail("source_id", $"{(sourceType == "bug" ? "Bug" : "计划")}不存在");
        var existing = entry.Links.Find().FirstOrDefault(l => l.SourceType == sourceType && l.SourceId == sourceId && l.ScriptId == scriptId);
        if (existing != null) return Result<Dictionary<string, object>>.OkResult(EnrichLink(entry, existing));
        var id = JsonUtil.GenId("link");
        entry.Links.Insert(new LinkEntity
        {
            Id = id, ProjectId = entry.Project.Id, SourceType = sourceType, SourceId = sourceId,
            ScriptId = scriptId, RelationType = JsonUtil.GetStr(body, "relation_type") ?? "regression",
            CreatedAt = JsonUtil.Now(), ClientRequestId = JsonUtil.GetStr(body, "client_request_id"),
        });
        return Result<Dictionary<string, object>>.OkResult(EnrichLink(entry, entry.Links.FindById(id)!));
    }

    public Result<Dictionary<string, object>> DeleteLink(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("link", id, projectId);
        if (err != null) return err;
        entry!.Links.Delete(id);
        return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["deleted"] = true });
    }
}
