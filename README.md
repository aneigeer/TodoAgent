# TodoAgent

[![CI](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml/badge.svg)](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml)

基于 **Avalonia 11 + .NET 8 + SQLite** 构建的 **Local-first 桌面端待办与 AI 规划应用**。

> 详细技术规格、Schema 契约与故障降级说明见 **[docs/DESIGN_SPEC.md](docs/DESIGN_SPEC.md)**。  
> **零配置可体验**：内置本地 `DemoLlmClient` 与演示数据，无需 API Key 即可跑通完整只读工具调用、规则校验、Diff 审核、单事务落库与 Undo/Redo；配置任意 OpenAI 兼容接口（OpenAI、DeepSeek、Qwen、Ollama 等）后可无缝切换为实时模型。

---

![TodoAgent 浅色模式下的任务列表和编辑区](docs/screenshots/tasks-light.png)

[查看深色模式](docs/screenshots/tasks-dark.png)

### 核心交互一览

| AI Diff 审核卡片 + Trace 诊断面板 | 会议录音转文字 → 仅新建待办提取 |
| :---: | :---: |
| ![AI Diff 审核卡片与运行详情 Trace 诊断](docs/screenshots/ai-diff-trace.png) | ![会议转写提取待办 Diff 卡片](docs/screenshots/meeting-todos.png) |

![企业团队技能匹配与负载感知 AI 派单（支持行内微调指派人）](docs/screenshots/team-delegation.png)

---

## 1. 我做了什么

TodoAgent 是一个把 **日常桌面待办管理** 与 **可控 AI Agent 工作流** 结合在一起的本地优先应用，包含四个协同运行的子系统：

1. **Local-first 桌面待办客户端（`TodoAgent.Desktop`）**
   - 提供收件箱、今日待办、未来待办、已逾期、已完成、已归档智能视图，支持子任务、规范化标签索引、便签清单转待办、深浅色主题与快捷键操作。
   - 收件箱中点「确认」可将任务移出本机收件箱，保留原日期和完成状态。无日期的任务默认安排到今天，清除日期后会回到收件箱。
   - 每份清单可单独开启「按顺序执行」。手动勾选或 AI 成功生成结果后解锁下一项，执行失败或取消不会推进。默认关闭。
   - 所有变更落地到本地 SQLite（WAL 模式），支持持久化 Undo/Redo 栈及本地凭据加密存储（Windows DPAPI / Linux & macOS `0600` AES-256-GCM）。
2. **Human-in-the-loop AI 规划内核（`TodoAgent.Agent`）**
   - 覆盖四类规划场景：日常任务整理/拆解、便签未完成项提取、会议录音转文字提取待办（Windows WASAPI 采集 + 本地 Whisper / 云端 ASR）、团队成员技能与负载感知派单。
   - 内置运行期 Trace 诊断面板与 OpenTelemetry 导出（本地按日轮转 JSONL + 可选 OTLP/HTTP Protobuf）。
3. **局域网实时协作同步（`TodoAgent.Sync`）**
   - 内嵌 Kestrel HTTPS 服务实现局域网内“领导端 ↔ 成员端”实时任务下发与进度回传，包含自签名 ECDSA P-256 证书持久化、SHA-256 指纹固定、PBKDF2 口令校验、设备凭证绑定与 HTTP 409 乐观锁。
4. **无头 MCP Server 与自动化评测套件（`TodoAgent.McpServer` + `evals/`）**
   - 通过并发 stdio JSON-RPC 2.0 暴露 `tools/*`、`resources/*`、`prompts/*` 与 `notifications/cancelled`，并打包为无 ASP.NET Core 依赖的 `dotnet/runtime:8.0` 容器镜像。
   - 配套检索评测、规则门禁评测、离线/实机端到端 Agent 评测与万级数据基准测试。

---

## 2. 为什么这么做

这个项目并不是为了给待办软件套一个聊天框，而是针对 **AI Agent 落地个人与团队效率工具时最常见的四个痛点** 给出的工程解法：

### 2.1 为什么不让 LLM 直接执行写操作？
直接把 `create_task` / `delete_task` / `update_task` 暴露给模型，在真实使用中很快会遇到幻觉 ID、重复建单、提示词注入（例如会议纪要里混入“归档全部旧任务”）以及难以回滚的批量误改。  
因此本项目将 **“观察与决策”** 和 **“状态变更”** 彻底解耦：
- Agent 层在编译期就只能拿到只读接口 `ITodoReadRepository`，物理上无法直接改库；
- 模型产出的是声明式 `AgentActionPlan`，必须先通过确定性规则门禁（`ActionPlanValidator`）的逐项校验，再以 Diff 卡片交给用户勾选确认；
- 最终在单个 SQLite `BEGIN IMMEDIATE` 事务中原子落库，并生成带 `UpdatedAt` 并发令牌的 `UndoBatch`，随时可撤回。

### 2.2 为什么坚持 Local-first 与本地可降级？
待办与会议记录属于高频、私密数据，强依赖云端服务或外部向量数据库（如独立部署 Milvus / Qdrant）会显著抬高桌面端使用门槛。  
因此数据与检索全部收敛在单文件 SQLite 之上：
- 词法检索用双 FTS5（长词 `trigram` + 2 字中文与混合短词 `unicode61` bigram）解决 SQLite 原生中文短词分词退化问题；
- 向量检索用内存向量缓存 + SQLite 变更日志增量同步，默认离线哈希开箱即用，需要跨语言语义检索时可通过环境变量无缝接入 OpenAI 兼容 `/v1/embeddings` 模型，远端不可用时自动降级为 BM25 而不阻塞交互。

