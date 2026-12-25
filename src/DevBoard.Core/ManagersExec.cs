using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevBoard.Core.Entities;
using PicoDB;

namespace DevBoard.Core;

/// <summary>执行闭环增强：日志文件、结构化 summary、重试策略、失败通知、入站触发令牌、定时调度（对齐上游 P1–P4）。</summary>
public sealed partial class Manager
{
    private static int _notifyFailures;
    public static int NotifyFailureCount => Volatile.Read(ref _notifyFailures);
    private static int _scheduleTickStarted;

    // ─── 日志文件 ───
    public static string RunLogPath(ProjectDb entry, string runId) => Path.Combine(entry.LogsDir, runId + ".log");

    private static void AppendRunLog(string file, string text)
    {
        try { lock (RunLock) File.AppendAllText(file, text, new UTF8Encoding(false)); }
        catch { /* 日志写失败不阻塞执行 */ }
    }

    /// <summary>按字节游标读日志增量（SSE 用）。无日志文件时退回 DB output。</summary>
    public object GetExecutionLogChunk(string runId, int fromByte, string? projectId)
    {
        var (entry, err) = Locate<Dictionary<string, object>>("test_run", runId, projectId);
        if (err != null) return err.ToResponse();
        var run = entry!.TestRuns.FindById(runId)!;
        var abs = string.IsNullOrEmpty(run.LogPath) ? RunLogPath(entry, runId) : ResolveLogPath(entry, run.LogPath);
        byte[] bytes;
        if (abs != null && File.Exists(abs)) bytes = File.ReadAllBytes(abs);
        else bytes = Encoding.UTF8.GetBytes(run.Output ?? "");
        var from = Math.Max(0, Math.Min(fromByte, bytes.Length));
        var take = Math.Min(256 * 1024, bytes.Length - from);
        // 不在多字节 UTF-8 字符中间截断：回退到完整字符边界
        if (from + take < bytes.Length)
        {
            while (take > 0 && (bytes[from + take] & 0xC0) == 0x80) take--;
        }
        var textSlice = Encoding.UTF8.GetString(bytes, from, take);
        return new Dictionary<string, object>
        {
            ["success"] = true,
            ["data"] = new Dictionary<string, object>
            {
                ["text"] = textSlice, ["nextByte"] = from + take, ["totalBytes"] = bytes.Length, ["from"] = from,
            },
        };
    }

    private static string? ResolveLogPath(ProjectDb entry, string? logPath)
    {
        if (string.IsNullOrEmpty(logPath)) return null;
        if (Path.IsPathRooted(logPath)) return logPath;
        var rel = logPath.StartsWith(".dev-board/", StringComparison.Ordinal) ? logPath[".dev-board/".Length..] : logPath;
        return Path.Combine(entry.DataDir, rel);
    }

    // ─── 结构化摘要 ───
    private static Dictionary<string, object> BuildSummary(ProjectDb entry, TestRunEntity run)
    {
        var script = run.ScriptId != null ? entry.Scripts.FindById(run.ScriptId) : null;
        var plan = run.PlanId != null ? entry.Plans.FindById(run.PlanId) : null;
        var output = run.Output ?? "";
        var stdoutLines = output.Split('\n').Count(l => l.Trim().Length > 0 && !l.StartsWith("[script-snapshot]"));
        var label = run.Status switch { "passed" => "成功", "failed" => "失败", "error" => "错误", "skipped" => "已跳过", _ => run.Status };
        var oneLiner = $"脚本「{(string.IsNullOrEmpty(script?.Name) ? run.ScriptId ?? "未知" : script!.Name)}」" +
            (plan != null ? $"（计划「{plan.Title}」）" : "") + $"执行{label}，耗时 {(run.DurationMs ?? 0) / 1000.0:0.0}s，退出码 {run.ExitCode?.ToString() ?? "null"}，stdout {stdoutLines} 行";
        return new Dictionary<string, object>
        {
            ["run_id"] = run.Id,
            ["script"] = new Dictionary<string, object> { ["id"] = run.ScriptId ?? "", ["name"] = script?.Name ?? "" },
            ["project"] = new Dictionary<string, object> { ["id"] = entry.Project.Id, ["name"] = entry.Project.Name },
            ["status"] = run.Status,
            ["exit_code"] = run.ExitCode != null ? run.ExitCode!.Value : (object)"",
            ["duration_ms"] = run.DurationMs ?? 0,
            ["started_at"] = run.StartedAt,
            ["finished_at"] = run.FinishedAt ?? "",
            ["attempt"] = run.Attempt,
            ["max_attempts"] = run.MaxAttempts,
            ["trigger_source"] = run.TriggerSource,
            ["stdout_lines"] = stdoutLines,
            ["output_bytes"] = Encoding.UTF8.GetByteCount(output),
            ["truncated"] = output.Contains("[输出已截断"),
            ["log_url"] = string.IsNullOrEmpty(run.LogPath) ? "" : $"/api/test-runs/{run.Id}/log",
            ["one_liner"] = oneLiner,
        };
    }

