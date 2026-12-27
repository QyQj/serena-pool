# Serena Pool

[English](README.md) | **简体中文**

Serena Pool 让同一台电脑上的多个 MCP 客户端和编码 Agent 共用 [Serena](https://github.com/oraios/serena) 进程。它按项目或 Git worktree 目录最多启动一个 Serena 实例，为每次领用提供独立的 Python REPL 会话，同时提供 `stdio` MCP 入口和独立的本机 Web 管理页。支持 Windows、Linux 和 macOS。

## 核心特性

- **按工作目录 / worktree 复用进程**：将 `workdir` 规范化为物理绝对路径（自动解析符号链接与目录联接），同一仓库的多个客户端共用同一个预热好的 Serena 与语言服务器进程，不同 Git worktree 并行运行、互不干扰。
- **隔离的 REPL 会话（领用 / Lease）**。每次调用 `acquire(workdir, session_id)` 都会获得私有的 `instance_id` 和独立的 Python 变量空间。同一 Agent 会话跨工作目录领用也只会收到一次 Serena 指引。
- **同目录串行调度**：发往同一项目目录的调用通过实例内互斥门控排队顺序执行，防止并发操作 REPL 或 LSP 状态产生冲突。
- **多客户端共享 stdio 实例池**。每个客户端经独立的桥接进程和本机命名管道连接共享核心。
- **支持 7 种客户端**：`serena-pool setup` 可按需安装配套 Skill、注册 MCP，或输出 stdio MCP JSON 交给 Moor 等网关托管。
- **本机 Web 管理页**：在 `http://127.0.0.1:32980/` 实时查看实例状态、PID、执行/排队数、最近错误、领用记录和近期调用，也可手动释放领用及回收空闲或已失效的实例。Windows 上可从系统托盘打开管理页。
- **子进程树可靠回收**：Windows 使用 Job Object（`KILL_ON_JOB_CLOSE`），Linux 和 macOS 使用独立 POSIX 进程组配合父进程守望启动器，即使管理进程异常退出也不会残留语言服务器子进程。

## 工作原理

```text
MCP 客户端 ── stdio ── 桥接器 ── MCP 管道 ──┐
                                           ├── 核心进程 ── Serena 工作进程
浏览器 ── HTTP ── 管理后台 ── 管理管道 ───────┘
```

1. **按需启动核心**。每个 `serena-pool mcp` 桥接器通过仅限同一用户的命名管道连接核心，需要时自动启动。使用配置的管理页端口标识实例池。多个桥接器同时启动时，由操作系统互斥锁保证同一用户、同一端口只启动一个核心。核心通过命名管道处理 MCP 和管理请求。
2. **按目录管理实例**。核心按项目或 Git worktree 启动 Serena REPL 工作进程，为每次领用打开独立的 REPL 会话。
3. **管理后台进程**。启用时，核心启动独立的 ASP.NET Core 管理后台，或连接已手动启动的管理后台。管理后台监听配置的回环 TCP 端口。管理后台通过专用管道读取实例状态、调用历史，并执行手动释放和回收。管理后台进程退出时，即使仍有客户端连接，核心也会退出。正在执行的调用会中断，工作进程会停止，领用和调用历史会清空。
4. **自动回收与空闲退出**。`Pool__LeaseTimeout` 默认在领用闲置 1 小时后让它失效，排队或执行中的调用会保持领用有效。实例没有领用或待处理调用后，默认再保留 10 分钟，由 `Pool__IdleTimeout` 控制。独立核心每 15 秒检查一次，所有 stdio 客户端断开且实例全部回收后退出，自动启动的管理后台随之退出。

## 运行前提

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 或更新版本（已包含 ASP.NET Core 10 运行时）。
- 支持 REPL 接口的 [Serena](https://github.com/oraios/serena)（需支持 `--agent-interface repl`，提供 `initial_instructions` 与 `serena_repl`）。
- 工作进程从 Serena 的 `serena_repl` 声明中读取内部会话参数（Serena 2.0.0 使用 `session_id`，2.1.0 使用 `session`）。Pool 独立管理这个参数，Agent 只需提供自己的 `session_id`，并保存每次领用返回的 `instance_id`。
- Serena 工作进程必须支持 MCP `2026-07-28`。实例池最多等待两分钟接收 `server/discover` 响应。发现超时或工作进程要求旧版 `initialize` 握手时，实例池直接报错。
- 注册或导出 MCP 配置需要安装 `serena`（Windows 上为 `serena.exe`）。`setup` 会搜索 `PATH` 和用户安装目录，也可通过 `Pool__Executable` 显式指定可执行文件或所在目录。

## 安装与快速配置

通过 [NuGet](https://www.nuget.org/packages/SerenaPool) 直接使用 `dnx` 或 `dotnet tool exec` 运行正式版（以下示例为 Codex 注册 MCP 与配套 skill）：

```sh
dnx SerenaPool -- setup codex
```

也可使用 `dotnet tool exec`：

```sh
dotnet tool exec SerenaPool -- setup codex
```

或者安装为全局工具后直接使用 `serena-pool` 命令：

```sh
dotnet tool install --global SerenaPool
serena-pool setup codex
```

> [!NOTE]
> 在 .NET 11 或更新版本的 SDK 中交互运行 `dotnet tool exec` 时，可在 `--` 前加上 `--yes` 跳过确认提示。`serena-pool setup` 检测到系统默认 SDK 为 .NET 11+ 时，会自动在写入客户端的启动参数中加入 `--yes`。

### 升级

`0.6.0` 起，调用 `acquire` 必须传入 `session_id`。请同时更新核心、自定义客户端和配套 Skill。以 Codex 为例，运行以下命令。

```sh
dotnet tool exec SerenaPool@0.7.0 -- setup codex
```

已安装的客户端如果共用同一份 skill，请在同一条命令里一起更新，例如 `setup codex cursor`。习惯使用全局命令时，先运行 `dotnet tool update --global SerenaPool --version 0.7.0`，再执行 `serena-pool setup codex`。

关闭连接旧共享池的客户端。等领用超时、旧核心退出后，再开启新会话。仅升级全局工具不会修改客户端里固定的版本。

### 配置方式

在终端运行 `serena-pool setup` 即可选择操作。安装时可从列表中选择客户端，也可以在命令行直接传入一个或多个客户端标识。

| 命令 | 操作 |
| --- | --- |
| `serena-pool setup codex` | 安装 Skill 并在 Codex 中注册 MCP。 |
| `serena-pool setup --skill-only codex` | 仅安装 Codex 的 Skill，只需安装 Serena Pool 工具。 |
| `serena-pool setup --keep-skill codex` | 注册 MCP 并保留已有 Skill，缺失时安装。 |
| `serena-pool setup --skill-only --overwrite-skill codex` | 仅更新 Skill，跳过询问，覆盖前备份有差异的文件。 |
| `serena-pool setup --mcp-only codex` | 仅注册或更新 Codex 的 MCP 条目。 |
| `serena-pool setup --mcp-json` | 把 `mcpServers` JSON 输出到标准输出，包含固定版本与可执行文件绝对路径，不写入安装文件。 |

发现没有安装记录或本地已修改的 Skill 时，`setup` 会说明原因。共用同一文件的客户端只询问一次。按 **回车** 保留原文件和之前的安装记录，输入 **y** 备份并覆盖。重定向输入或输出时，如遇冲突且未指定 `--keep-skill` 或 `--overwrite-skill`，安装会在写入前停止。两个选项均对本次选中的所有客户端生效。

只有 Gemini Antigravity 在提供 `agy-fast` 时，才用它执行简单的文本搜索、读取和编辑。语义查询和复杂操作仍使用 Serena。

使用 Moor 托管时，先运行 `setup --skill-only codex` 安装 Skill，再将 `setup --mcp-json` 的输出粘贴到 Moor 的 **服务器 → 导入 JSON**，然后让 Codex 连接 Moor 的 MCP 端点。[Moor 配置说明](https://github.com/varandrew/moor#quickstart)

### 由 DotHerd 托管

从 DotHerd 可访问的源执行 `dotherd install SerenaPool`，安装 0.4.0 或更新版本。先确认 DotHerd 宿主能找到 `serena`，也可通过 `Pool__Executable` 指定可执行文件或所在目录的绝对路径。迁移默认实例池时，先关闭直连 Serena Pool 的客户端，等领用超时、独立核心退出后再在 DotHerd 中启动。客户端应连接 DotHerd 网关。如需配套 Skill，可对相应客户端运行 `setup --skill-only`。

DotHerd 在前台运行 `serena-pool --supervised`，为每个客户端启动独立的 `mcp --connect-only` 桥接器。桥接器共享受管核心，核心不可用时会在 stderr 报错。DotHerd 停止服务或受管的管理后台进程退出时，核心会退出。实例与租约继续按原策略回收。DotHerd 提供托盘图标和打开管理页的操作。设置 `Pool__WebDashboard=false` 会关闭管理页并禁用打开操作。若需换端口，在 DotHerd 宿主环境中设置 `urls`，让受管核心和桥接器继承同一回环地址。NuGet 标准 MCP 清单使用独立的 `mcp` 入口。

### 支持的客户端（`setup`）

| 客户端标识 | MCP 配置写入位置 | Skill 安装路径 | 说明 |
| --- | --- | --- | --- |
| `codex` | `$CODEX_HOME/config.toml`（默认 `~/.codex/config.toml`） | `~/.agents/skills/serena-pool/SKILL.md` | 写入 `[mcp_servers.serena-pool]`。 |
| `claude-code` | `$CLAUDE_CONFIG_DIR/.claude.json`（默认 `~/.claude.json`） | `$CLAUDE_CONFIG_DIR/skills/serena-pool/SKILL.md`（默认 `~/.claude/skills/serena-pool/SKILL.md`） | 通过 `claude mcp add --transport stdio --scope user` 注册；需要 PATH 上有原生 `claude` 命令。 |
| `cursor` | `~/.cursor/mcp.json` | `~/.agents/skills/serena-pool/SKILL.md` | 写入 `mcpServers.serena-pool`（`type: "stdio"`）。 |
| `copilot` | `$COPILOT_HOME/mcp-config.json`（默认 `~/.copilot/mcp-config.json`） | `~/.agents/skills/serena-pool/SKILL.md` | Copilot CLI 与 VS Code 原生 Copilot 共用配置。 |
| `opencode` | `$OPENCODE_CONFIG`，或 `$XDG_CONFIG_HOME/opencode/opencode.json[c]`（默认 `~/.config/opencode/opencode.json`） | `~/.agents/skills/serena-pool/SKILL.md` | 写入 `mcp.serena-pool`（`type: "local"` 与 `command` 数组）。 |
| `antigravity` | `~/.gemini/config/mcp_config.json` | `~/.gemini/config/skills/serena-pool/SKILL.md` | 写入 `mcpServers.serena-pool`。 |
| `gemini-cli` | `$GEMINI_CLI_HOME/.gemini/settings.json`（默认 `~/.gemini/settings.json`） | `~/.agents/skills/serena-pool/SKILL.md` | 写入 `mcpServers.serena-pool`。 |

`setup` 在写入任何文件前都会执行检查并保障一致性：
- 自动按物理路径去重共享 skill 目录（例如 `codex`、`cursor`、`copilot`、`opencode` 与 `gemini-cli` 共用 `~/.agents/skills/serena-pool/SKILL.md`），并在 `~/.serena-pool/setup.json` 记录托管状态。
- 保留其他无关 MCP 条目以及已为 `serena-pool` 配置的自定义 `--urls` 参数。Codex 配置已有 `[mcp_servers]` 时，只追加 Serena Pool 的子表。
- 注册 MCP 时检查同名外部条目，安装 Skill 时检查是否有手动修改。同时注册 MCP 和写入 Skill 时，还会检查共用该文件的其他客户端是否固定在不同版本。
- 注册 MCP 或输出 JSON 前会运行找到的 Serena，确认它支持 REPL。
- 在各宿主的 MCP 条目中将 Serena 的绝对路径写为 `Pool__Executable`，并清理已有受管条目中的旧凭证设置。
- 覆盖已有 MCP 配置或 Skill 前会创建备份，文件名以 `.SerenaPool` 结尾。若已有同名备份，会在后缀前加编号。
- 写入过程中若发生异常，会自动回滚本次所有改动。

安装 Skill 或注册 MCP 后，终端会输出版本及本次操作涉及的路径。注册 MCP 时还会显示写入的管理项、备份路径（如有）及运行地址。之后在客户端开启新会话即可加载。

通过 HTTP `/mcp` 地址接入的客户端需要改用 stdio。

## 连接与管理

### CLI 命令

```sh
serena-pool mcp [--urls http://127.0.0.1:32980] [--serena-web-dashboard <true|false>]
serena-pool mcp --connect-only [--urls http://127.0.0.1:32980]
serena-pool dashboard [--urls http://127.0.0.1:32980]
serena-pool --supervised [--urls http://127.0.0.1:32980] [--serena-web-dashboard <true|false>]
serena-pool setup [--skill-only] [--keep-skill | --overwrite-skill] [client ...]
serena-pool setup --mcp-only [client ...]
serena-pool setup --mcp-json
serena-pool [--lang en|zh-CN] --help
```

### MCP 连接方式

- **stdio**：手动配置客户端时，可将启动命令设为已安装的 `serena-pool` 并传入 `["mcp"]`（或使用 `setup` 生成的固定版本 `dotnet tool exec SerenaPool@<版本> -- mcp`）：

  ```json
  {
    "mcpServers": {
      "serena-pool": {
        "command": "serena-pool",
        "args": ["mcp"]
      }
    }
  }
  ```

- **自定义端口**：如需更换端口，请为需要共享实例池的所有 stdio 客户端 `mcp` 命令传入相同的 `--urls http://127.0.0.1:<端口>`，单独启动管理后台时也给 `serena-pool dashboard` 传入同一地址。`--urls` 必须是带固定非零端口的本机回环 `http` 或 `https` 地址，且不能包含路径、用户信息、查询参数或片段。

### MCP 工具与 REPL 用法

支持 MCP 工具标题的客户端会显示 `SerenaPool Acquire` 这样的标题。实际调用名见下表。

| MCP 工具 | 用法说明 |
| --- | --- |
| `list()` | 只读查看当前所有实例（`number`、`workdir`、`pid`、`state`、`started`、`recycleAt`、`running`、`queued`、`lastError`）以及公开的领用编号，不会泄露私有的 `instance_id`。 |
| `acquire(workdir, session_id)` | 传入已存在的工作目录绝对路径和当前 Agent 的非空会话 ID。首次成功领用返回 `{ instance_id, workdir, instructions }`，同一会话再次领用只返回 `{ instance_id, workdir }`。 |
| `call(instance_id, code)` | 在领用的 Serena REPL 会话中执行 Python 代码，变量在同一领用周期内持久保留。通过 `s.lsp` 调用符号分析，通过 `s.info(...)` 查看 API 签名。 |

同一 Agent 在同一对话中始终使用同一个 `session_id`，包括切换工作目录和重连时。不同对话、不同子 Agent 各用独立 ID。宿主未提供独立 ID 时，为该 Agent 会话生成一次 UUID 并复用。核心只在内存中记录这些 ID，核心重启后会再次发送指引。收到 `instructions` 时请阅读。

请妥善保管每个工作目录的私有 `instance_id`，后续用它调用 `call`。以下示例展示可在 REPL 中运行的代码。

```python
# 查询可用的 Serena LSP 接口签名
s.info("lsp.find_symbol", "lsp.find_referencing_symbols")
```

```python
# 在当前领用的工作目录中查找符号（变量在后续 call() 中保留）
symbols = s.lsp.find_symbol(
    "InstancePool",
    relative_path="src/SerenaPool/InstancePool.cs",
    include_body=False,
)
symbols
```

领用过期或底层 Serena 实例重启后，请用原来的 `session_id` 重新领用，再用新返回的 `instance_id` 调用 `call`。原 REPL 变量会随旧领用失效。

### Web 管理页

在浏览器打开 [http://127.0.0.1:32980/](http://127.0.0.1:32980/)（若使用了 `--urls` 则替换为对应端口）。

运行概览显示实例总数、领用数，以及执行中和排队中的调用数。可按工作目录搜索实例，按状态筛选调用日志。筛选不会影响概览数字和 REPL 工具排行。点击页眉的太阳或月亮图标可切换明暗主题。

- **仅限本机同源访问**：仅放行回环 IP、`127.0.0.1`/`localhost` 主机头及同源 `Origin` 请求，跨源或非本机访问将返回 `403 Forbidden`。
- **手动操作**：管理页可以释放领用（`DELETE /api/leases/{number}`），也可以回收空闲或已失效的实例（`DELETE /api/workers/{number}`）。执行前会弹出确认对话框。
- **调用日志与 REPL 工具统计**：`/api/calls` 列出内存中最近 200 条已结束的请求，包括工作目录、公开领用编号、状态、含排队时间的耗时和 REPL 调用次数。管理页统计外层 `serena_repl` 调用，纯 Python 脚本也计入，并按次数排列脚本中实际执行的 Serena 方法。展开工作目录可查看完整路径。点击「返回内容」列的终端图标可查看结果或错误，每条最多在内存保留 16 KiB 的 UTF-8 文本。返回内容可能包含代码和其他项目数据，重启共享池后清空。
- **自动刷新**：页面可见时每 2.5 秒更新实例状态和调用历史。关闭浏览器页面不会停止后台实例池。

Windows、macOS 和 Linux 都提供管理页，浏览器标签使用 Serena Pool 图标。Windows 上每个共享池还会显示一个同款托盘图标，点击即可用默认浏览器打开管理页。Windows Explorer 重启后，管理后台会自动重新注册托盘图标。管理页默认启用，浏览器按需打开。可在连接首个独立 MCP 客户端前运行 `serena-pool dashboard`。核心不可用时，管理请求返回 HTTP 503。管理后台退出后，重新连接 MCP 客户端或在 DotHerd 中重启 SerenaPool，再重新领用实例。

如需关闭管理页、管理 API、调用跟踪和托盘，在 MCP 条目的环境配置中将 `Pool__WebDashboard` 设为 `"false"`。stdio 照常使用，实例池不占用 TCP 端口。若希望共享池启动时自动打开已启用的管理页，将 `Pool__WebDashboardOpenOnLaunch` 设为 `"true"`。

在 Codex 中，把开关加到 `[mcp_servers.serena-pool]` 的现有 `env` 表中，并保留 `setup` 写入的 Serena 路径。例如：

```toml
env = { Pool__Executable = 'C:\tools\serena.exe', Pool__WebDashboard = "false" }
```

如需为各 Serena 实例启用其自带的后台，在 MCP 客户端或 DotHerd 宿主环境中设置 `Pool__SerenaWebDashboard=true`，也可在 `mcp` 或 `--supervised` 命令末尾加上 `--serena-web-dashboard true`。命令行参数优先于环境变量，启动新核心时生效。修改后需重启核心。实例后台启动时不会自动弹窗，可从 Serena 自己的托盘图标或实例后台地址手动打开。

## 进程日志

管理后台、stdio 桥接器和核心分别写入 `dashboard-*.log`、`stdio-*.log` 和 `core-*.log`。文件名包含 UTC 启动时间和 PID。日志记录启动、连接、退出及故障，省略 MCP 消息和 REPL 输入及输出。

- Windows：`%LOCALAPPDATA%\SerenaPool\logs`
- Linux：`$XDG_STATE_HOME/SerenaPool/logs`，默认 `~/.local/state/SerenaPool/logs`
- macOS：`~/Library/Logs/SerenaPool`

## 环境变量

Serena Pool 的 CLI、后台诊断和 MCP 消息默认跟随系统界面语言。将 `SERENA_POOL_LANGUAGE` 设为 `en` 或 `zh-CN` 可覆盖默认值。单次命令可使用优先级更高的 `--lang`，例如 `serena-pool --lang en setup --help`。管理页跟随浏览器语言，也可在页头切换。

请将这些变量写入 MCP 客户端配置。共享后台管理进程在启动时读取这些设置，修改配置或升级包后需重启后台进程。

| 环境变量 | 默认值 | 说明 |
| --- | --- | --- |
| `SERENA_POOL_LANGUAGE` | 系统界面语言，其他语言默认英语 | 用于 CLI 输出和实例池消息，可设为英语或简体中文。 |
| `Pool__Executable` | 依次搜索 `PATH`、`UV_TOOL_BIN_DIR`、`XDG_BIN_HOME` 和 `~/.local/bin` | 指定 Serena 可执行文件或其所在目录的绝对路径。 |
| `Pool__IdleTimeout` | `00:10:00` | 实例在无领用和待处理调用时的空闲保留时长（必须大于零）。 |
| `Pool__WebDashboard` | `true` | 启用管理页、管理 API 和 Windows 托盘图标。 |
| `Pool__WebDashboardOpenOnLaunch` | `false` | 共享池启动时，用浏览器打开已启用的管理页。 |
| `Pool__SerenaWebDashboard` | `false` | 启动各 Serena 实例自带的后台，页面可手动打开。 |
| `Pool__LeaseTimeout` | `01:00:00` | 无活动领用的超时回收时长，排队与执行期间暂停计时（必须大于零）。 |

## 从源码构建、测试与打包

源码构建需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（见 `global.json`）。运行冒烟测试还需在 `PATH` 上提供 `git`、`serena` 和 `uv`。Serena 通过 `uv` 为测试工作目录启动 Python 语言服务器。

```sh
# 构建解决方案
dotnet build SerenaPool.slnx -c Release

# 打包 NuGet 工具包（产物位于 src/SerenaPool/bin/Release）
dotnet pack src/SerenaPool -c Release

# 验证本地打包产物
dotnet tool exec SerenaPool@0.7.0 --source src/SerenaPool/bin/Release -- --help

# 使用真实 Serena 与临时目录运行端到端冒烟测试
dotnet run --project tests/SerenaPool.Smoke -c Release -- "<可写临时目录的绝对路径>"
```

冒烟测试会在指定目录中创建临时 Git worktree 与独立的 `SERENA_HOME`，使用真实 Serena 与语言服务器验证核心随管理后台退出、`stdio` 访问、同一会话并发领用只返回一次指引、会话命名空间隔离、排队调用取消、Web 管理接口、实例崩溃隔离、子进程树清理及自动空闲退出。

也可发布依赖系统 .NET 运行时的单文件可执行程序（将 `win-x64` 替换为 `linux-x64`、`linux-arm64`、`osx-x64` 或 `osx-arm64` 可生成其他平台版本）：

```sh
dotnet publish src/SerenaPool -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

## 许可证

[MIT](https://github.com/QyQj/serena-pool/blob/main/LICENSE)
