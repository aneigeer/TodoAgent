# TodoAgent Technical Design Specification & Operations Runbook

> **Document Version**: 2.2.0 (`Schema v5`, `Prompt 2026.12-v3`, `MCP 2024-11-05`)  
> **Scope**: Formal architecture specification, state-machine & JSON Schema contracts, RAG scaling & token-cost model, security boundaries, and production failure-mode runbook.

---

## 1. System Overview & Architectural Invariants

TodoAgent is a **Local-first desktop task manager** with a **Human-in-the-loop AI planning runtime**, an optional **embedded Kestrel HTTPS LAN sync host**, and a **headless MCP stdio server** packaged in a lightweight Linux container (`mcr.microsoft.com/dotnet/runtime:8.0`, zero ASP.NET Core dependency).

### 1.1 Hard Compile-Time & CI Invariants

| Invariant | Enforcement Mechanism |
| :--- | :--- |
| Zero external dependencies in `TodoAgent.Domain` | `DomainArchitectureTests` in CI |
| Agent layer cannot mutate persistence directly | `TodoReadTools` and `ActionPlanValidator` accept ONLY `ITodoReadRepository` |
| Headless `TodoAgent.Infrastructure` & `TodoAgent.McpServer` carry zero ASP.NET Core bloat | Kestrel isolated in `TodoAgent.Sync`; guarded by `InfrastructureArchitectureTests` |
| Zero sync-over-async blocking (`.GetAwaiter().GetResult()`, `.Wait()`, `.Result`) in production code | Custom Roslyn Analyzer `TDA001` (`severity = error`, `TreatWarningsAsErrors = true`) |
| Zero `async void` outside Avalonia `*.axaml.cs` UI handlers | Custom Roslyn Analyzer `TDA002` (`severity = error`) |
| Zero concrete repository casts in ViewModels | `MainWindowViewModel` depends strictly on `ITodoRepository`, `IUndoService`, `IAgentRunStore` |
| Zero vulnerable direct or transitive NuGet dependencies | CI JSON vulnerability gate (`dotnet list package --vulnerable --include-transitive`) |

---

## 2. Storage Engine & Schema Evolution (SQLite v5)

All database migrations (`v1 → v5`) execute atomically inside a `BEGIN IMMEDIATE` transaction paired with `PRAGMA user_version = N`, guaranteeing a crash never leaves a half-migrated schema. Database-level WAL (`PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;`) is configured **once** during initialization.

### 2.1 Core Tables & Indexes

- **`todo_items` + `todo_subtasks`**: Primary aggregate storage with `ON DELETE CASCADE`, UTC ISO-8601 timestamps, and `DateOnly` due dates.
- **`todo_tags (task_id, tag_lower)`** (`v5`): Normalized indexed tag lookup table (`idx_todo_tags_tag_lower`) replacing full-table `LIKE` scans.
- **`todo_items_fts` (`trigram`) + `todo_items_fts_bigrams` (`unicode61`, `v5`)**: Dual FTS5 virtual tables. Multi-char (≥3) queries execute against `todo_items_fts` (`bm25(10.0, 2.0, 4.0)`); 2-char Chinese words (e.g., `"组会"`, `"报销"`) and mixed short tokens (e.g., `"AI 面试"`) execute against pre-tokenized CJK bigrams in `todo_items_fts_bigrams` (`bm25(0.0, 10.0, 2.0, 4.0)`), avoiding `LIKE` full-table scans.
- **`todo_embeddings (task_id, model)`** (`v4`): Composite primary key allowing multiple embedding models (e.g. `local-ngram-hash-256` and `text-embedding-3-small`) to coexist with SHA-256 `content_hash` staleness tracking.
- **`agent_runs (run_id, status, plan_json, trace_json, updated_at)`**: Multi-run lifecycle audit table (`pending → applied | dismissed | superseded`) indexed on `(status, updated_at DESC)`.
- **`undo_history`**: Incremental diff-synced Memento Undo/Redo stacks with `ExpectedCurrentUpdatedAt` optimistic concurrency tokens.
- **`team_members` + `team_sync_sessions` + `sync_revisions`** (`v2`/`v5`): Case-insensitive unique member names, referential name-sync triggers, TTL-bounded session tokens (`expires_at`), and durable monotonic sync revisions surviving host restarts.

---

## 3. Explicit Agent State Machine & Wire Contracts

### 3.1 Finite State Machine (`AgentLoopRunner`)

```mermaid
stateDiagram-v2
    [*] --> PrepareTurn
    PrepareTurn --> Failed : Pre-flight Token Budget Exceeded
    PrepareTurn --> InvokeLlm : Context Trimmed & Budget OK
    InvokeLlm --> ExecuteTools : HasToolCalls && toolRounds < MaxToolRounds
    InvokeLlm --> ValidatePlan : Final JSON Candidate
    ExecuteTools --> PrepareTurn : Task.WhenAll Read-Only Tools (<=6/round)
    ValidatePlan --> Completed : Valid ActionPlan + Extra Guards Pass
    ValidatePlan --> ScheduleRepair : Invalid && retryCount < MaxValidationRetries
    ValidatePlan --> Failed : Retries Exhausted or Empty Guard
    ScheduleRepair --> PrepareTurn : Append Structured Repair Prompt
    Completed --> [*]
    Failed --> [*]
```

