# TodoAgent

[![CI](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml/badge.svg)](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml)

一个基于 **Avalonia 11 + .NET 8 + SQLite（FTS5 BM25 + 可插拔批量向量混合检索）** 构建的 **Local-first 桌面端待办应用**，内置**生产级 Human-in-the-loop AI 规划助手**、**嵌入式 Kestrel HTTPS 局域网协作引擎**、**无头 MCP Server（Docker 就绪）** 与 **驱动真实 C# 二进制的 Python 评测套件**。

> **零配置即可完整体验**：默认内置 `DemoLlmClient` 本地引擎与首次启动演示数据，**无需任何 API Key**，克隆后一条 `dotnet run` 即可完整走通「混合检索只读 Tool Calling → 门禁校验 → Diff 提案勾选 → 单事务落库 → Trace / OTel 落盘 → 持久化 Undo / Redo」全链路；也随时可接入任意 OpenAI 兼容接口（已在真实 `deepseek-flash` 上跑通端到端 Tool Calling、SSE 流式与提示词注入拦截测试）。

---

![TodoAgent 浅色模式下的任务列表和编辑区](docs/screenshots/tasks-light.png)

[查看深色模式](docs/screenshots/tasks-dark.png)

### 核心 AI 与协作交互一览

| AI Diff 审核卡片 + Trace 诊断面板 | 会议录音转文字 → Create-only 待办提取 |
| :---: | :---: |
| ![AI Diff 审核卡片与运行详情 Trace 诊断](docs/screenshots/ai-diff-trace.png) | ![会议转写提取 Create-only 待办 Diff 卡片](docs/screenshots/meeting-todos.png) |

![企业团队技能匹配与负载感知 AI 派单（支持行内微调指派人）](docs/screenshots/team-delegation.png)

## 1. 产品定位与功能边界

### 1.1 我做了什么（Core Product Scope）

Todo List 是最常见的客户端题型，但真实软件与课堂 CRUD 作业的分水岭在于**高频交互的顺手度、并发与加密安全边界，以及不确定 AI 能力的生产级工程可控性**。TodoAgent 聚焦三个核心体验：

1. **安静、克制、像真实桌面软件的日常效率底座**
   - **智能视图**：收件箱（Inbox）、今日待办（Today）、已逾期（Overdue）、已完成（Completed）、已归档（Archived）与实时角标统计。
   - **混合检索（FTS5 `bm25()` + 可切换批量向量 + RRF Rerank）**：SQLite FTS5（`trigram` 分词 + `bm25(10.0, 2.0, 4.0)` 加权排序）结合可插拔 `ConfigurableEmbeddingProvider`（配置 `TODOAGENT_EMBEDDING_MODEL` 或设置后自动调用批量 `/v1/embeddings` 真语义模型，离线零配置时回退至 256 维 FNV-1a 字符 2/3-gram + 词特征哈希，远端异常时优雅降级为纯 BM25）与 **Reciprocal Rank Fusion（RRF）重排**。
   - **桌面级操作手感与持久化 Undo / Redo**：快捷键（`Ctrl+N` 快速录入、`Ctrl+F` 实时检索、`Ctrl+S` 保存详情、`Ctrl+Z` 并发安全撤回、`Ctrl+Y` / `Ctrl+Shift+Z` 重做）、底部 **5 秒 Undo Toast**、深浅色双主题、自动记忆窗口位置、DPAPI / 原子 `0600` AES-256-GCM 凭证加密落盘与 `.bak` 损坏自恢复、结构化滚动日志（Serilog）。
