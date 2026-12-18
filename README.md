# TodoAgent

[![CI](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml/badge.svg)](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml)

一个基于 **Avalonia 11 + .NET 8 + SQLite（双 FTS5 BM25 和增量向量索引）** 构建的 **Local-first 桌面端待办应用**，内置**显式状态机 Human-in-the-loop AI 规划内核**、**独立 `TodoAgent.Sync` Kestrel HTTPS 局域网协作模块**、**并发 stdio无头 MCP Server（精简 `dotnet/runtime:8.0` 镜像）**、**自定义 Roslyn Analyzer（`TDA001`/`TDA002`）** 与 **驱动真实 C# 二进制的分类难例评测套件**。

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
   - **双 FTS5 BM25 + 无截断内存缓存混合检索**：≥3 字查询走 `todo_items_fts`（`trigram`），2 字中文（如 `"组会"`、`"报销"`）与混合短词（如 `"AI 面试"`）走预分词 **`todo_items_fts_bigrams`（`unicode61`）原生 BM25**，彻底消除中文短词全表 `LIKE` 退化；向量层采用按模型隔离的**内存向量缓存**（无 500 条截断、热查询零 BLOB 反序列化、仅按需水合 Top-K 命中项），支持通过 `ConfigurableEmbeddingProvider` 切换批量 `/v1/embeddings` 真语义模型，SQLite 事务记录任务新增、修改与删除。热查询读增量，远端文档索引在有界队列中合并处理。向量排序在本机以 SIMD 计算精确相似度。
   - **桌面级操作手感与持久化 Undo / Redo**：支持带并发冲突校验的 `Ctrl+Z` 撤回与 `Ctrl+Y` 重做、增量 Diff 同步 `undo_history`、失败告警事件 `PersistenceFailed`、DPAPI / 原子 `0600` AES-256-GCM 凭证加密（支持 `TODOAGENT_MASTER_KEY_FILE` 外置密钥路径）与 `.bak` 损坏隔离恢复。
2. **显式状态机与多模型协议**
   - **显式有限状态机（`AgentLoopRunner`）**：`PrepareTurn → InvokeLlm → (ExecuteTools → PrepareTurn)* → ValidatePlan → (ScheduleRepair → PrepareTurn)* → Completed | Failed`，将 Prompt 与 Schema 抽离至版本化 `PromptRegistry`（`2026.12-v3`）。
   - **事前 Token 预算 + 协议安全上下文裁剪**：`TokenEstimator` 区分中日韩文字/JSON/ASCII 估算 Token，在发请求前执行**事前预算熔断**；上下文裁剪按 `Assistant(tool_calls)` + 配对 `Tool` 响应作为原子块驱逐，超长工具输出以合法 JSON 摘要表示。首次调用前检查预算，并按剩余预算限制模型输出。
   - **Structured Outputs 与流式安全**：在兼容端点发送 OpenAI 严格 `json_schema`。DeepSeek Chat Completions 使用 JSON Object。兼容端点可在拒绝响应格式时级联降级；支持文本与 `delta.tool_calls` SSE 流式组装、DeepSeek `reasoning_content` 往返透传，以及**防流式重试污染**（已吐出首段文本后不再静默重试拼接脏内容）。
   - **确定性门禁与多轮运行审计**：`ActionPlanValidator` 拦截幻觉 ID、互斥动作、累计子任务超限、重复创建幂等冲突（`duplicate_create`）与会议 `Create-only` 提示词注入；`IAgentRunStore` 保留 `pending / applied / dismissed / superseded` 审计历史，已保存提案的状态与任务变更在同一个事务中提交。
   - **可观测性与 MCP**：OpenTelemetry .NET SDK 按 Counter 和 Histogram 类型导出 OTLP Protobuf，支持 `OTEL_EXPORTER_OTLP_ENDPOINT` 和 `OTEL_EXPORTER_OTLP_HEADERS`。本地 JSONL 与远端导出独立。MCP 使用有界并发 stdio 传输，提供读工具、资源和提示词，并处理请求取消。
3. **编译期安全守卫与分层 CI 质量门禁**
   - 自定义 Roslyn Analyzer 检查同步等待与 `async void` 委托。Avalonia 事件处理方法须处理异步异常。
   - Kestrel 局域网同步独立拆出为 `TodoAgent.Sync`（事务内原子 HTTP 409 乐观锁 + 任务与同步版本同事务提交 + 加密保存 `lan-sync-cert.pfx` + 证书指纹固定 + `SemaphoreSlim` 全异步启停），无头 `TodoAgent.McpServer` 与 `Dockerfile` 彻底卸下 `Microsoft.AspNetCore.App`，运行在精简 **`mcr.microsoft.com/dotnet/runtime:8.0`** 镜像。
   - CI 在 Windows 和 Ubuntu 跑离线回归、分层覆盖率与依赖审计。真实模型与神经向量评测可通过单独的工作流按需运行。

