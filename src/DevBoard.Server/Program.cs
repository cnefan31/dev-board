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
    public static readonly HashSet<string> LoopbackHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "127.0.0.1", "localhost", "::1", "::ffff:127.0.0.1",
    };

    public static async Task Main(string[] args)
    {
        var port = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var p) ? p : 5180;
        var host = Environment.GetEnvironmentVariable("HOST") ?? "127.0.0.1";
        var token = Environment.GetEnvironmentVariable("DEVBOARD_TOKEN") ?? "";
        if (!LoopbackHosts.Contains(host) && string.IsNullOrEmpty(token))
        {
            Console.Error.WriteLine("[dev-board] 拒绝启动：HOST 非本机地址时必须设置 DEVBOARD_TOKEN 环境变量（读写均需令牌鉴权）。");
            Environment.Exit(1);
        }

        // --stdio：同一个应用以纯 MCP stdio 模式启动（供 Claude Desktop / Cursor 配置），不监听 HTTP
        if (args.Contains("--stdio"))
        {
            using var stdioWs = new Workspace();
            var stdioMgr = new Manager(stdioWs);
            stdioMgr.ReconcileRunningRuns();
            await new McpStdioTransport(McpTools.Build(stdioMgr, stdioWs)).RunAsync();
            return;
        }

        using var ws = new Workspace();
        var mgr = new Manager(ws);
        mgr.ReconcileRunningRuns();

        await using var server = new NanoWebServer();
        server.AccessLog.Enabled = false;
        server.UseCors();

        // MCP 与 REST 共用同一个 Manager / Workspace / 校验层：stdio 与 Streamable HTTP 双传输
        var mcp = McpTools.Build(mgr, ws);
        if (Environment.GetEnvironmentVariable("DEVBOARD_MCP_STDIO") == "1")
            _ = new McpStdioTransport(mcp).RunAsync();
        new McpHttpTransport(mcp, new McpHttpOptions { Path = "/mcp" }).Map(server);

        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (!Directory.Exists(wwwroot)) wwwroot = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
        server.UseStaticFiles("/", wwwroot, 60);

        // 统一安全/鉴权中间件：Host 白名单 + 可选令牌
        server.Use(async (req, res) =>
        {
            var reqHost = (req.Headers["Host"] ?? "").Split(':')[0].Trim();
            if (!string.IsNullOrEmpty(reqHost) && !LoopbackHosts.Contains(reqHost) && string.IsNullOrEmpty(token))
            {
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
                    await res.WriteJsonAsync(JsonUtil.Stringify(new Dictionary<string, object> { ["success"] = false, ["message"] = "需要有效的访问令牌（Authorization: Bearer <token>）" }), 401);
                    return false;
                }
                if (!string.IsNullOrEmpty(bearer) || !string.IsNullOrEmpty(queryToken))
                    res.SetHeader("Set-Cookie", $"devboard_token={Uri.EscapeDataString(token)}; Path=/; HttpOnly; SameSite=Strict; Max-Age=2592000");
            }
            return true;
        });

        server.OnUnhandledException((ex, req) => Console.Error.WriteLine($"[server error] {req.Method} {req.Path}: {ex}"));
        ApiRoutes.Map(server, mgr, ws, token);

        using var shutdown = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("\n[dev-board] 收到 Ctrl+C，正在停止服务…");
            try { shutdown.Cancel(); } catch (ObjectDisposedException) { }
        };
        Console.CancelKeyPress += onCancel;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { shutdown.Cancel(); } catch (ObjectDisposedException) { }
        };

        server.Listen(host, port);
        await server.StartAsync();
        Console.WriteLine($"dev-board (REST + MCP /mcp + stdio + NanoHttp + PicoDB) listening on http://{host}:{port}");

        try { await Task.Delay(Timeout.Infinite, shutdown.Token); }
        catch (OperationCanceledException) { }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            Console.WriteLine("[dev-board] 服务已停止");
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
