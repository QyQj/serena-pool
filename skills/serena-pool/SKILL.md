---
name: serena-pool
description: Mandatory workflow for code exploration, symbol navigation (definitions, references, implementations, overloads, renaming), and batched multi-file search, read, or scripted edits via the local Serena Pool MCP server. Trigger automatically whenever a task involves reading/searching 2+ files, tracing symbols in C#/C++/TS/JS/Python/Go/Rust/Java, or doing repetitive cross-file edits.
---

# Serena Pool

First inspect the MCP tools available in this session and locate the three tools published by Serena Pool (`acquire`, `call`, `list`; names may be prefixed by the host). If the server is unavailable, fall back to the existing code search and editing workflow.

## 1. Lease Lifecycle
- Use your own stable agent session ID as `session_id` across turns, worktrees and reconnects. In Codex, use `CODEX_THREAD_ID` or `CODEX_SESSION_ID` when it identifies this agent. If no agent-specific ID is available, generate a private UUID once and reuse it. Each chat and sub-agent needs its own ID.
- Reuse the private `instance_id` for the same agent, chat and worktree. Look it up in earlier tool results or private session state before acquiring. Keep it across replies and waits for user input.
- When no valid lease is available, call `acquire(workdir, session_id)` with an absolute path. Verify the returned `workdir` before using `call(instance_id, code)`. If it differs, acquire for the intended directory.
- Read `instructions` whenever present. Only the first successful acquisition per `session_id` in a running pool core includes them, even across worktrees. An omitted field is expected. Each acquisition still opens an independent REPL.
- In Codex `functions.exec`, return `instance_id` and `workdir` to the current agent. Retain any generated `session_id` there too. `store` and `load` can lose state across turns. Keep both IDs out of user-facing replies, shared files and other agents' context.
- Idle leases expire automatically via `Pool__LeaseTimeout` (default 1 hour). Queued or running calls keep their lease active. Workers without leases or pending calls recycle after `Pool__IdleTimeout` (default 10 minutes).
- Call `list()` only when queued, timed out, or troubleshooting occupancy. It shows public lease numbers only.
- If a lease expires, its worker restarts or `call` reports an invalid lease, reacquire with the same `session_id`. Use the new `instance_id`. The old REPL variables are gone. Check file state before retrying any write that might have completed.

## 2. Semantic Queries (`s.lsp`)
- Assume LSP is available for standard codebases (C#, C/C++, TypeScript/JavaScript, Python, Go, Rust, Java, etc.) unless `acquire` or `s.lsp` reports otherwise.
- Always use `s.lsp` for file structure, symbol definitions, references, implementations, overloads, impact analysis, and symbol renaming. Check signatures with `s.info("lsp.find_symbol", "lsp.find_referencing_symbols")` when unsure.
- Resolve the exact overload and relative path before looking up references, and read method bodies on demand.
- For cross-layer changes, run LSP reference checks first, then search XAML bindings, resource keys, reflection, and string references in the same REPL session.

## 3. Mandatory Batched File Search, Read, and Write in REPL
- **Gemini Antigravity only**: When `agy-fast` is available, use its `batch_search`, `read_slices`, and `apply_edits` for plain text searches, simple file reads, and straightforward edits. Use Serena for semantic queries, reads coupled with LSP results, and programmatic filtering or transformations. All other clients and Antigravity sessions without `agy-fast` follow the standard workflow below.
- **Hard trigger**: Outside this exception, **batch** repository searches, reads of **2 or more files**, combined LSP and source lookups, and repetitive cross-file edits into a single `call(instance_id, code)` using `s` methods or Python (`pathlib`/`re`). Do not issue repeated single-file native read/grep calls.
- REPL batching works regardless of whether LSP supports the file type (e.g., XAML, JSON, config, Markdown).
- REPL variables persist across calls within the same lease; cache file lists or query results to avoid repeated work.
- **Output control**: Filter, deduplicate, count, and slice line ranges in Python before calling `print`. Never print whole files or untrimmed large result sets.
- **Write restrictions**:
  - Keep all paths strictly inside `workdir`.
  - Preserve original file encoding and line endings (watch UTF-8 BOM and `\r\n` vs `\n`).
  - Verify expected match counts (or run a dry-run preview) before bulk writes, and print the modified file list with replacement counts afterward.
- **Tool split**: Use Serena for symbol renaming; use REPL scripts for batched cross-file operations outside the Antigravity exception; use native patch/edit tools only for small single-file edits.

## 4. Fallback
- If the language server is unavailable, or semantic queries fail or return unexpectedly empty twice in a row, fall back to text search (or pure text search inside REPL) and note which references could not be semantically verified.