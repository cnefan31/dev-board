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
        if (!string.IsNullOrEmpty(r.Summary) && JsonUtil.ParseObject(r.Summary).GetValueOrDefault("one_liner") is { } ol) d["one_liner"] = ol;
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
            var dup = entry.TestRuns.Find(Query.Eq(TestRunEntityFields.ClientRequestId, crid)).FirstOrDefault();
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
    /// <summary>单条执行输出保留上限（KB，来自 appsettings.json 的 Security:ScriptOutputMaxKb，默认 200）。</summary>
    public static int OutputMaxKb = 200;
    /// <summary>同一项目允许同时执行的脚本数（appsettings.json 的 Execution:Concurrency，默认 1 = 串行）。</summary>
    public static int RunConcurrency = 1;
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
            var dup = entry.TestRuns.Find(Query.Eq(TestRunEntityFields.ClientRequestId, JsonUtil.GetStr(options, "idempotency_key"))).FirstOrDefault();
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
        else bugId = entry.Links.Find(QAnd(Query.Eq(LinkEntityFields.ScriptId, scriptId), Query.Eq(LinkEntityFields.SourceType, "bug"))).FirstOrDefault()?.SourceId;
        string? planId = null;
        if (options.ValueKind == JsonValueKind.Object && options.TryGetProperty("plan_id", out _))
        {
            planId = JsonUtil.GetStr(options, "plan_id");
            if (!string.IsNullOrEmpty(planId) && entry.Plans.FindById(planId) == null) return Result<Dictionary<string, object>>.Fail("plan_id", "关联计划不存在");
        }
        else
        {
            planId = (!string.IsNullOrEmpty(bugId) ? entry.Bugs.FindById(bugId)?.PlanId : null)
                ?? entry.Links.Find(QAnd(Query.Eq(LinkEntityFields.ScriptId, scriptId), Query.Eq(LinkEntityFields.SourceType, "plan"))).FirstOrDefault()?.SourceId;
        }

        // 门禁互斥（对齐上游 run_gate_smoke）：
        //   ① 同一脚本已有 running/queued → 默认直接 skipped（不起进程），排队等待需显式传 mode=wait
        //   ② 同项目其它脚本在跑 → 一律进 FIFO 队列并返回 queued + queue_position
        var mode = JsonUtil.GetStr(options, "mode") == "wait" ? "wait" : "skip";
        List<TestRunEntity> sameScript;
        lock (RunLock)
        {
            sameScript = entry.TestRuns.Find().Where(r => r.ScriptId == scriptId && r.Status is "running" or "queued").ToList();
            if (sameScript.Count == 0 && ActiveScripts.GetValueOrDefault(project.Id)?.Contains(scriptId) == true)
            {
                // 刚提交、异步线程尚未落库的同一脚本：按内存登记表补判
                sameScript = new List<TestRunEntity> { new() { Id = "(pending)", Status = "running" } };
            }
        }
        if (sameScript.Count > 0 && mode != "wait")
        {
            var b = sameScript[0];
            var skipped = new TestRunEntity
            {
                Id = JsonUtil.GenId("run"), ProjectId = entry.Project.Id, ScriptId = scriptId, BugId = bugId, PlanId = planId,
                Kind = "script", Status = "skipped",
                Output = $"[门禁互斥] 同一脚本已有{(b.Status == "queued" ? "排队" : "运行")}中的执行（{b.Id}），按门禁互斥约束本次已跳过（skipped）；如需排队等待请传 mode=\"wait\"",
                StartedAt = JsonUtil.Now(), FinishedAt = JsonUtil.Now(),
                ClientRequestId = JsonUtil.GetStr(options, "idempotency_key"),
                Summary = "",
                ScriptSnapshot = JsonUtil.Stringify(new Dictionary<string, object> { ["id"] = script.Id, ["name"] = script.Name, ["command"] = script.Command, ["params"] = parameters, ["timeout"] = script.Timeout }),
            };
            entry.TestRuns.Insert(skipped);
            Log.LogWarning("门禁互斥：脚本 {ScriptId} 已有执行 {BusyId}，本次跳过 {SkippedId}", scriptId, b.Id, skipped.Id);
            return Result<Dictionary<string, object>>.OkResult(SerializeRun(skipped));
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
            var active = Math.Max(ActiveRuns.GetValueOrDefault(project.Id), entry.TestRuns.Find().Count(r => r.Status == "running"));
            var queuedCount = entry.TestRuns.Find().Count(r => r.Status == "queued");
            queuedNow = active >= RunConcurrency;
            if (queuedNow)
            {
                run.Status = "queued";
                run.Output = cmdHeader + "\n[调试排队] 同项目其它脚本正在运行，本次进入 FIFO 队列等待…\n";
            }
            entry.TestRuns.Insert(run);
            if (!ActiveScripts.TryGetValue(project.Id, out var set)) ActiveScripts[project.Id] = set = new HashSet<string>();
            set.Add(scriptId);
            queuePosition = active + queuedCount + 1;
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
                q.Enqueue(() =>
                {
                    var queuedRun = entry.TestRuns.FindById(run.Id);
                    if (queuedRun != null) { queuedRun.Output = (queuedRun.Output ?? "") + "[调试排队] 已轮到执行\n"; entry.TestRuns.Update(queuedRun); }
                    ExecuteJob(entry, script, run.Id, tokens, paramArgs, cmdHeader, gate == "confirm" ? JsonUtil.GetStr(options, "confirm_note") ?? "" : "");
                });
            }
            DrainQueue(project.Id);
        }
        else
        {
            lock (RunLock) { ActiveRuns[project.Id] = ActiveRuns.GetValueOrDefault(project.Id) + 1; }
            // 异步执行，HTTP 立即返回 running；结束后释放占用并拉起队列里的下一个
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { ExecuteJob(entry, script, run.Id, tokens, paramArgs, cmdHeader, gate == "confirm" ? JsonUtil.GetStr(options, "confirm_note") ?? "" : ""); }
                finally
                {
                    lock (RunLock)
                    {
                        var left = ActiveRuns.GetValueOrDefault(project.Id) - 1;
                        if (left <= 0) ActiveRuns.Remove(project.Id); else ActiveRuns[project.Id] = left;
                        ActiveScripts.Remove(project.Id);
                    }
                    DrainQueue(project.Id);
                }
            });
        }
        return Result<Dictionary<string, object>>.OkResult(result);
    }

    private void DrainQueue(string projectId)
    {
        while (true)
        {
            Action job;
            lock (RunLock)
            {
                if (ActiveRuns.GetValueOrDefault(projectId) >= RunConcurrency) return;
                if (!Queues.TryGetValue(projectId, out var q) || q.Count == 0) return;
                job = q.Dequeue();
                ActiveRuns[projectId] = ActiveRuns.GetValueOrDefault(projectId) + 1;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { job(); }
                finally
                {
                    lock (RunLock)
                    {
                        var left = ActiveRuns.GetValueOrDefault(projectId) - 1;
                        if (left <= 0) ActiveRuns.Remove(projectId); else ActiveRuns[projectId] = left;
                        ActiveScripts.Remove(projectId);
                    }
                    DrainQueue(projectId);
                }
            });
        }
    }

    private void ExecuteJob(ProjectDb entry, ScriptEntity script, string runId, List<string> tokens, List<string> paramArgs, string cmdHeader, string confirmNote)
    {
        var logFile = RunLogPath(entry, runId);
        try { File.WriteAllText(logFile, "", new UTF8Encoding(false)); } catch { }
        var firstAttempt = true;
        while (true)
        {
            var run = entry.TestRuns.FindById(runId);
            if (run == null) return;
            run.Status = "running"; entry.TestRuns.Update(run);
            var start = DateTime.UtcNow;
            var prefix = run.Output ?? "";
            if (firstAttempt) { AppendRunLog(logFile, prefix); firstAttempt = false; }
            var (exitCode, attemptOutput) = RunProcessOnce(entry, script, tokens, paramArgs, logFile);
            var text = prefix + attemptOutput;
            var maxKb = Math.Max(16, OutputMaxKb);
            if (text.Length > maxKb * 1024) text = text[..(maxKb * 1024)] + $"\n[输出已截断：超过 {maxKb}KB]";
            var attempt = run.Attempt;
            // 重试策略：failed 且退出码在白名单内且未达上限 → retrying 持锁等待重试
            var rp = JsonUtil.ParseObject(script.RetryPolicy);
            var maxAttempts = Math.Clamp(JsonUtil.GetInt(JsonUtil.ToElement(JsonUtil.Stringify(rp)), "max_attempts", 1), 1, 5);
            var retryOn = new List<int>();
            var rpEl = JsonUtil.Parse(script.RetryPolicy);
            if (rpEl.ValueKind == JsonValueKind.Object && rpEl.TryGetProperty("retry_on", out var roEl) && roEl.ValueKind == JsonValueKind.Array)
                foreach (var x in roEl.EnumerateArray()) if (x.TryGetInt32(out var n)) retryOn.Add(n);
            if (exitCode != 0 && retryOn.Contains(exitCode) && attempt < maxAttempts)
            {
                var backoff = Math.Clamp(JsonUtil.GetInt(JsonUtil.ToElement(JsonUtil.Stringify(rp)), "backoff_ms", 0), 0, 600000);
                run.Status = "retrying"; run.Attempt = attempt + 1; run.MaxAttempts = maxAttempts; run.ExitCode = exitCode; run.Output = text;
                entry.TestRuns.Update(run);
                Log.LogWarning("脚本 {ScriptId} 第 {Attempt} 次失败（exit {Exit}），{Backoff}ms 后重试", script.Id, attempt, exitCode, backoff);
                AppendRunLog(logFile, $"\n[第 {attempt + 1}/{maxAttempts} 次尝试]\n");
                Thread.Sleep(backoff);
                continue;
            }
            run = entry.TestRuns.FindById(runId)!;
            run.Status = exitCode == 0 ? "passed" : "failed";
            run.ExitCode = exitCode;
            run.Output = text;
            run.DurationMs = (int)(DateTime.UtcNow - start).TotalMilliseconds;
            run.FinishedAt = JsonUtil.Now();
            run.LogPath = logFile;
            run.MaxAttempts = maxAttempts;
            run.Summary = JsonUtil.Stringify(BuildSummary(entry, run));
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
            SendRunNotify(entry, script, run);
            CleanupOldLogs(entry.LogsDir);
            return;
        }
    }

    private (int ExitCode, string Output) RunProcessOnce(ProjectDb entry, ScriptEntity script, List<string> tokens, List<string> paramArgs, string logFile)
    {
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
        var output = new StringBuilder();
        var logGate = new object();
        try
        {
            using var proc = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("无法启动进程");
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) { lock (logGate) { output.AppendLine(e.Data); AppendRunLog(logFile, e.Data + "\n"); } } };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) { lock (logGate) { output.AppendLine(e.Data); AppendRunLog(logFile, e.Data + "\n"); } } };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            if (!proc.WaitForExit(Math.Max(1, script.Timeout) * 1000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                output.AppendLine($"\n[超时] 脚本执行超过 {script.Timeout} 秒，已终止进程树。");
                AppendRunLog(logFile, $"[超时] 脚本执行超过 {script.Timeout} 秒，已终止进程树。\n");
                exitCode = -2;
            }
            else
            {
                proc.WaitForExit(); // 确保异步输出事件全部送达
                exitCode = proc.ExitCode;
            }
        }
        catch (Exception ex)
        {
            output.AppendLine($"[执行失败] {ex.Message}");
            AppendRunLog(logFile, $"[执行失败] {ex.Message}\n");
            exitCode = -1;
        }
        var text = output.ToString();
        return (exitCode, text);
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
        TestRunEntity? baseline;
        if (baseMode == "last_success")
            baseline = entry.TestRuns.Find().Where(r => r.Id != runId && r.ScriptId == run.ScriptId && r.Status == "passed").OrderByDescending(r => r.StartedAt).FirstOrDefault();
        else if (baseMode == "prev")
            baseline = entry.TestRuns.Find().Where(r => r.Id != runId && r.ScriptId == run.ScriptId).OrderByDescending(r => r.StartedAt).FirstOrDefault();
        else
        {
            baseline = entry.TestRuns.FindById(baseMode);
            if (baseline == null) return Result<object>.Fail("base", "找不到对比基线").ToResponse();
        }
        if (baseline == null) return Result<object>.Fail("base", "找不到对比基线").ToResponse();
        var (baseEnv, targetEnv) = (JsonUtil.ParseObject(baseline.EnvFingerprint), JsonUtil.ParseObject(run.EnvFingerprint));
        var envDiff = new Dictionary<string, object>();
        foreach (var k in baseEnv.Keys.Union(targetEnv.Keys))
        {
            var b = JsonUtil.Stringify(baseEnv.GetValueOrDefault(k));
            var t = JsonUtil.Stringify(targetEnv.GetValueOrDefault(k));
            if (b != t) envDiff[k] = new object[] { b, t };
        }
        return new Dictionary<string, object>
        {
            ["success"] = true,
            ["data"] = new Dictionary<string, object>
            {
                ["base"] = new Dictionary<string, object> { ["id"] = baseline.Id, ["status"] = baseline.Status, ["duration_ms"] = baseline.DurationMs ?? 0, ["env"] = baseEnv },
                ["target"] = new Dictionary<string, object> { ["id"] = run.Id, ["status"] = run.Status, ["duration_ms"] = run.DurationMs ?? 0, ["env"] = targetEnv },
                ["duration_delta_ms"] = (run.DurationMs ?? 0) - (baseline.DurationMs ?? 0),
                ["exit_changed"] = baseline.ExitCode != run.ExitCode,
                ["status_changed"] = baseline.Status != run.Status,
                ["env_diff"] = envDiff,
                ["output_diff"] = DiffLines(baseline.Output ?? "", run.Output ?? ""),
            },
        };
    }

    private static readonly Regex AnsiRe = new(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);

    private static Dictionary<string, object> DiffLines(string baseText, string targetText)
    {
        var b = AnsiRe.Replace(baseText, "").Split('\n');
        var t = AnsiRe.Replace(targetText, "").Split('\n');
        int first = -1;
        var len = Math.Min(b.Length, t.Length);
        for (int i = 0; i < len; i++) if (b[i] != t[i]) { first = i; break; }
        if (first == -1 && b.Length != t.Length) first = len;
        var bSet = b.ToHashSet();
        var tSet = t.ToHashSet();
        return new Dictionary<string, object>
        {
            ["added"] = t.Where(l => !bSet.Contains(l)).Take(50).ToArray(),
            ["removed"] = b.Where(l => !tSet.Contains(l)).Take(50).ToArray(),
            ["first_divergence"] = first >= 0
                ? new Dictionary<string, object> { ["line"] = first + 1, ["base"] = first < b.Length ? b[first] : "", ["target"] = first < t.Length ? t[first] : "" }
                : null!,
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