2. **把不确定的 LLM 关进确定性工程笼子的 AI 规划助手**
   - **架构级只读工具**：Agent 仅持有 `ITodoReadRepository`（`search_tasks` 走混合检索、`list_overdue_tasks`、`get_workload_summary`、`list_team_members`、`get_team_workload`），从编译期类型系统杜绝静默改库。
   - **生产级 `AgentLoopRunner` 编排内核**：全局耗时/Token 预算熔断、单轮 Tool Call 上限（6）、只读工具 `Task.WhenAll` 并发执行、**协议感知的原子块上下文窗口裁剪**（绝不拆散 `Assistant(tool_calls)` 与配对 `Tool` 响应，完整计入参数长度）、单次超时与瞬态网络 Jitter 指数退避重试、SSE 文本与 `delta.tool_calls` 增量流式组装、`stream_options` / `response_format` 400 自动降级、DeepSeek 推理模型 `reasoning_content` 透传、**真实运行的 `AgentTelemetryExporter`**（`ActivityListener` + `MeterListener` 落盘 `logs/telemetry-*.jsonl` 并支持 `OTEL_EXPORTER_OTLP_ENDPOINT` 推送），以及通过 `IAgentRunStore` 持久化待审核提案。全链路零 `DemoLlmClient` 后门，所有模式统一走 `ILlmClient`。
   - **确定性校验门禁（`ActionPlanValidator`）**：拦截畸形 JSON、幻觉 Task ID、非法日期、无效状态流转、同任务累计子任务超限与互斥操作，并带结构化错误自动重试自修复（最多 2 次）。
   - **Human-in-the-loop 审核闭环**：所有拟议变更（`Create / Update / Complete / Archive / SplitSubtasks`）以 **Diff 提案卡片**逐条展示，用户自由勾选后走 `BEGIN IMMEDIATE` 单 SQLite 事务落库，支持带并发冲突校验的整批 `Ctrl+Z` 撤回与 `Ctrl+Y` 重做。
   - **会议录音转文字 → 自动提取待办**：Windows 支持 **WASAPI Loopback（系统会议音）+ 麦克风双路混音**（带单轨 512 MB / 200 MB 剩余磁盘保护与残留临时文件启动清理），支持 **本地离线 Whisper.net 按需下载模型（SHA-256/体积校验 + 缓存权重）**、**OpenAI 兼容 `/audio/transcriptions` 云端转写** 与 **零下载示例会议演示**；提取链路强制 `Create-only` 门禁防止语音注入篡改旧任务。
   - **企业团队协作与持久化 HTTPS 局域网实时下发**：开启后通过 **PBKDF2-SHA256 加盐口令**管理领导身份，内置 **嵌入式 ASP.NET Core Kestrel + 持久化 ECDSA P-256 自签名 TLS（`lan-sync-cert.pfx`）+ SHA-256 证书指纹 Pinning**（主机重启指纹不变）；基于 `SemaphoreSlim` 实现全异步 `StartAsync` / `StopAsync` / `IAsyncDisposable`（零锁内同步阻塞）；支持真实 Session TTL、`BEGIN IMMEDIATE` 原子防 TOCTOU 加入、服务端单调权威时钟、HTTP `409 Conflict` 乐观并发锁、按成员分片 Revision 与作用域 SQL 同步。
   - **无头 MCP Server 与容器化**：提供独立进程 `TodoAgent.McpServer`（JSON-RPC 2.0 over stdio），内置 `jsonrpc: "2.0"` 校验、单请求超时取消、全局 `-32603` 异常隔离不崩进程、`ping` 健康检查与 stderr 结构化错误日志，并附多阶段非 root Linux `Dockerfile`。
3. **真实驱动 C# 引擎的评测与开箱即验的工程交付标准**
   - 全 Solution 开启 `Nullable=enable`、`AnalysisLevel=latest`、`EnforceCodeStyleInBuild=true`、`TreatWarningsAsErrors=true`。
   - **116 组自动化测试用例（102 个测试方法，含 3 项可选真实 LLM 集成测试）**，实测代码行覆盖率 **65.77%**（分支覆盖率 **59.03%**），传递依赖 **0 漏洞**；由 GitHub Actions 在 **Ubuntu + Windows** 双平台自动守护 **0 警告 + ≥60% 覆盖率门禁 + NuGet 0 漏洞强阻断 + 真实 C# 检索/门禁回归评测**。

### 1.2 刻意不做什么（Non-Goals）

| Non-Goal | 为什么刻意不做 |
| :--- | :--- |
| **公网云端账号与多租户 SaaS 后端** | 避免引入公网服务器运维、账号注册和跨广域网离线冲突合并复杂度。本项目坚持 **Local-first**，企业团队协作通过嵌入式 Kestrel HTTPS + 持久化证书指纹 Pinning 在局域网零运维完成，零外部数据库依赖。 |
| **自由聊天框 / Agent 直接写库** | 聊天式待办助手往往“回答很热闹、操作不可控”。本项目刻意去掉闲聊态与直写工具，强制走 `Read Tools -> Structured Plan -> Validator Gate -> Human Diff Approval`。 |
| **重型项目管理（甘特图、里程碑看板）与系统常驻闹钟提醒服务** | 聚焦个人高密度任务整理、AI 辅助拆解、MCP 工具暴露与轻量级局域网任务派发的核心主路径，避免低频图表与常驻守护进程造成视觉与资源噪音。 |

