using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevBoard.Core.Entities;
using PicoDB;

namespace DevBoard.Core;

public sealed partial class Manager
{
    private static readonly string[] DocRulesOrder =
    [
        "需求规格", "规范", "决策", "设计", "资产目录", "计划索引", "评审报告", "测试报告", "Bug 记录",
    ];

    private static string SpecificDocCategory(string rel)
    {
        if (Regex.IsMatch(rel, @"^docs/(PRD|总体需求文档概要|实现规格|界面交互需求|界面交互改版需求|界面交互改版-产品设计|数值表|验收清单|需求台账)\.")) return "需求规格";
        if (Regex.IsMatch(rel, @"^docs/(自动测试规范|计划创建规范|DATA_SPEC|AI_ASSET_GUIDE|资源索引|README)\.md$|^docs/auto-test/|^AGENTS\.md$")) return "规范";
        if (rel.StartsWith("docs/design/", StringComparison.Ordinal)) return "设计";
        if (rel.StartsWith("docs/decisions/", StringComparison.Ordinal)) return "决策";
        if (rel.StartsWith("docs/reviews/", StringComparison.Ordinal) || rel.StartsWith("research/", StringComparison.Ordinal)) return "评审报告";
        if (rel.StartsWith("docs/assets_catalog/", StringComparison.Ordinal)) return "资产目录";
        if (Regex.IsMatch(rel, @"^docs/plans/(_archive/)?[^/]+/README\.md$|^docs/plans/(_archive/)?README\.md$")) return "计划索引";
        if (rel.StartsWith("docs/bugs/", StringComparison.Ordinal)) return "Bug 记录";
        if (Regex.IsMatch(rel, @"^reports/.*\.md$")) return "测试报告";
        if (Regex.IsMatch(rel, @"^docs/[^/]+\.md$")) return "需求规格";
        return "";
    }

    private static (string? Rel, string? Error) NormalizeRelDocPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return (null, "path 不能为空");
        var rel = path.Replace('\\', '/').Trim().TrimStart('/');
        if (!rel.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return (null, "path 必须以 .md 结尾");
        if (rel.Split('/').Any(seg => seg is ".." or ".git" or ".dev-board" or "node_modules")) return (null, "path 不允许包含 .. 或指向 .git/.dev-board/node_modules");
        return (rel, null);
    }

    private static string SafeFileName(string s)
    {
        var bad = new HashSet<char> { '<', '>', ':', (char)34, '/', '\\', '|', '?', '*' };
        var clean = new string((s ?? "").Select(c => bad.Contains(c) || c < 0x20 ? '_' : c).ToArray());
        clean = Regex.Replace(clean, @"\s+", "").TrimEnd('.', ' ');
        return clean.Length > 80 ? clean[..80] : clean;
    }

    /// <summary>与上游 libraryWrite.defaultDocRelPath 一致：按分类选择收录目录。</summary>
    private static string DefaultDocRelPath(string category, string title)
    {
        var baseName = SafeFileName(title.Length > 0 ? title : "未命名文档");
        if (baseName.Length == 0) baseName = "未命名文档";
        var dir = category switch
        {
            "决策" => "docs/decisions",
            "设计" => "docs/design",
            "评审报告" => "docs/reviews",
            "资产目录" => "docs/assets_catalog",
            "测试报告" => "reports",
            "规范" => "docs/auto-test",
            _ => "docs",
        };
        return $"{dir}/{baseName}.md";
    }

