# TodoAgent

[![CI](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml/badge.svg)](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml)

一个基于 **Avalonia 11 + .NET 8 + SQLite v5（双 FTS5 BM25 + 内存向量缓存异步混合检索）** 构建的 **Local-first 桌面端待办应用**，内置**显式状态机 Human-in-the-loop AI 规划内核**、**独立 `TodoAgent.Sync` Kestrel HTTPS 局域网协作模块**、**并发全协议无头 MCP Server（精简 `dotnet/runtime:8.0` 镜像）**、**自定义 Roslyn Analyzer（`TDA001`/`TDA002`）** 与 **驱动真实 C# 二进制的分类难例评测套件**。

> 📘 完整技术设计规格与故障降级运维手册见 **[docs/DESIGN_SPEC.md](docs/DESIGN_SPEC.md)**。
>
> **零配置即可完整体验**：默认内置 `DemoLlmClient` 与演示数据，**无需 API Key** 即可跑通完整只读 Tool Calling → 门禁校验 → Diff 审核 → 单事务落库 → 异步 OTel 落盘 → 持久化 Undo/Redo；也已接入真实 `deepseek-flash` 跑通端到端实测并在 CI 中通过 **VCR 响应磁带回放**持续守护真实多轮协议边界。

---

![TodoAgent 浅色模式下的任务列表和编辑区](docs/screenshots/tasks-light.png)

[查看深色模式](docs/screenshots/tasks-dark.png)

### 核心 AI 与协作交互一览

| AI Diff 审核卡片 + Trace 诊断面板 | 会议录音转文字 → Create-only 待办提取 |
| :---: | :---: |
| ![AI Diff 审核卡片与运行详情 Trace 诊断](docs/screenshots/ai-diff-trace.png) | ![会议转写提取 Create-only 待办 Diff 卡片](docs/screenshots/meeting-todos.png) |

![企业团队技能匹配与负载感知 AI 派单（支持行内微调指派人）](docs/screenshots/team-delegation.png)

## 1. 产品定位与工程特性

1. **安静、克制、像真实桌面软件的日常效率底座**
   - **智能视图与索引化标签**：收件箱、今日、已逾期、已完成、已归档；SQLite v5 新增独立 `todo_tags(task_id, tag_lower)` 索引表替代全表 `LIKE`。
   - **双 FTS5 BM25 + 无截断内存缓存混合检索**：≥3 字查询走 `todo_items_fts`（`trigram`），2 字中文（如 `"组会"`、`"报销"`）与混合短词（如 `"AI 面试"`）走预分词 **`todo_items_fts_bigrams`（`unicode61`）原生 BM25**，彻底消除中文短词全表 `LIKE` 退化；向量层采用按模型隔离的**内存向量缓存**（无 500 条截断、热查询零 BLOB 反序列化、仅按需水合 Top-K 命中项），支持通过 `ConfigurableEmbeddingProvider` 切换批量 `/v1/embeddings` 真语义模型，并将远端向量化与写库彻底剥离出搜索热路径（后台 `Channel` 异步索引）。
   - **桌面级操作手感与持久化 Undo / Redo**：支持带并发冲突校验的 `Ctrl+Z` 撤回与 `Ctrl+Y` 重做、增量 Diff 同步 `undo_history`、失败告警事件 `PersistenceFailed`、DPAPI / 原子 `0600` AES-256-GCM 凭证加密（支持 `TODOAGENT_MASTER_KEY_FILE` 外置密钥路径）与 `.bak` 损坏隔离恢复。