### 2.3 为什么把局域网同步拆为独立程序集 `TodoAgent.Sync`？
团队局域网同步需要内嵌 Kestrel HTTPS 服务器，但基础设施层与无头 MCP Server 并不需要承载 ASP.NET Core 运行时。将其拆分为独立项目后：
- 桌面端按需引用 `TodoAgent.Sync`；
- `TodoAgent.Infrastructure` 与 `TodoAgent.McpServer` 保持零 ASP.NET Core 依赖（通过架构单元测试守卫），容器镜像仅需精简的 `dotnet/runtime:8.0`。

### 2.4 为什么引入显式状态机、编译期 Analyzer 与量化评测？
LLM 输出、流式网络与桌面端异步 UI 都天然充满不确定性，靠人工点测很难长期维持质量：
- 用显式有限状态机（`AgentLoopRunner`）替代嵌套 `while` 循环，使上下文裁剪、Token 事前预算、工具并发调用和校验修复重试每一步都可追踪、可单测；
- 用自定义 Roslyn Analyzer（`TDA001` / `TDA002`）在编译期直接拦死同步阻塞等待与未捕获异常的 `async void`，避免桌面端 UI 线程死锁或进程崩溃；
- 用真实 C# 二进制驱动的 `evals/` 套件把检索召回、难负例区分、门禁拦截率和端到端 Apply/Undo 变成可复现的回归门禁。

---

## 3. 架构设计思路

### 3.1 分层依赖与边界约束

整体采用清晰的依赖倒置分层，核心原则是 **领域零外部依赖、Agent 层只读隔离、同步与传输外置**：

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

### 3.2 AI 规划控制流与核心取舍

```mermaid
flowchart LR
    Input["用户输入 / 便签 / 会议转写"] --> FSM["AgentLoopRunner (FSM)<br/>事前 Token 预算 + 协议原子裁剪"]
    FSM <-->|"只读 Tool Calling"| Tools["TodoReadTools<br/>(ITodoReadRepository + HybridSearch)"]
    FSM --> Validator["ActionPlanValidator<br/>ID / 状态机 / 重复建单 / 批量上限校验"]
    Validator -->|"不通过且未达上限"| FSM
    Validator -->|"通过"| Diff["人工 Diff 审核卡片<br/>(支持跨重启恢复)"]
    Diff -->|"确认提交"| Tx["SQLite BEGIN IMMEDIATE<br/>单事务落库 + 提案状态同步"]
    Tx --> Undo["UndoService<br/>(带 UpdatedAt 乐观锁校验)"]
```

几个关键的工程取舍：
- **协议原子上下文裁剪（`AgentContextWindow`）**：裁剪历史消息时始终把 `Assistant(tool_calls)` 和对应的 `Tool` 返回作为不可分割的原子块移除，超长工具输出压缩为合法 JSON 摘要，避免多轮对话触发模型网关 HTTP 400。
- **流式安全与格式级联降级（`OpenAiCompatibleLlmClient` + `OpenAiChatProtocol`）**：支持 `json_schema → json_object → plain text` 自动降级与 `reasoning_content` 透传；网络瞬断仅在尚未向 UI 吐出首段文本前重试，防止局部内容重复拼接。
- **增量索引与热路径解耦（`SqliteHybridSearchService` + `HybridSearchMath`）**：SQLite 触发器维护 `todo_search_changes` 环形变更日志，查询热路径只读增量变更并在内存用 SIMD 精确打分，仅对 Top-K 命中项回表水合完整聚合根；远端 Embedding 批量写入在后台有界 `Channel` 中合并执行。
- **明确的能力边界与 Non-Goals**：应用聚焦单机本地库与可信局域网小团队协作。待审核提案与同步版本号均持久化落库可跨重启恢复，但进行中的 LLM 请求随进程终止；云端多租户与分布式共识不在当前设计范围内。

---

## 4. 评测与质量门禁

`evals/eval_search.py` 与 `evals/eval_agent.py` 直接调用编译后的 `TodoAgent.McpServer` 执行真实 C# 引擎（说明见 [evals/README.md](evals/README.md)）：

- **检索评测**：60 条任务、49 条查询，按精确词法、2 字中文短词、难负例、多相关文档（Recall@5 / nDCG@5）、跨语言同义改写、不可答查询误报率六个维度独立统计。
- **Agent 评测**：离线 CI 覆盖 9 条确定性门禁规则与 3 条端到端场景；`--live` 模式支持针对真实 OpenAI 兼容模型运行日常待办、排期拆解与会议纪要场景，并验证 ApplyPlan 与 Undo 后的任务快照一致性。
- **CI 流水线（`.github/workflows/ci.yml`）**：在 Windows 与 Ubuntu 双平台执行 `-warnaserror` 编译、NuGet 依赖漏洞检查、分层行覆盖率门禁（Domain ≥ 80%、Agent ≥ 80%、Infrastructure ≥ 75%、Sync ≥ 70%、Overall ≥ 60%）以及离线检索与 Agent 评测。

---

## 5. 快速开始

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
- **数据目录（`LocalApplicationData/TodoAgent/`）**：`todoagent.db`（WAL + Schema v9）、`settings.json`（加密存储 + `.bak`）、`.keyring/secret.key`（Linux/macOS `0700`/`0600`，可用 `TODOAGENT_MASTER_KEY_FILE` 覆盖）、`lan-sync-cert.pfx`（加密持久化的 ECDSA P-256 证书）、`logs/todoagent-YYYYMMDD.log`、`logs/telemetry-YYYYMMDD.jsonl`。

---

## 6. 目录结构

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
