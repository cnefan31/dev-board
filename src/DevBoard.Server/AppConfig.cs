using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NLog;
using NLog.Extensions.Logging;

namespace DevBoard.Server;

/// <summary>
/// 统一配置读取：根目录 appsettings.json（JSONC，允许 // 注释与末尾逗号）。
/// 优先级：环境变量（双下划线路径，如 Logging__LogLevel=Debug）> appsettings.Development.json > appsettings.json > 内置默认。
/// 也兼容旧的可单独覆盖文件 appsettings.local.json。
/// </summary>
public sealed class AppConfig
{
    // ── Server ──
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 5180;
    public string Token { get; init; } = "";
    public HashSet<string> LoopbackHosts { get; init; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "127.0.0.1", "localhost", "::1", "::ffff:127.0.0.1",
    };
    // ── Data ──
    public string DataDir { get; init; } = "data";
    public string ProjectDataDir { get; init; } = ".dev-board";
    // ── Security ──
    public int AttachmentMaxMb { get; init; } = 50;
    public int ScriptOutputMaxKb { get; init; } = 200;
    // ── Execution ──
    public int ExecutionConcurrency { get; init; } = 1;
    public int QueueTimeoutSec { get; init; } = 1800;
    /// <summary>定时调度 tick 间隔（毫秒），默认 20s。</summary>
    public int ScheduleTickMs { get; init; } = 20000;
    // ── Mcp ──
    public bool McpAllowRun { get; init; }
    public string McpHttpPath { get; init; } = "/mcp";
    public bool McpStdio { get; init; }
    // ── AI ──
    public string AiBaseUrl { get; init; } = "";
    public string AiApiKey { get; init; } = "";
    public string AiModel { get; init; } = "";
    /// <summary>appsettings.json 的实际路径（AI 模型列表所在的配置文件）。</summary>
    public string SettingsFile { get; init; } = "";
    public int AiTimeoutSec { get; init; } = 90;
    // ── Logging ──
    public string LogLevel { get; init; } = "Info";
    public string LogDirectory { get; init; } = "logs";
    public string NLogConfig { get; init; } = "";
    /// <summary>appsettings.json 的 NLog 节原始 JSON（targets + rules），为空时用内置默认 Console+File。</summary>
    public string NLogJson { get; init; } = "";

    public static AppConfig Load(string baseDir, string? explicitSettingsFile = null)
    {
        var configFile = Path.Combine(baseDir, "appsettings.json");
        var devFile = Path.Combine(baseDir, "appsettings.Development.json");
        var localFile = Path.Combine(baseDir, "appsettings.local.json");
        if (!File.Exists(configFile))
        {
            // 仓库根目录（源码运行 dotnet run 时）向上找一层
            var parent = Path.Combine(baseDir, "..", "..", "..", "..");
            if (File.Exists(Path.Combine(parent, "appsettings.json"))) configFile = Path.GetFullPath(Path.Combine(parent, "appsettings.json"));
        }

        try
        {
            var builder = new ConfigurationBuilder();
            if (File.Exists(configFile)) builder.AddJsonFile(configFile, optional: true, reloadOnChange: false);
            if (File.Exists(localFile)) builder.AddJsonFile(localFile, optional: true, reloadOnChange: false);
            if (File.Exists(devFile)) builder.AddJsonFile(devFile, optional: true, reloadOnChange: false);
            builder.AddEnvironmentVariables();
            var c = builder.Build();
            return FromConfiguration(c, Path.GetFullPath(configFile));
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine($"[dev-board] appsettings.json 解析失败：{ex.Message}");
            throw;
        }
    }