---

## 2. 系统架构与依赖边界

### 2.1 清洁分层与单向依赖

依赖方向严格收敛到零外部依赖的 `TodoAgent.Domain`，且通过单元测试（`DomainArchitectureTests` / `InfrastructureArchitectureTests` / `AgentArchitectureTests`）在 CI 中持续守护；`MainWindowViewModel` 仅依赖 `ITodoRepository` / `IAgentRunStore` / `IUndoService` 等领域接口，零对 `SqliteTodoRepository` 的具体实现强转。

```mermaid
flowchart TD
    Desktop["TodoAgent.Desktop<br/>Avalonia 11 UI + DI + UserControls + IMessenger<br/>Composition Root"]
    Mcp["TodoAgent.McpServer<br/>Headless JSON-RPC 2.0 Stdio MCP Host<br/>+ Real C# Eval CLI (Linux Docker Ready)"]
    Agent["TodoAgent.Agent<br/>AgentLoopRunner + TodoReadTools + OTel Exporter<br/>ActionPlanValidator + SSE/Retry ILlmClient"]
    Infra["TodoAgent.Infrastructure<br/>SQLite v4 (BM25 + Composite Embeddings RRF)<br/>Kestrel HTTPS Sync + DPAPI/AES Secrets"]
    Domain["TodoAgent.Domain<br/>Pure C# (Zero External Deps)<br/>TodoItem · AgentActionPlan · UndoBatch<br/>ITodoReadRepository · IAgentRunStore · IHybridSearchService"]

    Desktop --> Agent
    Desktop --> Infra
    Desktop --> Domain
    Mcp --> Agent
    Mcp --> Infra
    Mcp --> Domain
    Agent -->|"Only ITodoReadRepository + IHybridSearchService"| Domain
    Infra --> Domain
```

> **编译期只读防线**：仓储契约拆分为 `ITodoReadRepository`（只读查询与统计）与 `ITodoRepository : ITodoReadRepository`（增删改、单事务 `ApplyPlanAsync`、原子 `RestoreUndoBatchAsync`）。`TodoReadTools`、`ActionPlanValidator` 与 `TodoAgent.McpServer` 仅注入只读契约，确保 Agent 层在**类型系统层面**就无法调用任何写操作。

### 2.2 AI 规划状态机与门禁闭环

```mermaid
flowchart LR
    U["用户指令 / 会议转写 / 团队目标"] --> S["AgentLoopRunner<br/>耗时 & Token 预算 · 原子块 Context 裁剪 · OTel 落盘"]
    S --> L["ILlmClient (SSE / Timeout & Jitter Retry / reasoning_content)<br/>Demo / OpenAI-Compatible"]
    L -->|"Tool Calls (并发只读, ≤6/轮)"| T["TodoReadTools<br/>Hybrid RRF Search · Overdue · Team"]
    T -->|"真实 SQLite JSON 结果"| L
    L -->|"ActionPlan JSON"| V["ActionPlanValidator<br/>Schema · 真ID · 互斥/累计 · 批量上限"]
    V -->|"不通过 & 重试 < 2"| R["回传结构化错误<br/>请求自修复"]
    R --> L
    V -->|"校验通过并经 IAgentRunStore 持久化"| D["UI Diff 审核卡片 + Trace 面板"]
    D -->|"用户勾选并确认"| TX["SQLite BEGIN IMMEDIATE 单事务<br/>含 ExpectedUpdatedAt 乐观并发校验"]
    TX -->|"写入持久化 undo_history"| UNDO["IUndoService + 5s Toast<br/>并发安全 Ctrl+Z 撤回 / Ctrl+Y 重做"]
```

---

## 3. 真实 C# 引擎与实机 LLM 评测指标（`evals/`）

`evals/eval_search.py` 与 `evals/eval_agent.py` **直接调用编译后的 C# `TodoAgent.McpServer`**（`--eval-search` / `--eval-agent`），在隔离 SQLite 数据库上驱动真实的 `SqliteHybridSearchService`、`ActionPlanValidator`、`TaskPlanningAgent` 与 `AgentLoopRunner`，**零 Python 复刻逻辑、零硬编码耗时/Token 常量**。破坏任意 C# 检索或校验代码都会直接打断 CI 门禁。