---

## 2. 系统架构与依赖边界

```mermaid
flowchart TD
    Analyzers["TodoAgent.Analyzers (Roslyn)<br/>Compile-Time TDA001 & TDA002 Guards"]
    Desktop["TodoAgent.Desktop<br/>Avalonia 11 + DI + UserControls + IMessenger<br/>Split Partial ViewModels"]
    Sync["TodoAgent.Sync<br/>Embedded Kestrel HTTPS + Persisted TLS Cert<br/>Atomic 409 Lock + Durable Revisions"]
    Mcp["TodoAgent.McpServer<br/>Concurrent JSON-RPC 2.0 Stdio MCP Host<br/>Zero ASP.NET Core (dotnet/runtime:8.0)"]
    Agent["TodoAgent.Agent<br/>Explicit FSM · PromptRegistry · Structured Outputs<br/>ActionPlanValidator · OpenTelemetry SDK"]
    Infra["TodoAgent.Infrastructure<br/>SQLite v8 (Dual FTS5 + Index Change Log)<br/>DPAPI / Atomic 0600 AES-256-GCM Settings"]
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

### 3.1 检索

评测集包含 60 条任务和 49 条查询，覆盖中文短词、难负例、多相关文档和不可答查询。多文档查询同时检查 Recall@5 和 nDCG@5。不可答查询单独检查误报率。默认使用离线字符哈希，真实跨语言召回使用独立的神经向量模型门禁。

### 3.2 Agent

离线评测验证可重复的工作流。真实 DeepSeek Flash 场景集覆盖生活待办、报销、发布拆分和会议纪要。每次评测使用独立 SQLite 数据库，核对目标任务、动作和撤销后的任务快照。运行方法见 [评测说明](evals/README.md)。

### 3.3 部署范围

桌面端针对本地数据库与可信局域网协作设计。提案在确认前可以跨重启恢复。运行中的模型调用随进程结束，云端多实例、多租户和线上流量指标需要独立部署与验收。MCP 支持 stdio。万条任务基准测量单机本地检索，线上容量需要结合实际硬件和并发单独测量。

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
- 数据目录（`LocalApplicationData/TodoAgent/`）：`todoagent.db`（WAL + schema v8）、`settings.json`（加密 + `.bak`）、`.keyring/secret.key`（Linux/macOS 原子 `0700`/`0600`，可用 `TODOAGENT_MASTER_KEY_FILE` 外置）、`lan-sync-cert.pfx`（加密保存的 ECDSA P-256 证书及私钥）、`logs/todoagent-YYYYMMDD.log`、`logs/telemetry-YYYYMMDD.jsonl`。

---

## 5. 项目结构与分层测试门禁

```text
TodoAgent/
├── .editorconfig                         # 统一代码风格与 TDA001/TDA002 严重级别
├── Directory.Build.props                 # Nullable、latest 分析、WarningsAsErrors、注入自定义 Analyzer
├── Dockerfile                            # 多阶段非 root Linux 镜像（精简 dotnet/runtime:8.0）
├── docs/DESIGN_SPEC.md                   # 正式技术规格书、状态机契约、成本模型与故障降级 Runbook
├── evals/                                # 检索、离线护栏与真实模型场景集
├── src/
│   ├── TodoAgent.Analyzers/              # 自定义 Roslyn Analyzer（TDA001 禁同步阻塞 · TDA002 禁非 UI async void）
│   ├── TodoAgent.Domain/                 # 纯 C# 聚合根与只读/运行审计契约（行覆盖 87.36%）
│   ├── TodoAgent.Agent/                  # 显式状态机、PromptRegistry、TokenEstimator、JSON Schema、异步 OTel（83.90%）
│   ├── TodoAgent.Infrastructure/         # SQLite、增量索引、加密配置
│   ├── TodoAgent.Sync/                   # 独立 Kestrel 持久化 HTTPS 局域网同步与原子 409 乐观锁（75.83%）
│   ├── TodoAgent.McpServer/              # 并发 stdio MCP Server + --eval-search/--eval-agent/--benchmark-scale
│   └── TodoAgent.Desktop/                # Avalonia 11 UI、DI、UserControls、IMessenger、模块化 Partial ViewModels
└── tests/TodoAgent.Tests/                # 编译期规则、真实 SQLite、协议回放和可选 API 集成测试
```

---

## License

MIT License — 详见 [LICENSE](LICENSE)。
