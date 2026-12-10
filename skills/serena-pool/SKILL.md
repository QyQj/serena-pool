---
name: serena-pool
description: Mandatory workflow for code exploration, symbol navigation (definitions, references, implementations, overloads, renaming), and batched multi-file search, read, or scripted edits via the local Serena Pool MCP server. Trigger automatically whenever a task involves reading/searching 2+ files, tracing symbols in C#/C++/TS/JS/Python/Go/Rust/Java, or doing repetitive cross-file edits.
---

# Serena Pool

First inspect the MCP tools available in this session and locate the three tools published by Serena Pool (`acquire`, `call`, `list`; names may be prefixed by the host). If the server is unavailable, fall back to the existing code search and editing workflow.

## 1. Lease Lifecycle
- Reuse the same private `instance_id` across turns in the same chat, for the same agent and worktree. Use separate leases for different chats, agents (including sub-agents), and worktrees.
- **Keep the lease at a turn boundary by default.** A final reply, progress report, or wait for user input does not end the task. Follow-up questions about the same incident or deliverable belong to the same task. For example, answering why frames arrive late during a stutter investigation leaves the lease available for the next question.
- Before acquiring, look up the current worktree's `instance_id` in your earlier `acquire` result or private agent session state. If you can recover it, use it in `call(instance_id, code)` for the work at hand.
- With Codex `functions.exec`, include `instance_id` and `workdir` in the result returned to the current agent. `store` and `load` can lose their state across turns. Keep the ID in the agent's tool context and out of user-facing replies, shared files, and other agents' context.
- Call `acquire(workdir)` when there is no recoverable ID or the old lease is invalid. Pass the absolute path, verify the returned `workdir`, and read `instructions`. If the path does not match, acquire again for the intended directory before using `call`.
- Idle leases expire automatically via `Pool__LeaseTimeout` (default 1 hour). Queued or running calls keep their lease active. Workers without leases or pending calls recycle after `Pool__IdleTimeout` (default 10 minutes).
- Call `list()` only when queued, timed out, or troubleshooting occupancy. It shows public lease numbers only.
- If the lease expires, its worker restarts, or `call` reports that the lease is invalid, acquire a new lease and read the returned `instructions`. The old REPL variables are gone. Check file state before retrying any write that might have completed.

## 2. Semantic Queries (`s.lsp`)
- Assume LSP is available for standard codebases (C#, C/C++, TypeScript/JavaScript, Python, Go, Rust, Java, etc.) unless `acquire` or `s.lsp` reports otherwise.
- Always use `s.lsp` for file structure, symbol definitions, references, implementations, overloads, impact analysis, and symbol renaming. Check signatures with `s.info("lsp.find_symbol", "lsp.find_referencing_symbols")` when unsure.
- Resolve the exact overload and relative path before looking up references, and read method bodies on demand.
- For cross-layer changes, run LSP reference checks first, then search XAML bindings, resource keys, reflection, and string references in the same REPL session.

## 3. Mandatory Batched File Search, Read, and Write in REPL
- **Hard trigger**: Whenever you need to search across the repo, read snippets from **2 or more files**, combine LSP lookups with source reading, or apply repetitive edits across files, **must** batch them into a single `call(instance_id, code)` using `s` methods or Python (`pathlib`/`re`). Do not issue repeated single-file native read/grep calls.
- REPL batching works regardless of whether LSP supports the file type (e.g., XAML, JSON, config, Markdown).
- REPL variables persist across calls within the same lease; cache file lists or query results to avoid repeated work.
- **Output control**: Filter, deduplicate, count, and slice line ranges in Python before calling `print`. Never print whole files or untrimmed large result sets.
- **Write restrictions**:
  - Keep all paths strictly inside `workdir`.
  - Preserve original file encoding and line endings (watch UTF-8 BOM and `\r\n` vs `\n`).
  - Verify expected match counts (or run a dry-run preview) before bulk writes, and print the modified file list with replacement counts afterward.
- **Tool split**: Use Serena for symbol renaming; use REPL scripts for all batched cross-file search/read/write; use native patch/edit tools only for small single-file edits.

## 4. Fallback
- If the language server is unavailable, or semantic queries fail or return unexpectedly empty twice in a row, fall back to text search (or pure text search inside REPL) and note which references could not be semantically verified.