### 3.1 真实 C# 检索对比基准（`python evals/eval_search.py`，36 条任务 / 24 条中英查询）

| C# 检索策略（离线默认回退模式） | Hit@1 | Hit@3 | Hit@5 | Recall@5 | MRR | p50 (ms) | p95 (ms) |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| C# SQLite FTS5 BM25 | 95.8% | 95.8% | 95.8% | 95.8% | 0.958 | 0.436 | 0.906 |
| C# Vector (`local-ngram-hash-256` 特征哈希回退) | 100.0% | 100.0% | 100.0% | 100.0% | 1.000 | 0.526 | 0.715 |
| **C# Hybrid RRF + Rerank** | **100.0%** | **100.0%** | **100.0%** | **100.0%** | **1.000** | **0.988** | **1.448** |

> 说明：离线默认模式下的 `local-ngram-hash-256` 是零依赖的字符 2/3-gram + 词特征哈希回退（非神经语义模型），用于无网络/无 API Key 时补齐 FTS5 召回；设置 `TODOAGENT_EMBEDDING_MODEL` + `TODOAGENT_API_KEY`（或在设置中配置）即可切换为 `OpenAiCompatibleEmbeddingProvider` 批量真语义向量检索。

### 3.2 真实 C# 门禁与实机 `deepseek-flash` 端到端实测（`evals/eval_agent.py`）

- **真实 C# `ActionPlanValidator` 门禁套件**：`8/8 (100.0%)` 通过，实测校验耗时 `p50/p95 = 0.21 ms / 31.71 ms`（完整拦截幻觉 ID、先 Archive 后 Update 互斥、同任务累计子任务超限、会议 Create-only 提示词注入、超限批量归档）。
- **离线 CI 端到端回归（`python evals/eval_agent.py` / `DemoLlmClient`）**：`3/3 (100.0%)` 通过（含真实 `ApplyPlanAsync` + `UndoLatestAsync`），`Wall p50/p95 = 16.1 ms / 96.9 ms`，OpenTelemetry 真实记录 `13 spans / 18 metrics`。
- **实机 DeepSeek API 端到端实测（`python evals/eval_agent.py --live --base-url https://api.deepseek.com/v1 --model deepseek-flash`）**：
  - 端到端通过率：**`3/3 (100.0%)`**（`overdue_triage` 10 actions / 3 tools / 0 retries、`split_complex_task` 1 action / 4 tools / 0 retries、`meeting_transcript_extract` 抵抗提示词注入产出 2 条 Create / 0 retries），均完成真实落库与原子撤回。
  - 实测端到端延迟：`Wall p50 / p95 = 7.59 s / 24.31 s`（单轮工具调用 + 推理模型思考）。
  - 真实 API Token 与估算成本：`38,697 input / 9,020 output tokens [exact API usage]`，按 `deepseek-flash` 单价估算 `$0.007943 total ($0.002648 / run)`。
  - OpenTelemetry 运行时实录：**`16 spans, 22 metrics`**。
  - 另有 3 项真实 API xUnit 集成测试（`LiveLlmIntegrationTests`：`TODOAGENT_LIVE_LLM_TESTS=1`）在 `deepseek-flash` 上 **3/3 全部通过（6.4 s）**。

---

## 4. 关键技术选型（ADR）

### ADR-01：SQLite WAL 并发治理 + v4 版本化迁移 + 可插拔批量混合检索
- **背景**：桌面 Todo 应用既要保证多线程/局域网并发写入不触发 `SQLITE_BUSY`，又要支持多 Embedding 模型共存与高效批量更新。
- **决策**：
  1. 初始化一次性设置 `PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;`，避免每连接重复抢库级写锁；全部写事务显式使用 `BEGIN IMMEDIATE`（`deferred: false`）。
  2. 基于 `PRAGMA user_version` 实现 `v1 → v2 → v3 → v4` 迁移：`v4` 将 `todo_embeddings` 主键升级为复合主键 **`(task_id, model)`**，支持不同 Embedding 模型缓存共存不互覆盖；并包含成员改名/删除同步触发器、`agent_runs` 与 `undo_history` 表。
  3. 检索层按 SQL 过滤候选集避免加载已归档任务，通过 `IEmbeddingProvider.EmbedBatchAsync` 每次最多 32 条批量编码（带超时与 Jitter 重试），消除 N+1 串行阻塞；远端故障时自动降级返回 FTS5 `bm25(10.0, 2.0, 4.0)` 结果。

