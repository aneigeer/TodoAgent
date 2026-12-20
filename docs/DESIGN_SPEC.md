# TodoAgent Technical Design Specification & Operations Runbook

> **Document Version**: 2.3.0 (`SQLite Schema v9`, `Prompt 2026.12-v4`, `MCP 2024-11-05`)
> **Scope**: Architecture invariants, storage schema, agent state machine and wire contracts, hybrid search design, LAN sync security, telemetry, and failure runbook.

---

## 1. System Overview & Architectural Invariants

TodoAgent is a **local-first desktop task manager** built on Avalonia 11, .NET 8, and SQLite. AI planning runs strictly behind read-only tool interfaces and a deterministic validation gate, requiring explicit human review before any write transaction executes. LAN synchronization is isolated in `TodoAgent.Sync`, keeping `TodoAgent.Infrastructure` and the headless `TodoAgent.McpServer` free of ASP.NET Core dependencies (`mcr.microsoft.com/dotnet/runtime:8.0`).

### 1.1 Compile-Time & CI Invariants

| Invariant | Enforcement |
| :--- | :--- |
| Zero external package dependencies in `TodoAgent.Domain` | `DomainArchitectureTests` |
| Agent layer cannot mutate persistence directly | `TodoReadTools` and `ActionPlanValidator` depend only on `ITodoReadRepository` |
| No ASP.NET Core references in `TodoAgent.Infrastructure` or `TodoAgent.McpServer` | Kestrel isolated in `TodoAgent.Sync`; `InfrastructureArchitectureTests` |
| No sync-over-async blocking (`.GetAwaiter().GetResult()`, `.Wait()`, `.Result`, `Thread.Sleep`) | Roslyn Analyzer `TDA001` (`error`, `TreatWarningsAsErrors = true`) |
| No `async void` outside exception-guarded Avalonia `*.axaml.cs` event handlers | Roslyn Analyzer `TDA002` (`error`) |
| No concrete repository casts in ViewModels | ViewModels depend strictly on `ITodoRepository`, `IUndoService`, `IAgentRunStore` |
| No vulnerable direct or transitive NuGet packages | CI `dotnet list package --vulnerable --include-transitive` check |
| Layered line coverage gates | CI enforces Domain ≥ 80%, Agent ≥ 80%, Infrastructure ≥ 75%, Sync ≥ 70%, Overall ≥ 60% |

---

## 2. Storage Engine & Schema (`SQLite Schema v9`)

`SqliteConnectionContext` manages WAL mode (`PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;` set once at initialization), per-connection `foreign_keys = ON` + `busy_timeout = 5000`, and `BEGIN IMMEDIATE` write transactions. `SqliteSchema` initializes fresh databases directly to v9 in a single transaction while supporting transactional upgrades for older schema versions (`PRAGMA user_version`).

### 2.1 Tables, Indexes & Triggers

- **`todo_items` + `todo_subtasks`**: Primary task aggregate with `ON DELETE CASCADE`, UTC ISO-8601 timestamps, `DateOnly` due dates, and normalized `title_key` indexed for active tasks (`WHERE status IN (0, 1)`) to enforce duplicate-title idempotency. Version 9 adds two flags, both off by default. The checklist order flag (`sequential_checklist`) travels with the task. Inbox confirmation (`inbox_confirmed`) stays local and resets when the due date is cleared.
- **`todo_tags (task_id, tag_lower)`**: Normalized tag lookup table (`idx_todo_tags_tag_lower`) queried via `EXISTS`.
- **`todo_items_fts` (`trigram`) + `todo_items_fts_bigrams` (`unicode61`)**: Dual FTS5 indexes. Tokens ≥ 3 characters query `todo_items_fts` (`bm25(10.0, 2.0, 4.0)`); 2-character CJK words and mixed short tokens query pre-tokenized bigrams in `todo_items_fts_bigrams` (`bm25(0.0, 10.0, 2.0, 4.0)`).
- **`todo_embeddings (task_id, model)`**: Composite primary key allowing multiple embedding models to coexist with SHA-256 `content_hash` staleness tracking.
- **`todo_search_changes`**: Trigger-maintained ring-buffered change log (last 4,096 revisions) enabling incremental in-memory index synchronization without rescanning unchanged rows.
- **`agent_runs`**: Multi-run lifecycle audit table (`pending → applied | dismissed | superseded`) indexed on `(status, updated_at DESC)`. Applying a saved proposal marks its row `applied` inside the same transaction as the task writes.
- **`undo_history`**: Incremental diff-synced Undo/Redo stacks storing `ExpectedCurrentUpdatedAt` optimistic concurrency tokens.
- **`team_members` + `team_sync_sessions` + `sync_revisions`**: Case-insensitive unique member names, referential name-sync triggers, TTL-bounded session tokens, and trigger-maintained monotonic sync revisions (`global`, `roster`, `member:<id>`).