### 3.2 Budget, Context Trimming & Protocol Hardening

1. **Pre-Flight Token Budgeting (`TokenEstimator`)**:
   - Token approximation distinguishes CJK characters (`1.4 tok/char`), JSON/code punctuation (`0.5 tok/char`), ASCII prose (`0.28 tok/char`), plus chat framing overhead (`+4 tok/msg`).
   - Before every `InvokeLlm` call, `PrepareTurn` verifies `usedTokens + estimatedNextPrompt <= MaxTotalTokens` (default `32,000`).
2. **Protocol-Atomic Context Trimming**:
   - `messages[2..]` is partitioned into indivisible atomic groups: each `Assistant(tool_calls)` message plus all immediately following `Tool(tool_call_id)` responses are evicted **together**, preventing HTTP 400 orphaned tool-call errors on OpenAI/DeepSeek/Qwen.
   - Character budgets count `Content`, `ReasoningContent`, `ToolCallId`, `ToolName`, and all `ToolCalls` arguments.
   - **Single-Payload Guard**: If a single remaining `Tool` or `User` message still exceeds `MaxContextChars`, its content is truncated cleanly with `\n...[truncated to fit context window]`.
3. **Structured Outputs & Multi-Provider Compatibility (`OpenAiCompatibleLlmClient`)**:
   - Final plan turns send OpenAI Structured Outputs (`response_format: { type: "json_schema", json_schema: { name: "todoagent_action_plan", schema: ... } }`) from `PromptRegistry` (`version = 2026.12-v3`).
   - On HTTP 400 gateway rejection, the client cascades automatically: `json_schema → json_object → plain text` (and `stream_options` → stream without `stream_options`).
   - **SSE Streaming Safety**: Supports incremental `delta.tool_calls` assembly and DeepSeek `reasoning_content` round-tripping. Single-attempt timeouts retry with jittered exponential backoff **only before the first text chunk has been emitted** (`emittedAnyChunk == false`), eliminating duplicate dirty partial text on the UI.
4. **Deterministic Guardrail (`ActionPlanValidator`)**:
   - Validates JSON extraction, real SQLite Task/Assignee IDs, date bounds, status transitions, cumulative per-task `SplitSubtasks` limit (≤20), mutually exclusive actions (e.g. `Archive` + `Update`), bulk archive cap (≤5), and **duplicate-Create idempotency** (rejects creating an active title that already exists or appears twice in one plan).

---

## 4. Hybrid Search & Scaling Model

### 4.1 Architecture

- **Read Hot Path**:
  1. Executes FTS5 BM25 (`todo_items_fts` or `todo_items_fts_bigrams`).
  2. Scores all eligible task headers against a warm in-memory per-model vector cache (`ConcurrentDictionary<string, ModelVectorCache>`) — **no 500-task cutoff** and **zero per-query BLOB deserialization**.
  3. Hydrates full `TodoItem` + `SubTaskItem` objects **only for top-K winning IDs** via `GetByIdsAsync`.
  4. Fuses lexical & vector ranks via Reciprocal Rank Fusion (`1.05 / (60 + rank_lex) + 1.0 / (60 + rank_vec)`) plus title/tag/similarity rerank boosts.
- **Non-Blocking Remote Indexing**:
  - When a remote `OpenAiCompatibleEmbeddingProvider` (`IsLocalFast == false`) is configured, `SearchAsync` never blocks on HTTP `/v1/embeddings` or SQLite write transactions; missing tasks are enqueued onto a bounded background `Channel` worker (batch size ≤32, retries strictly limited to transient 429/5xx/network faults — never 400/401/403).
