using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevBoard.Core;
using NanoHttp.Mcp.Transport;
using NanoHttp.Server;
using NanoHttp.Server.Http;

namespace DevBoard.Server;

public static class Program
{
    public static bool McpAllowRun;

    public static readonly HashSet<string> LoopbackHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "127.0.0.1", "localhost", "::1", "::ffff:127.0.0.1",
    };

    public static async Task Main(string[] args)
    {
        // 配置根目录：优先当前工作目录（含 appsettings.json 时，dotnet run 与发布产物都可直接读仓库根 appsettings.json），否则程序目录
        var cwd = Directory.GetCurrentDirectory();
        var baseDir = File.Exists(Path.Combine(cwd, "appsettings.json")) ? cwd : AppContext.BaseDirectory;
        var cfg = AppConfig.Load(baseDir);
        using var loggerFactory = AppLog.Configure(cfg, baseDir);
        var logger = loggerFactory.CreateLogger("DevBoard");
        var nanoLogger = loggerFactory.CreateLogger("NanoHttp");
        logger.LogInformation("dev-board 启动中：配置来自 {BaseDir}，日志级别 {LogLevel}，日志目录 {LogDir}", baseDir, cfg.LogLevel, cfg.LogDirectory);

        McpAllowRun = cfg.McpAllowRun;
        var port = cfg.Port;
        var host = cfg.Host;
        var token = cfg.Token;
        if (!cfg.LoopbackHosts.Contains(host) && string.IsNullOrEmpty(token))
        {
            logger.LogCritical("拒绝启动：Host={Host} 非本机地址时必须在 appsettings.json 的 Server.Token（或环境变量 DEVBOARD_TOKEN）配置访问令牌", host);
            Console.Error.WriteLine("[dev-board] 拒绝启动：Server.Host 非本机地址时必须在 appsettings.json 的 Server.Token（或环境变量 DEVBOARD_TOKEN）配置访问令牌（读写均需令牌鉴权）。");
            Environment.Exit(1);
        }

        // --stdio：同一个应用以纯 MCP stdio 模式启动（供 Claude Desktop / Cursor 配置），不监听 HTTP
        if (args.Contains("--stdio"))
        {
            using var stdioWs = new Workspace(cfg.DataDir);
            var stdioMgr = new Manager(stdioWs, loggerFactory.CreateLogger("DevBoard.Manager"));
            stdioMgr.ReconcileRunningRuns();
            logger.LogInformation("以 MCP stdio 模式启动，项目注册表 {DataDir}", stdioWs.DataDir);
            await new McpStdioTransport(McpTools.Build(stdioMgr, stdioWs)).RunAsync();
            logger.LogInformation("MCP stdio 传输已结束");
            return;
        }

        using var ws = new Workspace(cfg.DataDir);
        var mgr = new Manager(ws, loggerFactory.CreateLogger("DevBoard.Manager"));
        mgr.ReconcileRunningRuns();
        Manager.StartScheduleTick(mgr, cfg.ScheduleTickMs);
        Manager.OutputMaxKb = cfg.ScriptOutputMaxKb;
        Manager.RunConcurrency = cfg.ExecutionConcurrency;
        Workspace.ProjectDataDirName = cfg.ProjectDataDir;
        logger.LogInformation("项目注册表 {Registry}，已登记 {Count} 个项目", Path.Combine(ws.DataDir, "registry.db"), (int)ws.Projects.Count());

        await using var server = new NanoWebServer();
        server.Logger = nanoLogger;
        // NanoHttp 访问日志：走同一个 ILogger（NLog console+file），排除 /api/health，不记录查询串
        server.AccessLog.Enabled = true;
        server.AccessLog.IncludeQueryString = false;
        server.AccessLog.SlowRequestThreshold = TimeSpan.FromSeconds(1);
        server.UseCors();

        // MCP 与 REST 共用同一个 Manager / Workspace / 校验层：stdio 与 Streamable HTTP 双传输
        var mcp = McpTools.Build(mgr, ws);
        if (cfg.McpStdio)
        {
            _ = new McpStdioTransport(mcp).RunAsync();
            logger.LogInformation("MCP stdio 传输已同时启用");
        }
        new McpHttpTransport(mcp, new McpHttpOptions { Path = cfg.McpHttpPath }).Map(server);
        logger.LogInformation("MCP 47 工具已挂载至 {Path}", cfg.McpHttpPath);

        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (!Directory.Exists(wwwroot)) wwwroot = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
        server.UseStaticFiles("/", wwwroot, 60);

        // 统一安全/鉴权中间件：Host 白名单 + 可选令牌
        server.Use(async (req, res) =>
        {
            var reqHost = (req.Headers["Host"] ?? "").Split(':')[0].Trim();
            if (!string.IsNullOrEmpty(reqHost) && !LoopbackHosts.Contains(reqHost) && string.IsNullOrEmpty(token))
            {
                logger.LogWarning("拒绝非本机 Host 头：{Host}（远端 {Remote}）", reqHost, req.RemoteEndPoint);
                await res.WriteJsonAsync(JsonUtil.Stringify(new Dictionary<string, object> { ["success"] = false, ["message"] = "非本机 Host 头被拒绝：本服务仅允许本机访问" }), 403);
                return false;
            }
            if (!string.IsNullOrEmpty(token) && req.Path.StartsWith("/api", StringComparison.OrdinalIgnoreCase))
            {
                if (req.Method == "OPTIONS" || (req.Method == "GET" && req.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))) return true;
                var bearer = req.Headers["Authorization"] ?? "";
                if (bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) bearer = bearer[7..].Trim();
                var queryToken = req.GetQuery("token") ?? "";
                var cookieToken = ExtractCookie(req.Headers["Cookie"], "devboard_token");
                if (!FixedTimeEqualsAny(bearer, queryToken, cookieToken, token))
                {
                    logger.LogWarning("鉴权失败：{Method} {Path}（远端 {Remote}）", req.Method, req.Path, req.RemoteEndPoint);
                    await res.WriteJsonAsync(JsonUtil.Stringify(new Dictionary<string, object> { ["success"] = false, ["message"] = "需要有效的访问令牌（Authorization: Bearer <token>）" }), 401);
                    return false;
                }
                if (!string.IsNullOrEmpty(bearer) || !string.IsNullOrEmpty(queryToken))
                    res.SetHeader("Set-Cookie", $"devboard_token={Uri.EscapeDataString(token)}; Path=/; HttpOnly; SameSite=Strict; Max-Age=2592000");
            }
            return true;
        });

        server.OnUnhandledException((ex, req) => logger.LogError(ex, "未捕获异常：{Method} {Path}", req.Method, req.Path));
        ApiRoutes.Map(server, mgr, ws, cfg, logger);

        using var shutdown = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("\n[dev-board] 收到 Ctrl+C，正在停止服务…");
            logger.LogInformation("收到关闭信号");
            try { shutdown.Cancel(); } catch (ObjectDisposedException) { }
        };
        Console.CancelKeyPress += onCancel;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { shutdown.Cancel(); } catch (ObjectDisposedException) { }
        };

        server.Listen(host, port);
        await server.StartAsync();
        logger.LogInformation("dev-board (REST + MCP {McpPath} + NanoHttp + PicoDB) 已监听 http://{Host}:{Port}", cfg.McpHttpPath, host, port);

        try { await Task.Delay(Timeout.Infinite, shutdown.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            logger.LogInformation("dev-board 服务已停止");
        }
    }

    private static bool FixedTimeEqualsAny(params string[] values)
    {
        var expected = Encoding.UTF8.GetBytes(values[^1]);
        foreach (var v in values[..^1])
        {
            var got = Encoding.UTF8.GetBytes(v ?? "");
            if (got.Length == expected.Length && CryptographicOperations.FixedTimeEquals(got, expected)) return true;
        }
        return false;
    }

    private static string ExtractCookie(string? cookie, string name)
    {
        foreach (var part in (cookie ?? "").Split(';'))
        {
            var i = part.IndexOf('=');
            if (i > 0 && part[..i].Trim() == name)
            {
                try { return Uri.UnescapeDataString(part[(i + 1)..].Trim()); } catch { return ""; }
            }
        }
        return "";
    }
}
