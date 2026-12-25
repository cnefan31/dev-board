using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevBoard.Core.Entities;
using Microsoft.Extensions.Logging;
using PicoDB;

namespace DevBoard.Core;

public sealed partial class Manager
{
    // ─── test_run ───
    private static Dictionary<string, object> SerializeRun(TestRunEntity r)
    {
        var d = Serialize(r);
        d["summary"] = JsonUtil.ParseObject(r.Summary);
        d["script_snapshot"] = JsonUtil.ParseObject(r.ScriptSnapshot);
        d["env_fingerprint"] = JsonUtil.ParseObject(r.EnvFingerprint);
        d["params_json"] = JsonUtil.ParseObject(r.ParamsJson);
        return d;
    }

    public object ListTestRuns(JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var (pid, scriptId, bugId, planId, kind, status, includeOutput) = (
            QueryHelper.Str(q, "project_id"), QueryHelper.Str(q, "script_id"), QueryHelper.Str(q, "bug_id"),
            QueryHelper.Str(q, "plan_id"), QueryHelper.Str(q, "kind"), QueryHelper.Str(q, "status"),
            QueryHelper.Bool(q, "include_output") == true || QueryHelper.Str(q, "include_output") == "1");
        var all = new List<Dictionary<string, object>>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && entry.Project.Id != pid) continue;
            foreach (var r in entry.TestRuns.Find().ToList())
            {
                if (scriptId != null && r.ScriptId != scriptId) continue;
                if (bugId != null && r.BugId != bugId) continue;
                if (planId != null && r.PlanId != planId) continue;
                if (kind != null && r.Kind != kind) continue;
                if (status != null && r.Status != status) continue;
                var d = Serialize(r);
                if (!includeOutput) d.Remove("output");
                d["script_name"] = r.ScriptId != null ? entry.Scripts.FindById(r.ScriptId)?.Name ?? "" : "";
                d["bug_title"] = r.BugId != null ? entry.Bugs.FindById(r.BugId)?.Title ?? "" : "";
                var plan = r.PlanId != null ? entry.Plans.FindById(r.PlanId) : null;
                d["plan_title"] = plan?.Title ?? "";
                d["plan_status"] = plan?.Status ?? "";
                d["summary"] = JsonUtil.ParseObject(r.Summary);
                if (!string.IsNullOrEmpty(r.PlanId))
                {
                    var reqs = Closure.PlanRequirementMap(entry, new[] { r.PlanId });
                    d["requirement_ids"] = reqs.GetValueOrDefault(r.PlanId, new List<string>());
                }
                all.Add(d);
            }
        }
        all = all.OrderByDescending(d => d.GetValueOrDefault("started_at")?.ToString() ?? "").ThenBy(d => d.GetValueOrDefault("id")?.ToString() ?? "").ToList();
        return PagedResult<Dictionary<string, object>>.Make(all, all.Count, page, limit).ToResponse();
    }

    public Result<Dictionary<string, object>> GetTestRun(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("test_run", id, projectId);
        return err != null ? err : Result<Dictionary<string, object>>.OkResult(SerializeRun(entry!.TestRuns.FindById(id)!));
    }

    public Result<Dictionary<string, object>> CreateManualVerification(JsonElement body)
    {
        var errors = new List<FieldError>();
        foreach (var p in body.EnumerateObject())
        {
            if (!new[] { "project_id", "bug_id", "result", "note", "target_status", "plan_id", "client_request_id" }.Contains(p.Name))
                errors.Add(new FieldError(p.Name, $"{p.Name} 不是允许的字段"));
        }
        var bugId = JsonUtil.GetStr(body, "bug_id");
        var result = JsonUtil.GetStr(body, "result");
        if (string.IsNullOrWhiteSpace(bugId)) errors.Add(new FieldError("bug_id", "bug_id 为必填项"));
        if (result != "passed" && result != "failed") errors.Add(new FieldError("result", "result 只能是 passed / failed"));
        if (errors.Count > 0) return Result<Dictionary<string, object>>.Fail(errors);
        var (entry, err) = Locate<Dictionary<string, object>>("bug", bugId!, JsonUtil.GetStr(body, "project_id"));
        if (err != null) return err;
        var bug = entry!.Bugs.FindById(bugId!)!;
        var nextStatus = JsonUtil.GetStr(body, "target_status") ?? (result == "passed" ? "closed" : "open");
        var planId = body.TryGetProperty("plan_id", out _) ? JsonUtil.GetStr(body, "plan_id") : bug.PlanId;
        if (!string.IsNullOrEmpty(planId) && entry.Plans.FindById(planId) == null)
            return Result<Dictionary<string, object>>.Fail("plan_id", "关联计划不存在");
        if (nextStatus == "transferred" && string.IsNullOrEmpty(planId))
            return Result<Dictionary<string, object>>.Fail("plan_id", "target_status 为 transferred 时关联计划必填");
        var crid = JsonUtil.GetStr(body, "client_request_id");
        if (!string.IsNullOrEmpty(crid))
        {
            var dup = entry.TestRuns.Find(Query.Eq("ClientRequestId", crid)).FirstOrDefault();
            if (dup != null) return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["run"] = SerializeRun(dup), ["bug"] = SerializeBug(bug, entry) });
        }
        var now = JsonUtil.Now();
        var header = $"[人工验证] {(result == "passed" ? "验证通过" : "验证未通过")}（{bug.Status} → {nextStatus}）";
        var note = (JsonUtil.GetStr(body, "note") ?? "").Trim();
        var run = new TestRunEntity
        {
            Id = JsonUtil.GenId("run"), ProjectId = entry.Project.Id, BugId = bugId, PlanId = planId,
            Kind = "manual", Status = result!, Output = note.Length > 0 ? header + "\n" + note : header,
            StartedAt = now, FinishedAt = now, ClientRequestId = crid,
        };
        entry.TestRuns.Insert(run);
        bug.Status = nextStatus; bug.UpdatedAt = now; entry.Bugs.Update(bug);
        return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["run"] = SerializeRun(run), ["bug"] = SerializeBug(bug, entry) });
    }

    public Result<Dictionary<string, object>> CreatePlanVerification(JsonElement body)
    {
        var planId = JsonUtil.GetStr(body, "plan_id");
        var result = JsonUtil.GetStr(body, "result");
        if (string.IsNullOrEmpty(planId)) return Result<Dictionary<string, object>>.Fail("plan_id", "plan_id 必填");
        if (result != "passed" && result != "failed") return Result<Dictionary<string, object>>.Fail("result", "result 只能是 passed / failed");
        var (entry, err) = Locate<Dictionary<string, object>>("plan", planId, JsonUtil.GetStr(body, "project_id"));
        if (err != null) return err;
        var now = JsonUtil.Now();
        var note = (JsonUtil.GetStr(body, "note") ?? "").Trim();
        var header = $"[计划验证] {(result == "passed" ? "通过" : "未通过")}（{planId}）";
        var run = new TestRunEntity
        {
            Id = JsonUtil.GenId("run"), ProjectId = entry!.Project.Id, PlanId = planId,
            Kind = "manual", Status = result!, Output = note.Length > 0 ? header + "\n" + note : header,
            StartedAt = now, FinishedAt = now, TriggerSource = "manual",
            TriggerActor = JsonUtil.GetStr(body, "actor") ?? "",
        };
        entry.TestRuns.Insert(run);
        var plan = GetPlan(planId, entry.Project.Id);
        return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["run"] = SerializeRun(run), ["plan"] = plan.Data });
    }

    // ─── 脚本执行（门禁互斥 + 调试排队 + 无 shell 注入） ───
    private static readonly object RunLock = new();
    private static readonly Dictionary<string, int> ActiveRuns = new();
    private static readonly Dictionary<string, HashSet<string>> ActiveScripts = new();
    private static readonly Dictionary<string, Queue<Action>> Queues = new();

    public static (int running, int queued, int retrying) GetRunStats(Manager m)
    {
        int running = 0, queued = 0, retrying = 0;
        foreach (var entry in m.Ws.ListProjectDbs())
        {
            foreach (var r in entry.TestRuns.Find().ToList())
            {
                if (r.Status == "running") running++;
                else if (r.Status == "queued") queued++;
                else if (r.Status == "retrying") retrying++;
            }
        }
        return (running, queued, retrying);
    }

    public void ReconcileRunningRuns()
    {
        lock (RunLock) { ActiveRuns.Clear(); ActiveScripts.Clear(); Queues.Clear(); }
        foreach (var entry in Ws.ListProjectDbs())
        {
            foreach (var r in entry.TestRuns.Find().ToList())
            {
                if (r.Status == "running" || r.Status == "queued" || r.Status == "retrying")
                {
                    r.Status = "error";
                    r.Output = (r.Output ?? "") + "\n[服务重启] 遗留的在途执行已自动结算为 error。";
                    r.FinishedAt = JsonUtil.Now();
                    entry.TestRuns.Update(r);
                }
            }
        }
    }

    private static readonly Regex CmdMetaRe = new(@"[&|<>^%!()]", RegexOptions.Compiled);
    private static readonly Regex ParamNameRe = new(@"^[A-Za-z0-9_.-]+$", RegexOptions.Compiled);
    private static readonly Regex SecretNameRe = new(@"token|secret|password|passwd|api[_-]?key|pwd", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static List<string> TokenizeCommand(string cmd)
    {
        var tokens = new List<string>();
        var cur = new StringBuilder();
        char? quote = null;
        bool has = false;
        foreach (var ch in (cmd ?? "").Trim())
        {
            if (quote.HasValue)
            {
                if (ch == quote.Value) quote = null;
                else cur.Append(ch);
            }
            else if (ch is '"' or '\'') { quote = ch; has = true; }
            else if (char.IsWhiteSpace(ch)) { if (cur.Length > 0 || has) { tokens.Add(cur.ToString()); cur.Clear(); has = false; } }
            else cur.Append(ch);
        }
        if (cur.Length > 0 || has) tokens.Add(cur.ToString());
        return tokens;
    }

    private static Dictionary<string, object?> MergeParams(ScriptEntity script, string? profile, JsonElement options)
    {
        var merged = JsonUtil.ParseObject(script.Params);
        var profiles = JsonUtil.Parse(script.Profiles);
        if (!string.IsNullOrEmpty(profile) && profiles.ValueKind == JsonValueKind.Array)
        {
            var pr = profiles.EnumerateArray().FirstOrDefault(p => QueryHelper.Str(p, "name") == profile);
            if (pr.ValueKind == JsonValueKind.Object && pr.TryGetProperty("params", out var pp) && pp.ValueKind == JsonValueKind.Object)
                foreach (var kv in pp.EnumerateObject()) merged[kv.Name] = kv.Value.ValueKind == JsonValueKind.Null ? null : kv.Value.Clone();
        }
        if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("params", out var op) && op.ValueKind == JsonValueKind.Object)
            foreach (var kv in op.EnumerateObject()) merged[kv.Name] = kv.Value.ValueKind == JsonValueKind.Null ? null : kv.Value.Clone();
        return merged;
    }

    private static string ParamText(object? v) => v switch
    {
        null => "",
        JsonElement je => je.ValueKind == JsonValueKind.String ? je.GetString() ?? "" : je.ToString(),
        bool b => b ? "true" : "false",
        _ => v.ToString() ?? "",
    };

    public Result<Dictionary<string, object>> RunScript(string scriptId, JsonElement options)
    {
        var optErrors = Validation.ValidateScriptRunOptions(options);
        if (optErrors.Count > 0) return Result<Dictionary<string, object>>.Fail(optErrors);
        var (entry, err) = Locate<Dictionary<string, object>>("script", scriptId, null);
        if (err != null) return err;
        var script = entry!.Scripts.FindById(scriptId)!;
        var project = entry.Project;
        if (!string.IsNullOrEmpty(JsonUtil.GetStr(options, "idempotency_key")))
        {
            var dup = entry.TestRuns.Find(Query.Eq("ClientRequestId", JsonUtil.GetStr(options, "idempotency_key"))).FirstOrDefault();
            if (dup != null) return Result<Dictionary<string, object>>.OkResult(SerializeRun(dup));
        }
        if (!Directory.Exists(project.Path)) return Result<Dictionary<string, object>>.Fail("project_id", $"项目目录不存在：{project.Path}");
        var tokens = TokenizeCommand(script.Command);
        if (tokens.Count == 0) return Result<Dictionary<string, object>>.Fail("command", "脚本命令为空");

        var parameters = MergeParams(script, JsonUtil.GetStr(options, "profile"), options);
        var paramArgs = parameters.Where(kv => kv.Value != null).Select(kv => $"{kv.Key}={ParamText(kv.Value)}").ToList();
        var isCmd = tokens[0].EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || tokens[0].EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        if (isCmd && (tokens.Concat(paramArgs).Any(t => CmdMetaRe.IsMatch(t))))
            return Result<Dictionary<string, object>>.Fail("command", "Windows 批处理脚本（.cmd/.bat）的命令与参数不允许包含 cmd 元字符 & | < > ^ % ! ( )");

        var gate = script.Gate ?? "none";
        if (gate == "confirm")
        {
            if (!QueryHelper.Bool(options, "confirm").GetValueOrDefault())
                return Result<Dictionary<string, object>>.Fail("confirm", "该脚本已启用执行前确认门控（gate=confirm），必须显式传 confirm=true 才可执行");
            if (string.IsNullOrWhiteSpace(JsonUtil.GetStr(options, "confirm_note")))
                return Result<Dictionary<string, object>>.Fail("confirm_note", "该脚本需填写人工复核说明 confirm_note（为何执行）");
            if (JsonUtil.GetStr(options, "trigger_source") is "webhook" or "schedule")
                return Result<Dictionary<string, object>>.Fail("gate", "高危脚本不支持 webhook / 定时调度自动触发，请人工执行");
        }

        var secretKeys = JsonUtil.ParseStringList(script.SecretParams).ToHashSet();
        foreach (var kv in parameters)
            if (SecretNameRe.IsMatch(kv.Key)) secretKeys.Add(kv.Key);
        var displayArgs = parameters.Where(kv => kv.Value != null).Select(kv => secretKeys.Contains(kv.Key) ? $"{kv.Key}=***" : $"{kv.Key}={ParamText(kv.Value)}");
        var cmdHeader = "$ " + string.Join(" ", tokens.Concat(displayArgs));

        string? bugId = null;
        if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("bug_id", out _))
        {
            bugId = JsonUtil.GetStr(options, "bug_id");
            if (!string.IsNullOrEmpty(bugId) && entry.Bugs.FindById(bugId) == null) return Result<Dictionary<string, object>>.Fail("bug_id", "关联 Bug 不存在");
        }
        else bugId = entry.Links.Find(QAnd(Query.Eq("ScriptId", scriptId), Query.Eq("SourceType", "bug"))).FirstOrDefault()?.SourceId;
        string? planId = null;
        if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("plan_id", out _))
        {
            planId = JsonUtil.GetStr(options, "plan_id");
            if (!string.IsNullOrEmpty(planId) && entry.Plans.FindById(planId) == null) return Result<Dictionary<string, object>>.Fail("plan_id", "关联计划不存在");
        }
        else
        {
            planId = (!string.IsNullOrEmpty(bugId) ? entry.Bugs.FindById(bugId)?.PlanId : null)
                ?? entry.Links.Find(QAnd(Query.Eq("ScriptId", scriptId), Query.Eq("SourceType", "plan"))).FirstOrDefault()?.SourceId;
        }

        var mode = JsonUtil.GetStr(options, "mode") == "wait" ? "wait" : "skip";
        lock (RunLock)
        {
            if (ActiveScripts.GetValueOrDefault(project.Id)?.Contains(scriptId) == true)
                return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object>
                {
                    ["id"] = "", ["status"] = "skipped", ["kind"] = "script", ["script_id"] = scriptId,
                    ["output"] = "[门禁互斥] 同一脚本已有运行/排队中的执行，按门禁互斥约束本次跳过",
                    ["started_at"] = JsonUtil.Now(), ["finished_at"] = JsonUtil.Now(),
                });
        }
        var pre = entry.TestRuns.Find().Where(r => r.ScriptId == scriptId && r.Status is "running" or "queued").ToList();
        if (pre.Count > 0) return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object>
        {
            ["id"] = "", ["status"] = "skipped", ["kind"] = "script", ["script_id"] = scriptId,
            ["output"] = $"[门禁互斥] 同一脚本已有{(pre[0].Status == "queued" ? "排队" : "运行")}中的执行（{pre[0].Id}），按门禁互斥约束本次跳过",
            ["started_at"] = JsonUtil.Now(), ["finished_at"] = JsonUtil.Now(),
        });
        lock (RunLock)
        {
            var busy = entry.TestRuns.Find().Where(r => r.ScriptId == scriptId && r.Status is "running" or "queued").ToList();
            if (busy.Count == 0 && ActiveRuns.GetValueOrDefault(project.Id) > 0)
                busy = entry.TestRuns.Find().Where(r => r.Status is "running" or "queued").ToList();
            if (busy.Count > 0)
            {
                if (mode != "wait")
                {
                    var b = busy[0];
                    var skipped = new TestRunEntity
                    {
                        Id = JsonUtil.GenId("run"), ProjectId = entry.Project.Id, ScriptId = scriptId, BugId = bugId, PlanId = planId,
                        Kind = "script", Status = "skipped",
                        Output = $"[门禁互斥] 同一脚本已有{(b.Status == "queued" ? "排队" : "运行")}中的执行（{b.Id}），按门禁互斥约束本次跳过；如需排队等待请传 mode=\"wait\"",
                        StartedAt = JsonUtil.Now(), FinishedAt = JsonUtil.Now(),
                        ScriptSnapshot = JsonUtil.Stringify(new Dictionary<string, object> { ["id"] = script.Id, ["name"] = script.Name, ["command"] = script.Command, ["params"] = parameters, ["timeout"] = script.Timeout }),
                    };
                    entry.TestRuns.Insert(skipped);
                    Log.LogWarning("门禁互斥：脚本 {ScriptId} 已有执行 {BusyId}，本次跳过 {SkippedId}", scriptId, b.Id, skipped.Id);
                    return Result<Dictionary<string, object>>.OkResult(SerializeRun(skipped));
                }
                // mode == wait: 同一脚本已在跑/排队时按门禁互斥直接跳过，不再重复入队
                var waitBusy = busy[0];
                return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object>
                {
                    ["id"] = "", ["status"] = "skipped", ["kind"] = "script",
                    ["script_id"] = scriptId, ["bug_id"] = bugId, ["plan_id"] = planId,
                    ["output"] = $"[门禁互斥] 同一脚本已有{(waitBusy.Status == "queued" ? "排队" : "运行")}中的执行（{waitBusy.Id}），按门禁互斥约束本次跳过",
                    ["started_at"] = JsonUtil.Now(), ["finished_at"] = JsonUtil.Now(),
                });
            }
        }
        var rp = JsonUtil.ParseObject(script.RetryPolicy);
        var maxAttempts = Math.Clamp(JsonUtil.GetInt(JsonUtil.ToElement(JsonUtil.Stringify(rp)), "max_attempts", 1), 1, 5);
        string triggerSource = JsonUtil.GetStr(options, "trigger_source") ?? "manual";
        var run = new TestRunEntity
        {
            Id = JsonUtil.GenId("run"), ProjectId = entry.Project.Id, ScriptId = scriptId, BugId = bugId, PlanId = planId,
            Kind = "script", Status = "running",
            Output = cmdHeader + (gate == "confirm" ? $"\n[人工确认门控] 已复核（{JsonUtil.GetStr(options, "confirm_note")}）\n" : "\n"),
            ScriptSnapshot = JsonUtil.Stringify(new Dictionary<string, object> { ["id"] = script.Id, ["name"] = script.Name, ["command"] = script.Command, ["params"] = parameters, ["timeout"] = script.Timeout, ["secret_params"] = JsonUtil.ParseStringList(script.SecretParams) }),
            TriggerSource = triggerSource, TriggerActor = JsonUtil.GetStr(options, "trigger_actor") ?? "",
            MaxAttempts = maxAttempts, ParamsJson = JsonUtil.Stringify(parameters),
            StartedAt = JsonUtil.Now(), ClientRequestId = JsonUtil.GetStr(options, "idempotency_key"),
        };

        bool queuedNow;
        int queuePosition;
        lock (RunLock)
        {
            var busyCount = entry.TestRuns.Find().Count(r => r.Status is "running" or "queued");
            queuedNow = busyCount > 0 || ActiveRuns.GetValueOrDefault(project.Id) > 0;
            if (queuedNow) run.Status = "queued";
            entry.TestRuns.Insert(run);
            if (!ActiveScripts.TryGetValue(project.Id, out var set)) ActiveScripts[project.Id] = set = new HashSet<string>();
            set.Add(scriptId);
            queuePosition = busyCount + 1;
        }
        var result = SerializeRun(entry.TestRuns.FindById(run.Id)!);
        if (queuedNow) Log.LogInformation("脚本 {ScriptId} 进入排队：{RunId}（第 {Pos} 位）", scriptId, run.Id, queuePosition);
        else Log.LogInformation("开始执行脚本 {ScriptId}：{RunId}（$ {Command}）", scriptId, run.Id, script.Command);
        if (queuedNow)
        {
            result["queue_position"] = queuePosition;
            lock (RunLock)
            {
                if (!Queues.TryGetValue(project.Id, out var q)) Queues[project.Id] = q = new Queue<Action>();
                q.Enqueue(() => ExecuteJob(entry, script, run.Id, tokens, paramArgs, cmdHeader, gate == "confirm" ? JsonUtil.GetStr(options, "confirm_note") ?? "" : ""));
            }
            DrainQueue(project.Id);
        }
        else
        {
            lock (RunLock) { ActiveRuns[project.Id] = 1; }
            ExecuteJob(entry, script, run.Id, tokens, paramArgs, cmdHeader, gate == "confirm" ? JsonUtil.GetStr(options, "confirm_note") ?? "" : "");
        }
        return Result<Dictionary<string, object>>.OkResult(result);
    }

    private void DrainQueue(string projectId)
    {
        lock (RunLock)
        {
            if (ActiveRuns.GetValueOrDefault(projectId) > 0) return;
            if (!Queues.TryGetValue(projectId, out var q) || q.Count == 0) return;
            var job = q.Dequeue();
            ActiveRuns[projectId] = 1;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { job(); }
                finally
                {
                    lock (RunLock)
                    {
                        ActiveRuns.Remove(projectId);
                        ActiveScripts.Remove(projectId);
                    }
                    DrainQueue(projectId);
                }
            });
        }
    }

    private void ExecuteJob(ProjectDb entry, ScriptEntity script, string runId, List<string> tokens, List<string> paramArgs, string cmdHeader, string confirmNote)
    {
        var run = entry.TestRuns.FindById(runId);
        if (run == null) return;
        run.Status = "running"; entry.TestRuns.Update(run);
        var start = DateTime.UtcNow;
        string fileName;
        var args = new List<string>();
        var isCmd = tokens[0].EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || tokens[0].EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        if (isCmd && OperatingSystem.IsWindows())
        {
            fileName = "cmd.exe";
            args.Add("/d"); args.Add("/c"); args.AddRange(tokens); args.AddRange(paramArgs);
        }
        else
        {
            fileName = tokens[0];
            args.AddRange(tokens.Skip(1));
            args.AddRange(paramArgs);
        }
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = entry.Project.Path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        int exitCode = -1;
        var output = new StringBuilder(run.Output);
        try
        {
            using var proc = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("无法启动进程");
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(Math.Max(1, script.Timeout) * 1000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                output.AppendLine($"\n[超时] 脚本执行超过 {script.Timeout} 秒，已终止进程树。");
                exitCode = -2;
            }
            else exitCode = proc.ExitCode;
            output.Append(stdout.GetAwaiter().GetResult());
            var errText = stderr.GetAwaiter().GetResult();
            if (!string.IsNullOrEmpty(errText)) output.AppendLine(errText);
        }
        catch (Exception ex)
        {
            output.AppendLine($"[执行失败] {ex.Message}");
            exitCode = -1;
        }
        var text = output.ToString();
        if (text.Length > 200 * 1024) text = text[..(200 * 1024)] + "\n[输出已截断：超过 200KB]";
        run = entry.TestRuns.FindById(runId)!;
        run.Status = exitCode == 0 ? "passed" : "failed";
        run.ExitCode = exitCode;
        run.Output = text;
        run.DurationMs = (int)(DateTime.UtcNow - start).TotalMilliseconds;
        run.FinishedAt = JsonUtil.Now();
        entry.TestRuns.Update(run);
        Log.LogInformation("脚本 {ScriptId} 执行结束：{RunId} 状态={Status} 退出码={ExitCode} 耗时 {Duration}ms", script.ScriptNameForLog(script.Id), run.Id, run.Status, exitCode, run.DurationMs);
        if (!string.IsNullOrEmpty(run.BugId))
        {
            var bug = entry.Bugs.FindById(run.BugId);
            if (bug != null && bug.Status == "open")
            {
                bug.Status = "in_progress"; bug.UpdatedAt = JsonUtil.Now(); entry.Bugs.Update(bug);
            }
        }
        CleanupOldLogs(entry.LogsDir);
    }

    private static void CleanupOldLogs(string logsDir)
    {
        try
        {
            var files = new DirectoryInfo(logsDir).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).Skip(200).ToList();
            foreach (var f in files) f.Delete();
        }
        catch { }
    }

    public object GetExecutionLogs(string runId, JsonElement q, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("test_run", runId, projectId);
        if (err != null) return err.ToResponse();
        var run = entry!.TestRuns.FindById(runId)!;
        var text = run.Output ?? "";
        var grep = QueryHelper.Str(q, "grep");
        if (!string.IsNullOrEmpty(grep))
        {
            try
            {
                var lines = text.Split('\n').Where(l => Regex.IsMatch(l, grep!, RegexOptions.IgnoreCase)).ToArray();
                text = string.Join("\n", lines);
            }
            catch { }
        }
        var tail = JsonUtil.GetInt(q, "tail", 0);
        if (tail > 0 && text.Length > tail) text = text[^tail..];
        return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["text"] = text, ["run_id"] = runId, ["status"] = run.Status } };
    }

    public object CompareRuns(string runId, JsonElement q, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("test_run", runId, projectId);
        if (err != null) return err.ToResponse();
        var run = entry!.TestRuns.FindById(runId)!;
        var baseMode = QueryHelper.Str(q, "base") ?? "prev";
        var candidates = entry.TestRuns.Find().Where(r => r.Id != runId && r.ScriptId == run.ScriptId).OrderByDescending(r => r.StartedAt).ToList();
        var baseline = baseMode == "last_success" ? candidates.FirstOrDefault(r => r.Status == "passed") : candidates.FirstOrDefault();
        return new Dictionary<string, object>
        {
            ["success"] = true,
            ["data"] = new Dictionary<string, object>
            {
                ["current"] = SerializeRun(run),
                ["base"] = baseline != null ? SerializeRun(baseline) : null,
                ["status_changed"] = baseline != null && baseline.Status != run.Status,
                ["duration_delta_ms"] = baseline?.DurationMs != null && run.DurationMs != null ? run.DurationMs - baseline.DurationMs : null,
            },
        };
    }

    // ─── attachment ───
    public object ListAttachments(JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var (pid, ownerType, ownerId) = (QueryHelper.Str(q, "project_id"), QueryHelper.Str(q, "owner_type"), QueryHelper.Str(q, "owner_id"));
        var all = new List<Dictionary<string, object>>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(pid) && entry.Project.Id != pid) continue;
            foreach (var a in entry.Attachments.Find().ToList())
            {
                if (ownerType != null && a.OwnerType != ownerType) continue;
                if (ownerId != null && a.OwnerId != ownerId) continue;
                var d = Serialize(a);
                d["is_image"] = ImageFileRe.IsMatch(a.Filename);
                d["url"] = $"/api/attachments/{a.Id}/file";
                d["download_url"] = $"/api/attachments/{a.Id}/download";
                all.Add(d);
            }
        }
        all = all.OrderByDescending(d => d.GetValueOrDefault("CreatedAt")?.ToString() ?? "").ToList();
        return PagedResult<Dictionary<string, object>>.Make(all, all.Count, page, limit).ToResponse();
    }

    public Result<AttachmentEntity> GetAttachment(string id, string? projectId)
    {
        var (entry, err) = Locate<AttachmentEntity>("attachment", id, projectId);
        return err != null ? Result<AttachmentEntity>.Fail(err.Errors) : Result<AttachmentEntity>.OkResult(entry!.Attachments.FindById(id)!);
    }

    public string? ResolveProjectIdForOwner(string ownerType, string ownerId)
    {
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (ownerType == "bug" && entry.Bugs.FindById(ownerId) != null) return entry.Project.Id;
            if (ownerType == "plan" && entry.Plans.FindById(ownerId) != null) return entry.Project.Id;
            if (ownerType == "script" && entry.Scripts.FindById(ownerId) != null) return entry.Project.Id;
        }
        return null;
    }

    public Result<Dictionary<string, object>> CreateAttachment(ProjectDb entry, string ownerType, string ownerId, string filename, string filePath, long size)
    {
        var id = JsonUtil.GenId("att");
        var a = new AttachmentEntity
        {
            Id = id, ProjectId = entry.Project.Id, OwnerType = ownerType, OwnerId = ownerId,
            Filename = filename, Path = filePath, Size = size, CreatedAt = JsonUtil.Now(),
        };
        entry.Attachments.Insert(a);
        var d = Serialize(a);
        d["url"] = $"/api/attachments/{id}/file";
        d["download_url"] = $"/api/attachments/{id}/download";
        return Result<Dictionary<string, object>>.OkResult(d);
    }

    public Result<Dictionary<string, object>> DeleteAttachment(string id, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("attachment", id, projectId);
        if (err != null) return err;
        var a = entry!.Attachments.FindById(id)!;
        TryDeleteFile(a.Path);
        entry.Attachments.Delete(id);
        return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["deleted"] = true });
    }

    // ─── approval ───
    public Result<Dictionary<string, object>> CreateApproval(string projectId, string entity, string action, string targetId, JsonElement payload, string reason)
    {
        var entry = Ws.GetProjectDb(projectId);
        if (entry == null) return Result<Dictionary<string, object>>.Fail("project_id", "项目不存在");
        if (entity != "script") return Result<Dictionary<string, object>>.Fail("entity", "确认队列暂只支持 script 实体");
        if (action != "update" && action != "delete") return Result<Dictionary<string, object>>.Fail("action", "action 只能是 update / delete");
        if (string.IsNullOrEmpty(targetId)) return Result<Dictionary<string, object>>.Fail("target_id", "target_id 必填");
        var id = JsonUtil.GenId("appr");
        entry.Approvals.Insert(new ApprovalEntity
        {
            Id = id, ProjectId = projectId, Entity = entity, Action = action, TargetId = targetId,
            Payload = payload.ValueKind == JsonValueKind.Object ? payload.GetRawText() : "{}",
            Status = "pending", Reason = reason, CreatedAt = JsonUtil.Now(),
        });
        return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["id"] = id, ["status"] = "pending" });
    }

    public object ListApprovals(string? projectId, JsonElement q)
    {
        var (page, limit) = QueryHelper.Paging(q);
        var all = new List<Dictionary<string, object>>();
        foreach (var entry in Ws.ListProjectDbs())
        {
            if (!string.IsNullOrEmpty(projectId) && entry.Project.Id != projectId) continue;
            foreach (var a in entry.Approvals.Find().ToList()) all.Add(Serialize(a));
        }
        all = all.OrderByDescending(d => d.GetValueOrDefault("CreatedAt")?.ToString() ?? "").ToList();
        return PagedResult<Dictionary<string, object>>.Make(all, all.Count, page, limit).ToResponse();
    }

    public Result<Dictionary<string, object>> DecideApproval(string id, bool approved, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("approval", id, projectId);
        if (err != null) return err;
        var row = entry!.Approvals.FindById(id)!;
        if (row.Status != "pending") return Result<Dictionary<string, object>>.Fail("status", $"该请求已处理（{row.Status}）");
        object? result = null;
        if (approved)
        {
            var payload = JsonUtil.Parse(row.Payload);
            Result<Dictionary<string, object>>? res = row.Action == "update" ? UpdateScript(row.TargetId, payload) : DeleteScript(row.TargetId, projectId);
            if (res != null && !res.Ok)
            {
                row.Status = "failed"; row.DecidedAt = JsonUtil.Now(); entry.Approvals.Update(row);
                return Result<Dictionary<string, object>>.Fail(res.Errors);
            }
            result = res?.Data;
        }
        row.Status = approved ? "approved" : "rejected";
        row.DecidedAt = JsonUtil.Now();
        entry.Approvals.Update(row);
        return Result<Dictionary<string, object>>.OkResult(new Dictionary<string, object> { ["approved"] = approved, ["status"] = row.Status, ["result"] = result });
    }
}

internal static class ScriptEntityLogExtensions
{
    public static string ScriptNameForLog(this ScriptEntity s, string fallback) => string.IsNullOrEmpty(s.Name) ? fallback : s.Name;
}
