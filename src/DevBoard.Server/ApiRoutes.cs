using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;
using DevBoard.Core;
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


        void Get(string path, Func<NanoRequest, object> handler) =>
            server.MapGet(path, (req, res) => Send(res, handler(req)));
        void GetQ(string path, Func<JsonElement, object> handler) =>
            server.MapGet(path, (req, res) => Send(res, handler(Body(req))));
        void Post(string path, Func<JsonElement, object> handler) =>
            server.MapPost(path, (req, res) => Send(res, handler(Body(req))));
        void Post2(string path, Func<string, JsonElement, object> handler) =>
            server.MapPost(path, (req, res) => Send(res, handler(PathArg(req, path), Body(req))));
        void GetQ2(string path, Func<string, JsonElement, object> handler) =>
            server.MapGet(path, (req, res) => Send(res, handler(PathArg(req, path), Body(req))));
        void Put(string path, Func<string, JsonElement, object> handler) =>
            server.MapPut(path, (req, res) => Send(res, handler(PathArg(req, path), Body(req))));
        void Del(string path, Func<string, JsonElement, object> handler) =>
            server.MapDelete(path, (req, res) => Send(res, handler(PathArg(req, path), Body(req))));

        server.MapGet("/api/health", (_, res) =>
        {
            var (running, queued, retrying) = Manager.GetRunStats(m);
            return Send(res, new Dictionary<string, object>
            {
                ["success"] = true,
                ["data"] = new Dictionary<string, object> { ["status"] = "ok", ["running"] = running, ["queued"] = queued, ["retrying"] = retrying, ["notify_failures"] = 0 },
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
            return new Dictionary<string, object> { ["success"] = true, ["data"] = Constraints.InitProjectConstraints(p.Data!["Path"]?.ToString() ?? "") };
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
        var cfgPath = Path.IsPathRooted(cfg.AiConfigFile) ? cfg.AiConfigFile : Path.Combine(AppContext.BaseDirectory, cfg.AiConfigFile);
        AiConfig Load() => File.Exists(cfgPath)
            ? ParseAiConfig(File.ReadAllText(cfgPath))
            : new AiConfig();
        void Save(AiConfig c) { Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!); File.WriteAllText(cfgPath, JsonUtil.Stringify(c), new UTF8Encoding(false)); }

        AiModel? Active() => Load().Models.FirstOrDefault(x => x.Id == Load().Active) ?? Load().Models.FirstOrDefault();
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
                ["active"] = c.Active, ["models"] = c.Models.Select(x => new { x.Id, x.Name, x.BaseUrl, ApiKey = string.IsNullOrEmpty(x.ApiKey) ? "" : "***", x.Model }).ToArray(),
            } }, 200);
        });
        server.MapPost("/api/ai/config", (req, res) =>
        {
            var body = JsonDocument.Parse(req.ReadBodyAsStringAsync().GetAwaiter().GetResult()).RootElement;
            if (!body.TryGetProperty("models", out var modelsEl) || modelsEl.ValueKind != JsonValueKind.Array)
                return send(res, Error("models 必须是数组", "models"), 400);
            var prev = Load();
            var models = new List<AiModel>();
            foreach (var mm in modelsEl.EnumerateArray())
            {
                var id = JsonUtil.GetStr(mm, "id") ?? "m" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var prevKey = prev.Models.FirstOrDefault(x => x.Id == id)?.ApiKey ?? "";
                var key = JsonUtil.GetStr(mm, "api_key");
                models.Add(new AiModel
                {
                    Id = id, Name = JsonUtil.GetStr(mm, "name") ?? id,
                    BaseUrl = (JsonUtil.GetStr(mm, "base_url") ?? "").TrimEnd('/'),
                    ApiKey = key is null or "***" ? prevKey : key.Trim(),
                    Model = JsonUtil.GetStr(mm, "model") ?? "",
                });
            }
            var next = new AiConfig { Active = JsonUtil.GetStr(body, "active") ?? (models.FirstOrDefault()?.Id ?? "default"), Models = models };
            Save(next);
            return send(res, new Dictionary<string, object> { ["success"] = true, ["data"] = next }, 200);
        });
        server.MapPost("/api/ai/config/active", (req, res) =>
        {
            var body = JsonDocument.Parse(req.ReadBodyAsStringAsync().GetAwaiter().GetResult()).RootElement;
            var c = Load();
            var id = JsonUtil.GetStr(body, "id") ?? "";
            if (!c.Models.Any(x => x.Id == id)) return send(res, Error("模型不存在", "id"), 400);
            c.Active = id; Save(c);
            return send(res, new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["active"] = id } }, 200);
        });

        async Task<object> CallAi(string system, string user)
        {
            if (!Configured()) return Error("AI 未配置：请在「AI 设置」页配置模型，或设置 DEVBOARD_AI_BASE_URL / DEVBOARD_AI_API_KEY / DEVBOARD_AI_MODEL", "ai");
            var a = Active()!;
            var baseUrl = string.IsNullOrEmpty(a.BaseUrl) ? cfg.AiBaseUrl : a.BaseUrl;
            var apiKey = string.IsNullOrEmpty(a.ApiKey) ? cfg.AiApiKey : a.ApiKey;
            var model = string.IsNullOrEmpty(a.Model) ? cfg.AiModel : a.Model;
            var url = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? baseUrl
                : baseUrl.TrimEnd('/') + (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? "/chat/completions" : "/chat/completions");
            var payload = JsonUtil.Stringify(new Dictionary<string, object>
            {
                ["model"] = model, ["temperature"] = 0.2,
                ["response_format"] = new Dictionary<string, object> { ["type"] = "json_object" },
                ["messages"] = new object[]
                {
                    new Dictionary<string, object> { ["role"] = "system", ["content"] = system + "\n\n只输出严格符合要求的 JSON 对象，不要输出解释或 Markdown 代码块。" },
                    new Dictionary<string, object> { ["role"] = "user", ["content"] = user },
                },
            });
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
                using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                using var response = await client.SendAsync(request);
                var text = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode) return Error($"AI 服务返回 HTTP {(int)response.StatusCode}：{text[..Math.Min(300, text.Length)]}", "ai");
                var root = JsonDocument.Parse(text).RootElement;
                var content = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
                var match = System.Text.RegularExpressions.Regex.Match(content, @"\{[\s\S]*\}");
                if (match.Success) return new Dictionary<string, object> { ["success"] = true, ["data"] = JsonDocument.Parse(match.Value).RootElement.Clone() };
                return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["intent"] = "chat", ["response"] = content, ["ready"] = false } };
            }
            catch (Exception ex) { logger.LogError(ex, "AI 请求失败：{Model}", model); return Error($"AI 请求失败：{ex.Message}", "ai"); }
        }

        server.MapPost("/api/ai/extract", async (req, res) =>
        {
            var body = JsonDocument.Parse(req.ReadBodyAsStringAsync().GetAwaiter().GetResult()).RootElement;
            var entity = JsonUtil.GetStr(body, "entity") ?? "";
            var text = JsonUtil.GetStr(body, "text") ?? "";
            if (!new[] { "bug", "requirement", "plan" }.Contains(entity)) { await send(res, Error("entity 只能是 bug / requirement / plan", "entity"), 400); return; }
            if (string.IsNullOrWhiteSpace(text)) { await send(res, Error("text 不能为空", "text"), 400); return; }
            var schema = Schemas.All().GetValueOrDefault(entity);
            var system = $"你是 dev-board 的 {entity} 结构化录入助手。先判断 intent（chat 提问 / intake 录入），信息不足时一次只问一个缺失字段，足够时输出 ready=true 与完整字段。字段：{JsonUtil.Stringify(schema)}";
            var result = await CallAi(system, text);
            var ok = result is Dictionary<string, object> d && d.GetValueOrDefault("success") is true;
            logger.LogInformation("AI extract：实体 {Entity}，成功 {Ok}", entity, ok);
            await send(res, result, ok ? 200 : 502);
        });
        server.MapPost("/api/ai/opinion", async (req, res) =>
        {
            var body = JsonDocument.Parse(req.ReadBodyAsStringAsync().GetAwaiter().GetResult()).RootElement;
            var entity = JsonUtil.GetStr(body, "entity") ?? "";
            var id = JsonUtil.GetStr(body, "id") ?? "";
            var pid = JsonUtil.GetStr(body, "project_id");
            object? rec = entity switch { "bug" => m.GetBug(id, pid).Data, "plan" => m.GetPlan(id, pid).Data, "requirement" => m.GetRequirement(id, pid).Data, _ => null };
            if (rec == null) { await send(res, Error("记录不存在", "id"), 404); return; }
            var result = await CallAi("你是资深代码评审助手，请基于给定项目数据给出简洁可执行的评审意见，输出 {\"opinion\":\"...\"}。", JsonUtil.Stringify(new Dictionary<string, object> { ["entity"] = entity, ["record"] = rec, ["instruction"] = JsonUtil.GetStr(body, "instruction") ?? "" }));
            await send(res, result, 200);
        });
        server.MapPost("/api/ai/plan-draft", async (req, res) =>
        {
            var body = JsonDocument.Parse(req.ReadBodyAsStringAsync().GetAwaiter().GetResult()).RootElement;
            var bug = m.GetBug(JsonUtil.GetStr(body, "bug_id") ?? "", JsonUtil.GetStr(body, "project_id"));
            if (!bug.Ok) { await send(res, bug.ToResponse(), 404); return; }
            var result = await CallAi("根据 Bug 生成开发计划草稿，输出 {\"title\",\"category\",\"priority\",\"summary\",\"acceptance\",\"test_cases\"}。", JsonUtil.Stringify(bug.Data));
            await send(res, result, 200);
        });
        server.MapPost("/api/ai/update-draft", async (req, res) =>
        {
            var body = JsonDocument.Parse(req.ReadBodyAsStringAsync().GetAwaiter().GetResult()).RootElement;
            var entity = JsonUtil.GetStr(body, "entity") ?? "";
            var id = JsonUtil.GetStr(body, "id") ?? "";
            var pid = JsonUtil.GetStr(body, "project_id");
            object? rec = entity switch { "bug" => m.GetBug(id, pid).Data, "plan" => m.GetPlan(id, pid).Data, "requirement" => m.GetRequirement(id, pid).Data, _ => null };
            if (rec == null) { await send(res, Error("记录不存在", "id"), 404); return; }
            var result = await CallAi("根据用户意图基于当前记录输出需要更新的字段 JSON（仅包含允许字段）。", JsonUtil.Stringify(new Dictionary<string, object> { ["entity"] = entity, ["record"] = rec, ["instruction"] = JsonUtil.GetStr(body, "instruction") ?? "" }));
            await send(res, result, 200);
        });
    }

    private static AiConfig ParseAiConfig(string json)
    {
        var root = JsonUtil.Parse(json);
        if (root.ValueKind != JsonValueKind.Object) return new AiConfig();
        var models = new List<AiModel>();
        if (root.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var m in arr.EnumerateArray())
                models.Add(new AiModel { Id = JsonUtil.GetStr(m,"id") ?? "default", Name = JsonUtil.GetStr(m,"name") ?? "", BaseUrl = JsonUtil.GetStr(m,"base_url") ?? "", ApiKey = JsonUtil.GetStr(m,"api_key") ?? "", Model = JsonUtil.GetStr(m,"model") ?? "" });
        return new AiConfig { Active = JsonUtil.GetStr(root,"active") ?? "default", Models = models.Count > 0 ? models : [new AiModel()] };
    }

    private sealed class AiConfig { public string Active { get; set; } = "default"; public List<AiModel> Models { get; set; } = [new AiModel()]; }
    private sealed class AiModel { public string Id { get; set; } = "default"; public string Name { get; set; } = "默认模型"; public string BaseUrl { get; set; } = ""; public string ApiKey { get; set; } = ""; public string Model { get; set; } = ""; }
}

public sealed class ApiException : Exception
{
    public int Status { get; }
    public ApiException(int status, string message) : base(message) { Status = status; }
}
