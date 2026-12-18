# TodoAgent

[![CI](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml/badge.svg)](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml)

基于 **Avalonia 11 + .NET 8 + SQLite** 构建的 **Local-first 桌面端待办与 AI 规划应用**。

核心设计目标是在保持本地优先、克制安静的桌面体验前提下，把 AI 能力严格约束在**只读检索 → 结构化方案生成 → 确定性规则校验 → 人工 Diff 审核 → 单事务提交与可撤销回滚**的闭环内，不让模型直接修改本地数据库。

> 架构契约、Schema 设计与故障降级说明见 **[docs/DESIGN_SPEC.md](docs/DESIGN_SPEC.md)**。
>
> **开箱即用**：应用内置本地 `DemoLlmClient` 与演示数据，不配置 API Key 即可运行完整的工具调用、规则校验、Diff 审核、事务提交与 Undo/Redo 流程；配置任意 OpenAI 兼容接口（如 OpenAI、DeepSeek、Qwen、Ollama）后可直接切换为实时模型规划。

---

![TodoAgent 浅色模式下的任务列表和编辑区](docs/screenshots/tasks-light.png)

[查看深色模式](docs/screenshots/tasks-dark.png)

### 核心交互一览

| AI Diff 审核卡片 + Trace 诊断面板 | 会议录音转文字 → 仅新建待办提取 |
| :---: | :---: |
| ![AI Diff 审核卡片与运行详情 Trace 诊断](docs/screenshots/ai-diff-trace.png) | ![会议转写提取待办 Diff 卡片](docs/screenshots/meeting-todos.png) |

![企业团队技能匹配与负载感知 AI 派单（支持行内微调指派人）](docs/screenshots/team-delegation.png)

---

## 1. 核心特性

### 本地优先任务管理与混合检索
- **智能视图与规范化索引**：支持收件箱、今日、已逾期、已完成、已归档视图，并通过独立 `todo_tags` 表维护标签索引。
- **双 FTS5 BM25 + 向量混合检索**：长词查询使用 `todo_items_fts`（`trigram`），2 字中文及中英混合短词使用 `todo_items_fts_bigrams`（`unicode61`）；向量检索基于按模型隔离的内存向量缓存与 SQLite `todo_search_changes` 增量变更日志，支持本机 SIMD 精确计算与后台有界队列异步建索引，可在离线特征哈希与 OpenAI 兼容 `/v1/embeddings` 模型间切换。
- **持久化 Undo / Redo 与本地凭据加密**：撤回/重做栈以增量 Diff 落库并带 `UpdatedAt` 乐观锁冲突检测；API Key 与同步凭据在 Windows 使用 DPAPI、在 Linux/macOS 使用 `0600` 密钥文件的 AES-256-GCM 加密存储（支持 `TODOAGENT_MASTER_KEY_FILE` 外置密钥路径），配置文件损坏时自动隔离备份并回滚。

### Human-in-the-loop AI 规划内核
- **显式状态机（`AgentLoopRunner`）**：按 `PrepareTurn → InvokeLlm → ExecuteTools → ValidatePlan → ScheduleRepair → Completed | Failed` 显式驱动，Prompt 与 JSON Schema 统一由版本化 `PromptRegistry` 管理。
- **事前预算与协议安全裁剪**：`TokenEstimator` 在发起请求前估算上下文与剩余输出预算；`AgentContextWindow` 按 `Assistant(tool_calls)` 与对应 `Tool` 响应成组裁剪，避免截断破坏工具调用协议。
- **多模型协议适配与流式安全**：支持 OpenAI `json_schema` / `json_object` 自动降级、SSE 流式文本与增量 `delta.tool_calls` 组装、DeepSeek `reasoning_content` 往返透传，且仅在尚未输出首段流式文本前重试瞬时故障。
- **确定性门禁与运行审计**：`ActionPlanValidator` 在展示 Diff 前拦截非法 JSON、不存在的 Task/Member ID、互斥状态变更、累计子任务超限、同名活跃任务重复创建及会议场景的非 `Create` 动作；提案与任务变更在同一 SQLite 事务中原子提交。

### 局域网协作、无头 MCP 与工程约束
- **独立局域网同步模块（`TodoAgent.Sync`）**：内置 Kestrel HTTPS 服务（持久化自签名 ECDSA P-256 证书 + SHA-256 指纹固定）、PBKDF2 领导口令校验、设备凭证绑定、HTTP 409 乐观锁及持久化单调同步版本号。
- **无头 MCP Server（`TodoAgent.McpServer`）**：基于标准输入输出提供并发 JSON-RPC 2.0 MCP 服务（`tools/*`、`resources/*`、`prompts/*` 与 `notifications/cancelled`），不依赖 ASP.NET Core，容器镜像基于 `mcr.microsoft.com/dotnet/runtime:8.0`。
- **编译期与 CI 守卫**：内置自定义 Roslyn Analyzer（`TDA001` 禁止生产代码同步阻塞等待、`TDA002` 禁止非 UI 事件处理的 `async void`），CI 在 Windows 与 Ubuntu 上执行 `-warnaserror` 编译、NuGet 漏洞扫描、分层覆盖率门禁与检索/Agent 回归评测。

---

## 2. 系统架构与依赖边界