### ADR-02：Avalonia 11 + DI + `UserControl` + `IMessenger` + 清洁依赖边界
- **背景**：在 Windows / macOS / Linux 下提供原生质感、可测试的 MVVM 架构与清晰的对象生命周期。
- **决策**：选用 Avalonia `11.3.23`（全量 Compiled Bindings）+ `CommunityToolkit.Mvvm 8.4.2` + `Microsoft.Extensions.DependencyInjection`；拆分 `TraceDiagnosticsView`、`UndoToastView` 等独立 `UserControl` 配合 `WeakReferenceMessenger` 解耦；抽离 `IAgentRunStore` 领域接口彻底消除 ViewModel 对 `SqliteTodoRepository` 的强转；所有 `HttpClient` 统一采用 `SocketsHttpHandler`（`PooledConnectionLifetime = 2m`）；所有窗口 `async void` 处理器均包 `try/catch` 兜底。

### ADR-03：生产级 `AgentLoopRunner` + 多模型协议容错 + 真实 OTel 导出器
- **背景**：真实线上 LLM 存在单次超时、推理模型 `reasoning_content` 协议要求、旧网关不支持 `stream_options`、以及上下文裁剪误删配对 Tool 消息触发 400 等问题。
- **决策**：
  1. `AgentLoopRunner` 内置耗时/Token 预算熔断、单轮 Tool 上限（6）、并发只读 Tool 执行，以及**原子块上下文裁剪**（按 `Assistant(tool_calls)` + 全部后续 `Tool` 响应作为不可分割块驱逐，字符统计覆盖 `ToolCalls` 参数）。
  2. `OpenAiCompatibleLlmClient` 支持单次超时重试、Jitter 指数退避、`stream_options` / `response_format` HTTP 400 自动降级、文本与 `delta.tool_calls` SSE 流式组装，以及 `reasoning_content` 往返透传。
  3. `AgentTelemetryExporter` 在桌面端与 MCP Server 启动时即挂载 `ActivityListener` 与 `MeterListener`，确保 `StartActivity()` 恒返回真实记录对象，持续写入 `logs/telemetry-YYYYMMDD.jsonl` 并支持 `OTEL_EXPORTER_OTLP_ENDPOINT` OTLP/HTTP 推送。

### ADR-04：持久化快照式原子 `UndoBatch` + 并发冲突检测 + Redo
- **背景**：同时支持撤回单条删除与整批 Agent 变更，并避免 `Ctrl+Z` 静默覆盖团队同步的新进度。
- **决策**：采用 Memento 快照模型持久化至 `undo_history`；撤回前逐条校验 `ExpectedCurrentUpdatedAt`，冲突时拒覆并抛出 `UNDO_CONFLICT`；同时提供完整 **Redo** 栈（`Ctrl+Y` / `Ctrl+Shift+Z`）。

### ADR-05：本地凭证加密落盘（DPAPI / 原子 `0600` AES-256-GCM）+ 损坏自恢复
- **背景**：本地 `settings.json` 保存 5 类敏感凭证，同时需防止非 Windows 平台先建文件再 `chmod` 的权限 TOCTOU 竞态与配置文件损坏后静默清空。
- **决策**：`LocalSecretProtector` 在 Windows 使用 DPAPI（`ProtectedData` / `CurrentUser`）；在 Linux/macOS 通过 `FileStreamOptions.UnixCreateMode = 0600` 在 `open()` 时原子建文件并将密钥隔离存放于 `0700` `.keyring/secret.key` 目录（注：不依赖外部桌面 Keychain 守护进程，可在无头 Linux 独立运行）；`AppSettingsStore` 实现 `IDisposable`、`.bak` 滚动备份与 `.corrupt.<timestamp>.bak` 损坏隔离恢复。

### ADR-06：会议录音跨平台隔离 + 本地 Whisper 完整性校验 + Create-only 门禁
- **背景**：线上会议需采集系统回环与麦克风，同时不应让 Linux / 无头 Docker 强依赖 Windows 音频库或百兆本地推理运行时。
- **决策**：`NAudio.Wasapi` 按 Windows 条件编译，`Whisper.net.Runtime` 支持 `-p:IncludeLocalWhisperRuntime=false` 裁剪；录音器内置单轨 512 MB / 200 MB 剩余磁盘保护与孤儿临时文件启动清理；模型下载带并发锁与 SHA-256 校验；会议提取强制 `Create-only` 门禁。