    private static AppConfig FromConfiguration(IConfiguration c, string settingsFile)
    {
        // 环境变量兼容旧名（HOST / PORT / DEVBOARD_TOKEN / DEVBOARD_DATA_DIR / DEVBOARD_LOG_LEVEL / DEVBOARD_LOG_DIR ...）
        string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
        string S(string key, string env, string fallback) => Env(env) ?? (c[key] is { Length: > 0 } v ? v : fallback);
        int I(string key, string env, int fallback) => int.TryParse(Env(env), out var n) ? n : (int.TryParse(c[key], out var cn) ? cn : fallback);
        bool B(string key, string env, bool fallback)
        {
            var e = Env(env);
            if (e != null) return e is "1" or "true" or "True" or "TRUE";
            return bool.TryParse(c[key], out var cb) ? cb : fallback;
        }

        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in (c["Server:LoopbackHosts"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) hosts.Add(h);
        if (hosts.Count == 0) { hosts.Add("127.0.0.1"); hosts.Add("localhost"); hosts.Add("::1"); hosts.Add("::ffff:127.0.0.1"); }

        return new AppConfig
        {
            SettingsFile = settingsFile,
            Host = S("Server:Host", "HOST", "127.0.0.1"),
            Port = I("Server:Port", "PORT", 5180),
            Token = S("Server:Token", "DEVBOARD_TOKEN", ""),
            LoopbackHosts = hosts,
            DataDir = S("Data:DataDir", "DEVBOARD_DATA_DIR", "data"),
            ProjectDataDir = c["Data:ProjectDataDir"] is { Length: > 0 } ppd ? ppd : ".dev-board",
            AttachmentMaxMb = I("Security:AttachmentMaxMb", "DEVBOARD_ATTACHMENT_MAX_MB", 50),
            ScriptOutputMaxKb = I("Security:ScriptOutputMaxKb", "DEVBOARD_SCRIPT_OUTPUT_MAX_KB", 200),
            ExecutionConcurrency = Math.Max(1, I("Execution:Concurrency", "DEVBOARD_RUN_CONCURRENCY", 1)),
            QueueTimeoutSec = Math.Max(1, I("Execution:QueueTimeoutSec", "DEVBOARD_RUN_QUEUE_TIMEOUT", 1800)),
            ScheduleTickMs = Math.Max(2000, I("Execution:ScheduleTickMs", "DEVBOARD_SCHED_TICK_MS", 20000)),
            McpAllowRun = B("Mcp:AllowRun", "DEVBOARD_MCP_ALLOW_RUN", false),
            McpHttpPath = c["Mcp:HttpPath"] is { Length: > 0 } hp ? hp : "/mcp",
            McpStdio = B("Mcp:Stdio", "DEVBOARD_MCP_STDIO", false),
            AiBaseUrl = S("AI:BaseUrl", "DEVBOARD_AI_BASE_URL", ""),
            AiApiKey = S("AI:ApiKey", "DEVBOARD_AI_API_KEY", ""),
            AiModel = S("AI:Model", "DEVBOARD_AI_MODEL", ""),
            AiTimeoutSec = Math.Max(5, I("AI:TimeoutSec", "DEVBOARD_AI_TIMEOUT", 90)),
            LogLevel = S("Logging:LogLevel", "DEVBOARD_LOG_LEVEL", "Info"),
            LogDirectory = S("Logging:Directory", "DEVBOARD_LOG_DIR", "logs"),
            NLogConfig = c["Logging:NLogConfig"] is { Length: > 0 } nc ? nc : "",
            NLogJson = SerializeSection(c.GetSection("NLog")),
        };
    }

    /// <summary>把 IConfiguration 的 NLog 节手工序列化回 JSON（AOT 安全，不用反射序列化）。</summary>
    private static string SerializeSection(IConfigurationSection section)
    {
        var children = section.GetChildren().ToList();
        return children.Count == 0 ? "" : WriteNode(children).Json;
    }
    private static (string Json, bool IsArray) WriteNode(List<IConfigurationSection> children)
    {
        if (children.All(c => int.TryParse(c.Key, out _)))
            return ("[" + string.Join(",", children.OrderBy(c => int.Parse(c.Key)).Select(c => WriteChild(c))) + "]", true);
        return ("{" + string.Join(",", children.Select(c => Q(c.Key) + ":" + WriteChild(c))) + "}", false);
    }
    private static string WriteChild(IConfigurationSection c)
    {
        var kids = c.GetChildren().ToList();
        if (kids.Count == 0) return Q(c.Value ?? "");
        return WriteNode(kids).Json;
    }
    private static string Q(string v)
    {
        var sb = new System.Text.StringBuilder("\"");
        foreach (var ch in v)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(ch); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}

/// <summary>ILogger + NLog 初始化：targets / rules 来自 appsettings.json 的 NLog 节（或可选外部 nlog.config），目录与级别来自 Logging 节。</summary>
public static class AppLog
{
    /// <summary>把 appsettings.json 的 NLog 节（targets/rules/variables）转成 NLog XML。</summary>
    private static string BuildNLogXml(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        var sb = new System.Text.StringBuilder("<nlog>");
        if (root.TryGetProperty("targets", out var targets) && targets.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            sb.Append("<targets>");
            foreach (var t in targets.EnumerateObject())
            {
                sb.Append($"<target name=\"{Esc(t.Name)}\"");
                bool first = true;
                if (t.Value.ValueKind == System.Text.Json.JsonValueKind.Object)
                    foreach (var a in t.Value.EnumerateObject())
                    {
                        if (a.Name == "type") { sb.Append($" xsi:type=\"{Esc(a.Value.ToString())}\""); first = false; continue; }
                        sb.Append($" {Esc(a.Name)}=\"{Esc(a.Value.ToString())}\"");
                    }
                if (first) sb.Append(" xsi:type=\"Console\"");
                sb.Append(" />");
            }
            sb.Append("</targets>");
        }
        if (root.TryGetProperty("rules", out var rules) && rules.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            sb.Append("<rules>");
            foreach (var r in rules.EnumerateArray())
            {
                if (r.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                sb.Append("<logger");
                foreach (var a in r.EnumerateObject()) sb.Append($" {Esc(a.Name)}=\"{Esc(a.Value.ToString())}\"");
                sb.Append(" />");
            }
            sb.Append("</rules>");
        }
        sb.Append("</nlog>");
        return sb.ToString();
    }
    private static string Esc(string s) => System.Security.SecurityElement.Escape(s) ?? "";

    public static ILoggerFactory Configure(AppConfig cfg, string baseDir)
    {
        var logDir = Path.IsPathRooted(cfg.LogDirectory) ? cfg.LogDirectory : Path.Combine(baseDir, cfg.LogDirectory);
        Directory.CreateDirectory(logDir);

        // 优先：Logging:NLogConfig 指向的外部 nlog.config；其次：appsettings.json 的 NLog 节；最后：内置默认 Console+File
        string? nlogXml = null;
        if (!string.IsNullOrEmpty(cfg.NLogConfig))
        {
            var configPath = Path.Combine(baseDir, cfg.NLogConfig);
            if (!File.Exists(configPath)) configPath = Path.Combine(AppContext.BaseDirectory, cfg.NLogConfig);
            if (File.Exists(configPath)) nlogXml = File.ReadAllText(configPath);
        }
        if (nlogXml == null && !string.IsNullOrEmpty(cfg.NLogJson)) nlogXml = BuildNLogXml(cfg.NLogJson);
        if (nlogXml == null)
            nlogXml = $"<nlog autoReload=\"false\"><targets><target name=\"console\" xsi:type=\"Console\" layout=\"${{level:uppercase=true}}: ${{message}}\" /><target name=\"file\" xsi:type=\"File\" fileName=\"${{logDirectory}}/dev-board-${{shortdate}}.log\" layout=\"${{longdate}}|${{level:uppercase=true}}|${{logger}}|${{message}}\" encoding=\"utf-8\" archiveEvery=\"Day\" maxArchiveFiles=\"7\" createDirs=\"true\" /></targets><rules><logger name=\"*\" minLevel=\"${{minLevel}}\" writeTo=\"console,file\" /></rules></nlog>";
        nlogXml = nlogXml.Replace("autoReload=\"true\"", "autoReload=\"false\"")
            .Replace("${var:logDirectory}", logDir).Replace("${var:minLevel}", cfg.LogLevel)
            .Replace("${logDirectory}", logDir).Replace("${minLevel}", cfg.LogLevel);
        if (Environment.GetEnvironmentVariable("DEVBOARD_NLOG_INTERNAL") == "1")
            nlogXml = nlogXml.Replace("internalLogLevel=\"Off\"", $"internalLogLevel=\"Debug\" internalLogFile=\"{Path.Combine(logDir, "nlog-internal.log")}\"");
        var tmp = Path.Combine(logDir, ".nlog-effective.config");
        File.WriteAllText(tmp, nlogXml.Replace("<nlog ", "<nlog xmlns=\"http://www.nlog-project.org/schemas/NLog.xsd\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" internalLogLevel=\"Off\" throwExceptions=\"false\" "));
        LogManager.Configuration = new NLog.Config.XmlLoggingConfiguration(tmp, LogManager.LogFactory);

        LogManager.Configuration.Variables["logDirectory"] = logDir;
        LogManager.Configuration.Variables["minLevel"] = cfg.LogLevel;
        LogManager.ReconfigExistingLoggers();

        var minMsLog = cfg.LogLevel.ToLowerInvariant() switch
        {
            "trace" => Microsoft.Extensions.Logging.LogLevel.Trace,
            "debug" => Microsoft.Extensions.Logging.LogLevel.Debug,
            "warn" or "warning" => Microsoft.Extensions.Logging.LogLevel.Warning,
            "error" => Microsoft.Extensions.Logging.LogLevel.Error,
            "fatal" or "critical" => Microsoft.Extensions.Logging.LogLevel.Critical,
            "off" or "none" => Microsoft.Extensions.Logging.LogLevel.None,
            _ => Microsoft.Extensions.Logging.LogLevel.Information,
        };
        return LoggerFactory.Create(builder =>
        {
            builder.ClearProviders();
            builder.SetMinimumLevel(minMsLog);
            builder.AddNLog(LogManager.Configuration);
        });
    }
}