    private static string SyncFirstH1(string content, string title)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
        if (lines.Count > 0 && lines[0].StartsWith("# ")) lines[0] = "# " + title;
        else lines.Insert(0, "# " + title);
        return string.Join("\n", lines);
    }

    private static string TitleOfContent(string content, string filePath, string category)
    {
        foreach (var line in content.Split('\n'))
            if (line.StartsWith("# ")) return line[2..].Trim();
        return System.IO.Path.GetFileNameWithoutExtension(filePath);
    }

    // ─── doc ───
    public object ListDocs(JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var (pid, qTerm, category) = (QueryHelper.Str(q, "project_id"), QueryHelper.Str(q, "q"), QueryHelper.Str(q, "category"));
        var all = new List<Dictionary<string, object>>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && entry.Project.Id != pid) continue;
            foreach (var d in entry.Docs.Find().ToList())
            {
                if (category != null && d.Category != category) continue;
                if (!QueryHelper.MatchesQ(qTerm, d.Title, d.Path, d.Category, d.Content)) continue;
                all.Add(new Dictionary<string, object>
                {
                    ["id"] = d.Id, ["project_id"] = d.ProjectId, ["category"] = d.Category,
                    ["title"] = d.Title, ["path"] = d.Path, ["size"] = d.Size,
                    ["mtime"] = d.Mtime ?? "", ["created_at"] = d.CreatedAt, ["updated_at"] = d.UpdatedAt ?? "",
                });
            }
        }
        return PagedResult<Dictionary<string, object>>.Make(all, all.Count, page, limit).ToResponse();
    }

    public Result<Dictionary<string, object>> GetDoc(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("doc", id, projectId);
        return err != null ? err : Result<Dictionary<string, object>>.OkResult(Serialize(entry!.Docs.FindById(id)!));
    }

    public object GetDocCategories(string? projectId)
    {
        var map = new Dictionary<string, int>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(projectId) && entry.Project.Id != projectId) continue;
            foreach (var d in entry.Docs.Find().ToList())
                map[d.Category] = map.GetValueOrDefault(d.Category) + 1;
        }
        return new Dictionary<string, object>
        {
            ["success"] = true,
            ["data"] = map.OrderBy(kv => kv.Key).Select(kv => new Dictionary<string, object> { ["category"] = kv.Key, ["count"] = kv.Value }).ToArray(),
        };
    }

    public Result<Dictionary<string, object>> CreateDoc(JsonElement body)
    {
        var errors = Validation.Validate("doc", body);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var entry = Ws.GetProjectDb(JsonUtil.GetStr(body, "project_id")!);
        if (entry == null) return Result<Dictionary<string, object>>.Fail("project_id", "项目不存在");
        var crid = JsonUtil.GetStr(body, "client_request_id");
        if (!string.IsNullOrEmpty(crid))
        {
            var dup = entry.Docs.Find(Query.Eq(DocEntityFields.ClientRequestId, crid)).FirstOrDefault();
            if (dup != null) return Result<Dictionary<string, object>>.OkResult(Serialize(dup));
        }
        var category = JsonUtil.GetStr(body, "category") ?? "";
        var rawContent = JsonUtil.GetStr(body, "content") ?? "";
        var titleIn = JsonUtil.GetStr(body, "title") ?? "";
        string? rel;
        if (JsonUtil.GetStr(body, "path") is { Length: > 0 } p)
        {
            var (r, err) = NormalizeRelDocPath(p);
            if (err != null) return Result<Dictionary<string, object>>.Fail("path", err);
            rel = r!;
        }
        else
        {
            var m = Regex.Match(rawContent, @"^#\s+(.+)$", RegexOptions.Multiline);
            var t = titleIn.Length > 0 ? titleIn : m.Success ? m.Groups[1].Value.Trim() : "未命名文档";
            rel = DefaultDocRelPath(category, t);
        }
        var abs = System.IO.Path.GetFullPath(System.IO.Path.Combine(entry.Project.Path, rel));
        var root = System.IO.Path.GetFullPath(entry.Project.Path);
        if (!abs.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return Result<Dictionary<string, object>>.Fail("path", "path 解析后超出项目根目录");

        var specificCat = SpecificDocCategory(rel);
        if (category.Length > 0 && specificCat.Length > 0 && category != specificCat)
            return Result<Dictionary<string, object>>.Fail("category", $"路径 {rel} 按规则固定归属「{specificCat}」，与传入 category「{category}」不一致");
        category = specificCat.Length > 0 ? specificCat : category.Length > 0 ? category : "需求规格";
        if (entry.Docs.Find(Query.Eq(DocEntityFields.Path, rel)).Any())
            return Result<Dictionary<string, object>>.Fail("path", $"路径 {rel} 已存在文档，请使用 PUT /api/docs/:id 修改");

        var content = rawContent.Length > 800000 ? rawContent[..800000] : rawContent;
        if (titleIn.Length > 0) content = SyncFirstH1(content, titleIn);
        var title = TitleOfContent(content, abs, category);
        var did = "doc_" + Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(rel))).ToLowerInvariant()[..12];
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(abs)!);
        File.WriteAllText(abs, content, new UTF8Encoding(false));
        var fi = new FileInfo(abs);
        var now = JsonUtil.Now();
        entry.Docs.Insert(new DocEntity
        {
            Id = did, ProjectId = entry.Project.Id, Category = category, Title = title, Path = rel,
            Content = content, Size = fi.Length, Mtime = now, CreatedAt = now, UpdatedAt = now, ClientRequestId = crid,
        });
        return Result<Dictionary<string, object>>.OkResult(Serialize(entry.Docs.FindById(did)!));
    }

    public Result<Dictionary<string, object>> UpdateDoc(string id, JsonElement body)
    {
        var errors = Validation.Validate("doc", body, partial: true);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var pid = JsonUtil.GetStr(body, "project_id");
        if (string.IsNullOrEmpty(pid)) return Result<Dictionary<string, object>>.Fail("project_id", "更新资料必须传 project_id");
        var (entry, err) = Locate<Dictionary<string, object>>("doc", id, pid);
        if (err != null) return err;
        var existing = entry!.Docs.FindById(id)!;
        var rel = existing.Path;
        if (JsonUtil.GetStr(body, "path") is { Length: > 0 } p)
        {
            var (r, perr) = NormalizeRelDocPath(p);
            if (perr != null) return Result<Dictionary<string, object>>.Fail("path", perr);
            rel = r!;
        }
        var oldAbs = System.IO.Path.Combine(entry.Project.Path, existing.Path);
        var newAbs = System.IO.Path.GetFullPath(System.IO.Path.Combine(entry.Project.Path, rel));
        var content = body.TryGetProperty("content", out _) ? (JsonUtil.GetStr(body, "content") ?? "") : (File.Exists(oldAbs) ? File.ReadAllText(oldAbs) : existing.Content);
        if (body.TryGetProperty("title", out _)) content = SyncFirstH1(content, JsonUtil.GetStr(body, "title") ?? "");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(newAbs)!);
        File.WriteAllText(newAbs, content, new UTF8Encoding(false));
        if (!string.Equals(newAbs, System.IO.Path.GetFullPath(oldAbs), StringComparison.Ordinal) && File.Exists(oldAbs)) File.Delete(oldAbs);
        var category = JsonUtil.GetStr(body, "category") ?? existing.Category;
        existing.Category = SpecificDocCategory(rel) is { Length: > 0 } sc ? sc : category;
        existing.Title = TitleOfContent(content, newAbs, existing.Category);
        existing.Path = rel; existing.Content = content; existing.Size = new FileInfo(newAbs).Length;
        existing.UpdatedAt = JsonUtil.Now(); existing.Mtime = existing.UpdatedAt;
        if (JsonUtil.GetStr(body, "client_request_id") is { Length: > 0 } crid) existing.ClientRequestId = crid;
        entry.Docs.Update(existing);
        return Result<Dictionary<string, object>>.OkResult(Serialize(existing));
    }

    // ─── 需求台账 Markdown 表格解析/回写（C# 原生实现，不依赖 Python） ───
    private static List<string> ParseMdRow(string line)
    {
        var cells = line.Trim().Trim('|').Split('|').Select(c => c.Trim().Replace("\\|", "|")).ToList();
        return cells;
    }

    private static string EscMd(string? s) => (s ?? "").Replace("|", "\\|").Replace("\r\n", " ").Replace("\n", "<br>");

    private static string TableSection(List<string[]> rows, string title) =>
        string.Join("\n", rows.Select(r => "| " + string.Join(" | ", r.Select(EscMd)) + " |"));

    private static void RebuildMarkdownTable(string filePath, string sectionHeader, string[] headers, List<List<string?>> rowsData, string defaultSubHeader)
    {
        var lines = File.Exists(filePath) ? File.ReadAllText(filePath).Replace("\r\n", "\n").Split('\n').ToList() : new List<string> { "# " + Path.GetFileNameWithoutExtension(filePath), "" };
        var newTable = new List<string>
        {
            "## " + sectionHeader,
            "",
            "| " + string.Join(" | ", headers) + " |",
            "| " + string.Join(" | ", headers.Select(_ => "---")) + " |",
        };
        foreach (var r in rowsData)
            newTable.Add("| " + string.Join(" | ", headers.Select((_, i) => EscMd(i < r.Count ? r[i] : ""))) + " |");

        var secIdx = lines.FindIndex(l => l.StartsWith("## ") && l.Substring(3).Trim() == sectionHeader);
        if (secIdx < 0)
        {
            while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
            lines.Add(""); lines.AddRange(newTable); lines.Add("");
        }
        else
        {
            var end = secIdx + 1;
            while (end < lines.Count && !lines[end].StartsWith("## ")) end++;
            lines.RemoveRange(secIdx, end - secIdx);
            lines.InsertRange(secIdx, newTable);
        }
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, string.Join("\n", lines), new UTF8Encoding(false));
    }

    private static readonly string[] ReqMainHeaders = ["编号", "标题", "分类", "依据文档", "实现状态", "验收编号", "关联 bug/计划", "状态"];

    private void WriteRequirementRowToMarkdown(ProjectDb entry, RequirementEntity r)
    {
        var path = System.IO.Path.Combine(entry.Project.Path, "docs", "需求台账.md");
        var section = string.IsNullOrEmpty(r.Category) ? "补充需求" : r.Category;
        // 读取现有该章节行
        var existingRows = ReadRequirementMarkdownRows(path).Where(x => x.Section == section).ToList();
        existingRows.RemoveAll(x => x.Id == r.Id);
        if (r.Kind == "requirement")
        {
            existingRows.Add(new ReqMdRow
            {
                Section = section, Id = r.Id, Cells = new List<string> { r.Id, r.Title, r.Category, r.Basis, r.ImplStatus, r.AcceptanceRaw, r.Related, r.Status },
            });
        }
        RebuildMarkdownTable(path, section, ReqMainHeaders,
            existingRows.Select(x => (List<string?>)x.Cells.Select(c => (string?)c).ToList()).ToList(), section);
    }

    private sealed class ReqMdRow
    {
        public string Section = "";
        public string Id = "";
        public List<string> Cells = new();
    }

    private static List<ReqMdRow> ReadRequirementMarkdownRows(string filePath)
    {
        var result = new List<ReqMdRow>();
        if (!File.Exists(filePath)) return result;
        string section = "默认";
        List<string>? headers = null;
        foreach (var line in File.ReadAllText(filePath).Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("## ")) { section = line[3..].Trim(); headers = null; continue; }
            if (!line.TrimStart().StartsWith('|')) continue;
            var cells = line.Trim().Trim('|').Split('|').Select(c => c.Trim().Replace("\\|", "|").Replace("<br>", "\n")).ToList();
            if (cells.Count < 2 || cells.All(c => Regex.IsMatch(c, @"^:?-+:?$"))) continue;
            if (headers == null) { headers = cells; continue; }
            var id = cells[0];
            if (id.Length == 0) continue;
            result.Add(new ReqMdRow { Section = section, Id = id, Cells = cells });
        }
        return result;
    }

    public static List<string> ExtractPlanTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new List<string>();
        return text.Split(new[] { ' ', ',', '，', '、', ';', '；', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !t.Contains('/') && (t.StartsWith("plan_", StringComparison.OrdinalIgnoreCase) || t.StartsWith("PLAN-", StringComparison.OrdinalIgnoreCase))).Distinct().ToList();
    }

    public static List<string> ExtractBugTokens(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new List<string>();
        return text.Split(new[] { ' ', ',', '，', '、', ';', '；', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !t.Contains('/') && t.StartsWith("BUG-", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
    }

    private void RefreshRequirementLinks(ProjectDb entry, RequirementEntity r)
    {
        var planIds = new HashSet<string>(JsonUtil.ParseStringList(r.PlanIds));
        foreach (var t in ExtractPlanTokens(r.Related))
            if (entry.Plans.FindById(t) != null) planIds.Add(t);
        // 移除在 related 中已不存在的自动计划关联（保留手动维护或仍提及的）
        r.PlanIds = JsonUtil.Stringify(planIds.OrderBy(x => x).ToList());
        var bugIds = JsonUtil.ParseStringList(r.BugIds).ToHashSet();
        foreach (var t in ExtractBugTokens(r.Related))
            if (entry.Bugs.FindById(t) != null) bugIds.Add(t);
        r.BugIds = JsonUtil.Stringify(bugIds.OrderBy(x => x).ToList());
        var accRaw = JsonUtil.Parse(r.AcceptanceRaw.Length > 0 ? "[]" : "[]");
        var accIds = new List<string>();
        var tokens = Closure.ExpandAcceptanceTokens(r.AcceptanceRaw);
        foreach (var a in entry.Acceptances.Find().ToList())
            if (tokens.Contains(a.Id, StringComparer.OrdinalIgnoreCase)) accIds.Add(a.Key);
        r.AcceptanceIds = JsonUtil.Stringify(accIds);
    }

    private static Dictionary<string, object> NormalizeReq(RequirementEntity r)
    {
        var d = Serialize(r);
        d["acceptance_ids"] = JsonUtil.ParseStringList(r.AcceptanceIds);
        d["plan_ids"] = JsonUtil.ParseStringList(r.PlanIds);
        d["bug_ids"] = JsonUtil.ParseStringList(r.BugIds);
        d["extra"] = JsonUtil.ParseObject(r.Extra);
        return d;
    }

    private static Dictionary<string, object> NormalizeAcc(AcceptanceEntity a)
    {
        var d = Serialize(a);
        d["plan_ids"] = JsonUtil.ParseStringList(a.PlanIds);
        d["bug_ids"] = JsonUtil.ParseStringList(a.BugIds);
        return d;
    }

    // ─── acceptance ───
    public object ListAcceptance(JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var (pid, qTerm, series, coverage) = (QueryHelper.Str(q, "project_id"), QueryHelper.Str(q, "q"), QueryHelper.Str(q, "series"), QueryHelper.Str(q, "coverage"));
        var coverageList = coverage?.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList() ?? new List<string>();
        var coverageCounts = new Dictionary<string, int>();
        var filtered = new List<Dictionary<string, object>>();

        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && entry.Project.Id != pid) continue;
            var reqs = entry.Requirements.Find(Query.Eq(RequirementEntityFields.Kind, "requirement")).ToList();
            var planMap = entry.Plans.Find().ToList().ToDictionary(p => p.Id);
            var stats = Closure.PlanTestStats(entry);
            var closureMap = reqs.ToDictionary(r => r.Key, r => Closure.RequirementClosure(r, planMap, stats)["derived_status"] as string ?? "unplanned");
            var refMap = new Dictionary<string, List<(string ReqId, string Derived)>>();
            foreach (var r in reqs)
                foreach (var akey in JsonUtil.ParseStringList(r.AcceptanceIds))
                {
                    if (!refMap.TryGetValue(akey, out var list)) refMap[akey] = list = new List<(string, string)>();
                    list.Add((r.Id, closureMap[r.Key]));
                }

            foreach (var a in entry.Acceptances.Find().ToList())
            {
                if (series != null && a.Series != series) continue;
                if (!QueryHelper.MatchesQ(qTerm, a.Id, a.Series, a.Section, a.Must, a.Forbid, a.Method, a.Status, a.TestFile)) continue;
                var refs = refMap.GetValueOrDefault(a.Key, new List<(string, string)>());
                var cov = refs.Count == 0 ? "unlinked" : refs.Any(r => r.Item2 == "implemented") ? "covered" : refs.All(r => r.Item2 == "test_failed") ? "failed" : "in_progress";
                coverageCounts[cov] = coverageCounts.GetValueOrDefault(cov) + 1;
                if (coverage != null && !coverageList.Contains(cov)) continue;
                var d = NormalizeAcc(a);
                d["coverage"] = cov;
                d["requirement_ids"] = refs.Select(r => r.Item1).ToArray();
                filtered.Add(d);
            }
        }
        return PagedResult<Dictionary<string, object>>.Make(filtered, filtered.Count, page, limit)
            .ToResponse(new Dictionary<string, object> { ["coverage_counts"] = coverageCounts });
    }

    public object GetAcceptanceSeries(string? projectId)
    {
        var map = new Dictionary<string, int>();
        foreach (var e in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(projectId) && e.Project.Id != projectId) continue;
            foreach (var a in e.Acceptances.Find().ToList()) map[a.Series] = map.GetValueOrDefault(a.Series) + 1;
        }
        return new Dictionary<string, object>
        {
            ["success"] = true,
            ["data"] = map.OrderBy(kv => kv.Key).Select(kv => new Dictionary<string, object> { ["series"] = kv.Key, ["count"] = kv.Value }).ToArray(),
        };
    }

    public object GetAcceptanceGaps(string? projectId)
    {
        var items = new List<Dictionary<string, object>>();
        var bySeries = new Dictionary<string, int>();
        int unresolvedTotal = 0, emptyCount = 0;
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(projectId) && entry.Project.Id != projectId) continue;
            var accIds = entry.Acceptances.Find().ToList().Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var r in entry.Requirements.Find(Query.Eq(RequirementEntityFields.Kind, "requirement")).ToList())
            {
                var raw = r.AcceptanceRaw?.Trim() ?? "";
                if (raw.Length == 0)
                {
                    emptyCount++;
                    items.Add(new Dictionary<string, object> { ["id"] = r.Id, ["title"] = r.Title, ["acceptance_raw"] = "", ["missing"] = Array.Empty<string>(), ["missing_count"] = 0, ["reason"] = "empty" });
                    continue;
                }
                var missing = Closure.ExpandAcceptanceTokens(raw).Where(t => !accIds.Contains(t)).ToList();
                if (missing.Count == 0) continue;
                unresolvedTotal += missing.Count;
                foreach (var t in missing)
                {
                    var m = Regex.Match(t, "^[A-Za-z]+");
                    var series = m.Success ? m.Value : "";
                    bySeries[series] = bySeries.GetValueOrDefault(series) + 1;
                }
                items.Add(new Dictionary<string, object> { ["id"] = r.Id, ["title"] = r.Title, ["acceptance_raw"] = raw, ["missing"] = missing, ["missing_count"] = missing.Count, ["reason"] = "unregistered" });
            }
        }
        return new Dictionary<string, object>
        {
            ["success"] = true,
            ["data"] = new Dictionary<string, object>
            {
                ["total_requirements"] = items.Count,
                ["unregistered_requirements"] = items.Count(x => (string)x["reason"] == "unregistered"),
                ["empty_requirements"] = emptyCount,
                ["unresolved_total"] = unresolvedTotal,
                ["by_series"] = bySeries,
                ["items"] = items,
            },
        };
    }

    public Result<Dictionary<string, object>> GetAcceptance(string key, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("acceptance", key, projectId);
        return err != null ? err : Result<Dictionary<string, object>>.OkResult(NormalizeAcc(entry!.Acceptances.FindById(key)!));
    }

    public Result<Dictionary<string, object>> CreateAcceptance(JsonElement body)
    {
        var errors = Validation.Validate("acceptance", body);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var entry = Ws.GetProjectDb(JsonUtil.GetStr(body, "project_id")!);
        if (entry == null) return Result<Dictionary<string, object>>.Fail("project_id", "项目不存在");
        var crid = JsonUtil.GetStr(body, "client_request_id");
        if (!string.IsNullOrEmpty(crid))
        {
            var dup = entry.Acceptances.Find(Query.Eq(AcceptanceEntityFields.ClientRequestId, crid)).FirstOrDefault();
            if (dup != null) return Result<Dictionary<string, object>>.OkResult(NormalizeAcc(dup));
        }
        var id = JsonUtil.GetStr(body, "id")!;
        var section = JsonUtil.GetStr(body, "section") ?? "补充验收条目";
        var series = Regex.Match(id, "^[A-Za-z]+") is { Success: true } m ? m.Value : "";
        var baseKey = $"{id}__{section}";
        var key = baseKey;
        int n = 2;
        while (entry.Acceptances.FindById(key) != null) key = $"{baseKey}_{n++}";
        var now = JsonUtil.Now();
        var entity = new AcceptanceEntity
        {
            Key = key, Id = id, ProjectId = entry.Project.Id, Series = series, Section = section,
            Must = JsonUtil.GetStr(body, "must")!, Forbid = JsonUtil.GetStr(body, "forbid") ?? "",
            Method = JsonUtil.GetStr(body, "method") ?? "", Status = JsonUtil.GetStr(body, "status") ?? "",
            CreatedAt = now, UpdatedAt = now, ClientRequestId = crid,
        };
        entry.Acceptances.Insert(entity);
        RebuildAcceptanceMarkdown(entry);
        return Result<Dictionary<string, object>>.OkResult(NormalizeAcc(entry.Acceptances.FindById(key)!));
    }

    public Result<Dictionary<string, object>> UpdateAcceptance(string key, JsonElement body)
    {
        var errors = Validation.Validate("acceptance", body, partial: true);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var pid = JsonUtil.GetStr(body, "project_id");
        if (string.IsNullOrEmpty(pid)) return Result<Dictionary<string, object>>.Fail("project_id", "更新资料必须传 project_id");
        var (entry, err) = Locate<Dictionary<string, object>>("acceptance", key, pid);
        if (err != null) return err;
        var a = entry!.Acceptances.FindById(key)!;
        var diff = new List<Dictionary<string, object>>();
        foreach (var f in new[] { "id", "section", "must", "forbid", "method", "status" })
            if (body.TryGetProperty(f, out _))
            {
                var v = JsonUtil.GetStr(body, f) ?? "";
                var old = f switch { "id" => a.Id, "section" => a.Section, "must" => a.Must, "forbid" => a.Forbid, "method" => a.Method, _ => a.Status };
                if (old != v) diff.Add(new Dictionary<string, object> { ["field"] = f, ["old"] = old, ["new"] = v });
                switch (f) { case "id": a.Id = v; break; case "section": a.Section = v; break; case "must": a.Must = v; break; case "forbid": a.Forbid = v; break; case "method": a.Method = v; break; case "status": a.Status = v; break; }
            }
        a.Series = Regex.Match(a.Id, "^[A-Za-z]+") is { Success: true } m ? m.Value : "";
        a.UpdatedAt = JsonUtil.Now();
        entry.Acceptances.Update(a);
        RebuildAcceptanceMarkdown(entry);
        RecordChangeLog(entry, "acceptance", key, a.Id, "update", diff);
        return Result<Dictionary<string, object>>.OkResult(NormalizeAcc(a));
    }

    private static void RebuildAcceptanceMarkdown(ProjectDb entry)
    {
        var path = System.IO.Path.Combine(entry.Project.Path, "docs", "验收清单.md");
        var all = entry.Acceptances.Find().ToList();
        foreach (var g in all.GroupBy(a => string.IsNullOrEmpty(a.Section) ? "补充验收条目" : a.Section))
        {
            var rows = g.Select(a => new List<string?> { a.Id, a.Must, a.Forbid, a.Method, a.Status }).ToList();
            RebuildMarkdownTable(path, g.Key, ["编号", "必须项", "禁止项", "验收方式", "状态"], rows, g.Key);
        }
    }

    // ─── requirement ───
    public object ListRequirements(JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var (pid, qTerm, kind, status, gap, derived, sort) = (
            QueryHelper.Str(q, "project_id"), QueryHelper.Str(q, "q"), QueryHelper.Str(q, "kind"),
            QueryHelper.Str(q, "status"), QueryHelper.Str(q, "gap"), QueryHelper.Str(q, "derived"), QueryHelper.Str(q, "sort"));
        var gapList = gap?.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList() ?? new List<string>();
        var all = new List<(Dictionary<string, object> Row, string Derived, int Order)>();
        var order = 0;
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && entry.Project.Id != pid) continue;
            var planMap = entry.Plans.Find().ToList().ToDictionary(p => p.Id);
            var stats = Closure.PlanTestStats(entry);
            foreach (var r in entry.Requirements.Find().ToList())
            {
                if (kind != null && r.Kind != kind) continue;
                if (status != null && r.Status != status) continue;
                if (!QueryHelper.MatchesQ(qTerm, r.Id, r.Title, r.Status, r.Basis, r.ImplStatus, r.AcceptanceRaw, r.Related, r.Category)) continue;
                var closure = Closure.RequirementClosure(r, planMap, stats);
                string? d = derived;
                if (d != null && closure["derived_status"]?.ToString() != d) continue;
                if (gapList.Count > 0)
                {
                    var gaps = ((IEnumerable<string>)closure["gaps"]).ToHashSet();
                    if (!gapList.Any(g => gaps.Contains(g))) continue;
                }
                var row = NormalizeReq(r);
                foreach (var kv in closure) row[kv.Key] = kv.Value;
                all.Add((row, closure["derived_status"]?.ToString() ?? "", order++));
            }
        }
        if (sort == "closure")
        {
            var rank = new Dictionary<string, int> { ["unplanned"] = 0, ["test_failed"] = 1, ["pending_test"] = 2, ["in_progress"] = 3, ["partial"] = 4, ["planned"] = 5, ["implemented"] = 6, ["archived"] = 7 };
            all = all.OrderBy(x => rank.GetValueOrDefault(x.Derived, 99)).ThenBy(x => x.Row.GetValueOrDefault("Id")?.ToString() ?? "").ThenBy(x => x.Order).ToList();
        }
        return PagedResult<Dictionary<string, object>>.Make(all.Select(x => x.Row), all.Count, page, limit).ToResponse();
    }

    private static string? DerivedLabels(string? derived, Dictionary<string, object> closure) => derived;

    public object GetRequirementSummary(string? projectId)
    {
        var derived = new Dictionary<string, int>();
        var gaps = new Dictionary<string, int>();
        int total = 0, stale = 0;
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(projectId) && entry.Project.Id != projectId) continue;
            var planMap = entry.Plans.Find().ToList().ToDictionary(p => p.Id);
            var stats = Closure.PlanTestStats(entry);
            foreach (var r in entry.Requirements.Find(Query.Eq(RequirementEntityFields.Kind, "requirement")).ToList())
            {
                var c = Closure.RequirementClosure(r, planMap, stats);
                var ds = c["derived_status"]?.ToString() ?? "";
                derived[ds] = derived.GetValueOrDefault(ds) + 1; total++;
                foreach (var g in (IEnumerable<string>)c["gaps"]) gaps[g] = gaps.GetValueOrDefault(g) + 1;
                if (((List<string>)c["stale_plan_ids"]).Count > 0) stale++;
            }
        }
        return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["total"] = total, ["derived"] = derived, ["gaps"] = gaps, ["stale_link_count"] = stale } };
    }

    public Result<Dictionary<string, object>> GetRequirement(string key, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("requirement", key, projectId);
        if (err != null) return err;
        var r = entry!.Requirements.FindById(key)!;
        var req = NormalizeReq(r);
        var planMap = entry.Plans.Find().ToList().ToDictionary(p => p.Id);
        var stats = Closure.PlanTestStats(entry);
        var closure = Closure.RequirementClosure(r, planMap, stats);
        var planIds = JsonUtil.ParseStringList(r.PlanIds);
        var plans = planIds.Select(pid =>
        {
            if (!planMap.TryGetValue(pid, out var p)) return new Dictionary<string, object> { ["id"] = pid, ["title"] = "", ["status"] = "", ["test_case_count"] = 0, ["test_run_total"] = 0, ["test_passed_total"] = 0 };
            var st = stats.GetValueOrDefault(pid, new TestStat());
            return new Dictionary<string, object>
            {
                ["id"] = p.Id, ["title"] = p.Title, ["status"] = p.Status, ["priority"] = p.Priority,
                ["test_case_count"] = Closure.PlanTestCaseTotal(p.Config), ["test_run_total"] = st.Total, ["test_passed_total"] = st.Passed,
            };
        }).ToList();
        var bugs = JsonUtil.ParseStringList(r.BugIds).Select(bid =>
        {
            var b = entry.Bugs.FindById(bid);
            return b != null ? new Dictionary<string, object> { ["id"] = b.Id, ["title"] = b.Title, ["status"] = b.Status, ["severity"] = b.Severity }
                : new Dictionary<string, object> { ["id"] = bid, ["title"] = "", ["status"] = "", ["severity"] = "" };
        }).ToList();
        var acceptances = JsonUtil.ParseStringList(r.AcceptanceIds).Select(akey =>
        {
            var a = entry.Acceptances.FindById(akey);
            return a != null ? new Dictionary<string, object> { ["key"] = a.Key, ["id"] = a.Id, ["section"] = a.Section, ["must"] = a.Must, ["status"] = a.Status }
                : new Dictionary<string, object> { ["key"] = akey, ["id"] = akey, ["section"] = "", ["must"] = "", ["status"] = "" };
        }).ToList();
        var testCases = new List<Dictionary<string, object>>();
        foreach (var pid in planIds.Where(planMap.ContainsKey))
        {
            var cfg = JsonUtil.Parse(planMap[pid].Config);
            if (cfg.TryGetProperty("test_cases", out var tc) && tc.ValueKind == JsonValueKind.Array)
            {
                var i = 0;
                foreach (var c in tc.EnumerateArray()) testCases.Add(new Dictionary<string, object> { ["plan_id"] = pid, ["plan_title"] = planMap[pid].Title, ["index"] = i++, ["case"] = c.Clone() });
            }
        }
        var testRuns = entry.TestRuns.Find().Where(tr => tr.PlanId != null && planIds.Contains(tr.PlanId)).OrderByDescending(tr => tr.StartedAt).Take(100)
            .Select(tr => new Dictionary<string, object> { ["id"] = tr.Id, ["plan_id"] = tr.PlanId ?? "", ["bug_id"] = tr.BugId ?? "", ["kind"] = tr.Kind, ["status"] = tr.Status, ["exit_code"] = tr.ExitCode, ["started_at"] = tr.StartedAt, ["plan_title"] = planMap.GetValueOrDefault(tr.PlanId ?? "")?.Title ?? "" }).ToList();

        var d = new Dictionary<string, object>();
        foreach (var kv in req) d[kv.Key] = kv.Value;
        foreach (var kv in closure) d[kv.Key] = kv.Value;
        d["plans"] = plans; d["bugs"] = bugs; d["acceptances"] = acceptances;
        d["test_cases"] = testCases; d["test_runs"] = testRuns;
        return Result<Dictionary<string, object>>.OkResult(d);
    }

    public Result<Dictionary<string, object>> CreateRequirement(JsonElement body)
    {
        var errors = Validation.Validate("requirement", body);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var entry = Ws.GetProjectDb(JsonUtil.GetStr(body, "project_id")!);
        if (entry == null) return Result<Dictionary<string, object>>.Fail("project_id", "项目不存在");
        var crid = JsonUtil.GetStr(body, "client_request_id");
        if (!string.IsNullOrEmpty(crid))
        {
            var dup = entry.Requirements.Find(Query.Eq(RequirementEntityFields.ClientRequestId, crid)).FirstOrDefault();
            if (dup != null) return Result<Dictionary<string, object>>.OkResult(NormalizeReq(dup));
        }
        var id = JsonUtil.GetStr(body, "id")!;
        if (entry.Requirements.Find(Query.Eq(RequirementEntityFields.Id, id)).Any(x => x.Kind == (JsonUtil.GetStr(body, "kind") ?? "requirement")))
            return Result<Dictionary<string, object>>.Fail("id", $"编号 {id} 已存在");
        var kind = JsonUtil.GetStr(body, "kind") ?? "requirement";
        var now = JsonUtil.Now();
        var key = id;
        int suffix = 2;
        while (entry.Requirements.FindById(key) != null) key = $"{id}__{suffix++}";
        var r = new RequirementEntity
        {
            Key = key, Id = id, ProjectId = entry.Project.Id, Kind = kind,
            Category = JsonUtil.GetStr(body, "section") ?? JsonUtil.GetStr(body, "category") ?? "补充需求",
            Title = JsonUtil.GetStr(body, "title")!, Status = JsonUtil.GetStr(body, "status") ?? (kind == "pending" ? "待拍板" : kind == "decision" ? "已裁决" : ""),
            Basis = JsonUtil.GetStr(body, "basis") ?? "", ImplStatus = JsonUtil.GetStr(body, "impl_status") ?? "",
            AcceptanceRaw = JsonUtil.GetStr(body, "acceptance_raw") ?? "", Related = JsonUtil.GetStr(body, "related") ?? "",
            CreatedAt = now, UpdatedAt = now, ClientRequestId = crid,
        };
        RefreshRequirementLinks(entry, r);
        entry.Requirements.Insert(r);
        WriteRequirementRowToMarkdown(entry, r);
        RecordChangeLog(entry, "requirement", key, r.Id, "create");
        var planMap = entry.Plans.Find().ToList().ToDictionary(x => x.Id);
        var stats = Closure.PlanTestStats(entry);
        var data = NormalizeReq(r);
        foreach (var kv in Closure.RequirementClosure(r, planMap, stats)) data[kv.Key] = kv.Value;
        return Result<Dictionary<string, object>>.OkResult(data);
    }

    private List<FieldError> UpdateRequirementInternal(string key, ProjectDb entry, Dictionary<string, object?> fields, bool checkKind = true)
    {
        var r = entry.Requirements.FindById(key);
        if (r == null) return [new FieldError("key", "记录不存在")];
        if (fields.TryGetValue("title", out var t)) r.Title = t?.ToString() ?? r.Title;
        if (fields.TryGetValue("status", out var s)) r.Status = s?.ToString() ?? "";
        if (fields.TryGetValue("basis", out var b)) r.Basis = b?.ToString() ?? "";
        if (fields.TryGetValue("impl_status", out var im)) r.ImplStatus = im?.ToString() ?? "";
        if (fields.TryGetValue("acceptance_raw", out var ar)) r.AcceptanceRaw = ar?.ToString() ?? "";
        if (fields.TryGetValue("related", out var rel)) r.Related = rel?.ToString() ?? "";
        if (fields.TryGetValue("section", out var sec)) r.Category = sec?.ToString() ?? "";
        if (fields.TryGetValue("category", out var cat)) r.Category = cat?.ToString() ?? "";
        if (fields.TryGetValue("kind", out var k) && k?.ToString() is string kk && kk != r.Kind && checkKind)
            return [new FieldError("kind", $"kind 创建后不可修改（当前为 {r.Kind}）；如需变更类型请新建对应 kind 条目")];
        r.UpdatedAt = JsonUtil.Now();
        RefreshRequirementLinks(entry, r);
        entry.Requirements.Update(r);
        WriteRequirementRowToMarkdown(entry, r);
        return new List<FieldError>();
    }

    public Result<Dictionary<string, object>> UpdateRequirement(string key, JsonElement body)
    {
        var errors = Validation.Validate("requirement", body, partial: true);
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var pid = JsonUtil.GetStr(body, "project_id");
        if (string.IsNullOrEmpty(pid)) return Result<Dictionary<string, object>>.Fail("project_id", "更新资料必须传 project_id");
        var (entry, err) = Locate<Dictionary<string, object>>("requirement", key, pid);
        if (err != null) return err;
        var fields = new Dictionary<string, object?>();
        foreach (var p in body.EnumerateObject()) fields[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText();
        var before = entry!.Requirements.FindById(key)!;
        var oldVals = new Dictionary<string, string> { ["title"] = before.Title, ["status"] = before.Status, ["basis"] = before.Basis, ["impl_status"] = before.ImplStatus, ["acceptance_raw"] = before.AcceptanceRaw, ["related"] = before.Related, ["section"] = before.Category, ["category"] = before.Category };
        var errs = UpdateRequirementInternal(key, entry!, fields);
        if (errs.Count > 0) return Result<Dictionary<string, object>>.Fail(errs);
        var after = entry!.Requirements.FindById(key)!;
        var diff = new List<Dictionary<string, object>>();
        var newVals = new Dictionary<string, string> { ["title"] = after.Title, ["status"] = after.Status, ["basis"] = after.Basis, ["impl_status"] = after.ImplStatus, ["acceptance_raw"] = after.AcceptanceRaw, ["related"] = after.Related, ["section"] = after.Category };
        foreach (var kv in newVals) if (oldVals.GetValueOrDefault(kv.Key, "") != kv.Value) diff.Add(new Dictionary<string, object> { ["field"] = kv.Key, ["old"] = oldVals.GetValueOrDefault(kv.Key, ""), ["new"] = kv.Value });
        RecordChangeLog(entry!, "requirement", key, after.Id, "update", diff);
        return Result<Dictionary<string, object>>.OkResult(NormalizeReq(entry.Requirements.FindById(key)!));
    }

    public object GetChangeLogs(string? projectId, string entity, string entityKey)
    {
        var rows = new List<Dictionary<string, object>>();
        foreach (var e in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(projectId) && e.Project.Id != projectId) continue;
            foreach (var c in e.ChangeLogs.Find(QAnd(Query.Eq(ChangeLogEntityFields.Entity, entity), Query.Eq(ChangeLogEntityFields.EntityKey, entityKey))).ToList())
                rows.Add(new Dictionary<string, object> { ["id"] = c.Id, ["entity"] = c.Entity, ["entity_key"] = c.EntityKey, ["entity_id"] = c.EntityId, ["action"] = c.Action, ["changes"] = JsonUtil.Parse(c.Changes), ["created_at"] = c.CreatedAt });
        }
        return new Dictionary<string, object> { ["success"] = true, ["data"] = rows.OrderByDescending(r => r["created_at"]).Take(100).ToArray() };
    }

    public Result<Dictionary<string, object>> SetRequirementArchived(string key, bool archived, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("requirement", key, projectId);
        if (err != null) return err;
        var r = entry!.Requirements.FindById(key)!;
        r.Archived = archived ? 1 : 0;
        entry.Requirements.Update(r);
        RecordChangeLog(entry, "requirement", key, r.Id, archived ? "archive" : "unarchive");
        return Result<Dictionary<string, object>>.OkResult(NormalizeReq(r));
    }

    public object BatchArchiveRequirements(JsonElement body)
    {
        var projectId = JsonUtil.GetStr(body, "project_id");
        var archived = !body.TryGetProperty("archived", out var a) || QueryHelper.Bool(body, "archived") == true;
        var updated = new List<string>();
        var failed = new List<Dictionary<string, object>>();
        foreach (var k in JsonUtil.GetStringList(body, "keys").Distinct())
        {
            var r = SetRequirementArchived(k, archived, projectId);
            if (r.Ok) updated.Add(k); else failed.Add(new Dictionary<string, object> { ["key"] = k, ["message"] = r.Errors.FirstOrDefault()?.Message ?? "操作失败" });
        }
        return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["archived"] = archived, ["updated"] = updated, ["failed"] = failed } };
    }

    public object CleanupStaleLinks(string? projectId)
    {
        if (string.IsNullOrEmpty(projectId)) return new Dictionary<string, object> { ["success"] = false };
        var entry = Ws.GetProjectDb(projectId);
        if (entry == null) return new Dictionary<string, object> { ["success"] = false };
        var planIds = entry.Plans.Find().ToList().Select(p => p.Id).ToHashSet();
        var bugIds = entry.Bugs.Find().ToList().Select(b => b.Id).ToHashSet();
        var cleaned = new List<Dictionary<string, object>>();
        foreach (var r in entry.Requirements.Find(Query.Eq(RequirementEntityFields.Kind, "requirement")).ToList())
        {
            var tokens = (r.Related ?? "").Split(new[] { ' ', ',', '，', '、', ';', '；', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var stale = tokens.Where(t => !t.Contains('/') && ((t.StartsWith("plan_", StringComparison.OrdinalIgnoreCase) && !planIds.Contains(t)) || (t.StartsWith("BUG-", StringComparison.OrdinalIgnoreCase) && !bugIds.Contains(t)))).ToList();
            // 同时清 plan_ids / bug_ids 里指向已删除记录的悬挂 id（删除计划后 plan_ids 不会自动缩）
            var stalePlanIds = JsonUtil.ParseStringList(r.PlanIds).Where(x => !planIds.Contains(x)).ToList();
            var staleBugIds = JsonUtil.ParseStringList(r.BugIds).Where(x => !bugIds.Contains(x)).ToList();
            if (stale.Count == 0 && stalePlanIds.Count == 0 && staleBugIds.Count == 0) continue;
            var rel = r.Related;
            foreach (var t in stale) rel = Closure.RemoveRelatedToken(rel, t);
            UpdateRequirementInternal(r.Key, entry, new Dictionary<string, object?> { ["related"] = rel }, false);
            if (stalePlanIds.Count > 0 || staleBugIds.Count > 0)
            {
                var row = entry.Requirements.FindById(r.Key)!;
                if (stalePlanIds.Count > 0) row.PlanIds = JsonUtil.Stringify(JsonUtil.ParseStringList(row.PlanIds).Where(x => planIds.Contains(x)).ToList());
                if (staleBugIds.Count > 0) row.BugIds = JsonUtil.Stringify(JsonUtil.ParseStringList(row.BugIds).Where(x => bugIds.Contains(x)).ToList());
                row.UpdatedAt = JsonUtil.Now();
                entry.Requirements.Update(row);
            }
            cleaned.Add(new Dictionary<string, object> { ["id"] = r.Id, ["removed"] = stale.Concat(stalePlanIds).Concat(staleBugIds).Distinct().ToList() });
        }
        return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["cleaned"] = cleaned, ["count"] = cleaned.Count } };
    }

    public Result<Dictionary<string, object>> VerifyRequirement(string key, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("requirement", key, projectId);
        if (err != null) return err;
        var r = entry!.Requirements.FindById(key)!;
        r.VerifiedAt = JsonUtil.Now(); entry.Requirements.Update(r);
        return Result<Dictionary<string, object>>.OkResult(NormalizeReq(r));
    }

    public Result<Dictionary<string, object>> SetRequirementAiOpinion(string key, string? opinion, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("requirement", key, projectId);
        if (err != null) return err;
        var r = entry!.Requirements.FindById(key)!;
        r.AiOpinion = opinion ?? ""; entry.Requirements.Update(r);
        return Result<Dictionary<string, object>>.OkResult(NormalizeReq(r));
    }

    public Result<Dictionary<string, object>> DeleteRequirement(string key, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("requirement", key, projectId);
        if (err != null) return err;
        var r = entry!.Requirements.FindById(key)!;
        var planIds = JsonUtil.ParseStringList(r.PlanIds);
        var bugIds = JsonUtil.ParseStringList(r.BugIds);
        if (planIds.Count > 0 || bugIds.Count > 0)
            return Result<Dictionary<string, object>>.Fail("requirement", "该需求已关联计划或 Bug，直接删除会断开关联；请改用「归档」保留闭环记录");
        entry.Requirements.Delete(key);
        return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["deleted"] = true });
    }

    public object SyncLibrary(string? projectId)
    {
        var results = new List<Dictionary<string, object>>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(projectId) && entry.Project.Id != projectId) continue;
            try
            {
                RebuildAcceptanceMarkdown(entry);
                foreach (var r in entry.Requirements.Find().ToList()) WriteRequirementRowToMarkdown(entry, r);
                // 从项目内 Markdown 源文件扫描收录文档并刷新 doc 派生表（保留库内已有行内容一致）
                var root = System.IO.Path.GetFullPath(entry.Project.Path);
                var docsDir = System.IO.Path.Combine(root, "docs");
                if (Directory.Exists(docsDir))
                {
                    foreach (var file in Directory.EnumerateFiles(docsDir, "*.md", SearchOption.AllDirectories))
                    {
                        var full = System.IO.Path.GetFullPath(file);
                        if (full.Contains($"{System.IO.Path.DirectorySeparatorChar}.dev-board{System.IO.Path.DirectorySeparatorChar}") || full.Contains(".git")) continue;
                        var rel = System.IO.Path.GetRelativePath(root, full).Replace(System.IO.Path.DirectorySeparatorChar, '/');
                        var text = File.ReadAllText(full);
                        var title = TitleOfContent(text, full, "");
                        var existing = entry.Docs.Find(Query.Eq(DocEntityFields.Path, rel)).FirstOrDefault();
                        if (existing != null)
                        {
                            existing.Content = text; existing.Title = title; existing.Size = text.Length; existing.Mtime = JsonUtil.Now();
                            entry.Docs.Update(existing);
                        }
                        else
                        {
                            var now = JsonUtil.Now();
                            entry.Docs.Insert(new DocEntity
                            {
                                Id = "doc_" + Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(rel))).ToLowerInvariant()[..12],
                                ProjectId = entry.Project.Id, Category = SpecificDocCategory(rel) is { Length: > 0 } sc ? sc : "需求规格",
                                Title = title, Path = rel, Content = text, Size = text.Length, Mtime = now, CreatedAt = now, UpdatedAt = now,
                            });
                        }
                    }
                }
                results.Add(new Dictionary<string, object>
                {
                    ["project_id"] = entry.Project.Id, ["success"] = true,
                    ["doc_count"] = (int)entry.Docs.Count(), ["acceptance_count"] = (int)entry.Acceptances.Count(), ["requirement_count"] = (int)entry.Requirements.Count(),
                });
            }
            catch (Exception ex)
            {
                results.Add(new Dictionary<string, object> { ["project_id"] = entry.Project.Id, ["success"] = false, ["message"] = ex.Message });
            }
        }
        return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["results"] = results } };
    }
}