- **Honest Capability Boundary**:
  - Default offline `local-ngram-hash-256` provides fast lexical/subword vector recall with zero network dependency, but has **0% true cross-lingual synonym understanding** (transparently measured in `evals/eval_search.py`'s `paraphrase-crosslingual` category). Configure `TODOAGENT_EMBEDDING_MODEL` (e.g., `text-embedding-3-small` or Ollama `bge-m3`) for true neural semantic retrieval.
  - Up to ~50k tasks fits comfortably in memory (~50 MB for 256-dim floats, sub-15 ms p95). Beyond 100k tasks, migrate the vector branch to `sqlite-vec` or PostgreSQL `pgvector` HNSW.

---

## 5. Security & LAN Sync Protocol (`TodoAgent.Sync`)

- **Transport Security**: Embedded ASP.NET Core Kestrel listens strictly over **HTTPS** using a persisted ECDSA P-256 certificate (`lan-sync-cert.pfx`, atomic `0600` write on Unix, auto-renewed within 7 days of expiry). Clients validate the host's SHA-256 certificate fingerprint (explicit pinning or TOFU).
- **Concurrency & Consistency**:
  - `POST /api/team/join`: Single `BEGIN IMMEDIATE` transaction (`AtomicJoinSubordinateAsync`) enforcing leader impersonation block (`403`), device-credential binding (`409`), and 7-day TTL `MemberSessionToken` (`expires_at`).
  - `POST /api/sync/task-update`: Single `BEGIN IMMEDIATE` transaction (`AtomicUpdateTaskAsync`) validating ownership (`403`), optimistic lock `ExpectedUpdatedAt` (`409 Conflict`, eliminating TOCTOU Lost Updates), state transitions (`400`), and strictly monotonic server timestamps.
  - `sync_revisions` persists global/roster/per-member revision counters in SQLite so host restarts never reset client `since` cursors.
- **Lifecycle Safety**: `LanTeamSyncHost` uses `SemaphoreSlim` with full async `StartAsync` / `StopAsync` / `IAsyncDisposable` (zero sync-over-async).
- **Local Secrets (`LocalSecretProtector`)**:
  - Windows: DPAPI (`ProtectedData`, `DataProtectionScope.CurrentUser`).
  - Linux/macOS: AES-256-GCM with atomic `FileStreamOptions.UnixCreateMode = 0600` key creation inside `0700` `.keyring/secret.key` (overrideable outside the settings directory via `TODOAGENT_MASTER_KEY_FILE`, e.g., `/run/secrets/todoagent.key`). Decryption failures emit structured Serilog warnings instead of failing silently.

---

## 6. Observability & MCP Protocol

- **Telemetry (`AgentTelemetryExporter`)**:
  - Subscribes via `ActivityListener` + `MeterListener` so `ActivitySource.StartActivity` is always active.
  - Hot-path callbacks perform lock-free `Channel.Writer.TryWrite` only; a background batch worker flushes dynamically UTC-date-rolled `logs/telemetry-YYYYMMDD.jsonl` (14-day retention cleanup) and batched OTLP/HTTP JSON to both `/v1/traces` and `/v1/metrics` when `OTEL_EXPORTER_OTLP_ENDPOINT` is configured.
  - Emits `gen_ai.system`, `gen_ai.request.model`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`, `gen_ai.tool.name`, and `ActivityStatusCode.Error` on faults.
- **MCP Stdio Server (`TodoAgent.McpServer`)**:
  - Concurrent JSON-RPC 2.0 dispatch (bounded semaphore + serialized stdout writer) so slow tool calls never block `ping`.
  - Enforces `initialize` handshake (`-32002`), supports `notifications/cancelled` via per-request `CancellationTokenSource`, catches unhandled exceptions into `-32603` without crashing stdio, and exposes `tools/*`, `resources/*` (`todoagent://tasks/summary`, `todoagent://tasks/overdue`, `todoagent://schemas/action-plan`), and `prompts/*` (`overdue_triage`, `split_complex_task`).

---

## 7. Failure Modes & Operations Runbook

| Failure Scenario | System Behavior & Automatic Degradation | Operator Diagnosis / Recovery |
| :--- | :--- | :--- |
| **LLM HTTP 429 / 5xx / single-attempt timeout** | Jittered exponential backoff retry (up to `MaxTransientRetries`); SSE timeout retries only if 0 chunks emitted | Inspect `logs/telemetry-YYYYMMDD.jsonl` (`todoagent.llm.retries`) and `logs/todoagent-*.log` |
| **Gateway rejects `json_schema` or `stream_options` (HTTP 400)** | Automatically cascades `json_schema → json_object → plain text` and drops `stream_options` | Transparent; no user action needed |
| **Remote `/v1/embeddings` outage or 401/403** | 400/401/403 fail immediately without retry; `SqliteHybridSearchService` degrades gracefully to SQLite FTS5 BM25 | Verify `TODOAGENT_EMBEDDING_API_KEY` / `TODOAGENT_EMBEDDING_MODEL` or unset to use offline fallback |
| **Corrupted `settings.json`** | Quarantined to `settings.json.corrupt.<timestamp>.bak`; automatically restored from rolling `settings.json.bak` | Inspect quarantined file; re-enter secrets if DPAPI/key changed |
| **LAN Sync HTTP 409 Conflict / `UNDO_CONFLICT`** | Server rejects stale write with `serverUpdatedAt`; Undo refuses to overwrite newer synced task | Pull latest snapshot (`SyncNow`) before re-applying changes |
| **Host TLS certificate compromised or expired** | Auto-renews within 7 days of expiry | Delete `lan-sync-cert.pfx`, restart host, and re-verify new SHA-256 fingerprint on clients |
| **Undo background SQLite persistence error** | Emits `UndoService.PersistenceFailed` instead of silent swallow | Check disk space / DB file permissions in `LocalApplicationData/TodoAgent/` |