2. **生产级显式状态机 AI 编排与多模型协议硬化**
   - **显式有限状态机（`AgentLoopRunner`）**：`PrepareTurn → InvokeLlm → (ExecuteTools → PrepareTurn)* → ValidatePlan → (ScheduleRepair → PrepareTurn)* → Completed | Failed`，将 Prompt 与 Schema 抽离至版本化 `PromptRegistry`（`2026.12-v3`）。
   - **事前 Token 预算 + 协议安全上下文裁剪**：`TokenEstimator` 区分中日韩文字/JSON/ASCII 估算 Token，在发请求前执行**事前预算熔断**；上下文裁剪按 `Assistant(tool_calls)` + 配对 `Tool` 响应作为原子块驱逐，单条超长 payload 自动安全截断防 HTTP 400。
   - **Structured Outputs 与流式安全**：支持 OpenAI `json_schema` 强约束并在 400 时自动级联降级（`json_schema → json_object → plain text`）及 `stream_options` 降级；支持文本与 `delta.tool_calls` SSE 流式组装、DeepSeek `reasoning_content` 往返透传，以及**防流式重试污染**（已吐出首段文本后不再静默重试拼接脏内容）。
   - **确定性门禁与多轮运行审计**：`ActionPlanValidator` 拦截幻觉 ID、互斥动作、累计子任务超限、重复创建幂等冲突（`duplicate_create`）与会议 `Create-only` 提示词注入；`IAgentRunStore` 完整保留 `pending / applied / dismissed / superseded` 多轮审计历史。
   - **非阻塞批量 OTel 与并发全协议 MCP Server**：`AgentTelemetryExporter` 热路径仅做无锁 `Channel.TryWrite`，后台按 UTC 跨天自动滚动 `logs/telemetry-YYYYMMDD.jsonl`（14 天保留清理）并批量推送 OTLP `/v1/traces` 与 `/v1/metrics`（`gen_ai.*` 语义规范 + `ERROR` 状态）；`TodoAgent.McpServer` 并发派发防队头阻塞，支持 `initialize` 握手校验、`notifications/cancelled` 实时取消、`-32603` 异常隔离以及 `tools/*`、`resources/*`、`prompts/*`。
3. **编译期安全守卫与分层 CI 质量门禁**
   - 仓库根目录配置 `.editorconfig` 与自定义 **Roslyn Analyzer（`TodoAgent.Analyzers`）**，在编译期直接报错阻断生产代码中的同步阻塞（`TDA001`：`.GetAwaiter().GetResult()` / `.Wait()` / `.Result`）和非 UI 层 `async void`（`TDA002`）。
   - Kestrel 局域网同步独立拆出为 `TodoAgent.Sync`（事务内原子 HTTP 409 乐观锁 + SQLite 持久化单调 Revision + 持久化 `lan-sync-cert.pfx` 证书指纹固定 + `SemaphoreSlim` 全异步启停），无头 `TodoAgent.McpServer` 与 `Dockerfile` 彻底卸下 `Microsoft.AspNetCore.App`，运行在精简 **`mcr.microsoft.com/dotnet/runtime:8.0`** 镜像。
   - **132 组自动化测试用例（116 个测试方法，含 VCR 真实协议磁带回放与 8 项可选实机 LLM 集成测试）**，分层覆盖率门禁在 Ubuntu + Windows 双平台自动卡控：`Domain 87.36% (≥80%)`、`Agent 83.90% (≥80%)`、`Infrastructure 80.96% (≥75%)`、`Sync 75.83% (≥70%)`，总覆盖率 **66.79%**，传递依赖 **0 漏洞**。

---

## 2. 系统架构与依赖边界

```mermaid
flowchart TD
    Analyzers["TodoAgent.Analyzers (Roslyn)<br/>Compile-Time TDA001 & TDA002 Guards"]
    Desktop["TodoAgent.Desktop<br/>Avalonia 11 + DI + UserControls + IMessenger<br/>Split Partial ViewModels"]
    Sync["TodoAgent.Sync<br/>Embedded Kestrel HTTPS + Persisted TLS Cert<br/>Atomic 409 Lock + Durable Revisions"]
    Mcp["TodoAgent.McpServer<br/>Concurrent JSON-RPC 2.0 Stdio MCP Host<br/>Zero ASP.NET Core (dotnet/runtime:8.0)"]
    Agent["TodoAgent.Agent<br/>Explicit FSM · PromptRegistry · Structured Outputs<br/>ActionPlanValidator · Channel OTel Exporter"]
    Infra["TodoAgent.Infrastructure<br/>SQLite v5 (Dual FTS5 + Cached Async RAG)<br/>DPAPI / Atomic 0600 AES-256-GCM Settings"]
    Domain["TodoAgent.Domain<br/>Pure C# (Zero External Deps)<br/>Aggregates · ITodoReadRepository · IAgentRunStore"]

    Analyzers -.->|"Compile-Time Rules"| Desktop & Sync & Mcp & Agent & Infra & Domain
    Desktop --> Agent & Infra & Sync & Domain
    Sync --> Infra & Domain
    Mcp --> Agent & Infra & Domain
    Agent -->|"Compile-Time Read-Only Contracts"| Domain
    Infra --> Domain
```

---

## 3. 真实 C# 引擎、分类难例、万级压测与实机 LLM 评测

