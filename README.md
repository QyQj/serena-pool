# Serena Pool

**English** | [简体中文](https://github.com/QyQj/serena-pool/blob/main/README.zh-CN.md)

Serena Pool lets multiple local MCP clients and coding agents share [Serena](https://github.com/oraios/serena) processes on the same machine. It runs at most one Serena process per project or Git worktree directory, gives each caller an isolated Python REPL session, exposes a `stdio` MCP transport, and includes an independent local Web dashboard for inspecting workers and leases. Supports Windows, Linux, and macOS.

## Features

- **One worker per checkout / worktree**: Resolves `workdir` to its canonical physical path (including symlinks and junctions), so clients targeting the same repository reuse one warm Serena and language server process while separate Git worktrees run concurrently.
- **Isolated REPL sessions (leases)**. Each `acquire(workdir, session_id)` creates a private `instance_id` and an independent Python namespace. The pool sends the Serena instructions only once per agent session, even across worktrees.
- **Serialized per-worker execution**: Calls targeting the same directory are queued and executed sequentially through a per-worker gate, preventing concurrent REPL or LSP state collisions.
- **Shared `stdio` pool**. Each client has its own bridge to the shared core over a local named pipe.
- **Setup for 7 clients**: `serena-pool setup` can install the companion skill, register the MCP server, or print stdio MCP JSON for a gateway such as Moor.
- **Local Web dashboard**: At `http://127.0.0.1:32980/`, view workers, leases and recent calls, release leases, and recycle idle or failed workers. On Windows, open the dashboard from the notification area.
- **Process-tree cleanup**: Contains spawned Serena and language server processes in a Windows Job Object (`KILL_ON_JOB_CLOSE`) on Windows or a dedicated POSIX process group with a parent-watching launcher on Linux and macOS.

## How It Works

```text
MCP client ── stdio ── Bridge ── MCP pipe ──┐
                                           ├── Core ── Serena workers
Browser ── HTTP ── Dashboard ── Admin pipe ──┘
```

1. **On-demand core**. A `serena-pool mcp` bridge connects to a same-user named pipe and starts the core if needed. The selected dashboard port identifies the pool. An operating-system mutex elects one core per user and port. The core uses named pipes for both MCP and dashboard operations.
2. **Per-directory workers**. The core starts one Serena REPL worker per project or Git worktree and opens a separate REPL session for each lease.
3. **Dashboard process**. When enabled, the core starts a separate ASP.NET Core dashboard or connects to one started manually. That process alone binds the configured loopback TCP port. The dashboard reads status and call history and sends management requests over its own named pipe. When the dashboard process exits, the core stops even if clients are connected. This interrupts active calls, stops workers, and clears leases and call history.
4. **Automatic recycling and shutdown**. `Pool__LeaseTimeout` expires inactive leases after 1 hour by default. Queued and running calls keep their leases active. Once a worker has no leases or pending calls, `Pool__IdleTimeout` keeps it warm for 10 minutes by default before recycling it. When no stdio clients or workers remain, a standalone core exits on its 15-second idle check. The automatically started dashboard exits with it.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) or newer (includes the ASP.NET Core 10 runtime).
- [Serena](https://github.com/oraios/serena) with REPL interface support (`--agent-interface repl`, exposing `initial_instructions` and `serena_repl`).
- The worker reads the internal `serena_repl` session parameter from Serena's schema (`session_id` in Serena 2.0.0 and `session` in 2.1.0). The pool manages this value separately from the agent's `session_id` and the lease's `instance_id`.
- Serena workers must support MCP `2026-07-28`. The pool waits up to two minutes for `server/discover` and reports an error if discovery times out or the worker requires the legacy `initialize` handshake.
- Install `serena` (`serena.exe` on Windows) to register or export MCP configuration. `setup` checks `PATH` and user installation directories, or accepts `Pool__Executable` as an explicit executable path or containing directory.

## Installation & Quick Setup

Run the stable package from [NuGet](https://www.nuget.org/packages/SerenaPool) directly with `dnx` or `dotnet tool exec` (the example below configures Codex):

```sh
dnx SerenaPool -- setup codex
```

Or with `dotnet tool exec`:

```sh
dotnet tool exec SerenaPool -- setup codex
```

You can also install it as a global .NET tool and run `serena-pool` directly:

```sh
dotnet tool install --global SerenaPool
serena-pool setup codex
```

> [!NOTE]
> When running `dotnet tool exec` interactively on .NET 11 or newer SDKs, pass `--yes` before `--` to skip the confirmation prompt. Inside generated MCP client configs, `serena-pool setup` automatically includes `--yes` when it detects .NET 11+.

### Upgrading

Since version `0.6.0`, Serena Pool requires `session_id` on every `acquire`. Update custom clients and the companion skill together with the core. For Codex, run the following command.

```sh
dotnet tool exec SerenaPool@0.7.0 -- setup codex
```

Include all installed clients that share the same skill directory in the same command, for example `setup codex cursor`. If you prefer using the global command, first run `dotnet tool update --global SerenaPool --version 0.7.0`, then run `serena-pool setup codex`.

Close clients connected to the old shared pool. After its leases expire and the old core exits, start a new client session. Updating the installed command alone does not change the pinned client configurations. Migrate clients configured with an HTTP `/mcp` URL to stdio.

### Setup Options

Run `serena-pool setup` in a terminal to choose an action. For installation, select clients from the list or pass one or more IDs on the command line.

| Command | Action |
| --- | --- |
| `serena-pool setup codex` | Install the skill and register MCP in Codex. |
| `serena-pool setup --skill-only codex` | Install the Codex skill. Requires only the Serena Pool tool. |
| `serena-pool setup --keep-skill codex` | Register MCP and keep the existing skill. Install it if missing. |
| `serena-pool setup --skill-only --overwrite-skill codex` | Replace the skill without prompting. Back up the previous file if it differs. |
| `serena-pool setup --mcp-only codex` | Register or update the Codex MCP entry. |
| `serena-pool setup --mcp-json` | Print an importable `mcpServers` JSON document to stdout with the pinned package version and absolute executable paths. Writes no setup files. |

If setup finds an untracked or locally edited skill, it explains why and asks once per file. Press **Enter** to keep the file and its previous setup record, or enter **y** to back it up and install the bundled version. With redirected input or output, a conflict stops setup before any writes unless you pass `--keep-skill` or `--overwrite-skill`. Both options apply to all selected clients.

Only Gemini Antigravity uses `agy-fast` when available for simple searches, reads, and edits. It still uses Serena for semantic queries and complex operations.

To let Moor manage Serena Pool, install the skill with `setup --skill-only codex` and paste the output of `setup --mcp-json` into Moor under **Servers → Import JSON**. Connect Codex to Moor's MCP endpoint. [Moor setup guide](https://github.com/varandrew/moor#quickstart)

### Run with DotHerd

Install a build of SerenaPool 0.4.0 or later from a source available to DotHerd with `dotherd install SerenaPool`. First make sure `serena` is discoverable to the DotHerd host, or set `Pool__Executable` to the absolute executable path or its directory. To migrate the default pool, close clients connected directly to Serena Pool, then wait for its leases to expire and the standalone core to exit before starting the app in DotHerd. Configure clients to use the DotHerd gateway. If a client needs the Serena Pool skill, use `setup --skill-only` for that client.

DotHerd runs `serena-pool --supervised` in the foreground and starts a separate `mcp --connect-only` bridge for each client. These bridges share the managed core and return a diagnostic on stderr if it is unavailable. The managed core runs until DotHerd stops it or its dashboard process exits. Worker and lease timeouts still apply. The managed dashboard is opened from DotHerd, which provides the tray icon. Setting `Pool__WebDashboard=false` disables the dashboard and its open action. For an alternate port, set the `urls` environment variable in the DotHerd host so both the managed core and its bridges inherit the same loopback address. The standard NuGet MCP declaration uses the standalone `mcp` entry point.

### Supported Clients (`setup`)

| Client ID | MCP Registration Target | Skill Path | Notes |
| --- | --- | --- | --- |
| `codex` | `$CODEX_HOME/config.toml` (default `~/.codex/config.toml`) | `~/.agents/skills/serena-pool/SKILL.md` | Writes `[mcp_servers.serena-pool]`. |
| `claude-code` | `$CLAUDE_CONFIG_DIR/.claude.json` (default `~/.claude.json`) | `$CLAUDE_CONFIG_DIR/skills/serena-pool/SKILL.md` (default `~/.claude/skills/serena-pool/SKILL.md`) | Runs `claude mcp add --transport stdio --scope user`; requires native `claude` on `PATH`. |
| `cursor` | `~/.cursor/mcp.json` | `~/.agents/skills/serena-pool/SKILL.md` | Writes `mcpServers.serena-pool` (`type: "stdio"`). |
| `copilot` | `$COPILOT_HOME/mcp-config.json` (default `~/.copilot/mcp-config.json`) | `~/.agents/skills/serena-pool/SKILL.md` | Shared by Copilot CLI and VS Code native Copilot. |
| `opencode` | `$OPENCODE_CONFIG`, or `$XDG_CONFIG_HOME/opencode/opencode.json[c]` (default `~/.config/opencode/opencode.json`) | `~/.agents/skills/serena-pool/SKILL.md` | Writes `mcp.serena-pool` with `type: "local"` and a `command` array. |
| `antigravity` | `~/.gemini/config/mcp_config.json` | `~/.gemini/config/skills/serena-pool/SKILL.md` | Writes `mcpServers.serena-pool`. |
| `gemini-cli` | `$GEMINI_CLI_HOME/.gemini/settings.json` (default `~/.gemini/settings.json`) | `~/.agents/skills/serena-pool/SKILL.md` | Writes `mcpServers.serena-pool`. |

`setup` checks all selected targets before modifying any files:
- Deduplicates shared skill paths (for example, `codex`, `cursor`, `copilot`, `opencode`, and `gemini-cli` share `~/.agents/skills/serena-pool/SKILL.md`) and tracks managed state in `~/.serena-pool/setup.json`.
- Preserves existing unrelated MCP entries and any custom `--urls` flags already configured for `serena-pool`. In Codex, setup adds the Serena Pool child table under the existing `[mcp_servers]` table.
- Checks for external `serena-pool` entries when registering MCP and locally edited skill files when installing skills. When registering MCP and writing a skill, setup also checks for version conflicts with other registered clients sharing that file.
- Runs the selected Serena executable to check REPL support before registering MCP or printing JSON.
- Writes the absolute Serena path as `Pool__Executable` in each MCP entry and removes legacy Serena Pool credential settings from existing managed entries.
- Backs up existing MCP configurations and skills before replacing them. Backup filenames end in `.SerenaPool` and receive a numbered suffix before that extension if the name is taken.
- Rolls back atomically if any file write fails mid-operation.

After setup installs a skill or registers MCP, it prints the package version and the paths for the selected action. MCP registration also reports any changed managed settings, backup paths, and runtime addresses. Start a new client session to load the changes.

## Connecting & Managing

### CLI Commands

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

### MCP Connection

- **stdio**: For manual client configuration, set the command to `serena-pool` (after global install) with `["mcp"]`, or use the pinned `dotnet tool exec SerenaPool@<version> -- mcp` command generated by `setup`:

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

- **Custom ports**: Pass the same `--urls http://127.0.0.1:<port>` flag to `serena-pool mcp` for every stdio client that should share a pool, and pass the same address to `serena-pool dashboard` when starting it independently. `--urls` must be a loopback `http` or `https` URL with a fixed non-zero port and no path, userinfo, query string, or fragment.

### MCP Tools & REPL Workflow

Clients that display MCP tool titles show names such as `SerenaPool Acquire`. The call identifiers are listed below.

| MCP Tool | Description |
| --- | --- |
| `list()` | Read-only snapshot of workers (`number`, `workdir`, `pid`, `state`, `started`, `recycleAt`, `running`, `queued`, `lastError`) and public lease numbers (never exposes private `instance_id`s). |
| `acquire(workdir, session_id)` | Pass an existing absolute directory and your agent's nonempty session ID. The first successful acquisition returns `{ instance_id, workdir, instructions }`. Later acquisitions in that session return only `{ instance_id, workdir }`. |
| `call(instance_id, code)` | Runs Python code inside the acquired Serena REPL session. Variables persist within the lease. Use `s.lsp` for symbol operations and `s.info(...)` for API signatures. |

Reuse the same `session_id` across turns, worktrees and reconnects. Give each chat and sub-agent its own ID. If the host provides none, generate a UUID once per agent session. The running core remembers IDs in memory only. Read `instructions` whenever present, including after a core restart.

Keep each `instance_id` private and reuse it with `call` for that worktree. The examples below run in the acquired REPL.

```python
# Inspect available Serena LSP signatures
s.info("lsp.find_symbol", "lsp.find_referencing_symbols")
```

```python
# Query symbols in the acquired checkout (variables persist across call() invocations)
symbols = s.lsp.find_symbol(
    "InstancePool",
    relative_path="src/SerenaPool/InstancePool.cs",
    include_body=False,
)
symbols
```

If a lease expires or its worker restarts, acquire again with the same `session_id`. Use the new `instance_id` for `call`. The old REPL variables are gone.

### Web Dashboard

Open [http://127.0.0.1:32980/](http://127.0.0.1:32980/) in your browser (replace the port if using `--urls`).

The overview shows worker and lease totals alongside running and queued calls. Search workers by directory and filter the call log by status. The totals and REPL tool ranking stay independent of both filters. Use the sun or moon button in the header to switch themes.

- **Local-only access**: Only loopback connections, `127.0.0.1`/`localhost` hosts, and matching `Origin` headers are accepted. Non-local or cross-origin requests receive `403 Forbidden`.
- **Manual actions**: The dashboard prompts for confirmation before releasing a lease (`DELETE /api/leases/{number}`) or recycling an idle or failed worker (`DELETE /api/workers/{number}`).
- **Call log and REPL usage**: `/api/calls` lists the last 200 completed request entries in memory, including the working directory, public lease number, status, elapsed time including queueing, and REPL invocation counts. The dashboard counts outer `serena_repl` calls, including scripts that use only Python, and ranks the Serena methods invoked inside them. Expand a directory name to see its full path. Select the terminal icon in the Response column to see the result or error, kept in memory as up to 16 KiB of UTF-8 text. Results can include code and other project data. Restarting the pool clears the history.
- **Live updates**: Polls worker status and call history every 2.5 seconds while the page is visible. Closing the browser tab does not stop the pool host.

The dashboard is available on Windows, macOS, and Linux. On Windows, select the Serena Pool notification-area icon to open it. Each shared pool has one notification-area icon. When Windows Explorer restarts, the dashboard registers the icon again automatically. The dashboard uses the project icon in the browser and stays enabled by default. You can start `serena-pool dashboard` before the first standalone MCP client. Management requests return HTTP 503 until the core is available. After the dashboard exits, reconnect the MCP client or restart SerenaPool in DotHerd, then acquire a new lease.

To disable the page, its management API, call tracing, and the tray icon, add `Pool__WebDashboard = "false"` to your MCP server's environment configuration. Stdio remains available and the pool leaves the TCP port free. To open the enabled page automatically when the shared pool starts, set `Pool__WebDashboardOpenOnLaunch = "true"`.

To enable Serena's own dashboard for each worker, set `Pool__SerenaWebDashboard=true` in the MCP client environment or the DotHerd host environment. You can also append `--serena-web-dashboard true` to `mcp` or `--supervised`. The CLI option overrides the environment variable and applies when starting a new pool core. Restart the core to apply a change. Workers start their own dashboards without opening a window automatically. Use Serena's own tray icon or the worker's dashboard URL to open one.

## Process Logs

The dashboard, stdio bridge, and core write separate `dashboard-*.log`, `stdio-*.log`, and `core-*.log` files. Each file name includes the UTC start time and process ID. Logs cover startup, connections, shutdown, and failures. They omit MCP messages and REPL inputs and results.

- Windows: `%LOCALAPPDATA%\SerenaPool\logs`
- Linux: `$XDG_STATE_HOME/SerenaPool/logs`, defaulting to `~/.local/state/SerenaPool/logs`
- macOS: `~/Library/Logs/SerenaPool`

## Environment Variables

Serena Pool uses the system UI language for CLI output, native diagnostics, and MCP messages. Set `SERENA_POOL_LANGUAGE` to `en` or `zh-CN` to override it. For a single command, `--lang` takes precedence over the environment variable, for example `serena-pool --lang zh-CN setup --help`. The dashboard uses the browser language and offers a switch in its header.

Set these variables in your MCP client configuration. The shared background host reads them at startup. Restart the background host after changing its configuration or upgrading the package.

| Environment Variable | Default | Description |
| --- | --- | --- |
| `SERENA_POOL_LANGUAGE` | System UI language (English for unsupported languages) | Selects English or Simplified Chinese for CLI output and pool messages. |
| `Pool__Executable` | Searches `PATH`, `UV_TOOL_BIN_DIR`, `XDG_BIN_HOME`, and `~/.local/bin` in order | Absolute path to the Serena executable or its containing directory. |
| `Pool__IdleTimeout` | `00:10:00` | How long a worker stays alive after it has no leases or pending calls (must be `> 0`). |
| `Pool__WebDashboard` | `true` | Enables the dashboard, management API, and Windows tray icon. |
| `Pool__WebDashboardOpenOnLaunch` | `false` | Opens the dashboard in the browser on shared pool startup when enabled. |
| `Pool__SerenaWebDashboard` | `false` | Starts Serena's own dashboard for each worker without opening it automatically. |
| `Pool__LeaseTimeout` | `01:00:00` | Inactivity timeout for an open lease; timer pauses while calls are queued or executing (must be `> 0`). |

## Building, Testing & Packaging from Source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (see `global.json`). Running the smoke test also requires `git`, `serena`, and `uv` on `PATH`. Serena uses `uv` to launch the Python language server for the test worktrees.

```sh
# Build the solution
dotnet build SerenaPool.slnx -c Release

# Pack the NuGet tool package (outputs to src/SerenaPool/bin/Release)
dotnet pack src/SerenaPool -c Release

# Verify the locally packed tool
dotnet tool exec SerenaPool@0.7.0 --source src/SerenaPool/bin/Release -- --help

# Run the end-to-end smoke test against a writable temporary directory
dotnet run --project tests/SerenaPool.Smoke -c Release -- "<absolute-path-to-writable-temp-dir>"
```

The smoke test creates temporary Git worktrees and an isolated `SERENA_HOME` inside the directory you pass, then verifies real Serena language servers, core shutdown on dashboard exit, `stdio` access, one-time instructions across concurrent acquisitions, lease isolation, queued call cancellation, dashboard APIs, worker crash isolation, process-tree cleanup, and automatic idle shutdown.

To publish a framework-dependent single-file executable (replace `win-x64` with `linux-x64`, `linux-arm64`, `osx-x64`, or `osx-arm64`):

```sh
dotnet publish src/SerenaPool -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
```

## License

[MIT](https://github.com/QyQj/serena-pool/blob/main/LICENSE)
