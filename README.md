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

- 服务通过 `Microsoft.Extensions.Logging.ILogger` 写日志，底层由 **NLog**（`NLog.Extensions.Logging` 6.3.0）驱动；NLog 目标/格式在根目录 **`nlog.config`** 中配置，随发布产物一起分发。
- 默认双路输出：**控制台**（`LEVEL: message`）+ **文件**（`<日志目录>/dev-board-<日期>.log`，`长日期|级别|Logger|消息`，按天滚动保留 7 天）。
- 日志级别由 `config/dev-board.json` 的 `logging.min_level` 或环境变量 `DEVBOARD_LOG_LEVEL` 控制（Trace/Debug/Info/Warn/Error/Fatal）；日志目录由 `logging.directory` / `DEVBOARD_LOG_DIR` 控制。
- 已覆盖：启动/停止生命周期、配置解析、HTTP 访问日志（NanoHttp `AccessLog`，排除 `/api/health`、不记查询串、≥1s 慢请求 Warn）、鉴权失败、非本机 Host 拒绝、未捕获异常（含堆栈）、Bug/脚本增删改、脚本执行开始/结束/排队/门禁跳过、AI 调用失败。
- 修改 `nlog.config` 重启后生效；可自行增加 target（如 `Network`、`Mail`）或调整 `rules`。

## 配置文件（config/dev-board.json）

仓库提供带注释的 JSONC 默认配置（支持 `//` 注释与末尾逗号），**优先级：环境变量 > config/dev-board.json > 内置默认值**。

| 节 | 键 | 默认 | 说明 / 环境变量 |
|---|---|---|---|
| server | host | `127.0.0.1` | 监听地址；非回环必须配 token（`HOST`） |
| server | port | `5180` | 端口（`PORT`） |
| server | token | 空 | 访问令牌，占位符已注释（`DEVBOARD_TOKEN`） |
| data | data_dir | `data` | 注册表目录（`DEVBOARD_DATA_DIR`） |
| logging | min_level | `Info` | 最低日志级别（`DEVBOARD_LOG_LEVEL`） |
| logging | directory | `logs` | 日志目录（`DEVBOARD_LOG_DIR`） |
| logging | nlog_config | `nlog.config` | NLog 配置文件 |
| mcp | allow_run | `false` | 是否允许 MCP 直接跑脚本（`DEVBOARD_MCP_ALLOW_RUN`） |
| ai | base_url / api_key / model | 空 | OpenAI 兼容回退（`DEVBOARD_AI_*`），界面「AI 设置」优先 |
| security | attachment_max_mb | `50` | 附件上传上限 |
| execution | concurrency / queue_timeout_sec | `1` / `1800` | 门禁互斥并发与排队超时 |

需要本地覆盖时，复制 `config/dev-board.json` 为 `config/dev-board.local.json` 修改，或在环境变量中给出同义值。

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

### 脚本执行：门禁互斥 + 调试排队

- 同项目脚本串行（默认并发 1）；
- 同一脚本已在运行/排队 → 直接返回 `status=skipped`，不起进程；
- 同项目其它脚本在运行 → 进入 FIFO 队列并返回 `status=queued`；
- 无 shell 注入（参数列表直传，`.cmd/.bat` 拒绝 cmd 元字符）；超时杀进程树；输出 200KB 截断；敏感参数在快照与历史中遮蔽为 `***`；
- `gate=confirm` 的高风险脚本需显式 `confirm=true` + `confirm_note`；MCP 执行需 `confirm=true` 或 `DEVBOARD_MCP_ALLOW_RUN=1`。

### 资料库双向一致

`doc` 正文落盘项目内 `.md` 并入库；`acceptance` / `requirement` 回写 `docs/验收清单.md` 与 `docs/需求台账.md` 的 Markdown 表格并刷新派生表，字段级变更写入独立 `change_log` 表。手工改过源 Markdown 后可调用 `POST /api/library/sync` 或 MCP `sync_library` 重建。

## 目录结构

```
dev-board/
├── DevBoard.slnx
├── Directory.Build.props
├── publish-aot.sh
├── src/
│   ├── DevBoard.Core/          # PicoDB 实体 + 数据层 + 统一校验 + 闭环计算 + 业务 Manager
│   │   ├── Entities/Entities.cs
│   │   ├── ProjectDb.cs        # Workspace / 每项目独立库
│   │   ├── Validation.cs       # REST 与 MCP 共用字段级校验
│   │   ├── Closure.cs          # 需求派生状态 / 闭环缺口
│   │   ├── Managers*.cs        # CRUD / 执行 / 资料库 / 审批
│   │   ├── Schemas.cs          # JSON Schema 模板
│   │   └── Constraints.cs      # AGENTS.md 托管块与骨架
│   └── DevBoard.Server/        # 单应用入口（REST + MCP + 静态前端）
│       ├── Program.cs
│       ├── ApiRoutes.cs
│       ├── McpTools.cs         # 47 个 MCP 工具
│       └── wwwroot/            # 静态 HTML/CSS/JS
├── tools/                      # 迁移辅助脚本
├── docs/                       # 项目硬约束等文档
└── tests/                      # 回归脚本
```

## API 概览

- 列表接口统一支持 `project_id`、`q`（多关键词 AND / 跨列 OR）、`category`/`status`/`priority`/`severity`/`focus`/`gap`、`page`/`limit`（不传返回全部，传了才分页），响应含 `page/page_size/total_pages/has_more/paginated`。
- 主要端点：`/api/projects`、`/api/requirements`、`/api/plans`、`/api/bugs`、`/api/scripts`、`/api/links`、`/api/test-runs`、`/api/attachments`、`/api/files/raw`、`/api/docs`、`/api/acceptance`、`/api/approvals`、`/api/ai/*`、`/api/templates/:entity`、`/api/library/sync`、`/api/health`。
- MCP 47 工具：`get_template`、`list_projects`、`create_project`、`init_project_constraints`、`sync_project_constraints`、Bug/计划/脚本/关联/执行/验证/资料库全套工具。

## 验证

`tests/e2e.py` 对 NativeAOT 产物执行全链路回归（静态前端、项目、需求、验收、计划闭环门槛、脚本执行与门禁互斥、Bug 人工验证、文档回写、审批队列、Ctrl+C/SIGINT 正常退出），35 项断言全绿；`tests/frontend_check.py` 检查静态前端取消按钮、必填标记与提示文案；MCP HTTP `/mcp` 与 `--stdio` 均返回 47 工具且与 REST 共享同一份数据。

```bash
python3 tests/e2e.py
python3 tests/frontend_check.py
python3 tests/logging_check.py
```
