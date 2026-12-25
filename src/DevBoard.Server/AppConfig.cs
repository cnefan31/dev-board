using System.Text;
using System.Text.Json;
using NLog;
using NLog.Extensions.Logging;
using Microsoft.Extensions.Logging;

namespace DevBoard.Server;

/// <summary>JSONC 默认配置（支持 // 注释与末尾逗号），环境变量优先。</summary>
public sealed class AppConfig
{
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 5180;
    public string Token { get; init; } = "";
    public string DataDir { get; init; } = "data";
    public string ProjectDataDir { get; init; } = ".dev-board";
    public string LogLevel { get; init; } = "Info";
    public string LogDirectory { get; init; } = "logs";
    public string NLogConfig { get; init; } = "nlog.config";
    public bool McpAllowRun { get; init; } = false;
    public string McpHttpPath { get; init; } = "/mcp";
    public bool McpStdio { get; init; } = false;
    public string AiBaseUrl { get; init; } = "";
    public string AiApiKey { get; init; } = "";
    public string AiModel { get; init; } = "";
    public string AiConfigFile { get; init; } = "config/ai-config.json";
    public int AttachmentMaxMb { get; init; } = 50;
    public int ScriptOutputMaxKb { get; init; } = 200;
    public int ExecutionConcurrency { get; init; } = 1;
    public int QueueTimeoutSec { get; init; } = 1800;
    public HashSet<string> LoopbackHosts { get; init; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "127.0.0.1", "localhost", "::1", "::ffff:127.0.0.1",
    };

    public static AppConfig Load(string baseDir)
    {
        var file = FindConfigFile(baseDir);
        var root = file != null ? JsonDocument.Parse(StripJsonComments(File.ReadAllText(file)), new JsonDocumentOptions { AllowTrailingCommas = true }).RootElement : default;

        string? Str(string section, string key, string? env = null)
        {
            var v = env != null ? Environment.GetEnvironmentVariable(env) : null;
            if (!string.IsNullOrEmpty(v)) return v;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(section, out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String)
                return p.GetString();
            return null;
        }
        int? Int(string section, string key, string? env = null)
        {
            var v = env != null ? Environment.GetEnvironmentVariable(env) : null;
            if (!string.IsNullOrEmpty(v) && int.TryParse(v, out var n)) return n;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(section, out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var pn)) return pn;
            return null;
        }
        bool? Bool(string section, string key, string? env = null)
        {
            var v = env != null ? Environment.GetEnvironmentVariable(env) : null;
            if (!string.IsNullOrEmpty(v) && bool.TryParse(v, out var b)) return b;
            if (v == "1") return true;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(section, out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(key, out var p) && (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False))
                return p.GetBoolean();
            return null;
        }
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("security", out var sec) && sec.TryGetProperty("loopback_hosts", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var h in arr.EnumerateArray()) if (h.ValueKind == JsonValueKind.String) hosts.Add(h.GetString()!);
        if (hosts.Count == 0) { hosts.Add("127.0.0.1"); hosts.Add("localhost"); hosts.Add("::1"); hosts.Add("::ffff:127.0.0.1"); }

        return new AppConfig
        {
            Host = Str("server", "host", "HOST") ?? "127.0.0.1",
            Port = Int("server", "port", "PORT") ?? 5180,
            Token = Str("server", "token", "DEVBOARD_TOKEN") ?? "",
            DataDir = Str("data", "data_dir", "DEVBOARD_DATA_DIR") ?? "data",
            LogLevel = Str("logging", "min_level", "DEVBOARD_LOG_LEVEL") ?? "Info",
            LogDirectory = Str("logging", "directory", "DEVBOARD_LOG_DIR") ?? "logs",
            NLogConfig = Str("logging", "nlog_config") ?? "nlog.config",
            McpAllowRun = Bool("mcp", "allow_run", "DEVBOARD_MCP_ALLOW_RUN") ?? false,
            McpHttpPath = Str("mcp", "http_path") ?? "/mcp",
            McpStdio = Bool("mcp", "stdio", "DEVBOARD_MCP_STDIO") ?? false,
            AiBaseUrl = Str("ai", "base_url", "DEVBOARD_AI_BASE_URL") ?? "",
            AiApiKey = Str("ai", "api_key", "DEVBOARD_AI_API_KEY") ?? "",
            AiModel = Str("ai", "model", "DEVBOARD_AI_MODEL") ?? "",
            AiConfigFile = Str("ai", "config_file") ?? "config/ai-config.json",
            AttachmentMaxMb = Int("security", "attachment_max_mb") ?? 50,
            ScriptOutputMaxKb = Int("security", "script_output_max_kb") ?? 200,
            ExecutionConcurrency = Int("execution", "concurrency") ?? 1,
            QueueTimeoutSec = Int("execution", "queue_timeout_sec") ?? 1800,
            LoopbackHosts = hosts,
        };
    }

    private static string? FindConfigFile(string baseDir)
    {
        foreach (var name in new[] { "dev-board.local.json", "config/dev-board.local.json", "config/dev-board.json", "dev-board.json" })
        {
            var p = Path.Combine(baseDir, name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>去掉 // 行注释（不误伤字符串内的 //）与 /* */ 块注释。</summary>
    private static string StripJsonComments(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool inString = false, escape = false, lineComment = false, blockComment = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i], next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (lineComment) { if (c == '\n') { lineComment = false; sb.Append(c); } continue; }
            if (blockComment) { if (c == '*' && next == '/') { blockComment = false; i++; } continue; }
            if (inString)
            {
                sb.Append(c);
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; sb.Append(c); continue; }
            if (c == '/' && next == '/') { lineComment = true; i++; continue; }
            if (c == '/' && next == '*') { blockComment = true; i++; continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }
}

/// <summary>ILogger + NLog 初始化：从 nlog.config 读取目标与格式，变量由 AppConfig 覆盖。</summary>
public static class AppLog
{
    public static ILoggerFactory Configure(AppConfig cfg, string baseDir)
    {
        var configPath = Path.Combine(baseDir, cfg.NLogConfig);
        if (!File.Exists(configPath)) configPath = Path.Combine(AppContext.BaseDirectory, cfg.NLogConfig);
        var logDir = Path.IsPathRooted(cfg.LogDirectory) ? cfg.LogDirectory : Path.Combine(baseDir, cfg.LogDirectory);
        Directory.CreateDirectory(logDir);

        var nlogXml = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
        if (nlogXml != null && Environment.GetEnvironmentVariable("DEVBOARD_NLOG_INTERNAL") == "1")
            nlogXml = nlogXml.Replace("internalLogLevel=\"Off\"", $"internalLogLevel=\"Debug\" internalLogFile=\"{Path.Combine(logDir, "nlog-internal.log")}\"");
        if (nlogXml != null)
        {
            var tmp = Path.Combine(logDir, ".nlog-effective.config");
            File.WriteAllText(tmp, nlogXml.Replace("autoReload=\"true\"", "autoReload=\"false\"")
                .Replace("${var:logDirectory}", logDir).Replace("${var:minLevel}", cfg.LogLevel));
            LogManager.Configuration = new NLog.Config.XmlLoggingConfiguration(tmp, LogManager.LogFactory);
        }
        else
            LogManager.Configuration = new NLog.Config.LoggingConfiguration();

        LogManager.Configuration.Variables["logDirectory"] = logDir;
        LogManager.Configuration.Variables["minLevel"] = cfg.LogLevel;
        // 变量在首次日志写入时解析，先触发一次配置生效以便 ${var:...} 从变量表取值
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