    // ─── 失败通知（JSON Webhook，只 http/https） ───
    private static readonly HttpClient NotifyClient = new() { Timeout = TimeSpan.FromSeconds(10) };

    private void SendRunNotify(ProjectDb entry, ScriptEntity script, TestRunEntity run)
    {
        try
        {
            var cfg = JsonUtil.ParseObject(script.Notify);
            if (cfg.Count == 0) return;
            var enabled = cfg.GetValueOrDefault("enabled") is bool b && b;
            if (!enabled) return;
            var on = cfg.GetValueOrDefault("on")?.ToString() ?? "failure";
            if (on == "failure" && run.Status == "passed") return;
            if (on == "change")
            {
                var prev = entry.TestRuns.Find().Where(r => r.ScriptId == script.Id && r.Id != run.Id && r.Status is "passed" or "failed" or "error")
                    .OrderByDescending(r => r.StartedAt).FirstOrDefault();
                if (prev != null && prev.Status == run.Status) return;
            }
            var url = cfg.GetValueOrDefault("url")?.ToString() ?? "";
            if (!Regex.IsMatch(url, @"^https?://", RegexOptions.IgnoreCase)) return;
            var output = run.Output ?? "";
            var tail = output.Length > 4096 ? output[^4096..] : output;
            var payload = JsonUtil.Stringify(new Dictionary<string, object>
            {
                ["event"] = "run.finished",
                ["project"] = new Dictionary<string, object> { ["id"] = entry.Project.Id, ["name"] = entry.Project.Name },
                ["script"] = new Dictionary<string, object> { ["id"] = script.Id, ["name"] = script.Name },
                ["run"] = new Dictionary<string, object>
                {
                    ["id"] = run.Id, ["status"] = run.Status, ["exit_code"] = run.ExitCode ?? 0,
                    ["duration_ms"] = run.DurationMs ?? 0, ["attempt"] = run.Attempt, ["trigger_source"] = run.TriggerSource,
                },
                ["summary"] = BuildSummary(entry, run).GetValueOrDefault("one_liner")?.ToString() ?? "",
                ["tail"] = tail,
                ["links"] = new Dictionary<string, object> { ["detail"] = "/test-runs?run=" + run.Id },
            });
            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
                        using var res = await NotifyClient.SendAsync(req);
                        if (res.IsSuccessStatusCode) return;
                        if (attempt == 1) throw new InvalidOperationException("HTTP " + (int)res.StatusCode);
                    }
                    catch (Exception ex)
                    {
                        if (attempt == 0) { await Task.Delay(1000); continue; }
                        Interlocked.Increment(ref _notifyFailures);
                        try { File.AppendAllText(Path.Combine(entry.LogsDir, "notify.log"), $"[{JsonUtil.Now()}] 通知发送失败（2 次）：{ex.Message}\n"); } catch { }
                    }
                }
            });
        }
        catch { /* 通知失败不影响执行 */ }
    }

    // ─── 入站触发令牌（库内只存 hash，可过期/吊销，带幂等键与限流） ───
    private static readonly Dictionary<string, long> TriggerHits = new();
    private const int TriggerLimitMs = 60 * 1000;
    private const int TriggerTtlDays = 30;

    private static string HashTriggerToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public object RegisterTriggerToken(string? projectId, int? ttlDays)
    {
        if (string.IsNullOrEmpty(projectId) || Ws.GetProjectDb(projectId) == null) return Result<object>.Fail("project_id", "项目不存在").ToResponse();
        var entry = Ws.GetProjectDb(projectId)!;
        var token = "tb_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(18)).ToLowerInvariant();
        var days = Math.Clamp(ttlDays ?? TriggerTtlDays, 1, 365);
        var row = new TriggerTokenEntity
        {
            TokenHash = HashTriggerToken(token), ProjectId = projectId,
            CreatedAt = JsonUtil.Now(), ExpiresAt = DateTimeOffset.UtcNow.AddDays(days).ToString("O"),
        };
        entry.TriggerTokens.Insert(row);
        return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["token"] = token, ["expires_at"] = row.ExpiresAt } };
    }

    private (ProjectDb? Entry, TriggerTokenEntity? Row)? ResolveTriggerToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var hash = HashTriggerToken(token);
        foreach (var entry in Ws.ListProjectDbs())
        {
            var row = entry.TriggerTokens.FindById(hash);
            if (row == null) continue;
            if (!string.IsNullOrEmpty(row.RevokedAt)) return null;
            if (!string.IsNullOrEmpty(row.ExpiresAt) && string.CompareOrdinal(row.ExpiresAt, JsonUtil.Now()) <= 0) return null;
            return (entry, row);
        }
        return null;
    }

    public object RevokeTriggerToken(string? token, string? projectId)
    {
        var r = ResolveTriggerToken(token);
        if (r == null) return Result<object>.Fail("token", "触发令牌无效").ToResponse();
        if (!string.IsNullOrEmpty(projectId) && r.Value.Entry!.Project.Id != projectId) return Result<object>.Fail("project_id", "令牌不属于该项目").ToResponse();
        var row = r.Value.Row!;
        row.RevokedAt = JsonUtil.Now();
        r.Value.Entry!.TriggerTokens.Update(row);
        TriggerHits.Remove(row.TokenHash);
        return new Dictionary<string, object> { ["success"] = true, ["data"] = new Dictionary<string, object> { ["revoked"] = true } };
    }

    public object TriggerRun(string scriptId, string? token, string? idempotencyKey)
    {
        var r = ResolveTriggerToken(token);
        if (r == null) return Result<object>.Fail("token", "触发令牌无效").ToResponse();
        var (entry, row) = r.Value;
        var script = entry!.Scripts.FindById(scriptId);
        if (script == null) return Result<object>.Fail("script_id", "脚本不存在").ToResponse();
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            var dup = entry.TestRuns.Find(Query.Eq(TestRunEntityFields.ClientRequestId, idempotencyKey)).FirstOrDefault();
            if (dup != null) return new Dictionary<string, object> { ["success"] = true, ["data"] = SerializeRun(dup) };
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (TriggerHits)
        {
            if (TriggerHits.TryGetValue(row!.TokenHash, out var last) && now - last < TriggerLimitMs)
                return Result<object>.Fail("rate_limit", "触发过于频繁，请稍后再试").ToResponse();
            TriggerHits[row.TokenHash] = now;
        }
        var opts = new Dictionary<string, object?>
        {
            ["trigger_source"] = "webhook", ["trigger_actor"] = "webhook",
            ["idempotency_key"] = string.IsNullOrEmpty(idempotencyKey) ? null : idempotencyKey,
        };
        var run = RunScript(scriptId, JsonUtil.ToElement(JsonUtil.Stringify(opts)));
        return run.ToResponse();
    }

    // ─── 定时调度（5 字段 cron / every / daily） ───
    public static void StartScheduleTick(Manager m, int tickMs = 20000)
    {
        if (Interlocked.Exchange(ref _scheduleTickStarted, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { await Task.Delay(Math.Max(2000, tickMs)).ConfigureAwait(false); TickSchedules(m); }
                catch { /* 调度失败不终止 tick */ }
            }
        });
    }

    public static void TickSchedules(Manager m)
    {
        var now = DateTime.Now;
        var minuteKey = $"{now:yyyy-M-d} {now:HH}:{now.Minute:00}";
        foreach (var entry in m.Ws.ListProjectDbs())
        {
            foreach (var script in entry.Scripts.Find().ToList())
            {
                if (string.IsNullOrWhiteSpace(script.Schedule)) continue;
                if ((script.Gate ?? "none") == "confirm") continue; // 高风险脚本不接受无人值守定时触发
                var sched = ParseSchedule(script.Schedule);
                if (sched == null) continue;
                var state = entry.ScheduleStates.FindById(script.Id);
                if (state?.LastFiredMinute == minuteKey) continue;
                if (!ScheduleDue(sched.Value, now, state?.LastFiredMinute)) continue;
                var opts = new Dictionary<string, object?> { ["trigger_source"] = "schedule", ["confirm_note"] = "调度触发 " + sched.Value.Kind };
                var r = m.RunScript(script.Id, JsonUtil.ToElement(JsonUtil.Stringify(opts)));
                if (!r.Ok) continue;
                var row = state ?? new ScriptScheduleStateEntity { ScriptId = script.Id };
                row.LastFiredMinute = minuteKey;
                row.LastRunId = r.Data?.GetValueOrDefault("id")?.ToString() ?? "";
                if (state == null) entry.ScheduleStates.Insert(row); else entry.ScheduleStates.Update(row);
            }
        }
    }

    public readonly record struct ScheduleSpec(string Kind, int Minutes, int Hour, int Minute, string[] Fields);

    public static ScheduleSpec? ParseSchedule(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var kind = JsonUtil.GetStr(root, "kind") ?? "";
            if (kind == "every")
            {
                var mins = JsonUtil.GetInt(root, "minutes", 0);
                if (mins < 1 || mins > 1440) return null;
                return new ScheduleSpec("every", mins, 0, 0, Array.Empty<string>());
            }
            if (kind == "daily")
            {
                var at = JsonUtil.GetStr(root, "at") ?? "";
                var mm = Regex.Match(at, @"^(\d{1,2}):(\d{2})$");
                if (!mm.Success) return null;
                var h = int.Parse(mm.Groups[1].Value); var mi = int.Parse(mm.Groups[2].Value);
                if (h > 23 || mi > 59) return null;
                return new ScheduleSpec("daily", 0, h, mi, Array.Empty<string>());
            }
            if (kind == "cron")
            {
                var fields = (JsonUtil.GetStr(root, "expr") ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 5) return null;
                if (CronFieldValues(fields[0], 0, 59) == null || CronFieldValues(fields[1], 0, 23) == null
                    || CronFieldValues(fields[2], 1, 31) == null || CronFieldValues(fields[3], 1, 12) == null
                    || CronFieldValues(fields[4], 0, 7) == null) return null;
                return new ScheduleSpec("cron", 0, 0, 0, fields);
            }
            return null;
        }
        catch { return null; }
    }

    private static HashSet<int>? CronFieldValues(string field, int min, int max)
    {
        var vals = new HashSet<int>();
        foreach (var part in field.Split(','))
        {
            var seg = part.Split('/');
            var step = seg.Length == 2 ? (int.TryParse(seg[1], out var s) ? s : -1) : 1;
            if (step < 1) return null;
            string range = seg[0];
            int lo, hi;
            if (range == "*") { lo = min; hi = max; }
            else if (range.Contains('-'))
            {
                var ab = range.Split('-');
                if (ab.Length != 2 || !int.TryParse(ab[0], out lo) || !int.TryParse(ab[1], out hi)) return null;
            }
            else
            {
                if (!int.TryParse(range, out lo)) return null;
                hi = seg.Length == 2 ? max : lo;
            }
            if (lo < min || hi > max || lo > hi) return null;
            for (int v = lo; v <= hi; v += step) vals.Add(v);
        }
        return vals;
    }

    private static bool ScheduleDue(ScheduleSpec s, DateTime now, string? lastFiredMinute)
    {
        var key = $"{now:yyyy-M-d} {now:HH}:{now.Minute:00}";
        if (lastFiredMinute == key) return false;
        if (s.Kind == "every")
        {
            if (string.IsNullOrEmpty(lastFiredMinute)) return true;
            if (!DateTime.TryParseExact(lastFiredMinute, new[] { "yyyy-M-d H:mm", "yyyy-MM-dd HH:mm" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var last)) return true;
            return (now - last).TotalMinutes >= s.Minutes;
        }
        if (s.Kind == "daily") return now.Hour == s.Hour && now.Minute == s.Minute;
        if (s.Kind == "cron")
        {
            var mSet = CronFieldValues(s.Fields[0], 0, 59)!;
            var hSet = CronFieldValues(s.Fields[1], 0, 23)!;
            var domSet = CronFieldValues(s.Fields[2], 1, 31)!;
            var monSet = CronFieldValues(s.Fields[3], 1, 12)!;
            var dowSet = CronFieldValues(s.Fields[4], 0, 7)!;
            var dow = (int)now.DayOfWeek;
            var dowMatch = dowSet.Contains(dow) || (dow == 0 && dowSet.Contains(7));
            if (!mSet.Contains(now.Minute) || !hSet.Contains(now.Hour) || !monSet.Contains(now.Month)) return false;
            var domRestricted = s.Fields[2] != "*";
            var dowRestricted = s.Fields[4] != "*";
            if (domRestricted && dowRestricted) return domSet.Contains(now.Day) || dowMatch;
            return domSet.Contains(now.Day) && dowMatch;
        }
        return false;
    }
}
