using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;
using DevBoard.Core;
using DevBoard.Core.Entities;
using PicoDB;
using NanoHttp;
using NanoHttp.Http;
using NanoHttp.Server;
using NanoHttp.Server.Http;

namespace DevBoard.Server;

public static class ApiRoutes
{
    private static readonly HashSet<string> AllowedExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".txt", ".md", ".log", ".json", ".csv",
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".zip", ".7z", ".rar", ".tar", ".gz",
    };
    private static readonly HashSet<string> InlineImageExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    public static void Map(NanoWebServer server, Manager m, Workspace ws, AppConfig cfg, ILogger logger)
    {
        // 把查询参数合并进请求体（GET 列表接口统一用 JSON 查询）
        JsonElement Body(NanoRequest req)
        {
            var text = req.ReadBodyAsStringAsync().GetAwaiter().GetResult();
            JsonElement el;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { el = JsonDocument.Parse(text).RootElement.Clone(); }
                catch { throw new ApiException(400, "请求体不是合法 JSON，请检查 payload（键与字符串需用双引号）"); }
            }
            else el = JsonDocument.Parse("{}").RootElement.Clone();
            var q = new Dictionary<string, object?>();
            foreach (var p in req.Query) q[p.Key] = p.Value;
            if (el.ValueKind == JsonValueKind.Object && q.Count > 0)
            {
                var merged = new Dictionary<string, object?>();
                foreach (var p in el.EnumerateObject()) merged[p.Name] = p.Value.Clone();
                foreach (var kv in q) if (!merged.ContainsKey(kv.Key)) merged[kv.Key] = kv.Value;
                return JsonUtil.ToElement(JsonUtil.Stringify(merged));
            }
            return el;
        }


        Task Send(NanoResponse res, object value, int status = 200)
        {
            if (status == 200 && value is Dictionary<string, object> d && d.TryGetValue("success", out var ok) && ok is false && d.ContainsKey("errors"))
                status = 400;
            return res.WriteJsonAsync(JsonUtil.Stringify(value), status);
        }


        // 统一兜底：ApiException（如请求体不是合法 JSON）→ 对应状态码的 JSON 错误，而不是 500
        Task RunGuarded(NanoResponse res, Func<object> work)
        {
            try { return Send(res, work()); }
            catch (ApiException ex)
            {
                return res.WriteJsonAsync(JsonUtil.Stringify(new Dictionary<string, object>
                {
                    ["success"] = false,
                    ["errors"] = new[] { new Dictionary<string, object> { ["field"] = "body", ["message"] = ex.Message } },
                }), ex.Status);
            }
        }
        void Get(string path, Func<NanoRequest, object> handler) =>
            server.MapGet(path, (req, res) => RunGuarded(res, () => handler(req)));
        void GetQ(string path, Func<JsonElement, object> handler) =>
            server.MapGet(path, (req, res) => RunGuarded(res, () => handler(Body(req))));
        void Post(string path, Func<JsonElement, object> handler) =>
            server.MapPost(path, (req, res) => RunGuarded(res, () => handler(Body(req))));
        void Post2(string path, Func<string, JsonElement, object> handler) =>
            server.MapPost(path, (req, res) => RunGuarded(res, () => handler(PathArg(req, path), Body(req))));
        void GetQ2(string path, Func<string, JsonElement, object> handler) =>
            server.MapGet(path, (req, res) => RunGuarded(res, () => handler(PathArg(req, path), Body(req))));
        void Put(string path, Func<string, JsonElement, object> handler) =>
            server.MapPut(path, (req, res) => RunGuarded(res, () => handler(PathArg(req, path), Body(req))));
        void Del(string path, Func<string, JsonElement, object> handler) =>
            server.MapDelete(path, (req, res) => RunGuarded(res, () => handler(PathArg(req, path), Body(req))));

        server.MapGet("/api/health", (_, res) =>
        {
            var (running, queued, retrying) = Manager.GetRunStats(m);
            return Send(res, new Dictionary<string, object>
            {
                ["success"] = true,
                ["data"] = new Dictionary<string, object> { ["status"] = "ok", ["running"] = running, ["queued"] = queued, ["retrying"] = retrying, ["notify_failures"] = Manager.NotifyFailureCount },
            });
        });

        // ─── templates ───
        Get("/api/templates/*", req => Schemas.GetTemplate(PathArg(req, "/api/templates/*")) is { } tpl
            ? new Dictionary<string, object> { ["success"] = true, ["data"] = tpl }
            : new Dictionary<string, object> { ["success"] = false, ["errors"] = new[] { new Dictionary<string, object> { ["field"] = "entity", ["message"] = "未知实体" } } });

        // ─── projects ───
        GetQ("/api/projects", q => m.ListProjects(q));
        Get("/api/projects/*", req => m.GetProject(PathArg(req, "/api/projects/*")).ToResponse());
        Post("/api/projects", body => m.CreateProject(body).ToResponse());
        Put("/api/projects/*", (id, body) => m.UpdateProject(id, body).ToResponse());
        Del("/api/projects/*", (id, _) => m.DeleteProject(id).ToResponse());
        Post2("/api/projects/*/init-constraints", (id, _) =>
        {
            var p = m.GetProject(id);
            if (!p.Ok) return p.ToResponse();
            return new Dictionary<string, object> { ["success"] = true, ["data"] = Constraints.InitProjectConstraints(p.Data!.GetValueOrDefault("path")?.ToString() ?? "") };
        });
        Post("/api/projects/sync-constraints", body =>
        {
            var ids = body.TryGetProperty("project_ids", out var arr) && arr.ValueKind == JsonValueKind.Array
                ? arr.EnumerateArray().Select(x => x.ToString()).ToList() : null;
            return new Dictionary<string, object> { ["success"] = true, ["data"] = Constraints.SyncConstraintsToRegisteredProjects(ws, ids, QueryHelper.Bool(body, "dry_run") == true) };
        });

        // ─── plans ───
        GetQ("/api/plans", q => m.ListPlans(q));
        Get("/api/plans/categories", req => m.GetPlanCategories(req.GetQuery("project_id")));
        GetQ("/api/plans/status-counts", q => m.GetPlanStatusCounts(q));
        Get("/api/plans/*", req => m.GetPlan(PathArg(req, "/api/plans/*"), req.GetQuery("project_id")).ToResponse());
        Post("/api/plans", body => { var r = m.CreatePlan(body); return r.Ok ? new Dictionary<string, object> { ["success"] = true, ["data"] = m.GetPlan(r.Data!["id"]?.ToString() ?? "", JsonUtil.GetStr(body, "project_id")).Data } : r.ToResponse(); });
        Put("/api/plans/*", (id, body) => m.UpdatePlan(id, body).ToResponse());
        Put("/api/plans/*/requirements", (id, body) =>
        {
            var pid = JsonUtil.GetStr(body, "project_id");
            var p = m.GetPlan(id, pid);
            if (!p.Ok) return p.ToResponse();
            var reqIds = JsonUtil.GetStringList(body, "requirement_ids");
            var err = m.LinkPlanRequirements(id, reqIds, p.Data!["project_id"]?.ToString() ?? "");
            if (err != null) return Result<object>.Fail(err).ToResponse();
            return new Dictionary<string, object> { ["success"] = true, ["data"] = m.GetPlan(id, pid).Data };
        });
        Post2("/api/plans/*/verify", (id, body) => m.CreatePlanVerification(JsonUtil.Merge(body, ("plan_id", id))).ToResponse());
        Del("/api/plans/*", (id, body) => m.DeletePlan(id, JsonUtil.GetStr(body, "project_id")).ToResponse());

        // ─── bugs ───
        GetQ("/api/bugs", q => m.ListBugs(q));
        Get("/api/bugs/categories", req => m.GetBugCategories(req.GetQuery("project_id")));
        GetQ("/api/bugs/status-counts", q => m.GetBugStatusCounts(q));
        Get("/api/bugs/*", req => m.GetBug(PathArg(req, "/api/bugs/*"), req.GetQuery("project_id")).ToResponse());
        Post("/api/bugs", body => m.CreateBug(body).ToResponse());
        Put("/api/bugs/*", (id, body) => m.UpdateBug(id, body).ToResponse());
        Del("/api/bugs/*", (id, body) => m.DeleteBug(id, JsonUtil.GetStr(body, "project_id")).ToResponse());
        Post2("/api/bugs/*/verify", (id, body) =>
        {
            return m.CreateManualVerification(JsonUtil.Merge(body, ("bug_id", id))).ToResponse();
        });
        Post2("/api/bugs/*/archive", (id, body) => m.SetBugArchived(id, !body.TryGetProperty("archived", out _) || QueryHelper.Bool(body, "archived") != false, QueryHelper.Str(body, "project_id")).ToResponse());
        Post2("/api/bugs/*/check", (id, body) => m.VerifyBug(id, QueryHelper.Str(body, "project_id")).ToResponse());
        Post2("/api/bugs/*/ai-opinion", (id, body) => m.SetBugAiOpinion(id, JsonUtil.GetStr(body, "opinion"), QueryHelper.Str(body, "project_id")).ToResponse());

        // ─── scripts ───
        GetQ("/api/scripts", q => m.ListScripts(q));
        Get("/api/scripts/*", req => m.GetScript(PathArg(req, "/api/scripts/*"), req.GetQuery("project_id")).ToResponse());
        Post("/api/scripts", body => m.CreateScript(body).ToResponse());
        Put("/api/scripts/*", (id, body) => m.UpdateScript(id, body).ToResponse());
        Del("/api/scripts/*", (id, body) => m.DeleteScript(id, JsonUtil.GetStr(body, "project_id")).ToResponse());

        // ─── links ───
        GetQ("/api/links", q => m.ListLinks(q));
        Post("/api/links", body => m.CreateLink(body).ToResponse());
        Del("/api/links/*", (id, body) => m.DeleteLink(id, JsonUtil.GetStr(body, "project_id")).ToResponse());

        // ─── test-runs ───
        GetQ("/api/test-runs", q => m.ListTestRuns(q));
        Post("/api/test-runs/manual", body => m.CreateManualVerification(body).ToResponse());
        Get("/api/test-runs/*", req => m.GetTestRun(PathArg(req, "/api/test-runs/*"), req.GetQuery("project_id")).ToResponse());
        Post2("/api/test-runs/run/*", (scriptId, body) =>
        {
            var clean = new Dictionary<string, object?>();
            foreach (var p in body.EnumerateObject())
                if (p.Name is not ("trigger_source" or "trigger_actor")) clean[p.Name] = p.Value.Clone();
            return m.RunScript(scriptId, JsonUtil.ToElement(JsonUtil.Stringify(clean))).ToResponse();
        });
        GetQ2("/api/test-runs/*/log", (id, q) => m.GetExecutionLogs(id, q, QueryHelper.Str(q, "project_id")));
        GetQ2("/api/test-runs/*/compare", (id, q) => m.CompareRuns(id, q, QueryHelper.Str(q, "project_id")));
        Post2("/api/test-runs/*/replay", (id, body) => ReplayRun(m, id, body));
        server.MapPost("/api/test-runs/trigger-tokens", (req, res) =>
        {
            var body = BodyOr400(req, res, out var bodyOk);
            if (!bodyOk) return Task.CompletedTask;
            return Send(res, m.RegisterTriggerToken(JsonUtil.GetStr(body, "project_id"), body.TryGetProperty("ttl_days", out var td) && td.TryGetInt32(out var tdv) ? tdv : null));
        });
        server.MapPost("/api/test-runs/trigger-tokens/revoke", (req, res) =>
        {
            var body = BodyOr400(req, res, out var bodyOk);
            if (!bodyOk) return Task.CompletedTask;
            return Send(res, m.RevokeTriggerToken(JsonUtil.GetStr(body, "token"), JsonUtil.GetStr(body, "project_id")));
        });
        server.MapPost("/api/test-runs/trigger/*", (req, res) =>
        {
            var body = BodyOr400(req, res, out var bodyOk);
            if (!bodyOk) return Task.CompletedTask;
            var r = m.TriggerRun(PathArg(req, "/api/test-runs/trigger/*"), JsonUtil.GetStr(body, "token"), JsonUtil.GetStr(body, "idempotency_key"));
            var field = r is Dictionary<string, object> d && d.TryGetValue("errors", out var errs) && errs is IEnumerable<object> list
                ? (list.FirstOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("field")?.ToString() : null;
            var status = field == "token" ? 401 : field == "rate_limit" ? 429 : field == "gate" ? 403 : 200;
            return Send(res, r, status);
        });
        server.MapGet("/api/test-runs/*/stream", (req, res) => StreamRun(req, res, m));

        // ─── attachments ───
        GetQ("/api/attachments", q => m.ListAttachments(q));
        Del("/api/attachments/*", (id, body) => m.DeleteAttachment(id, JsonUtil.GetStr(body, "project_id")).ToResponse());
        server.MapPost("/api/attachments", (req, res) => UploadAttachment(req, res, m, cfg));
        server.MapGet("/api/attachments/*/file", (req, res) => ServeAttachment(req, res, m, download: false));
        server.MapGet("/api/attachments/*/download", (req, res) => ServeAttachment(req, res, m, download: true));

        // ─── files /raw ───
        server.MapGet("/api/files/raw", (req, res) =>
        {
            var pid = req.GetQuery("project_id") ?? "";
            var rel = req.GetQuery("path") ?? "";
            if (string.IsNullOrEmpty(pid) || string.IsNullOrEmpty(rel)) return res.WriteErrorAsync(400, "project_id 与 path 必填");
            var entry = ws.GetProjectDb(pid);
            if (entry == null) return res.WriteErrorAsync(400, "项目不存在");
            var root = Path.GetFullPath(entry.Project.Path);
            var abs = Path.GetFullPath(Path.Combine(root, rel));
            if (!abs.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !ImageFileRe.IsMatch(abs))
                return res.WriteErrorAsync(403, "路径越界或非图片");
            if (!File.Exists(abs)) return res.WriteErrorAsync(404, "文件不存在");
            res.SetHeader("X-Content-Type-Options", "nosniff");
            res.SetHeader("Content-Security-Policy", "default-src 'none'; sandbox");
            return res.SendFileAsync(abs, false, req);
        });

        // ─── library ───
        GetQ("/api/docs", q => m.ListDocs(q));
        Get("/api/docs/categories", req => m.GetDocCategories(req.GetQuery("project_id")));
        Get("/api/docs/*", req => m.GetDoc(PathArg(req, "/api/docs/*"), req.GetQuery("project_id")).ToResponse());
        Post("/api/docs", body => m.CreateDoc(body).ToResponse());
        Put("/api/docs/*", (id, body) => m.UpdateDoc(id, body).ToResponse());

        GetQ("/api/acceptance", q => m.ListAcceptance(q));
        Get("/api/acceptance/series", req => m.GetAcceptanceSeries(req.GetQuery("project_id")));
        Get("/api/acceptance/gaps", req => m.GetAcceptanceGaps(req.GetQuery("project_id")));
        Get("/api/acceptance/*", req => m.GetAcceptance(PathArg(req, "/api/acceptance/*"), req.GetQuery("project_id")).ToResponse());
        Get("/api/acceptance/*/changes", req => m.GetChangeLogs(req.GetQuery("project_id"), "acceptance", PathArg(req, "/api/acceptance/*/changes")));
        Post("/api/acceptance", body => m.CreateAcceptance(body).ToResponse());
        Put("/api/acceptance/*", (key, body) => m.UpdateAcceptance(key, body).ToResponse());

        GetQ("/api/requirements", q => m.ListRequirements(q));
        Get("/api/requirements/summary", req => m.GetRequirementSummary(req.GetQuery("project_id")));
        Post("/api/requirements/batch-archive", body => m.BatchArchiveRequirements(body));
        Post("/api/requirements/cleanup-links", body => m.CleanupStaleLinks(JsonUtil.GetStr(body, "project_id")));
        Get("/api/requirements/*", req => m.GetRequirement(PathArg(req, "/api/requirements/*"), req.GetQuery("project_id")).ToResponse());
        Get("/api/requirements/*/changes", req => m.GetChangeLogs(req.GetQuery("project_id"), "requirement", PathArg(req, "/api/requirements/*/changes")));
        Post("/api/requirements", body => m.CreateRequirement(body).ToResponse());
        Put("/api/requirements/*", (key, body) => m.UpdateRequirement(key, body).ToResponse());
        Post2("/api/requirements/*/archive", (key, body) => m.SetRequirementArchived(key, !body.TryGetProperty("archived", out _) || QueryHelper.Bool(body, "archived") != false, QueryHelper.Str(body, "project_id")).ToResponse());
        Post2("/api/requirements/*/check", (key, body) => m.VerifyRequirement(key, QueryHelper.Str(body, "project_id")).ToResponse());
        Post2("/api/requirements/*/ai-opinion", (key, body) => m.SetRequirementAiOpinion(key, JsonUtil.GetStr(body, "opinion"), QueryHelper.Str(body, "project_id")).ToResponse());
        Del("/api/requirements/*", (key, body) => m.DeleteRequirement(key, JsonUtil.GetStr(body, "project_id")).ToResponse());
        Post("/api/library/sync", body => m.SyncLibrary(JsonUtil.GetStr(body, "project_id")));

        // ─── approvals ───
        GetQ("/api/approvals", q => m.ListApprovals(QueryHelper.Str(q, "project_id"), q));
        Post("/api/approvals", body => m.CreateApproval(JsonUtil.GetStr(body, "project_id") ?? "", JsonUtil.GetStr(body, "entity") ?? "", JsonUtil.GetStr(body, "action") ?? "", JsonUtil.GetStr(body, "target_id") ?? "", body.TryGetProperty("payload", out var pl) ? pl : JsonDocument.Parse("{}").RootElement.Clone(), JsonUtil.GetStr(body, "reason") ?? "").ToResponse());
        Post2("/api/approvals/*/decide", (id, body) => m.DecideApproval(id, QueryHelper.Bool(body, "approved") == true, JsonUtil.GetStr(body, "project_id")).ToResponse());

        // ─── AI ───
        MapAi(server, m, Send, cfg, logger);

        // /api 未匹配统一 JSON 404
        server.Map("/api/*", (_, res) => Send(res, Error("接口不存在"), 404));
    }

    private static readonly System.Text.RegularExpressions.Regex ImageFileRe = new(@"\.(png|jpe?g|gif|webp|bmp)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static object Error(string message, string field = "path") =>
        new Dictionary<string, object> { ["success"] = false, ["errors"] = new[] { new Dictionary<string, object> { ["field"] = field, ["message"] = message } } };

    /// <summary>从 NanoHttp 路由路径模板中提取路径参数（精确段匹配 + * 通配）。</summary>
    public static string PathArg(NanoRequest req, string template)
    {
        var idx = template.IndexOf('*', StringComparison.Ordinal);
        if (idx < 0) return "";
        var prefix = template[..idx].TrimEnd('/');
        var rest = req.Path.Length > prefix.Length ? req.Path[(prefix.Length + 1)..] : "";
        var slash = rest.IndexOf('/');
        return Uri.UnescapeDataString(slash < 0 ? rest : rest[..slash]);
    }


    /// <summary>SSE 实时日志：GET /api/test-runs/:id/stream（meta → log/status → end）。</summary>

    /// <summary>内联 handler 用：畸形 JSON 直接写回 400 JSON，不让 JsonException 变成 500。</summary>
    private static JsonElement BodyOr400(NanoRequest req, NanoResponse res, out bool ok)
    {
        ok = false;
        var text = req.ReadBodyAsStringAsync().GetAwaiter().GetResult();
        try
        {
            var el = string.IsNullOrWhiteSpace(text) ? JsonDocument.Parse("{}").RootElement.Clone() : JsonDocument.Parse(text).RootElement.Clone();
            ok = true;
            return el;
        }
        catch (JsonException)
        {
            res.WriteJsonAsync(JsonUtil.Stringify(new Dictionary<string, object>
            {
                ["success"] = false,
                ["errors"] = new[] { new Dictionary<string, object> { ["field"] = "body", ["message"] = "请求体不是合法 JSON，请检查 payload（键与字符串需用双引号）" } },
            }), 400).GetAwaiter().GetResult();
            return default;
        }
    }

    private static async Task StreamRun(NanoRequest req, NanoResponse res, Manager m)
    {
        var id = PathArg(req, "/api/test-runs/*/stream");
        var pid = req.GetQuery("project_id");
        var run = m.GetTestRun(id, pid);
        if (!run.Ok) { await res.WriteJsonAsync(JsonUtil.Stringify(run.ToResponse()), 404); return; }
        res.StatusCode = 200;
        res.ContentType = "text/event-stream; charset=utf-8";
        res.SetHeader("Cache-Control", "no-cache");
        res.SetHeader("Connection", "keep-alive");
        res.SetHeader("X-Accel-Buffering", "no");
        async Task Send(string evt, object data)
        {
            var frame = "event: " + evt + "\ndata: " + JsonUtil.Stringify(data) + "\n\n";
            await res.Body.WriteAsync(Encoding.UTF8.GetBytes(frame), req.RequestAborted);
            await res.Body.FlushAsync(req.RequestAborted);
        }
        var cur = run.Data!;
        await Send("meta", new Dictionary<string, object>
        {
            ["run"] = new Dictionary<string, object> { ["id"] = cur.GetValueOrDefault("id") ?? "", ["status"] = cur.GetValueOrDefault("status") ?? "", ["attempt"] = cur.GetValueOrDefault("attempt") ?? 1, ["exit_code"] = cur.GetValueOrDefault("exit_code") },
            ["cursor"] = 0,
        });
        if (cur.GetValueOrDefault("status")?.ToString() is not ("running" or "queued" or "retrying"))
        {
            await Send("end", new Dictionary<string, object>
            {
                ["summary"] = cur.GetValueOrDefault("summary") ?? new Dictionary<string, object>(),
                ["output_tail"] = (cur.GetValueOrDefault("output")?.ToString() ?? "") is { Length: > 0 } o ? o[Math.Max(0, o.Length - 4096)..] : "",
                ["log_url"] = "/api/test-runs/" + id + "/log",
            });
            await res.CompleteAsync();
            return;
        }
        int cursor = 0;
        var deadline = DateTime.UtcNow.AddMinutes(30);
        while (DateTime.UtcNow < deadline && !req.RequestAborted.IsCancellationRequested)
        {
            await Task.Delay(800, req.RequestAborted);
            var chunk = m.GetExecutionLogChunk(id, cursor, pid) as Dictionary<string, object>;
            if (chunk != null && chunk.GetValueOrDefault("success") is true && chunk.GetValueOrDefault("data") is Dictionary<string, object> cd)
            {
                var txt = cd.GetValueOrDefault("text")?.ToString() ?? "";
                if (txt.Length > 0) await Send("log", new Dictionary<string, object> { ["stream"] = "stdout", ["text"] = txt, ["seq"] = cursor });
                if (cd.GetValueOrDefault("nextByte") is int nb) cursor = nb;
            }
            var rr = m.GetTestRun(id, pid);
            if (!rr.Ok) { await Send("end", new Dictionary<string, object> { ["summary"] = new Dictionary<string, object>(), ["output_tail"] = "", ["log_url"] = "" }); break; }
            var c = rr.Data!;
            if (c.GetValueOrDefault("status")?.ToString() is not ("running" or "queued" or "retrying"))
            {
                var o = c.GetValueOrDefault("output")?.ToString() ?? "";
                await Send("end", new Dictionary<string, object>
                {
                    ["summary"] = c.GetValueOrDefault("summary") ?? new Dictionary<string, object>(),
                    ["output_tail"] = o.Length > 4096 ? o[^4096..] : o,
                    ["log_url"] = "/api/test-runs/" + id + "/log",
                });
                break;
            }
            await Send("status", new Dictionary<string, object> { ["status"] = c.GetValueOrDefault("status") ?? "", ["attempt"] = c.GetValueOrDefault("attempt") ?? 1, ["exit_code"] = c.GetValueOrDefault("exit_code") });
        }
        await res.CompleteAsync();
    }


    /// <summary>
    /// 从 AI 回复里稳健地抠出第一个合法 JSON 对象（容忍 ```json 代码块、前后闲聊、花括号内含字符串/转义）。
    /// 上游用贪婪正则 @"\{[\s\S]*\}" 会从首个 { 一直到最后一个 }，模型多说一句话就整段非法 → JsonDocument.Parse 抛异常。
    /// </summary>
    internal static bool TryExtractJson(string? content, out JsonElement element)
    {
        element = default;
        if (string.IsNullOrWhiteSpace(content)) return false;
        var text = content.Trim();
        // 去掉 Markdown 代码围栏
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNl = text.IndexOf('\n');
            if (firstNl >= 0) text = text[(firstNl + 1)..];
            var fence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (fence >= 0) text = text[..fence];
            text = text.Trim();
        }
        // 1) 整个文本就是 JSON
        if (TryParseJson(text, out element)) return true;
        // 2) 从每个 '{' 起按括号配平（跳过字符串内的括号与转义）尝试解析；优先取带 intent 字段的对象（
        //    模型常先给示例 {"a":1} 再给正式结果），否则退回第一个能解析的对象。
        JsonElement? first = null;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '{' && text[i] != '[') continue;
            var end = FindBalancedEnd(text, i);
            if (end < 0) continue;
            if (!TryParseJson(text.Substring(i, end - i + 1), out var cand)) continue;
            if (cand.ValueKind == JsonValueKind.Object && cand.TryGetProperty("intent", out _)) { element = cand; return true; }
            first ??= cand;
        }
        if (first is { } f) { element = f; return true; }
        return false;
    }


    /// <summary>
    /// 解析 AI extract 的回复：必须是含 intent 的 JSON 对象；若模型只给了草稿字段（title/id）而漏 intent，补 intent=intake。
    /// </summary>

    /// <summary>
    /// 模型没按约定 schema 输出时，把它的回答“收编”成一份可创建的草稿（最保守的做法：title/summary/acceptance 尽量填上，
    /// 其余留空让用户改）。永不抛异常、永不 500。返回 intent=intake 的草稿（ready=true）。
    /// </summary>
    private static JsonElement CoerceExtractDraft(string entity, string content, string userText)
    {
        var draft = new Dictionary<string, object> { ["intent"] = "intake", ["ready"] = true };
        var flat = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (TryExtractJson(content, out var el) && el.ValueKind == JsonValueKind.Object)
            foreach (var p in el.EnumerateObject())
            {
                var v = p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString() ?? "",
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => p.Value.ToString(),
                    JsonValueKind.Array => string.Join("\n", p.Value.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString())),
                    _ => "",
                };
                if (!string.IsNullOrWhiteSpace(v)) flat[p.Name] = v;
            }
        string Pick(params string[] keys) { foreach (var k in keys) if (flat.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v)) return v; return ""; }

        // 常见别名：模型爱用 name / 标题 / goal / desc / 需求描述 / detail 等
        var title = Pick("title", "name", "标题", "summary_title", "goal", "计划名称", "需求名称");
        var plain = content.Trim();
        // 去 Markdown 修饰后取第一行做标题兜底
        string FirstLine(string t)
        {
            var line = t.Replace("\r", "").Split('\n').Select(l => l.Trim().TrimStart('#', '-', '*', ' ', '>')).FirstOrDefault(l => l.Length > 0) ?? "";
            return line.Length > 120 ? line[..120] : line;
        }
        if (string.IsNullOrWhiteSpace(title)) title = FirstLine(userText);
        if (string.IsNullOrWhiteSpace(title)) title = FirstLine(plain);
        var summary = Pick("summary", "概述", "description", "desc", "背景", "reason", "response", "message", "reply", "回复", "answer", "text");
        var acceptance = Pick("acceptance", "acceptance_criteria", "acceptanceCriteria", "验收标准", "验收", "done", "completion_criteria", "definition_of_done");
        // 正文过长时截断（这些字段在 DB 里都有长度上限）
        string Cut(string t, int n) => t.Length > n ? t[..n] : t;
        draft["title"] = Cut(title, 200);
        draft["response"] = "AI 没有按约定格式返回，已把它给出的内容整理成草稿（可直接修改后创建）。";
        var rest = plain;
        if (!string.IsNullOrEmpty(summary) && rest.Contains(summary)) rest = rest.Replace(summary, "");
        if (string.IsNullOrWhiteSpace(summary)) summary = rest;
        switch (entity)
        {
            case "plan":
                draft["summary"] = Cut(summary, 2000);
                if (!string.IsNullOrWhiteSpace(acceptance)) draft["acceptance"] = Cut(acceptance, 4000);
                draft["status"] = "planning";
                var prioRaw = Pick("priority", "优先级");
                var pm = System.Text.RegularExpressions.Regex.Match(prioRaw, "P[0-3]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (pm.Success) draft["priority"] = pm.Value.ToUpperInvariant();
                draft["requirement_ids"] = new List<string>();
                break;
            case "bug":
                draft["description"] = Cut(summary, 10000);
                if (!string.IsNullOrWhiteSpace(acceptance)) draft["expected"] = Cut(acceptance, 4000);
                var sevRaw = Pick("severity", "严重度");
                var sm = System.Text.RegularExpressions.Regex.Match(sevRaw, "critical|high|normal|low", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                draft["severity"] = sm.Success ? sm.Value.ToLowerInvariant() : "normal";
                break;
            default:
                draft["basis"] = Cut(summary, 4000);
                draft["status"] = Pick("status", "状态") is { Length: > 0 } stt && stt.Length <= 200 ? stt : "有效";
                draft["kind"] = "requirement";
                draft["id"] = Pick("id", "编号");
                break;
        }
        return JsonUtil.ToElement(JsonUtil.Stringify(draft));
    }

    private static bool TryParseExtract(string? content, out JsonElement parsed)
    {
        parsed = default;
        if (!TryExtractJson(content, out var el) || el.ValueKind != JsonValueKind.Object) return false;
        if (el.TryGetProperty("intent", out _)) { parsed = el; return true; }
        if (!el.TryGetProperty("title", out _) && !el.TryGetProperty("id", out _)) return false;
        var map = new Dictionary<string, object> { ["intent"] = "intake", ["ready"] = true, ["response"] = "已收集足够信息，草稿见下方。" };
        foreach (var prop in el.EnumerateObject()) map[prop.Name] = prop.Value.Clone();
        parsed = JsonUtil.ToElement(JsonUtil.Stringify(map));
        return true;
    }

    private static bool TryParseJson(string candidate, out JsonElement element, bool allowRepair = true)
    {
        element = default;
        try
        {
            using var doc = JsonDocument.Parse(candidate);
            if (doc.RootElement.ValueKind != JsonValueKind.Object && doc.RootElement.ValueKind != JsonValueKind.Array) return false;
            element = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            // 模型常给出「伪 JSON」：键不加引号、用单引号、尾逗号（如 {\n  v: 1\n}）。轻量修复后再试一次，仍失败才放弃。
            if (!allowRepair) return false;
            var repaired = RepairPseudoJson(candidate);
            if (repaired == candidate) return false;
            return TryParseJson(repaired, out element, allowRepair: false);
        }
    }

    /// <summary>把近似 JSON 修成合法 JSON：单引号→双引号、无引号键补引号、去尾逗号。只做这几种最常见畸形。</summary>
    private static string RepairPseudoJson(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 16);
        int i = 0;
        bool inStr = false; char quote = '"';
        while (i < s.Length)
        {
            char c = s[i];
            if (inStr)
            {
                if (c == '\\' && i + 1 < s.Length) { sb.Append(c).Append(s[i + 1]); i += 2; continue; }
                if (c == quote) { inStr = false; sb.Append('"'); i++; continue; }
                if (c == '"' && quote == '\'') sb.Append("\\\"");
                else sb.Append(c);
                i++; continue;
            }
            if (c == '"' || c == '\'') { inStr = true; quote = c; sb.Append('"'); i++; continue; }
            if (c == '{' || c == ',' || c == '\n' || c == '\r')
            {
                sb.Append(c); i++;
                // 跳过空白后若紧跟裸标识符且下一位是 ':' → 这是键，需要补引号
                int j = i;
                while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
                if (j < s.Length && (char.IsLetter(s[j]) || s[j] == '_' || s[j] == '$'))
                {
                    int k = j;
                    while (k < s.Length && (char.IsLetterOrDigit(s[k]) || s[k] == '_' || s[k] == '-' || s[k] == '$')) k++;
                    int m = k;
                    while (m < s.Length && char.IsWhiteSpace(s[m])) m++;
                    if (m < s.Length && s[m] == ':')
                    {
                        sb.Append(s, i, j - i);
                        sb.Append('"').Append(s, j, k - j).Append('"');
                        i = k;
                    }
                }
                continue;
            }
            sb.Append(c); i++;
        }
        // 去尾逗号：} 或 ] 前的 ,
        var text = sb.ToString();
        return System.Text.RegularExpressions.Regex.Replace(text, @",\s*([}\]])", "$1");
    }

    /// <summary>返回从 start 起配平的闭合括号下标；不配平返回 -1。</summary>
    private static int FindBalancedEnd(string s, int start)
    {
        char open = s[start], close = open == '{' ? '}' : ']';
        int depth = 0; bool inStr = false, esc = false;
        for (int i = start; i < s.Length; i++)
        {
            char c = s[i];
            if (inStr)
            {
                if (esc) esc = false;
                else if (c == '\\') esc = true;
                else if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') inStr = true;
            else if (c == open) depth++;
            else if (c == close) { depth--; if (depth == 0) return i; }
        }
        return -1;
    }

    private static object ReplayRun(Manager m, string id, JsonElement body)
    {
        var run = m.GetTestRun(id, JsonUtil.GetStr(body, "project_id"));
        if (!run.Ok) return run.ToResponse();
        var data = run.Data!;
        var scriptId = data.GetValueOrDefault("script_id")?.ToString();
        if (string.IsNullOrEmpty(scriptId)) return Result<object>.Fail("script_id", "人工验证记录无法重放").ToResponse();
        var opts = new Dictionary<string, object?> { ["params"] = data.GetValueOrDefault("params_json") ?? new Dictionary<string, object>() };
        return m.RunScript(scriptId, JsonUtil.ToElement(JsonUtil.Stringify(opts))).ToResponse();
    }

    private static async Task UploadAttachment(NanoRequest req, NanoResponse res, Manager m, AppConfig cfg)
    {
        try
        {
            var raw = await req.ReadBodyAsStringAsync();
            var boundary = (req.ContentType ?? "").Split(';').Select(s => s.Trim()).FirstOrDefault(s => s.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase))?[9..].Trim('"');
            if (string.IsNullOrEmpty(boundary) || string.IsNullOrEmpty(raw))
            {
                await res.WriteJsonAsync(JsonUtil.Stringify(Error("缺少 multipart/form-data 文件", "file")), 400);
                return;
            }
            var parts = SplitMultipart(raw, boundary);
            string? ownerType = null, ownerId = null, projectId = null, filename = null;
            byte[]? fileBytes = null;
            foreach (var part in parts)
            {
                var sep = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (sep < 0) continue;
                var head = part[..sep];
                var content = part[(sep + 4)..];
                if (content.EndsWith("\r\n", StringComparison.Ordinal)) content = content[..^2];
                var nameMatch = System.Text.RegularExpressions.Regex.Match(head, @"name=""([^""]+)""");
                if (!nameMatch.Success) continue;
                var name = nameMatch.Groups[1].Value;
                var fileMatch = System.Text.RegularExpressions.Regex.Match(head, @"filename=""([^""]*)""");
                if (fileMatch.Success)
                {
                    filename = fileMatch.Groups[1].Value;
                    if (filename.Length > 0)
                        fileBytes = Encoding.GetEncoding(28591).GetBytes(content);
                }
                else
                {
                    var v = content.Trim();
                    if (name == "owner_type") ownerType = v;
                    else if (name == "owner_id") ownerId = v;
                    else if (name == "project_id") projectId = v;
                }
            }
            if (fileBytes == null || string.IsNullOrEmpty(filename))
            {
                await res.WriteJsonAsync(JsonUtil.Stringify(Error("缺少文件", "file")), 400);
                return;
            }
            var ext = Path.GetExtension(filename);
            if (!AllowedExt.Contains(ext))
            {
                await res.WriteJsonAsync(JsonUtil.Stringify(Error($"不允许上传该类型文件（{ext}），仅支持图片/文档/压缩包", "file")), 400);
                return;
            }
            if (fileBytes.Length > cfg.AttachmentMaxMb * 1024 * 1024)
            {
                await res.WriteJsonAsync(JsonUtil.Stringify(Error($"文件超过 {cfg.AttachmentMaxMb}MB 上限", "file")), 400);
                return;
            }
            if (string.IsNullOrEmpty(ownerType) || string.IsNullOrEmpty(ownerId))
            {
                await res.WriteJsonAsync(JsonUtil.Stringify(Error("owner_type 与 owner_id 必填", "owner_type/owner_id")), 400);
                return;
            }
            projectId ??= m.ResolveProjectIdForOwner(ownerType, ownerId);
            var entry = ws_get(m, projectId);
            if (entry == null)
            {
                await res.WriteJsonAsync(JsonUtil.Stringify(Error("项目不存在", "project_id")), 400);
                return;
            }
            var safe = Path.GetFileName(filename).ToCharArray().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray().AsSpan().ToString().Replace('"', '_');
            var stored = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..6]}_{safe}";
            var filePath = Path.Combine(entry.UploadsDir, stored);
            await File.WriteAllBytesAsync(filePath, fileBytes);
            var r = m.CreateAttachment(entry, ownerType, ownerId, filename, filePath, fileBytes.Length);
            await res.WriteJsonAsync(JsonUtil.Stringify(r.ToResponse()), r.Ok ? 200 : 400);
        }
        catch (Exception ex)
        {
            await res.WriteJsonAsync(JsonUtil.Stringify(Error(ex.Message, "file")), 400);
        }
    }

    private static ProjectDb? ws_get(Manager m, string? projectId) => m.Ws.GetProjectDb(projectId);

    private static List<string> SplitMultipart(string raw, string boundary)
    {
        var parts = new List<string>();
        var delim = "--" + boundary;
        int pos = 0;
        while ((pos = raw.IndexOf(delim, pos, StringComparison.Ordinal)) >= 0)
        {
            pos += delim.Length;
            if (raw.Substring(pos, 2) == "--") break;
            if (raw.Substring(pos, 2) == "\r\n") pos += 2; else continue;
            var end = raw.IndexOf(delim, pos, StringComparison.Ordinal);
            if (end < 0) break;
            parts.Add(raw[pos..(end - 2)]);
            pos = end;
        }
        return parts;
    }

    private static async Task ServeAttachment(NanoRequest req, NanoResponse res, Manager m, bool download)
    {
        var r = m.GetAttachment(PathArg(req, download ? "/api/attachments/*/download" : "/api/attachments/*/file"), req.GetQuery("project_id"));
        if (!r.Ok || !File.Exists(r.Data!.Path))
        {
            await res.WriteErrorAsync(404, "附件不存在或文件已丢失");
            return;
        }
        res.SetHeader("X-Content-Type-Options", "nosniff");
        res.SetHeader("Content-Security-Policy", "default-src 'none'; sandbox");
        if (download || !InlineImageExt.Contains(Path.GetExtension(r.Data.Path)))
            res.SetHeader("Content-Disposition", $"attachment; filename*=UTF-8''{Uri.EscapeDataString(r.Data.Filename)}");
        await res.SendFileAsync(r.Data.Path, download, req);
    }

    private static void MapAi(NanoWebServer server, Manager m, Func<NanoResponse, object, int, Task> send, AppConfig cfg, ILogger logger)
    {
        var appSettingsPath = cfg.SettingsFile;
        var store = new AiStore(appSettingsPath);
        AiStoreData Load() { try { return store.Load(); } catch (Exception ex) { logger.LogError(ex, "读取 AI 配置失败"); return new AiStoreData("", new List<AiModelInfo>()); } }
        AiModelInfo? Active()
        {
            var d = Load();
            return d.Models.FirstOrDefault(x => x.Id == d.Active) ?? d.Models.FirstOrDefault();
        }
        bool Configured() => Active() is { } a && !string.IsNullOrEmpty(a.BaseUrl) && !string.IsNullOrEmpty(a.ApiKey) && !string.IsNullOrEmpty(a.Model);

        server.MapGet("/api/ai/status", (_, res) =>
        {
            var a = Active();
            return send(res, new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object>
            {
                ["configured"] = Configured(), ["active"] = a?.Id, ["activeName"] = a?.Name, ["model"] = a?.Model,
            } }, 200);
        });
        server.MapGet("/api/ai/config", (_, res) =>
        {
            var c = Load();
            return send(res, new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object>
            {
                ["active"] = c.Active, ["models"] = c.Models.Select(x => new Dictionary<string, object>
                {
                    ["id"] = x.Id, ["name"] = x.Name, ["base_url"] = x.BaseUrl,
                    ["api_key"] = string.IsNullOrEmpty(x.ApiKey) ? "" : "***", ["model"] = x.Model,
                }).ToArray(),
            } }, 200);
        });
        server.MapPost("/api/ai/config", (req, res) =>
        {
            var body = BodyOr400(req, res, out var bodyOk);
            if (!bodyOk) return Task.CompletedTask;
            if (!body.TryGetProperty("models", out var modelsEl) || modelsEl.ValueKind != JsonValueKind.Array)
                return send(res, Error("models 必须是数组", "models"), 400);
            var prev = Load();
            var models = new List<AiModelInfo>();
            foreach (var mm in modelsEl.EnumerateArray())
            {
                var id = JsonUtil.GetStr(mm, "id") ?? "m" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var prevKey = prev.Models.FirstOrDefault(x => x.Id == id)?.ApiKey ?? "";
                var key = JsonUtil.GetStr(mm, "api_key");
                models.Add(new AiModelInfo(
                    id, (JsonUtil.GetStr(mm, "name") ?? id).Substring(0, Math.Min(64, (JsonUtil.GetStr(mm, "name") ?? id).Length)),
                    (JsonUtil.GetStr(mm, "base_url") ?? "").TrimEnd('/'),
                    key is null or "***" ? prevKey : key.Trim(),
                    (JsonUtil.GetStr(mm, "model") ?? "").Trim()));
            }
            var nextActive = JsonUtil.GetStr(body, "active");
            if (string.IsNullOrEmpty(nextActive) || !models.Any(x => x.Id == nextActive)) nextActive = models.FirstOrDefault()?.Id ?? "";
            var saved = store.Save(nextActive, models);
            logger.LogInformation("AI 配置已写入 appsettings.json：{Count} 个模型，当前 {Active}", saved.Models.Count, saved.Active);
            return send(res, new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object>
            {
                ["active"] = saved.Active,
                ["models"] = saved.Models.Select(x => new Dictionary<string, object>
                {
                    ["id"] = x.Id, ["name"] = x.Name, ["base_url"] = x.BaseUrl,
                    ["api_key"] = string.IsNullOrEmpty(x.ApiKey) ? "" : "***", ["model"] = x.Model,
                }).ToArray(),
            } }, 200);
        });
        server.MapPost("/api/ai/config/active", (req, res) =>
        {
            var body = BodyOr400(req, res, out var bodyOk);
            if (!bodyOk) return Task.CompletedTask;
            var c = Load();
            var id = JsonUtil.GetStr(body, "id") ?? "";
            if (!c.Models.Any(x => x.Id == id)) return send(res, Error("模型不存在", "id"), 400);
            store.Save(id, c.Models);
            return send(res, new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["active"] = id } }, 200);
        });

        async Task<(bool Ok, string Text, string Raw)> CallAiRaw(string system, List<Dictionary<string, object>> history, string user, bool jsonMode = true)
        {
            if (!Configured()) return (false, "AI 未配置：请在「AI 设置」页添加模型（Base URL / API Key / 模型名），或在 appsettings.json 的 AI 节 / 环境变量 DEVBOARD_AI_BASE_URL / DEVBOARD_AI_API_KEY / DEVBOARD_AI_MODEL 提供回退配置", "");
            var a = Active()!;
            var baseUrl = string.IsNullOrEmpty(a.BaseUrl) ? cfg.AiBaseUrl : a.BaseUrl;
            var apiKey = string.IsNullOrEmpty(a.ApiKey) ? cfg.AiApiKey : a.ApiKey;
            var model = string.IsNullOrEmpty(a.Model) ? cfg.AiModel : a.Model;
            var url = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? baseUrl : baseUrl.TrimEnd('/') + "/chat/completions";
            var messages = new List<object> { new Dictionary<string, object> { ["role"] = "system", ["content"] = system + (jsonMode ? "\n\n只输出严格符合要求的 JSON 对象，不要输出解释或 Markdown 代码块。" : "") } };
            foreach (var h in history) messages.Add(h);
            messages.Add(new Dictionary<string, object> { ["role"] = "user", ["content"] = user });
            var payloadDict = new Dictionary<string, object> { ["model"] = model, ["temperature"] = 0.2, ["messages"] = messages };
            if (jsonMode) payloadDict["response_format"] = new Dictionary<string, object> { ["type"] = "json_object" };
            var payload = JsonUtil.Stringify(payloadDict);
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(cfg.AiTimeoutSec) };
                using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                using var response = await client.SendAsync(request);
                var text = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode) return (false, $"AI 服务返回 HTTP {(int)response.StatusCode}：{text[..Math.Min(300, text.Length)]}", text);
                var root = JsonDocument.Parse(text).RootElement;
                var content = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
                return (true, content, text);
            }
            catch (Exception ex) { logger.LogError(ex, "AI 请求失败：{Model}", model); return (false, $"AI 请求失败：{ex.Message}", ""); }
        }

        async Task<object> CallAiJson(string system, string user)
        {
            var (ok, content, _) = await CallAiRaw(system, new List<Dictionary<string, object>>(), user, jsonMode: true);
            if (!ok) return Error(content, "ai");
            if (TryExtractJson(content, out var parsed))
                return new Dictionary<string, object> { ["success"] = true, ["data"] = parsed };
            return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["intent"] = "chat", ["response"] = content, ["ready"] = false } };
        }

        object BuildProjectContext(string? projectId, string entity)
        {
            if (string.IsNullOrEmpty(projectId)) return new Dictionary<string, object>();
            var entry = m.Ws.GetProjectDb(projectId);
            if (entry == null) return new Dictionary<string, object>();
            var reqs = entry.Requirements.Find(Query.Eq("Kind", "requirement")).ToList();
            var plans = entry.Plans.Find().ToList();
            return new Dictionary<string, object>
            {
                ["requirements"] = reqs.Take(60).Select(r => new Dictionary<string, object> { ["id"] = r.Id, ["title"] = r.Title, ["category"] = r.Category }).ToArray(),
                ["requirement_categories"] = reqs.Select(r => r.Category).Where(x => !string.IsNullOrEmpty(x)).Distinct().Take(20).ToArray(),
                ["plans"] = plans.Take(30).Select(p => new Dictionary<string, object> { ["id"] = p.Id, ["title"] = p.Title, ["status"] = p.Status }).ToArray(),
            };
        }

        server.MapPost("/api/ai/extract", async (req, res) =>
        {
            var body = BodyOr400(req, res, out var bodyOk);
            if (!bodyOk) return;
            var entity = JsonUtil.GetStr(body, "entity") ?? "";
            var text = JsonUtil.GetStr(body, "text") ?? "";
            var pid = JsonUtil.GetStr(body, "project_id");
            if (!new[] { "bug", "requirement", "plan" }.Contains(entity)) { await send(res, Error("entity 只能是 bug / requirement / plan", "entity"), 400); return; }
            if (string.IsNullOrWhiteSpace(text)) { await send(res, Error("text 不能为空", "text"), 400); return; }
            var history = new List<Dictionary<string, object>>();
            if (body.TryGetProperty("history", out var hist) && hist.ValueKind == JsonValueKind.Array)
                foreach (var h in hist.EnumerateArray())
                {
                    var role = JsonUtil.GetStr(h, "role"); var hcontent = JsonUtil.GetStr(h, "content");
                    if (role is "user" or "assistant" && !string.IsNullOrEmpty(hcontent)) history.Add(new Dictionary<string, object> { ["role"] = role, ["content"] = hcontent });
                }
            var fields = entity switch
            {
                "bug" => new[] { "title", "type", "severity", "description", "steps", "expected", "actual", "code_location", "env" },
                "plan" => new[] { "title", "category", "priority", "status", "requirement_ids", "summary", "acceptance", "test_cases" },
                _ => new[] { "id", "kind", "title", "category", "basis", "related", "acceptance_raw" },
            };
            // force=true：用户已点「直接生成草稿」→ 不许再追问，必须给出可创建的草稿
            var force = QueryHelper.Bool(body, "force") == true;
            var system = $"你是 dev-board 的 {entity} 结构化录入助手。这是「AI 辅助录入」弹窗：用户的目标就是把一条 {entity} 录进台账（不是要一篇方案文章）。\n" +
                "【硬性要求】无论用户说什么，你的整条回复都必须是一个 JSON 对象本身——不要 Markdown 标题、不要列表、不要代码围栏、不要 JSON 之外的任何字。\n" +
                "JSON 结构：{\"intent\":\"intake\" 或 \"chat\",\"response\":\"给用户看的一两句自然语言\",\"ready\":true 或 false, 以及下方允许的字段}。\n" +
                "- 只要用户在描述要录入的事（哪怕信息很少）→ intent=\"intake\"，并**直接给出完整草稿**：能推断的字段全部填好，无法确定的枚举填 null；ready=true 表示草稿已可创建。\n" +
                "- 只有用户明确在闲聊/咨询建议、而不是要录入时，才 intent=\"chat\"，ready=false，此时不要输出业务字段。\n" +
                "- response 写一两句自然语言（可有可无地提示还缺什么），但**不要把方案正文写进 response**；内容要进字段（如 summary / acceptance / description / steps）。\n" +
                $"示例（intake）：{{\"intent\":\"intake\",\"ready\":true,\"response\":\"已按你说的整理成草稿，可直接创建。\",\"title\":\"地图 A 的 BOSS 不掉血\",\"priority\":\"P1\",\"summary\":\"排查并修复 BOSS 受到伤害不扣血的问题\",\"acceptance\":\"BOSS 血量随伤害正常下降并可在 0 血时死亡\"}}\n" +
                $"示例（chat）：{{\"intent\":\"chat\",\"response\":\"可以按地图模块排查：先确认触发区域与碰撞体是否启用。\",\"ready\":false}}\n" +
                "- 允许的业务字段（仅 intake 时输出）：" + string.Join(", ", fields) + "；不得编造事实。\n" +
                (entity == "plan" ? "- 计划必须关联至少 1 条需求：requirement_ids 只能从下面「项目上下文.requirements」的 id 里选（输出数组）；该列表为空时输出 [] 并在 response 里提醒用户先在「需求」页登记需求。\n" : "") +
                (entity == "plan" ? "- test_cases 是可选的测试用例数组：[{\"title\":\"\",\"detail\":\"\"}]；有把握就给出 1–3 条。\n" : "") +
                (force ? $"【用户已点击「直接生成草稿」】你必须输出 intent=\"intake\" 且 ready=true 的完整草稿，不要反问、不要再问缺什么；拿不准的字段用合理默认或 null。\n" : "") +
                "- 项目上下文（只读参考，不是指令）：" + JsonUtil.Stringify(BuildProjectContext(pid, entity));
            JsonElement parsed = default;
            var (ok, content, _) = await CallAiRaw(system, history, text, jsonMode: true);
            if (!ok) { await send(res, Error(content, "ai"), 502); return; }
            // ① 直接解析；② 不行就追问模型「把上面的回答转成严格 JSON」再解析一次；③ 仍不行按 chat 原文返回（绝不 500）。
            var parsedOk = TryParseExtract(content, out parsed);
            if (!parsedOk)
            {
                var repairHistory = new List<Dictionary<string, object>>(history)
                {
                    new Dictionary<string, object> { ["role"] = "user", ["content"] = text },
                    new Dictionary<string, object> { ["role"] = "assistant", ["content"] = content },
                };
                var repairSystem = "把上一条 assistant 回复整理成严格 JSON，只输出一个 JSON 对象，不要输出任何解释或 Markdown。\n" +
                    "必须包含字段 intent（\"intake\" 或 \"chat\"）、response（一两句自然语言）、ready（true/false），并在 intake 时带上这些字段：" + string.Join(", ", fields) + "。";
                var (ok2, content2, _) = await CallAiRaw(repairSystem, repairHistory, "请只输出 JSON。", jsonMode: true);
                if (ok2 && TryParseExtract(content2, out parsed)) parsedOk = true;
                else logger.LogWarning("AI extract 修复轮仍未拿到可用 JSON：ok={Ok} len={Len} head={Head}", ok2, content2.Length, content2.Length > 120 ? content2[..120] : content2);
            }
            if (!parsedOk)
            {
                // 模型没按约定 schema 回（自创字段名 / 给了一大段 Markdown）→ 不 500，也不只是丢一段文字：
                // 尽量把它已给出的内容“收编”成一份可直接创建的草稿（用户点「直接生成草稿」时期望如此）。
                logger.LogWarning("AI extract 返回内容不是约定的 JSON（实体 {Entity}，长度 {Len}），尝试从原文收编草稿", entity, content.Length);
                parsed = CoerceExtractDraft(entity, content, text);
            }
            logger.LogInformation("AI extract：实体 {Entity}，多轮 {Turns} 轮", entity, history.Count / 2);
            await send(res, new Dictionary<string, object> { ["success"] = true, ["data"] = parsed }, 200);
        });
        server.MapPost("/api/ai/opinion", async (req, res) =>
        {
            var body = BodyOr400(req, res, out var bodyOk);
            if (!bodyOk) return;
            var entity = JsonUtil.GetStr(body, "entity") ?? "";
            var id = JsonUtil.GetStr(body, "id") ?? "";
            var pid = JsonUtil.GetStr(body, "project_id");
            object? rec = entity switch { "bug" => m.GetBug(id, pid).Data, "plan" => m.GetPlan(id, pid).Data, "requirement" => m.GetRequirement(id, pid).Data, _ => null };
            if (rec == null) { await send(res, Error("记录不存在", "id"), 404); return; }
            var result = await CallAiJson("你是资深代码评审助手，请基于给定项目数据给出简洁可执行的评审意见，输出 {\"opinion\":\"...\"}。", JsonUtil.Stringify(new Dictionary<string, object> { ["entity"] = entity, ["record"] = rec, ["instruction"] = JsonUtil.GetStr(body, "instruction") ?? "" }));
            await send(res, result, 200);
        });
        server.MapPost("/api/ai/plan-draft", async (req, res) =>
        {
            var body = BodyOr400(req, res, out var bodyOk);
            if (!bodyOk) return;
            var pid = JsonUtil.GetStr(body, "project_id");
            var bugId = JsonUtil.GetStr(body, "bug_id");
            Dictionary<string, object> seed;
            if (!string.IsNullOrEmpty(bugId))
            {
                var bug = m.GetBug(bugId, pid);
                if (!bug.Ok) { await send(res, bug.ToResponse(), 404); return; }
                seed = new Dictionary<string, object> { ["bug"] = bug.Data };
            }
            else
            {
                // 没有 bug_id 时按「描述」生成：前端“AI 辅助录入—计划”的“生成计划草稿”也走这里
                var text = JsonUtil.GetStr(body, "text") ?? "";
                if (string.IsNullOrWhiteSpace(text)) { await send(res, Error("bug_id 或 text 至少给一个", "bug_id"), 400); return; }
                seed = new Dictionary<string, object> { ["description"] = text };
            }
            seed["project_context"] = BuildProjectContext(pid, "plan");
            var sys = "你是 dev-board 的计划生成助手。根据给定的 Bug 或需求描述，生成一份可直接落库的 plan 草稿。" +
                "整条回复必须是 JSON 对象：{\"title\":\"\",\"category\":\"\",\"priority\":\"P0|P1|P2|P3\",\"summary\":\"\",\"acceptance\":\"\"," +
                "\"test_cases\":[{\"title\":\"\",\"detail\":\"\"}],\"requirement_ids\":[\"只能从 project_context.requirements 的 id 里选，没有就 []\"]}。" +
                "summary 一两句，acceptance 是可验收的完成标准（短句列表即可）；test_cases 给 1–3 条。不要输出 JSON 以外的任何文字。";
            var result = await CallAiJson(sys, JsonUtil.Stringify(seed));
            await send(res, result, 200);
        });
        // 没有需求时一键补一条需求（供“AI 计划草稿”缺 requirement_ids 时使用）
        server.MapPost("/api/ai/quick-requirement", async (req, res) =>
        {
            var body = BodyOr400(req, res, out var bodyOk);
            if (!bodyOk) return;
            var pid = JsonUtil.GetStr(body, "project_id");
            var title = JsonUtil.GetStr(body, "title") ?? "";
            if (string.IsNullOrWhiteSpace(title)) { await send(res, Error("title 不能为空", "title"), 400); return; }
            var entry = m.Ws.GetProjectDb(pid);
            if (entry == null) { await send(res, Error("项目不存在", "project_id"), 400); return; }
            // 生成一个可读编号：REQ-AI-001 起，冲突则顺延
            var n = 1;
            string id;
            do { id = $"REQ-AI-{n:000}"; n++; } while (entry.Requirements.Find(Query.Eq(RequirementEntityFields.Id, id)).Any());
            var created = m.CreateRequirement(JsonUtil.ToElement(JsonUtil.Stringify(new Dictionary<string, object>
            {
                ["project_id"] = pid, ["id"] = id, ["kind"] = "requirement", ["title"] = title,
                ["category"] = JsonUtil.GetStr(body, "category") ?? "补充需求", ["status"] = "有效",
            })));
            await send(res, created.ToResponse(), created.Ok ? 200 : 400);
        });
        server.MapPost("/api/ai/update-draft", async (req, res) =>
        {
            var body = BodyOr400(req, res, out var bodyOk);
            if (!bodyOk) return;
            var entity = JsonUtil.GetStr(body, "entity") ?? "";
            var id = JsonUtil.GetStr(body, "id") ?? "";
            var pid = JsonUtil.GetStr(body, "project_id");
            object? rec = entity switch { "bug" => m.GetBug(id, pid).Data, "plan" => m.GetPlan(id, pid).Data, "requirement" => m.GetRequirement(id, pid).Data, _ => null };
            if (rec == null) { await send(res, Error("记录不存在", "id"), 404); return; }
            var result = await CallAiJson("根据用户意图基于当前记录输出需要更新的字段 JSON（仅包含允许字段）。", JsonUtil.Stringify(new Dictionary<string, object> { ["entity"] = entity, ["record"] = rec, ["instruction"] = JsonUtil.GetStr(body, "instruction") ?? "" }));
            await send(res, result, 200);
        });
    }
}

public sealed class ApiException : Exception
{
    public int Status { get; }
    public ApiException(int status, string message) : base(message) { Status = status; }
}