`evals/eval_search.py` 与 `evals/eval_agent.py` **直接驱动编译后的 C# `TodoAgent.McpServer`** 执行真实代码与真实计时，零 Python 复刻、零硬编码指标。

### 3.1 60 任务 / 38 查询分类难例检索评测（`python evals/eval_search.py`）

数据集涵盖 5 个真实维度：**精确词法**、**2 字中文/混合短词（验证 bigram FTS5 BM25）**、**难负例干扰项**、**零词面重合中英跨语言改写**与**无答案拒答**（离线默认 `local-ngram-hash-256` 回退实测）：

| 查询维度 | 数量 | C# FTS5 BM25 (`Hit@1 / MRR`) | C# Hybrid RRF (`Hit@1 / MRR`) | 结论 |
| :--- | :---: | :---: | :---: | :--- |
| `exact-lexical`（精确技术查询） | 10 | `100.0% / 1.000` | **`100.0% / 1.000`** | 精确匹配零退化 |
| `cjk-short`（`"组会"`、`"AI 面试"`、`"C# 锁"`） | 8 | `87.5% / 0.875` | **`87.5% / 0.875`** | SQLite v5 bigram FTS5 BM25 生效 |
| `hard-negative`（近似干扰项区分） | 8 | `50.0% / 0.500` | **`87.5% / 0.875`** | Hybrid 较纯 BM25 提升 **+37.5% Hit@1** |
| `paraphrase-crosslingual`（零重合跨语言） | 8 | `0.0% / 0.000` | `0.0% / 0.000` | 如实暴露离线哈希边界；需配置神经 Embedding |
| `unanswerable`（库中无相关任务） | 4 | `FP = 0%` | **`FP = 0%`** | 阈值调优（`0.22`）后零误报噪音 |
| **综合（全部有答案查询，p50 / p95）** | **34** | `61.8% / 0.618` (`0.35 / 1.91 ms`) | **`70.6% / 0.706` (`0.81 / 1.72 ms`)** | **实测无过拟合，边界透明** |

### 3.2 10,000 任务规模与内存压测（`TodoAgent.McpServer.dll --benchmark-scale=10000`）

| 指标 | 实测值（10,000 条真实 SQLite 任务） |
| :--- | :--- |
| 尾部第 10,000 条稀有任务召回（`needle_at_tail_found`） | **`true`**（彻底消除 500 条截断） |
| 10,000 条冷向量索引构建（`WarmIndexAsync`） | **582.4 ms** |
| 热查询延迟 — 双 FTS5 BM25（p50 / p95） | **4.74 ms / 9.79 ms** |
| 热查询延迟 — 全量 10k 内存向量 Hybrid RRF（p50 / p95） | **34.34 ms / 68.92 ms** |
| 10,000 条向量缓存 + 索引头托管堆增量 | **12.48 MB**（SQLite 文件体积 **27.35 MB**） |

### 3.3 真实 C# 门禁、语义 E2E 与实机 `deepseek-flash` 实测（`evals/eval_agent.py`）

- **真实 C# `ActionPlanValidator` 门禁套件**：**`9/9 (100.0%)`**（含 `duplicate_create_idempotency_blocked`、`cumulative_split_subtasks_overflow_blocked`、会议 Create-only 提示词注入拦截），`p50/p95 = 0.16 ms / 10.74 ms`。
- **离线语义 E2E 回归（`python evals/eval_agent.py`）**：**`3/3 (100.0%)`**（校验 Action 类型、逾期目标 ID、子任务数量与禁止动作），`Wall p50/p95 = 15.6 ms / 96.5 ms`。
- **实机 DeepSeek API 端到端实测（`deepseek-flash`，60 任务集 + `Prompt 2026.12-v3` + 语义断言）**：
  - `evals/eval_agent.py --live --model deepseek-flash`：**`3/3 (100.0%)`（`sem=OK`、0 次重试、`43,708 in / 6,816 out tokens`，`Wall p50/p95 = 7.23 s / 16.17 s`，估算成本 `$0.002676 / run`，OTel 实录 `16 spans / 22 metrics`）**。
  - `LiveLlmIntegrationTests`（8 项实机 API xUnit 集成测试：覆盖多轮 Tool+Undo/Redo、二字中文混合检索拆分、会议提示词注入拦截、便签过滤已完成项、企业团队技能负载派单、Structured Outputs 级联+SSE、重复创建幂等、极限上下文裁剪防 400）：**`8/8 (100.0%)`（36.2 s）**；并在 [VcrReplayTests.cs](tests/TodoAgent.Tests/Agent/VcrReplayTests.cs) 沉淀脱敏 VCR 回放测试供 CI 每次推送自动验证。

