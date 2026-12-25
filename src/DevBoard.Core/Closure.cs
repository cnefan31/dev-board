using System.Text.Json;
using System.Text.RegularExpressions;
using DevBoard.Core.Entities;
using PicoDB;

namespace DevBoard.Core;

/// <summary>需求 → 计划 → 测试记录 闭环计算与互链写回。</summary>
public static class Closure
{
    public static readonly Dictionary<string, string> DerivedLabels = new()
    {
        ["unplanned"] = "未承接", ["planned"] = "已排期", ["in_progress"] = "进行中",
        ["partial"] = "部分完成", ["pending_test"] = "待测试", ["test_failed"] = "测试未通过",
        ["implemented"] = "已实现", ["archived"] = "已归档",
    };

    public static readonly Dictionary<string, string> GapLabels = new()
    {
        ["no_plan"] = "没有承接计划", ["no_test_case"] = "计划缺测试用例",
        ["no_test_record"] = "计划没有测试记录", ["no_pass"] = "测试记录未通过",
        ["no_acceptance"] = "没有验收编号", ["done_without_pass"] = "计划已完成但未通过测试",
    };

    public static string DeriveRequirementStatus(List<string> planStatuses, int testTotal, int testPassed, bool lastFailed)
    {
        if (planStatuses.Count == 0) return "unplanned";
        var active = planStatuses.Where(s => s != "archived").ToList();
        if (active.Count == 0) return "archived";
        if (active.Contains("in_progress")) return "in_progress";
        if (active.All(s => s == "planning")) return "planned";
        if (active.All(s => s == "done"))
        {
            if (lastFailed) return "test_failed";
            if (testPassed > 0) return "implemented";
            if (testTotal > 0) return "test_failed";
            return "pending_test";
        }
        return "partial";
    }

    public static Dictionary<string, TestStat> PlanTestStats(ProjectDb entry, IReadOnlyCollection<string>? planIds = null)
    {
        var map = new Dictionary<string, TestStat>();
        var all = entry.TestRuns.Find().ToList();
        foreach (var r in all)
        {
            if (string.IsNullOrEmpty(r.PlanId)) continue;
            if (planIds != null && !planIds.Contains(r.PlanId)) continue;
            if (!map.TryGetValue(r.PlanId, out var s)) s = new TestStat();
            s.Total += 1;
            if (r.Status == "passed") s.Passed += 1;
            if (string.CompareOrdinal(r.StartedAt, s.LastAt) >= 0)
            {
                s.LastAt = r.StartedAt;
                s.LastStatus = r.Status;
            }
            map[r.PlanId] = s;
        }
        return map;
    }

    /// <summary>plan_id → 需求 id 列表（需求台账 plan_ids 为唯一权威）。</summary>
    public static Dictionary<string, List<string>> PlanRequirementMap(ProjectDb entry, IReadOnlyCollection<string>? planIds = null)
    {
        var map = new Dictionary<string, List<string>>();
        foreach (var r in entry.Requirements.Find(Query.Eq(RequirementEntityFields.Kind, "requirement")).ToList())
        {
            foreach (var pid in JsonUtil.ParseStringList(r.PlanIds))
            {
                if (string.IsNullOrEmpty(pid)) continue;
                if (planIds != null && !planIds.Contains(pid)) continue;
                if (!map.TryGetValue(pid, out var list)) map[pid] = list = new List<string>();
                if (!list.Contains(r.Id)) list.Add(r.Id);
            }
        }
        return map;
    }

    public static int PlanTestCaseTotal(string configJson)
    {
        var cfg = JsonUtil.Parse(configJson);
        return cfg.ValueKind == JsonValueKind.Object && cfg.TryGetProperty("test_cases", out var tc) && tc.ValueKind == JsonValueKind.Array
            ? tc.GetArrayLength() : 0;
    }