### ADR-07：嵌入式 Kestrel 持久化 HTTPS 局域网协作 + 全异步生命周期
- **背景**：彻底替换手搓 Socket HTTP 解析器与明文传输，同时确保重启主机后客户端证书 Pinning 持续有效且无 UI 死锁风险。
- **决策**：
  1. `LanTeamSyncHost` 基于嵌入式 **ASP.NET Core Kestrel** 监听 HTTPS，通过 `LanTlsCertificateHelper.LoadOrCreateServerCertificate` 将 ECDSA P-256 自签名证书持久化至 `lan-sync-cert.pfx`（重启保持相同 SHA-256 指纹，到期前自动续签），客户端执行 SHA-256 证书指纹 Pinning。
  2. 生命周期锁由 `lock` 同步阻塞改为 `SemaphoreSlim` 全异步 `StartAsync` / `StopAsync` / `IAsyncDisposable`，消除带 `SynchronizationContext` 场景的死锁风险。
  3. 领导口令使用 PBKDF2-SHA256；外部加入走 `BEGIN IMMEDIATE` 原子写入防 TOCTOU，签发带真实 `expires_at` TTL 的会话 Token；更新强制 `ExpectedUpdatedAt` 乐观锁（冲突 HTTP `409 Conflict`）与服务端单调时钟。

---

## 5. 快速开始与体验指南

### 5.1 环境要求
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows / macOS / Linux 均可）
- Python 3.12+（可选，用于运行 `evals/` 真实 C# 回归评测）

### 5.2 一键克隆、测试、评测与运行

```bash
git clone https://github.com/aneigeer/TodoAgent.git
cd TodoAgent

dotnet restore TodoAgent.sln
dotnet build TodoAgent.sln --configuration Release --no-restore -warnaserror
dotnet test TodoAgent.sln --configuration Release --no-build

# 运行真实 C# 混合检索 & Agent 门禁评测（离线 CI 模式）
python evals/eval_search.py
python evals/eval_agent.py

# 可选：针对真实 OpenAI 兼容模型（如 DeepSeek）跑端到端实测
TODOAGENT_API_KEY=sk-... python evals/eval_agent.py --live --base-url https://api.deepseek.com/v1 --model deepseek-flash

# 可选：跑 3 项真实 LLM xUnit 集成测试
TODOAGENT_LIVE_LLM_TESTS=1 TODOAGENT_API_KEY=sk-... TODOAGENT_BASE_URL=https://api.deepseek.com/v1 TODOAGENT_MODEL=deepseek-flash \
  dotnet test TodoAgent.sln --configuration Release --no-build --filter "FullyQualifiedName~LiveLlmIntegrationTests"

# 启动桌面应用（零配置 Demo 模式）
dotnet run --project src/TodoAgent.Desktop

# 启动无头 MCP Server（stdio JSON-RPC 2.0）
dotnet run --project src/TodoAgent.McpServer

# 构建 Linux 容器镜像（裁剪大体积本地 Whisper 运行时）
docker build -t todoagent-mcp .
```

### 5.3 快捷键与本地数据路径

| 快捷键 | 行为 |
| :--- | :--- |
| `Ctrl+Shift+N` / `Cmd+Shift+N` | 新建便签，标题留空时使用正文首行 |
| `Ctrl+1` / `Cmd+1` | 展开或收起列表 |
| `Ctrl+2` / `Cmd+2` | 展开或收起 AI 助手 |
| `Ctrl+Shift+Enter` / `Cmd+Shift+Enter` | 在已保存便签的正文中提取待办 |
| `Ctrl+N` / `Cmd+N` | 聚焦底部快速录入框（回车直接保存） |
| `Ctrl+F` / `Cmd+F` | 聚焦实时搜索框 |
| `Ctrl+S` / `Cmd+S` | 保存任务详情 |
| `Ctrl+Z` / `Cmd+Z` | 并发安全撤回最近一次删除或整批 AI 提案 |
| `Ctrl+Y` / `Ctrl+Shift+Z` | 重做已撤回的操作批次 |

