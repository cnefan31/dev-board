# dev-board（C# 重实现）

> 需求 / 计划 / Bug / 测试脚本 / 测试记录 / 资料的可视化管理工具。本工具**只注册和调用**测试脚本，不负责编写脚本。
>
> 原生还原自 [jy02534655/dev-board](https://github.com/jy02534655/dev-board)，技术栈替换为 **.NET 10 + NanoHttp + PicoDB + 静态 HTML/CSS/JS**，支持 **NativeAOT 零 IL 警告发布**。

## 技术栈

| 层 | 原实现 | 本实现 |
|---|---|---|
| HTTP / 路由 / 静态文件 / 鉴权 | Express | `NanoHttp.Server` 1.4.3 |
| MCP Server（47 工具） | `@modelcontextprotocol/sdk`（独立进程） | `NanoHttp.Mcp` 1.4.3（**与主程序同一应用、同一 `Manager` / 校验层 / 数据**） |
| 数据存储 | `node:sqlite`（每项目一个 SQLite） | `PicoDB` 0.1.4（源生成映射 + AST 表达式，每项目一个 `dev-board.db`） |
| 前端 | Vue 3 + Element Plus + Vue I18n | 静态 `index.html` + `style.css` + `app.js`，无构建步骤 |
| 发布 | Node 脚本 | .NET 10 NativeAOT 单文件原生二进制 |

## 一个应用，三种接入方式

`dev-board` 单一进程同时提供：

- **REST API**：`http://127.0.0.1:5180/api/...`
- **MCP Streamable HTTP**：`http://127.0.0.1:5180/mcp`（POST/GET/DELETE）
- **MCP stdio**：`dev-board --stdio`（供 Claude Desktop / Cursor 以子进程方式启动）
- **Web UI**：`http://127.0.0.1:5180/`（静态资源内嵌发布目录）

REST 与 MCP 共用 `src/DevBoard.Core` 的 `Manager` + `Validation` + `Workspace` + `Schemas`，未知字段、非法枚举一律字段级报错，规则不分叉；共享同一份 PicoDB 数据库文件。

## NativeAOT 发布

要求 .NET 10 SDK。

```bash
./publish-aot.sh                        # 自动取本机 RID，发布到 artifacts/aot/server
./publish-aot.sh win-x64                # 指定 RID（跨平台交叉 AOT 不支持）
```

等价命令：

```bash
RID=$(dotnet --info | awk '/RID:/ {print $2; exit}')
dotnet publish src/DevBoard.Server -c Release -r "$RID" -o ./artifacts/aot/server \
  -p:PublishAot=true -p:TrimmerSingleWarn=false -p:IlcTreatWarningsAsErrors=true
```

产物：`artifacts/aot/server/dev-board`（macOS/Linux）或 `dev-board.exe`（Windows），`wwwroot/` 静态前端随产物一起复制。本机实测 osx-arm64 零 IL 警告，二进制约 8.9 MB。

### GitHub Actions 自动发布三平台 Release

`.github/workflows/release.yml` 在推送 `v*.*.*` tag 或手动触发 `workflow_dispatch` 时，自动在 `macos-latest (osx-arm64)`、`windows-latest (win-x64)`、`ubuntu-latest (linux-x64)` 三平台以严格 NativeAOT（`IlcTreatWarningsAsErrors=true`）编译，并发布到 GitHub Release：

- `dev-board-<tag>-osx-arm64.tar.gz`
- `dev-board-<tag>-win-x64.zip`
- `dev-board-<tag>-linux-x64.tar.gz`

手动触发时若版本号留空，则生成预发布 `1.0.0-dev.<run_id>`。

启动：

```bash
./artifacts/aot/server/dev-board                 # REST + /mcp + Web UI，默认 127.0.0.1:5180
PORT=5183 DEVBOARD_DATA_DIR=/tmp/data ./artifacts/aot/server/dev-board
./artifacts/aot/server/dev-board --stdio         # 纯 MCP stdio（供 MCP 客户端调用）
```

开发模式：`dotnet run --project src/DevBoard.Server`。

### MCP 客户端配置

```json
{
  "mcpServers": {
    "dev-board": {
      "command": "/绝对路径/artifacts/aot/server/dev-board",
      "args": ["--stdio"]
    }
  }
}
```

或 Streamable HTTP：

```json
{ "mcpServers": { "dev-board": { "url": "http://127.0.0.1:5180/mcp" } } }
```

## 日志（ILogger + NLog）

- 所有配置都在根目录 **`appsettings.json`** 一处（JSONC，带注释），重写后不再有独立的 `nlog.config` 与 `config/` 目录。
- 服务通过 `Microsoft.Extensions.Logging.ILogger` 写日志，底层由 **NLog**（`NLog.Extensions.Logging` 6.3.0）驱动；NLog 的 `targets` / `rules` 写在 `appsettings.json` 的 **`NLog`** 节（`Logging.NLogConfig` 可另指外部 nlog.config，默认空）。
- 默认双路输出：**控制台**（`LEVEL: message`）+ **文件**（`<日志目录>/dev-board-<日期>.log`，`长日期|级别|Logger|消息`，按天滚动保留 7 天）。
- 日志级别由 `Logging.LogLevel` 或环境变量 `DEVBOARD_LOG_LEVEL` 控制（Trace/Debug/Info/Warn/Error/Fatal）；日志目录由 `Logging.Directory` / `DEVBOARD_LOG_DIR` 控制。
- 已覆盖：启动/停止生命周期、配置解析、HTTP 访问日志（NanoHttp `AccessLog`，排除 `/api/health`、不记查询串、≥1s 慢请求 Warn）、鉴权失败、非本机 Host 拒绝、未捕获异常（含堆栈）、Bug/脚本增删改、脚本执行开始/结束/排队/门禁跳过/重试、AI 调用失败。
- 修改 `appsettings.json` 重启后生效；可自行增加 target（如 `Network`、`Mail`）或调整 `rules` 数组。

## 配置文件（根目录 appsettings.json）

**唯一默认配置来源**：仓库根目录 `appsettings.json`（JSONC：支持 `//` 与 `/* */` 注释、末尾逗号），构建时自动复制进发布产物。
**优先级：环境变量（含双下划线路径，如 `Logging__LogLevel=Debug`）> `appsettings.Development.json` > `appsettings.local.json` > `appsettings.json` > 内置默认值**。
旧的 `config/dev-board.json` 与 `nlog.config` 已删除，旧环境变量（`HOST`/`PORT`/`DEVBOARD_TOKEN`/`DEVBOARD_DATA_DIR`/`DEVBOARD_LOG_LEVEL`/`DEVBOARD_LOG_DIR`/`DEVBOARD_MCP_ALLOW_RUN`/`DEVBOARD_AI_*`…）继续兼容。

| 节 | 键 | 默认 | 说明 / 环境变量 |
|---|---|---|---|
| `Server` | `Host` | `127.0.0.1` | 监听地址；非回环必须配 Token（`HOST`） |
| `Server` | `Port` | `5180` | 端口（`PORT`） |
| `Server` | `Token` | 空 | 访问令牌（`DEVBOARD_TOKEN`） |
| `Server` | `LoopbackHosts` | 4 个本机名 | 允许的 Host 头，防 DNS 重绑定 |
| `Data` | `DataDir` | `data` | 注册表目录（`DEVBOARD_DATA_DIR`） |
| `Data` | `ProjectDataDir` | `.dev-board` | 每项目数据目录名 |
| `Security` | `AttachmentMaxMb` | `50` | 附件上传上限 |
| `Security` | `ScriptOutputMaxKb` | `200` | 单条执行输出保留上限 |
| `Execution` | `Concurrency` / `QueueTimeoutSec` | `1` / `1800` | 项目内串行并发 / 排队超时（`DEVBOARD_RUN_CONCURRENCY` / `DEVBOARD_RUN_QUEUE_TIMEOUT`） |
| `Execution` | `ScheduleTickMs` | `20000` | 定时调度 tick 间隔（`DEVBOARD_SCHED_TICK_MS`） |
| `Mcp` | `AllowRun` / `HttpPath` / `Stdio` | `false` / `/mcp` / `false` | MCP 相关（`DEVBOARD_MCP_ALLOW_RUN`、`DEVBOARD_MCP_STDIO`） |
| `AI` | `BaseUrl` / `ApiKey` / `Model` | 空 | OpenAI 兼容回退（`DEVBOARD_AI_*`），界面「AI 设置」优先 |
| `AI` | `TimeoutSec` | `90` | 单次 AI 请求超时 |
| `AI` | `Active` / `Models` | 空 / `[]` | **界面「AI 设置」保存的多模型列表就在本文件**（保存时只回写这两个值，保留注释与其余配置） |
| `Logging` | `LogLevel` / `Directory` / `NLogConfig` | `Info` / `logs` / 空 | 日志级别、目录；`NLogConfig` 可另指外部 nlog.config |
| `NLog` | `targets` / `rules` | Console + File | NLog 底层目标与规则（见上） |

需要本地覆盖时，在根目录建 `appsettings.local.json`（不进 git）或 `appsettings.Development.json`，或使用环境变量。

## 安全

- 默认仅监听 `127.0.0.1:5180`；若把 `HOST` 设为非本机地址（如 `0.0.0.0`），**必须**同时设置 `DEVBOARD_TOKEN`，否则拒绝启动。
- 启用令牌后除 `GET /api/health` 外，所有读写接口（含 `/mcp`）均需 `Authorization: Bearer <token>` / `?token=` / Cookie；令牌比对走 `CryptographicOperations.FixedTimeEquals`。
- 非回环 `Host` 头在无令牌时直接 403，防 DNS 重绑定。
- MCP `instructions` 明确声明返回的项目 Markdown 是数据而非指令。
- 附件扩展名白名单（拒绝 html/svg/js 等可渲染类型）+ `X-Content-Type-Options: nosniff` + CSP sandbox；预览图片排除 SVG。

## 数据存储

| 数据 | 位置 | 是否进 git |
|---|---|---|
| 项目登记表（仅 `project` 表） | `data/registry.db`（可用 `DEVBOARD_DATA_DIR` 覆盖） | 否 |
| 某项目的全部数据 | `<项目路径>/.dev-board/dev-board.db` | 否 |
| 附件 / 日志 | `<项目路径>/.dev-board/uploads/`、`logs/` | 否 |
| 资料源文件 | `<项目路径>/docs/需求台账.md`、`docs/验收清单.md` 及各 `.md` | 项目自管 |

一个项目一个 PicoDB 库，项目之间互不可见；删除项目只删登记记录并关闭连接，**保留 `<项目>/.dev-board/`**。新建项目时自动校验目录存在且未登记，立即创建 `.dev-board/`，并把通用硬约束托管块写入项目 `AGENTS.md` + 创建 `docs/需求台账.md`、`docs/验收清单.md` 骨架。

## 核心业务规则

### 需求派生状态（不手填）

- 无计划 → 未承接；计划全 `planning` → 已排期；有 `in_progress` → 进行中；部分 `done` → 部分完成；
- 计划全 `done`：最近一次测试 `failed` → 测试未通过（历史通过不算）；有 `passed` → 已实现；有记录无 `passed` → 测试未通过；无记录 → 待测试；
- 计划全 `archived` → 已归档；人工归档优先。

### 计划完成门槛

`updatePlan(status=done)` 强制校验：至少 1 条关联需求、`config.test_cases` 非空、至少 1 条 `status=passed` 的 `test_run`（脚本或人工验证均可）。新计划创建必须带 `requirement_ids` 且不能直接建为 `done`。

### 脚本执行：门禁互斥 + 调试排队 + 执行增强

- 同项目脚本串行（默认并发 1）；
- 同一脚本已在运行/排队 → 默认直接返回 `status=skipped`，不起进程（传 `mode=wait` 才排队等待）；
- 同项目其它脚本在运行 → 进入 FIFO 队列并返回 `status=queued` + `queue_position`；
- 无 shell 注入（参数列表直传，`.cmd/.bat` 拒绝 cmd 元字符）；超时杀进程树；输出 200KB 截断；敏感参数在快照与历史中遮蔽为 `***`；
- `gate=confirm` 的高风险脚本需显式 `confirm=true` + `confirm_note`；MCP 执行需 `confirm=true` 或 `DEVBOARD_MCP_ALLOW_RUN=1`；
- **执行增强（对齐上游 P1–P4）**：
  - 结构化摘要 `summary`（含 `one_liner`/`stdout_lines`/`output_bytes`/`truncated`/`log_url`，顶层同时暴露 `one_liner`）与执行日志文件 `<项目>/.dev-board/logs/<runId>.log`（`log_path` 字段）；
  - 重试策略 `retry_policy`：`{max_attempts, backoff_ms, retry_on:[退出码]}`，仅白名单退出码重试、最多 5 次，重试期间状态 `retrying`；
  - 失败通知 `notify`：`{enabled, url, on:"failure"|"change", timeout_ms}`，仅 http/https，只发 `run.finished`，不含参数值/环境变量值；失败计数见 `/api/health` 的 `notify_failures`，日志在 `<项目>/.dev-board/logs/notify.log`；
  - 实时日志 SSE：`GET /api/test-runs/:id/stream`（`meta` → `log`/`status` → `end`，按字节游标增量读）；
  - 历史对比 `GET /api/test-runs/:id/compare?base=prev|last_success|<runId>`（`exit_changed` / `duration_delta_ms` / `env_diff` / `output_diff`）；重放 `POST /api/test-runs/:id/replay`；
  - 入站触发令牌：`POST /api/test-runs/trigger-tokens`（返回 `tb_...`，库内只存 SHA-256）、`/trigger-tokens/revoke`、`POST /api/test-runs/trigger/:scriptId`（令牌校验 401 / 限流 60s 429 / 幂等键 `idempotency_key` 返回原记录）；
  - 定时调度：脚本 `schedule` 支持 `{"kind":"every","minutes":30}`、`{"kind":"daily","at":"09:30"}`、`{"kind":"cron","expr":"*/15 * * * *"}`，tick 每 20s 由 `Execution.ScheduleTickMs` 控制；`gate=confirm` 脚本不接受无人值守调度。

### 资料库双向一致

`doc` 正文落盘项目内 `.md` 并入库；`acceptance` / `requirement` 回写 `docs/验收清单.md` 与 `docs/需求台账.md` 的 Markdown 表格并刷新派生表，字段级变更写入独立 `change_log` 表。手工改过源 Markdown 后可调用 `POST /api/library/sync` 或 MCP `sync_library` 重建。

## 目录结构

```
dev-board/
├── DevBoard.slnx
├── Directory.Build.props
├── appsettings.json              # 唯一默认配置文件（JSONC，含 NLog 与 AI 模型列表）
├── publish-aot.sh
├── src/
│   ├── DevBoard.Core/          # PicoDB 实体 + 数据层 + 统一校验 + 闭环计算 + 业务 Manager
│   │   ├── Entities/Entities.cs
│   │   ├── ProjectDb.cs        # Workspace / 每项目独立库
│   │   ├── Validation.cs       # REST 与 MCP 共用字段级校验
│   │   ├── Closure.cs          # 需求派生状态 / 闭环缺口
│   │   ├── Managers*.cs        # CRUD / 执行 / 资料库 / 审批
│   │   ├── ManagersExec.cs     # 执行增强：日志文件 / summary / 重试 / 通知 / 触发令牌 / 调度
│   │   ├── Schemas.cs          # JSON Schema 模板
│   │   └── Constraints.cs      # AGENTS.md 托管块与骨架
│   └── DevBoard.Server/        # 单应用入口（REST + MCP + 静态前端）
│       ├── Program.cs
│       ├── ApiRoutes.cs
│       ├── AppConfig.cs        # 读 appsettings.json（Microsoft.Extensions.Configuration）
│       ├── AiStore.cs / Jsonc.cs  # AI 模型列表读写 appsettings.json（保留注释）
│       ├── McpTools.cs         # 47 个 MCP 工具
│       └── wwwroot/            # 静态 HTML/CSS/JS
├── tools/                      # 迁移辅助脚本
├── docs/                       # 项目硬约束等文档
└── tests/                      # 回归脚本
```

## API 概览

- 列表接口统一支持 `project_id`、`q`（多关键词 AND / 跨列 OR）、`category`/`status`/`priority`/`severity`/`focus`/`gap`、`page`/`limit`（不传返回全部，传了才分页），响应含 `page/page_size/total_pages/has_more/paginated`。
- 主要端点：`/api/projects`、`/api/requirements`、`/api/plans`、`/api/bugs`、`/api/scripts`、`/api/links`、`/api/test-runs`（含 `/:id/stream`、`/:id/log`、`/:id/compare`、`/:id/replay`、`/trigger-tokens`、`/trigger/:scriptId`）、`/api/attachments`、`/api/files/raw`、`/api/docs`、`/api/acceptance`、`/api/approvals`、`/api/ai/*`（`status` / `config` / `extract` / `opinion` / `plan-draft` / `update-draft`）、`/api/templates/:entity`、`/api/library/sync`、`/api/health`。
- MCP 47 工具：`get_template`、`list_projects`、`create_project`、`init_project_constraints`、`sync_project_constraints`、Bug/计划/脚本/关联/执行/验证/资料库全套工具。

## 验证

`tests/e2e.py` 对 NativeAOT 产物执行全链路回归（静态前端、项目、需求、验收、计划闭环门槛、脚本执行与门禁互斥、Bug 人工验证、文档回写、审批队列、Ctrl+C/SIGINT 正常退出），35 项断言全绿；`tests/frontend_check.py` 检查静态前端取消按钮、必填标记与提示文案（9 项）；`tests/logging_check.py` 校验 `appsettings.json` 统一配置与 Debug/Warn 级别日志输出（8 项）；MCP HTTP `/mcp` 与 `--stdio` 均返回 47 工具且与 REST 共享同一份数据。

```bash
python3 tests/e2e.py
python3 tests/frontend_check.py
python3 tests/logging_check.py
```

## 前端功能

- 项目 / 需求 / 计划 / Bug / 测试脚本 / 测试记录 / 资料 / AI 设置 八个页面，侧边栏切换，顶栏选择当前项目。
- 需求 / 计划 / Bug 页面有「🤖 AI 辅助录入」：自然语言多轮对话（`POST /api/ai/extract`，带 `history`），AI 给草稿后可在弹窗里修改并直接创建；Bug 详情与需求详情有「🤖 AI 意见」（`POST /api/ai/opinion`）。
- AI 设置页：说明此页用途、添加/编辑/切换/删除模型，保存后写回 `appsettings.json` 的 `AI.Active` 与 `AI.Models`。
- 测试记录「执行详情」：一句话摘要、实时日志（SSE 跟随）、与上次对比、重放；脚本表单支持 `schedule` / `retry_policy` / `notify` JSON。