    public static Dictionary<string, object> RequirementClosure(
        RequirementEntity req,
        Dictionary<string, PlanEntity> planMap,
        Dictionary<string, TestStat> testStats)
    {
        var planIds = JsonUtil.ParseStringList(req.PlanIds);
        var plans = planIds.Where(id => planMap.ContainsKey(id)).Select(id => planMap[id]).ToList();
        var stalePlanIds = planIds.Where(id => !planMap.ContainsKey(id)).ToList();
        var planStatuses = plans.Select(p => p.Status).ToList();
        var testTotal = plans.Sum(p => testStats.TryGetValue(p.Id, out var s) ? s.Total : 0);
        var testPassed = plans.Sum(p => testStats.TryGetValue(p.Id, out var s) ? s.Passed : 0);
        var lastFailed = plans.Any(p => testStats.TryGetValue(p.Id, out var s) && s.LastStatus == "failed");
        var testCaseTotal = plans.Sum(p => PlanTestCaseTotal(p.Config));
        var acceptanceIds = JsonUtil.ParseStringList(req.AcceptanceIds);
        var derived = req.Archived != 0 ? "archived"
            : DeriveRequirementStatus(planStatuses, testTotal, testPassed, lastFailed);

        var gaps = new List<string>();
        if (plans.Count == 0) gaps.Add("no_plan");
        if (plans.Count > 0 && testCaseTotal == 0) gaps.Add("no_test_case");
        if (plans.Count > 0 && testTotal == 0) gaps.Add("no_test_record");
        if (testTotal > 0 && testPassed == 0) gaps.Add("no_pass");
        if (acceptanceIds.Count == 0) gaps.Add("no_acceptance");
        if (derived is "pending_test" or "test_failed") gaps.Add("done_without_pass");

        var nextAction = derived == "archived" ? ""
            : gaps.Contains("no_plan") ? "制定计划"
            : gaps.Contains("no_test_case") ? "补测试用例"
            : derived == "test_failed" || gaps.Contains("no_pass") ? "复测并修复"
            : gaps.Contains("no_test_record") ? "跑测试并录入记录"
            : gaps.Contains("no_acceptance") ? "补验收编号" : "";

        return new Dictionary<string, object>
        {
            ["derived_status"] = derived,
            ["derived_label"] = DerivedLabels.GetValueOrDefault(derived, derived),
            ["plan_count"] = plans.Count,
            ["stale_plan_ids"] = stalePlanIds,
            ["plan_done_count"] = plans.Count(p => p.Status == "done"),
            ["test_case_total"] = testCaseTotal,
            ["test_run_total"] = testTotal,
            ["test_passed_total"] = testPassed,
            ["acceptance_total"] = acceptanceIds.Count,
            ["gaps"] = gaps,
            ["gap_labels"] = gaps.Select(g => GapLabels.GetValueOrDefault(g, g)).ToArray(),
            ["next_action"] = nextAction,
        };
    }

    private static readonly Regex RelatedTokenRe = new(@"(^|[\s,，、;；])", RegexOptions.Compiled);

    public static string AddRelatedToken(string? text, string token)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return token;
        if (HasRelatedToken(t, token)) return t;
        return t + "，" + token;
    }

    public static string RemoveRelatedToken(string? text, string token)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return t;
        var pattern = @"(^|[\s,，、;；])" + Regex.Escape(token) + @"(?=$|[\s,，、;；])";
        t = Regex.Replace(t, pattern, m => m.Groups[1].Value);
        t = Regex.Replace(t, @"^[，,、;；\s]+|[，,、；;\s]+$", "");
        return Regex.Replace(t, @"([，,、;；])\s*(?=[，,、;；])", "");
    }

    private static bool HasRelatedToken(string text, string token)
    {
        var pattern = @"(^|[\s,，、;；])" + Regex.Escape(token) + @"($|[\s,，、;；])";
        return Regex.IsMatch(text, pattern);
    }

    private static readonly Regex AccTokenRe = new(@"[A-Za-z]+\d+(?:\.\d+)?(?:[–\-~—](?:[A-Za-z]*\d+(?:\.\d+)?|[A-Za-z]+))?(?:\.\d+)?", RegexOptions.Compiled);
    private static readonly Regex AccRangeRe = new(@"^([A-Za-z]+)(\d+)(?:\.\d+)?[–\-~—](?:([A-Za-z]+))?(\d+)(?:\.\d+)?$", RegexOptions.Compiled);

    public static List<string> ExpandAcceptanceTokens(string? text, int limit = 300)
    {
        var outList = new List<string>();
        foreach (Match m in AccTokenRe.Matches(text ?? ""))
        {
            var tok = m.Value;
            var rm = AccRangeRe.Match(tok);
            if (rm.Success)
            {
                var p1 = rm.Groups[1].Value;
                var n1 = int.Parse(rm.Groups[2].Value);
                var p2 = rm.Groups[3].Value;
                var n2 = int.Parse(rm.Groups[4].Value);
                if (p2.Length > 0 && p1 != p2) continue;
                if (n2 - n1 > 0 && n2 - n1 <= 60)
                    for (var n = n1; n <= n2; n++) outList.Add(p1 + n);
                else outList.Add(tok);
            }
            else outList.Add(tok);
            if (outList.Count >= limit) break;
        }
        return outList.Distinct().ToList();
    }
}

public sealed class TestStat
{
    public int Total;
    public int Passed;
    public string LastAt = "";
    public string LastStatus = "";
}