```mermaid
flowchart TD
    Analyzers["TodoAgent.Analyzers (Roslyn)<br/>TDA001 & TDA002 Compile-Time Rules"]
    Desktop["TodoAgent.Desktop<br/>Avalonia 11 · DI · UserControls · ViewModels"]
    Sync["TodoAgent.Sync<br/>Kestrel HTTPS LAN Sync · TLS Pinning · 409 Lock"]
    Mcp["TodoAgent.McpServer<br/>Concurrent Stdio MCP Host · Eval CLI"]
    Agent["TodoAgent.Agent<br/>FSM Loop · PromptRegistry · Validator · OTel"]
    Infra["TodoAgent.Infrastructure<br/>SQLite v8 · Hybrid Search · Audio · Encrypted Settings"]
    Domain["TodoAgent.Domain<br/>Pure C# Aggregates & Repository Contracts"]

    Analyzers -.->|"Compile-Time Rules"| Desktop & Sync & Mcp & Agent & Infra & Domain
    Desktop --> Agent & Infra & Sync & Domain
    Sync --> Infra & Domain
    Mcp --> Agent & Infra & Domain
    Agent -->|"Read-Only Contracts"| Domain
    Infra --> Domain
```

---

## 3. 评测与适用范围

`evals/eval_search.py` 与 `evals/eval_agent.py` 通过编译后的 `TodoAgent.McpServer` 执行真实 C# 检索与 Agent 管道（说明见 [evals/README.md](evals/README.md)）：

- **检索评测**：基于 60 条任务与 49 条查询，分维度度量精确词法、2 字中文短词、难负例、多相关文档（Recall@5 / nDCG@5）、跨语言同义改写与不可答查询误报率。离线模式使用本地特征哈希，跨语言语义召回通过 `--require-neural` 接入神经向量模型验证。
- **Agent 评测**：离线 CI 覆盖 9 条确定性门禁规则与 3 条端到端场景；`--live` 模式支持针对真实 OpenAI 兼容模型运行日常待办、排期拆解与会议纪要场景，并核验应用计划与 Undo 后的任务快照一致性。
- **边界说明**：应用定位于单机本地库与可信局域网协作。待审核提案可跨重启恢复，但进行中的模型请求随进程结束；云端多租户或分布式部署不在当前范围内。

---

## 4. 快速开始

```bash
git clone https://github.com/aneigeer/TodoAgent.git
cd TodoAgent

dotnet restore TodoAgent.sln
dotnet build TodoAgent.sln --configuration Release --no-restore -warnaserror
dotnet test TodoAgent.sln --configuration Release --no-build

# 运行检索与 Agent 评测
python evals/eval_search.py
python evals/eval_agent.py

# 运行大规模索引与查询基准
dotnet src/TodoAgent.McpServer/bin/Release/net8.0/TodoAgent.McpServer.dll --benchmark-scale=10000

# 可选：针对真实 OpenAI 兼容 API 运行实时评测与集成测试
TODOAGENT_API_KEY=sk-... python evals/eval_agent.py --live --base-url https://api.deepseek.com/v1 --model deepseek-flash
TODOAGENT_LIVE_LLM_TESTS=1 TODOAGENT_API_KEY=sk-... dotnet test TodoAgent.sln --configuration Release --no-build --filter "FullyQualifiedName~LiveLlmIntegrationTests"

# 启动桌面端 / 启动无头 MCP Server / 构建 Linux 容器
dotnet run --project src/TodoAgent.Desktop
dotnet run --project src/TodoAgent.McpServer
docker build -t todoagent-mcp .
```

### 快捷键与本地数据路径
- **快捷键**：`Ctrl+N` 快速录入、`Ctrl+F` 搜索、`Ctrl+S` 保存、`Ctrl+Z` 撤回、`Ctrl+Y` / `Ctrl+Shift+Z` 重做、`Ctrl+Shift+N` 新建便签、`Ctrl+1` / `Ctrl+2` 切换列表与 AI 面板。
- **数据目录（`LocalApplicationData/TodoAgent/`）**：`todoagent.db`（WAL + Schema v8）、`settings.json`（加密存储 + `.bak`）、`.keyring/secret.key`（Linux/macOS `0700`/`0600`，可用 `TODOAGENT_MASTER_KEY_FILE` 覆盖）、`lan-sync-cert.pfx`（加密持久化的 ECDSA P-256 证书）、`logs/todoagent-YYYYMMDD.log`、`logs/telemetry-YYYYMMDD.jsonl`。

---

## 5. 目录结构

```text
TodoAgent/
├── .editorconfig                 # 代码风格与 TDA001/TDA002 严重级别配置
├── Directory.Build.props         # Nullable、TreatWarningsAsErrors、Roslyn Analyzer 注入
├── Dockerfile                    # 非 root 多阶段构建（dotnet/runtime:8.0）
├── docs/DESIGN_SPEC.md           # 架构规格书、Schema 契约与运维降级手册
├── evals/                        # 检索、规则门禁与 Agent 评测数据集和驱动脚本
├── src/
│   ├── TodoAgent.Analyzers/      # Roslyn Analyzer（TDA001 / TDA002）
│   ├── TodoAgent.Domain/         # 纯 C# 领域模型、规则与只读/持久层契约
│   ├── TodoAgent.Agent/          # FSM 编排、OpenAI 兼容客户端、校验门禁、OTel 导出
│   ├── TodoAgent.Infrastructure/ # SQLite 仓储、混合检索、音频采集与加密配置
│   ├── TodoAgent.Sync/           # Kestrel HTTPS 局域网同步主机与客户端
│   ├── TodoAgent.McpServer/      # 并发 stdio MCP Server 与评测 CLI 入口
│   └── TodoAgent.Desktop/        # Avalonia 11 桌面 UI、控件与模块化 ViewModels
└── tests/TodoAgent.Tests/        # 单元测试、SQLite 集成测试、协议回放与可选实机测试
```

---

## License

MIT License — 详见 [LICENSE](LICENSE)。