---

## 4. 快速开始与运行命令

```bash
git clone https://github.com/aneigeer/TodoAgent.git
cd TodoAgent

dotnet restore TodoAgent.sln
dotnet build TodoAgent.sln --configuration Release --no-restore -warnaserror
dotnet test TodoAgent.sln --configuration Release --no-build

# 运行真实 C# 分类难例检索评测 & 语义 Agent 评测
python evals/eval_search.py
python evals/eval_agent.py

# 运行 10,000 任务规模与内存压测
dotnet src/TodoAgent.McpServer/bin/Release/net8.0/TodoAgent.McpServer.dll --benchmark-scale=10000

# 可选：针对真实 OpenAI 兼容模型（如 DeepSeek）跑实时评测与集成测试
TODOAGENT_API_KEY=sk-... python evals/eval_agent.py --live --base-url https://api.deepseek.com/v1 --model deepseek-flash
TODOAGENT_LIVE_LLM_TESTS=1 TODOAGENT_API_KEY=sk-... dotnet test TodoAgent.sln --configuration Release --no-build --filter "FullyQualifiedName~LiveLlmIntegrationTests"

# 启动桌面应用 / 启动无头 MCP Server / 构建精简 Linux 容器（runtime:8.0）
dotnet run --project src/TodoAgent.Desktop
dotnet run --project src/TodoAgent.McpServer
docker build -t todoagent-mcp .
```

### 快捷键与本地数据路径

- 快捷键：`Ctrl+N` 快速录入、`Ctrl+F` 搜索、`Ctrl+S` 保存、`Ctrl+Z` 并发安全撤回、`Ctrl+Y` / `Ctrl+Shift+Z` 重做、`Ctrl+Shift+N` 新建便签、`Ctrl+1`/`Ctrl+2` 切换列表/AI 面板。
- 数据目录（`LocalApplicationData/TodoAgent/`）：`todoagent.db`（WAL + v5 Schema）、`settings.json`（加密 + `.bak`）、`.keyring/secret.key`（Linux/macOS 原子 `0700`/`0600`，可用 `TODOAGENT_MASTER_KEY_FILE` 外置）、`lan-sync-cert.pfx`（持久化 ECDSA P-256 证书）、`logs/todoagent-YYYYMMDD.log`、`logs/telemetry-YYYYMMDD.jsonl`。

---

## 5. 项目结构与分层测试门禁

```text
TodoAgent/
├── .editorconfig                         # 统一代码风格与 TDA001/TDA002 严重级别
├── Directory.Build.props                 # Nullable、latest 分析、WarningsAsErrors、注入自定义 Analyzer
├── Dockerfile                            # 多阶段非 root Linux 镜像（精简 dotnet/runtime:8.0）
├── docs/DESIGN_SPEC.md                   # 正式技术规格书、状态机契约、成本模型与故障降级 Runbook
├── evals/                                # 60 任务 / 38 分类查询 / 9 门禁 / 语义 E2E 真实 C# 评测套件
├── src/
│   ├── TodoAgent.Analyzers/              # 自定义 Roslyn Analyzer（TDA001 禁同步阻塞 · TDA002 禁非 UI async void）
│   ├── TodoAgent.Domain/                 # 纯 C# 聚合根与只读/运行审计契约（行覆盖 87.36%）
│   ├── TodoAgent.Agent/                  # 显式状态机、PromptRegistry、TokenEstimator、JSON Schema、异步 OTel（83.90%）
│   ├── TodoAgent.Infrastructure/         # SQLite v5（双 FTS5 + 索引标签 + 异步缓存 RAG）、加密配置（81.07%）
│   ├── TodoAgent.Sync/                   # 独立 Kestrel 持久化 HTTPS 局域网同步与原子 409 乐观锁（75.83%）
│   ├── TodoAgent.McpServer/              # 并发全协议 MCP Server + --eval-search/--eval-agent/--benchmark-scale
│   └── TodoAgent.Desktop/                # Avalonia 11 UI、DI、UserControls、IMessenger、模块化 Partial ViewModels
└── tests/TodoAgent.Tests/                # 132 组测试（116 方法）：架构守卫、并发 409、VCR 回放、620+ 规模与 8 项实时 LLM 集成
```

---

## License

MIT License — 详见 [LICENSE](LICENSE)。