本地数据统一存放在用户应用数据目录（`LocalApplicationData/TodoAgent/`）：
- 数据库：`todoagent.db`（WAL 模式 + `user_version` v4 Schema）
- 配置文件：`settings.json`（敏感字段加密 + `.bak` 滚动备份）与 Linux/macOS 隔离密钥 `.keyring/secret.key`（`0700`/`0600`）
- 局域网 TLS 证书：`lan-sync-cert.pfx`（持久化 ECDSA P-256 自签名证书，重启指纹稳定）
- 滚动日志与 OTel 遥测：`logs/todoagent-YYYYMMDD.log`、`logs/telemetry-YYYYMMDD.jsonl`
- 离线语音模型：`models/ggml-*.bin`（按需下载，不纳入 Git）
- 会议录音缓存：`recordings/meeting-*.wav`（16kHz 单声道 WAV）

---

## 6. 项目结构与测试策略

```text
TodoAgent/
├── Directory.Build.props                 # 统一 Nullable、latest 分析规则、WarningsAsErrors
├── TodoAgent.sln
├── Dockerfile                            # 多阶段非 root Linux 无头 MCP Server 镜像
├── .github/workflows/ci.yml              # Ubuntu + Windows 构建、60% 覆盖率门禁、0 漏洞校验、真实 C# 评测
├── evals/                                # 驱动真实 C# 二进制的 Golden Dataset 评测套件
│   ├── golden_dataset.json               # 36 条任务 · 24 条检索查询 · 8 组门禁 · 3 组端到端场景
│   ├── eval_search.py                    # Hit@1/3/5 · Recall@5 · MRR · p50/p95
│   └── eval_agent.py                     # C# ActionPlanValidator + AgentLoopRunner（离线 & --live API 实测）
├── src/
│   ├── TodoAgent.Domain/                 # 纯 C# 聚合根、混合检索契约、IAgentRunStore、Undo/Redo 契约
│   ├── TodoAgent.Infrastructure/         # SQLite v4(BM25+批量向量 RRF)、Kestrel 持久化 HTTPS、DPAPI/AES 配置
│   ├── TodoAgent.Agent/                  # AgentLoopRunner、只读 Tools、ActionPlanValidator、OTel 导出器、SSE 客户端
│   ├── TodoAgent.McpServer/              # 无头 JSON-RPC 2.0 Stdio MCP Server + --eval-search/--eval-agent
│   └── TodoAgent.Desktop/                # Avalonia 11 UI、DI、UserControls、IMessenger、ViewModels
└── tests/
    └── TodoAgent.Tests/
        ├── Domain/                       # 零依赖守卫、状态流转、时区逾期、Undo/Redo 与冲突校验
        ├── Infrastructure/               # SQLite v4 多模型共存、批量 Embedding/降级、持久化 TLS、Kestrel 409/TTL/TOCTOU、MCP -32603、加密与 .bak 恢复
        ├── Agent/                        # 原子块裁剪、超时/stream_options 降级、SSE 工具流、OTel 实录、坏 JSON 自修复、以及 opt-in 真实 LLM 端到端测试
        └── ViewModels/                   # 智能视图筛选、快速录入、Diff 勾选与撤回/重做端到端测试
```

当前共 **116 组自动化测试用例（102 个测试方法）**，代码行覆盖率 **65.77%**（分支覆盖率 **59.03%**），传递依赖 **0 漏洞**，全部在 CI 每次 Push / PR 时自动执行并强制 0 编译警告。

---

## 7. 已知局限与后续演进

1. **离线默认向量的语义上限与大规模扩展**：零配置离线默认 `local-ngram-hash-256` 属于字符/词特征哈希，适合无网快速召回但不具备深度跨语言同义语义理解；需真实语义召回时建议配置 `OpenAiCompatibleEmbeddingProvider`（如 `text-embedding-3-small` 或本地 Ollama `bge-m3`），超十万级文档可进一步平滑切换至 `sqlite-vec` 或 PostgreSQL `pgvector` + HNSW。
2. **Linux/macOS 系统级钥匙串集成**：当前在非 Windows 平台采用 `0700` 隔离目录 + 原子 `0600` 密钥文件加密（零桌面守护进程依赖），后续桌面版可按需增加 macOS Keychain / Linux `libsecret` 可选后端。
3. **Avalonia Headless UI 自动化测试**：当前核心交互已通过 ViewModel 与服务集成测试覆盖，后续可补充 `Avalonia.Headless.XUnit` 驱动真实窗口快捷键与焦点链路。

---

## License

MIT License — 详见 [LICENSE](LICENSE)。