---

## 3. Agent State Machine & Wire Contracts

### 3.1 Finite State Machine (`AgentLoopRunner`)

```mermaid
stateDiagram-v2
    [*] --> PrepareTurn
    PrepareTurn --> Failed : Context or Token Budget Exceeded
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

### 3.2 Budgeting, Context Window & Protocol Behavior

1. **Pre-Flight Token Budgeting (`TokenEstimator`)**:
   - Estimates prompt tokens distinguishing CJK characters, JSON/code punctuation, ASCII text, and chat message framing.
   - Before every `InvokeLlm` turn, `PrepareTurn` verifies remaining budget against `MaxTotalTokens` (default `32,000`) and bounds `max_tokens` / `max_completion_tokens` accordingly.
2. **Protocol-Atomic Context Trimming (`AgentContextWindow`)**:
   - Partitions `messages[2..]` into atomic units so each `Assistant(tool_calls)` message and all paired `Tool` responses are evicted together, preventing orphaned tool-call HTTP 400 errors.
   - Oversized tool outputs are summarized into valid JSON payloads rather than raw string slices.
3. **OpenAI-Compatible Transport (`OpenAiCompatibleLlmClient` + `OpenAiChatProtocol`)**:
   - Sends OpenAI Structured Outputs (`response_format: { type: "json_schema", ... }`) on final plan turns when supported, using `json_object` directly on `api.deepseek.com`, and cascades `json_schema → json_object → plain text` (and drops `stream_options`) on HTTP 400 rejections.
   - Assembles incremental SSE `delta.tool_calls` and round-trips `reasoning_content`. Transient timeout/network retries run with jittered exponential backoff only before the first stream chunk is emitted.
4. **Deterministic Validation (`ActionPlanValidator` + `ActionPlanJsonParser`)**:
   - Validates JSON structure, field constraints, live SQLite task/assignee IDs, sequential state transitions, cumulative subtask limits (≤ 20), bulk archive caps (≤ 5), duplicate active title prevention, and workflow-specific guards (such as `Create`-only for meeting transcripts).

---

## 4. Hybrid Search Architecture (`SqliteHybridSearchService`)

- **Read Path**:
  1. Executes SQLite FTS5 BM25 (`todo_items_fts` or `todo_items_fts_bigrams`).
  2. Synchronizes incremental document deltas from `todo_search_changes` and scores all eligible tasks against the warm per-model in-memory vector cache using SIMD dot products (`HybridSearchMath`).
  3. Hydrates full `TodoItem` + `SubTaskItem` aggregates only for top-K winning IDs via `GetByIdsAsync`.
  4. Combines lexical and vector ranks via Reciprocal Rank Fusion (`1.05 / (60 + rank_lex) + 1.0 / (60 + rank_vec)`) plus title, tag, similarity, and active-priority boosts.
- **Background Remote Indexing**:
  - When a remote `OpenAiCompatibleEmbeddingProvider` (`IsLocalFast == false`) is configured, search queries never block on remote `/v1/embeddings` HTTP calls; missing/stale documents are coalesced onto a bounded background `Channel` worker (batch size ≤ 64, retries restricted to transient 429/5xx/network failures).
- **Capability & Scale Boundary**:
  - Default offline `local-ngram-hash-256` provides fast lexical/subword recall with zero network dependencies, but does not capture zero-overlap cross-lingual synonyms. Configure `TODOAGENT_EMBEDDING_MODEL` (e.g. `text-embedding-3-small` or Ollama `bge-m3`) for neural semantic retrieval.
  - Up to ~50k tasks fits comfortably in memory (~50 MB for 256-dim floats). Beyond 100k tasks, migrate the vector index to `sqlite-vec` or `pgvector`.

---

## 5. Security & LAN Sync (`TodoAgent.Sync`)

- **Transport & Pinning**: `LanTeamSyncHost` runs Kestrel strictly over HTTPS using a locally persisted, encrypted ECDSA P-256 certificate (`lan-sync-cert.pfx`, auto-renewed within 7 days of expiry). `LanTeamSyncClient` validates the host SHA-256 fingerprint via explicit pinning or TOFU.
- **Access Control & Concurrency (`LanTeamAccess`, `LanTeamSyncEndpoints`, `MemberTaskUpdate`)**:
  - `POST /api/team/join`: Transactional join enforcing pairing-code rate limiting (HTTP 429), leader impersonation rejection (`403`), device-credential binding (`403`), and 7-day TTL session tokens.
  - `POST /api/sync/task-update`: Enforces ownership (`403`), member self-created task quota (`429`), delegated field restrictions, optimistic concurrency via `ExpectedUpdatedAt` (`409 Conflict`), and server-authoritative timestamps.
  - `GET /api/sync/snapshot?since=N`: Returns `Unchanged: true` when durable `sync_revisions` matches `since`, surviving host restarts.
- **Local Secrets (`LocalSecretProtector`)**:
  - Windows uses DPAPI (`DataProtectionScope.CurrentUser`); Linux/macOS uses AES-256-GCM with an atomic `0600` key in `.keyring/secret.key` (overrideable via `TODOAGENT_MASTER_KEY_FILE`).

---

## 6. Observability & MCP Server

- **Telemetry (`AgentTelemetryExporter` + `JsonlTelemetrySink`)**:
  - Subscribes to `AgentTelemetry.ActivitySource` and `AgentTelemetry.Meter` using lock-free `Channel` enqueueing on the hot path.
  - Background worker flushes UTC date-rolled `logs/telemetry-YYYYMMDD.jsonl` with 14-day retention cleanup.
  - When `OTEL_EXPORTER_OTLP_ENDPOINT` is configured, uses the OpenTelemetry .NET SDK to export OTLP/HTTP Protobuf traces (`/v1/traces`) and metrics (`/v1/metrics`, including explicit histogram buckets for `todoagent.agent.run.duration`) with `gen_ai.*` semantic attributes.
- **MCP Stdio Server (`McpStdioServer` + `McpCapabilities`)**:
  - Bounded concurrent JSON-RPC 2.0 dispatch with serialized stdout writes, `initialize` handshake enforcement (`-32002`), per-request cancellation via `notifications/cancelled`, and `tools/*`, `resources/*`, and `prompts/*` endpoints.

---

## 7. Failure Modes & Operations Runbook

| Failure Scenario | System Behavior & Degradation | Operator Action |
| :--- | :--- | :--- |
| **LLM HTTP 429 / 5xx / timeout** | Jittered exponential backoff up to `MaxTransientRetries`; SSE retries only before first emitted chunk | Check `logs/telemetry-YYYYMMDD.jsonl` and `logs/todoagent-*.log` |
| **Gateway rejects `json_schema` or `stream_options` (HTTP 400)** | Automatically falls back `json_schema → json_object → plain text` and omits `stream_options` | None required |
| **Remote `/v1/embeddings` outage or 401/403** | 4xx fails immediately without retry; hybrid search degrades to SQLite FTS5 BM25 | Verify `TODOAGENT_EMBEDDING_API_KEY` / `TODOAGENT_EMBEDDING_MODEL` or unset for offline fallback |
| **Corrupted `settings.json`** | Quarantined to `settings.json.corrupt.<timestamp>.bak`; restored from rolling `settings.json.bak` | Inspect quarantined file; re-enter API keys if host key changed |
| **LAN Sync HTTP 409 Conflict / `UNDO_CONFLICT`** | Rejects stale write with `serverUpdatedAt`; Undo refuses to clobber newer synced state | Pull latest snapshot before retrying edits |
| **Host TLS certificate rotated or compromised** | Auto-renews within 7 days of expiry | Delete `lan-sync-cert.pfx`, restart host, re-verify SHA-256 fingerprint on clients |
| **Undo background persistence error** | Emits `UndoService.PersistenceFailed` and logs warning | Verify disk space and file permissions in `LocalApplicationData/TodoAgent/` |
