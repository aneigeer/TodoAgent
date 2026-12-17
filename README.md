# TodoAgent

[![CI](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml/badge.svg)](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml)

一个基于 **Avalonia 11 + .NET 8 + SQLite（FTS5 BM25 + 256 维向量混合检索）** 构建的 **Local-first 桌面端待办应用**，内置**生产级 Human-in-the-loop AI 规划助手**、**嵌入式 Kestrel HTTPS 局域网协作引擎**、**无头 MCP Server（Docker 就绪）** 与 **Python Golden Dataset 评测体系**。

> **零配置即可完整体验**：默认内置 `DemoLlmClient` 本地引擎与首次启动演示数据，**无需任何 API Key**，克隆后一条 `dotnet run` 即可完整走通「混合检索只读 Tool Calling → 门禁校验 → Diff 提案勾选 → 单事务落库 → Trace / OTel 诊断 → 持久化 Undo / Redo」全链路；也随时可在设置中切换为任意 OpenAI 兼容接口（DeepSeek / 通义千问 / OpenAI / 本地 Ollama）。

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
   - **混合检索（FTS5 `bm25()` + 256 维 Embedding + RRF Rerank）**：SQLite FTS5（`trigram` 分词 + `bm25(10.0, 2.0, 4.0)` 加权排序）结合本地零依赖 256 维多语种 Embedding（可选 OpenAI `/v1/embeddings`）与 **Reciprocal Rank Fusion（RRF）重排**，兼顾中/日/英精确匹配与跨词语义召回。
   - **桌面级操作手感与持久化 Undo / Redo**：快捷键（`Ctrl+N` 快速录入、`Ctrl+F` 实时检索、`Ctrl+S` 保存详情、`Ctrl+Z` 并发安全撤回、`Ctrl+Y` / `Ctrl+Shift+Z` 重做）、底部 **5 秒 Undo Toast**、深浅色双主题、自动记忆窗口位置、DPAPI / AES-256-GCM 凭证加密落盘与 `.bak` 损坏自恢复、结构化滚动日志（Serilog）。
2. **把不确定的 LLM 关进确定性工程笼子的 AI 规划助手**
   - **架构级只读工具**：Agent 仅持有 `ITodoReadRepository`（`search_tasks` 走混合检索、`list_overdue_tasks`、`get_workload_summary`、`list_team_members`、`get_team_workload`），从编译期类型系统杜绝静默改库。
   - **生产级 `AgentLoopRunner` 编排内核**：全局耗时/Token 预算熔断、单轮 Tool Call 数量上限、只读工具 `Task.WhenAll` 并发执行、Context Window 自动裁剪、Jitter 指数退避 + 瞬态网络重试、`finish_reason` 校验、SSE 流式回调、OpenTelemetry 原生 `ActivitySource` / `Meter` 埋点，以及 SQLite `agent_runs` 待审核提案持久化（重启不丢挂起 Diff）。全链路零 `DemoLlmClient` 后门，所有规划模式统一走 `ILlmClient`。
   - **确定性校验门禁（`ActionPlanValidator`）**：拦截畸形 JSON、幻觉 Task ID、非法日期、无效状态流转、同任务累计子任务超限与互斥操作，并带结构化错误自动重试自修复（最多 2 次）。
   - **Human-in-the-loop 审核闭环**：所有拟议变更（`Create / Update / Complete / Archive / SplitSubtasks`）以 **Diff 提案卡片**逐条展示，用户自由勾选后走 `BEGIN IMMEDIATE` 单 SQLite 事务落库，支持带并发冲突校验的整批 `Ctrl+Z` 撤回与 `Ctrl+Y` 重做。
   - **会议录音转文字 → 自动提取待办**：Windows 支持 **WASAPI Loopback（系统会议音）+ 麦克风双路混音**（带单轨容量/剩余磁盘空间保护与残留临时文件启动清理），支持 **本地离线 Whisper.net 按需下载模型（SHA-256/体积校验 + 缓存权重）**、**OpenAI 兼容 `/audio/transcriptions` 云端转写** 与 **零下载示例会议演示**；提取链路强制 `Create-only` 门禁防止语音注入篡改旧任务。
   - **企业团队协作与 HTTPS 局域网实时下发**：默认安静个人模式；开启后通过 **PBKDF2-SHA256 加盐口令**管理领导身份，内置 **嵌入式 ASP.NET Core Kestrel + 自动生成 ECDSA P-256 自签名 TLS（HTTPS）+ SHA-256 证书指纹 Pinning**；支持真实 Session TTL 过期校验、`BEGIN IMMEDIATE` 原子防 TOCTOU 加入、服务端单调权威时钟、HTTP `409 Conflict` 乐观并发锁、按成员分片 Revision 与作用域 SQL 同步。
   - **无头 MCP Server 与容器化**：提供独立进程 `TodoAgent.McpServer`（JSON-RPC 2.0 over stdio），将混合检索只读工具与 `validate_action_plan` 门禁直接暴露给外部 AI Agent / IDE，并附多阶段非 root Linux `Dockerfile`。
3. **可量化的评测与开箱即验的工程交付标准**
   - 全 Solution 开启 `Nullable=enable`、`AnalysisLevel=latest`、`EnforceCodeStyleInBuild=true`、`TreatWarningsAsErrors=true`。
   - **106 组自动化测试用例（92 个测试方法）**，实测代码行覆盖率 **66.78%**（分支覆盖率 **60.28%**），由 GitHub Actions 在 **Ubuntu + Windows** 双平台自动守护 **0 警告 + ≥60% 覆盖率门禁 + NuGet 依赖漏洞扫描 + Python Golden Dataset 检索/门禁回归评测**。

### 1.2 刻意不做什么（Non-Goals）

| Non-Goal | 为什么刻意不做 |
| :--- | :--- |
| **公网云端账号与多租户 SaaS 后端** | 避免引入公网服务器运维、账号注册和跨广域网离线冲突合并复杂度。本项目坚持 **Local-first**，企业团队协作通过嵌入式 Kestrel HTTPS + 证书指纹 Pinning 在局域网零运维完成，零外部数据库依赖。 |
| **自由聊天框 / Agent 直接写库** | 聊天式待办助手往往“回答很热闹、操作不可控”。本项目刻意去掉闲聊态与直写工具，强制走 `Read Tools -> Structured Plan -> Validator Gate -> Human Diff Approval`。 |
| **重型项目管理（甘特图、里程碑看板）与系统常驻闹钟提醒服务** | 聚焦个人高密度任务整理、AI 辅助拆解、MCP 工具暴露与轻量级局域网任务派发的核心主路径，避免低频图表与常驻守护进程造成视觉与资源噪音。 |

---

## 2. 系统架构与依赖边界

### 2.1 清洁分层与单向依赖

依赖方向严格收敛到零外部依赖的 `TodoAgent.Domain`，且通过单元测试（`DomainArchitectureTests` / `InfrastructureArchitectureTests` / `AgentArchitectureTests`）在 CI 中持续守护，防止反向耦合。

```mermaid
flowchart TD
    Desktop["TodoAgent.Desktop<br/>Avalonia 11 UI + DI + UserControls + IMessenger<br/>Composition Root"]
    Mcp["TodoAgent.McpServer<br/>Headless JSON-RPC 2.0 Stdio MCP Host<br/>Linux Docker Ready"]
    Agent["TodoAgent.Agent<br/>AgentLoopRunner + TodoReadTools + OTel<br/>ActionPlanValidator + ILlmClient"]
    Infra["TodoAgent.Infrastructure<br/>SQLite (FTS5 BM25 + Embeddings RRF)<br/>Kestrel HTTPS Sync + DPAPI/AES Secrets"]
    Domain["TodoAgent.Domain<br/>Pure C# (Zero External Deps)<br/>TodoItem · AgentActionPlan · UndoBatch<br/>ITodoReadRepository · IHybridSearchService"]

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
    U["用户指令 / 会议转写 / 团队目标"] --> S["AgentLoopRunner<br/>耗时 & Token 预算 · Context 裁剪 · OTel"]
    S --> L["ILlmClient (SSE / Jitter Retry)<br/>Demo / OpenAI-Compatible"]
    L -->|"Tool Calls (并发只读, ≤6/轮)"| T["TodoReadTools<br/>Hybrid RRF Search · Overdue · Team"]
    T -->|"真实 SQLite JSON 结果"| L
    L -->|"ActionPlan JSON"| V["ActionPlanValidator<br/>Schema · 真ID · 互斥/累计 · 批量上限"]
    V -->|"不通过 & 重试 < 2"| R["回传结构化错误<br/>请求自修复"]
    R --> L
    V -->|"校验通过并持久化至 agent_runs"| D["UI Diff 审核卡片 + Trace 面板"]
    D -->|"用户勾选并确认"| TX["SQLite BEGIN IMMEDIATE 单事务<br/>含 ExpectedUpdatedAt 乐观并发校验"]
    TX -->|"写入持久化 undo_history"| UNDO["IUndoService + 5s Toast<br/>并发安全 Ctrl+Z 撤回 / Ctrl+Y 重做"]
```

---

## 3. 检索与 Agent 评测指标（`evals/`）

`evals/` 目录提供基于 Python 的 **Golden Dataset 回归评测套件**（16 条中英任务 + 12 条语义/精确/跨语言查询 + 6 组门禁安全用例），每次 CI 自动运行并校验指标门禁：

### 3.1 检索对比基准（`python evals/eval_search.py`）

| 检索策略 | Hit@1 | Hit@3 | Hit@5 | Recall@5 | MRR | p50 (ms) | p95 (ms) |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| Lexical FTS5 BM25 | 58.3% | 58.3% | 58.3% | 50.0% | 0.583 | 0.099 | 0.298 |
| Vector Cosine (256d) | 91.7% | 91.7% | 91.7% | 91.7% | 0.917 | 0.438 | 0.522 |
| **Hybrid RRF + Rerank** | **83.3%** | **100.0%** | **100.0%** | **100.0%** | **0.917** | **0.493** | **0.659** |

### 3.2 Agent 门禁与成本基准（`python evals/eval_agent.py --model gpt-4o-mini`）

- **Guardrail Accuracy**：`6/6 (100.0%)`（完整拦截幻觉 ID、先 Archive 后 Update 互斥操作、超限批量归档）
- **Latency p50 / p95**：`365.0 ms / 520.0 ms`
- **Token & 成本核算**：`5,090 input / 960 output tokens`，按 `gpt-4o-mini` 计费 `$0.000223 / run`

---

## 4. 关键技术选型（ADR）

### ADR-01：SQLite WAL 并发治理 + 版本化迁移 + Hybrid Search（BM25 + 向量 + RRF）
- **背景**：桌面 Todo 应用既要保证多线程/局域网并发写入不触发 `SQLITE_BUSY`，又要支持跨词语义检索与可演进的 Schema。
- **决策**：
  1. 启动初始化一次性设置 `PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;`，避免每次开连接重复抢库级写锁；全部写事务显式使用 `BEGIN IMMEDIATE`（`deferred: false`），杜绝 WAL 模式下先读后写升级锁绕过 `busy_timeout`。
  2. 基于 `PRAGMA user_version` 实现 `v1 → v2 → v3` 版本化迁移，包含 `team_members(name COLLATE NOCASE)` 唯一索引、成员改名/删除同步触发器、`todo_embeddings`、`agent_runs` 与 `undo_history` 表。
  3. 检索层采用 **FTS5 `trigram` + `bm25(10.0, 2.0, 4.0)`** 与 **256 维本地 Embedding（可选 OpenAI `/v1/embeddings`）** 双路召回，经 **RRF (`k=60`) + 标题/标签加权重排**输出统一相关性得分。

### ADR-02：Avalonia 11 + DI + `UserControl` + `IMessenger` + Compiled Bindings
- **背景**：需要在 Windows / macOS / Linux 下提供原生质感、可测试的 MVVM 架构与清晰的对象生命周期。
- **决策**：选用 Avalonia `11.3.23`（开启 `AvaloniaUseCompiledBindingsByDefault`）+ `CommunityToolkit.Mvvm 8.4.2` + `Microsoft.Extensions.DependencyInjection` 统一组合根；拆分 `TraceDiagnosticsView`、`UndoToastView` 等独立 `UserControl`，配合 `WeakReferenceMessenger` 解耦跨区域通知；所有 `HttpClient` 使用带 `PooledConnectionLifetime = 2m` 的 `SocketsHttpHandler`；所有窗口 `async void` 处理器均包 `try/catch` 防止进程闪退。

### ADR-03：生产级 `AgentLoopRunner` + 确定性门禁 + OpenTelemetry 可观测性
- **背景**：真实生产环境的 LLM 存在超时挂起、畸形响应、Token 失控、幻觉 ID 与重启丢失上下文等风险。
- **决策**：
  1. `AgentLoopRunner` 统一托管全部规划器：内置全局 Wall-clock 截止时间、Token 预算熔断、单轮 Tool 上限（6）、`Task.WhenAll` 并发只读工具、Context Window 裁剪、`finish_reason` 校验、Jitter 指数退避重试与 SSE 流式回调；通过 `System.Diagnostics.ActivitySource` 与 `Meter` 输出 OpenTelemetry 兼容遥测。
  2. `ActionPlanValidator` 校验 JSON（兼容代码块剥离）、批量回查真实 ID、累计同任务子任务增量与互斥动作拦截，并将待审核提案持久化至 `agent_runs` 表。
  3. 彻底移除所有 `if (client is DemoLlmClient)` 后门，演示引擎严格走统一 `ILlmClient` 协议。

### ADR-04：持久化快照式原子 `UndoBatch` + 并发冲突检测 + Redo
- **背景**：支持撤回单条删除与整批 Agent 变更，同时避免团队协作场景下 `Ctrl+Z` 静默覆盖下属刚同步上来的新进度。
- **决策**：采用 Memento 快照模型并持久化至 `undo_history`（重启保留撤回/重做栈）；撤回前逐条校验 `ExpectedCurrentUpdatedAt`，若任务已被外部同步修改则拒绝覆盖并抛出 `UNDO_CONFLICT`；同时提供完整 **Redo** 栈（`Ctrl+Y` / `Ctrl+Shift+Z`）。

### ADR-05：本地凭证加密落盘（DPAPI / AES-256-GCM）+ 损坏自恢复
- **背景**：本地 `settings.json` 需保存 API Key、配对码、会话 Token 与设备密钥，明文落盘存在泄露风险。
- **决策**：`LocalSecretProtector` 在 Windows 上通过 `ProtectedData`（DPAPI `CurrentUser`）加密、在 Linux/macOS 上通过 AES-256-GCM（`0600` 权限独立密钥文件）加密落盘，并向后兼容自动迁移旧版明文；`AppSettingsStore` 实现 `IDisposable`，维护 `.bak` 滚动备份，遇到损坏文件时隔离归档 `.corrupt.<timestamp>.bak` 并自动从 `.bak` 恢复。

### ADR-06：会议录音（WASAPI Loopback 跨平台隔离）+ 本地 Whisper 完整性校验 + Create-only 门禁
- **背景**：线上会议需同时采集系统回环与麦克风，同时不应让 Linux / 无头 Docker 构建强依赖 Windows 音频库或百兆本地推理运行时。
- **决策**：
  1. `NAudio.Wasapi` 按 Windows 平台条件编译（`ENABLE_WINDOWS_WASAPI`），`Whisper.net.Runtime` 支持 `-p:IncludeLocalWhisperRuntime=false` 裁剪；录音器内置单轨 512 MB 上限、200 MB 剩余磁盘保护与启动清理孤儿临时文件 `tmp-*.wav`。
  2. `WhisperModelManager` 具备并发下载锁与 SHA-256/精确体积校验；`WhisperLocalSpeechToTextService` 按路径缓存 `WhisperFactory` 并跳过已合规 16kHz Mono WAV 的重复重采样。
  3. `MeetingTranscriptPlanner` 强制 `Create-only` 门禁防止语音提示词注入修改旧任务。

### ADR-07：嵌入式 Kestrel HTTPS 局域网实时协作 + 证书指纹 Pinning
- **背景**：放弃脆弱的手搓 Socket HTTP 解析器与明文传输，同时保持零管理员权限、零外部数据库、开箱即用。
- **决策**：
  1. `LanTeamSyncHost` 基于嵌入式 **ASP.NET Core Kestrel** 监听 HTTPS，首次启动自动生成 **ECDSA P-256 自签名 TLS 证书**（含本机与局域网 SAN），无需管理员权限配置 `netsh urlacl`。
  2. 客户端 `LanTeamSyncClient` 通过 `SocketsHttpHandler` 执行 **SHA-256 证书指纹 Pinning**（显式校验或首次信任 TOFU），彻底阻断明文嗅探与中间人劫持。
  3. 身份与数据一致性：领导本机口令采用 PBKDF2-SHA256（100,000 次迭代）；外部加入走单事务 `BEGIN IMMEDIATE` 原子写入防 TOCTOU，签发带真实 **TTL（`expires_at`）** 的 256-bit `MemberSessionToken`；任务更新强制 `ExpectedUpdatedAt` 乐观并发校验（冲突返回 HTTP `409 Conflict`）与服务端单调时钟，防客户端时钟漂移污染；快照查询按成员作用域 SQL 过滤与独立 Revision 计数，停机时通过 `StopAsync` 优雅排空在途请求。

---

## 5. 快速开始与体验指南

### 5.1 环境要求
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows / macOS / Linux 均可）
- Python 3.12+（可选，用于运行 `evals/` 回归评测）

### 5.2 一键克隆、测试、评测与运行

```bash
git clone https://github.com/aneigeer/TodoAgent.git
cd TodoAgent

dotnet restore TodoAgent.sln
dotnet build TodoAgent.sln --configuration Release --no-restore -warnaserror
dotnet test TodoAgent.sln --configuration Release --no-build

# 运行 Python 混合检索 & Agent 门禁评测
python evals/eval_search.py
python evals/eval_agent.py --model gpt-4o-mini

# 启动桌面应用（零配置 Demo 模式）
dotnet run --project src/TodoAgent.Desktop

# 或启动无头 MCP Server（stdio JSON-RPC 2.0）
dotnet run --project src/TodoAgent.McpServer

# 或构建 Linux 容器镜像（裁剪大体积本地 Whisper 运行时）
docker build -t todoagent-mcp .
```

### 5.3 推荐 60 秒体验路径（无需 API Key）

1. **查看预置场景**：首次启动会自动写入 6 条贴近真实工作流的演示任务（含逾期、今日、无子任务的复杂任务和已完成项）。
2. **体验快速交互**：
   - 按 `Ctrl+N` 输入标题回车快速添加；按 `Ctrl+F` 搜索 `"周报"` 或 `"SQLite"` 验证实时检索；
   - 点击侧栏标签，或在搜索框输入 `#work` 精确筛选；
   - 点击「新建便签」写下内容，按 `Ctrl+S` 保存；选中正文几行点击「提取待办」批量生成任务；
   - 鼠标移到任务行点击垃圾桶删除，按 `Ctrl+Z` 撤回，再按 `Ctrl+Y` 重做。
3. **体验受控 AI 规划、会议转待办与 HTTPS 局域网派发**：
   - 点击右上方的 **「会议录音」** 或 **「AI 助手」**；
   - **会议转待办**：点 **「试用示例会议」** 零配置体验，或在 Windows 开会时选择「系统会议音 + 麦克风」录制并提取 `Create-only` Diff 卡片；
   - **企业团队派发与 HTTPS 局域网下发**：点击左侧栏 **「开启企业协作」→「身份与联机设置」**：
     - **领导端**：创建领导身份（PBKDF2 口令）→ 启动 HTTPS 局域网主机（自动展示 `https://` 地址、6 位配对码与 TLS SHA-256 指纹）；
     - **下属端**（同局域网另一台电脑，或本机带 `--profile=member` 启动第二实例）：填写姓名与技能，输入领导端 HTTPS 地址与配对码实名加入，实时同步任务并回传进度；
   - **任务规划**：点击 **「整理逾期任务，重排今日优先级」** 或 **「把最复杂的任务拆成可执行的子任务」**，在 **Diff 审核卡片**中勾选应用，展开 **「运行详情」** 查看每步 Trace，按 `Ctrl+Z` / `Ctrl+Y` 体验原子撤回与重做。
4. **接入真实 LLM（可选）**：
   - 推荐通过环境变量注入 API Key（优先级：`TODOAGENT_API_KEY` > `OPENAI_API_KEY` > 加密本地设置文件）：
     ```powershell
     $env:TODOAGENT_API_KEY = "sk-your-key"
     dotnet run --project src/TodoAgent.Desktop
     ```
   - 在 **「设置」** 中取消勾选「使用本地演示引擎」，填写 OpenAI / DeepSeek / 通义千问 / 本地 Ollama 端点与模型名即可生效。

### 5.4 快捷键与本地数据路径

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
- 数据库：`todoagent.db`（WAL 模式 + `user_version` v3 Schema）
- 配置文件：`settings.json`（敏感字段 DPAPI / AES-256-GCM 加密 + `.bak` 滚动备份）
- 局域网 TLS 证书：`lan-sync-cert.pfx`（自动生成 ECDSA P-256 自签名证书）
- 滚动日志：`logs/todoagent-YYYYMMDD.log`（保留最近 14 天）
- 离线语音模型：`models/ggml-*.bin`（按需下载，不纳入 Git）
- 会议录音缓存：`recordings/meeting-*.wav`（16kHz 单声道 WAV）

---

## 6. 项目结构与测试策略

```text
TodoAgent/
├── Directory.Build.props                 # 统一 Nullable、latest 分析规则、WarningsAsErrors
├── TodoAgent.sln
├── Dockerfile                            # 多阶段非 root Linux 无头 MCP Server 镜像
├── .github/workflows/ci.yml              # Ubuntu + Windows 构建、60% 覆盖率门禁、漏洞扫描、Python 评测
├── evals/                                # Python Golden Dataset 检索 & Agent 门禁/成本评测套件
│   ├── golden_dataset.json
│   ├── eval_search.py                    # Hit@1/3/5 · Recall@5 · MRR · p50/p95
│   └── eval_agent.py                     # 门禁准确率 · 幻觉拦截 · Token/USD 成本核算
├── src/
│   ├── TodoAgent.Domain/                 # 纯 C# 聚合根、混合检索契约、提案与 Undo/Redo 契约
│   ├── TodoAgent.Infrastructure/         # SQLite(BM25+Embeddings RRF)、Kestrel HTTPS 同步、DPAPI/AES 配置
│   ├── TodoAgent.Agent/                  # AgentLoopRunner、只读 Tools、ActionPlanValidator、OTel、SSE 客户端
│   ├── TodoAgent.McpServer/              # 无头 JSON-RPC 2.0 Stdio MCP Server
│   └── TodoAgent.Desktop/                # Avalonia 11 UI、DI、UserControls、IMessenger、ViewModels
└── tests/
    └── TodoAgent.Tests/
        ├── Domain/                       # 零依赖守卫、状态流转、时区逾期、Undo/Redo 与冲突校验
        ├── Infrastructure/               # WAL/迁移、FTS5 特殊字符、混合检索、MCP 协议、Kestrel HTTPS/409/TTL/TOCTOU、DPAPI 加密与 .bak 恢复
        ├── Agent/                        # 坏 JSON 自修复、幻觉与互斥拦截、预算熔断、并行 Tool、SSE、Jitter 重试
        └── ViewModels/                   # 智能视图筛选、快速录入、Diff 勾选与撤回/重做端到端测试
```

当前共 **106 组自动化测试用例（92 个测试方法）**，代码行覆盖率 **66.78%**，全部在 CI 每次 Push / PR 时自动执行并强制 0 编译警告。

---

## 7. 已知局限与后续演进

1. **向量索引规模扩展**：当前 `SqliteHybridSearchService` 面向本地个人/小团队（千级至万级任务）采用 SQLite 存储 Embedding + 内存余弦计算（p95 < 1 ms）；若扩展至十万级以上文档，可平滑替换为 `sqlite-vec` 或 PostgreSQL `pgvector` + HNSW 索引。
2. **Avalonia Headless UI 自动化测试**：当前核心交互已通过 ViewModel 与服务集成测试覆盖，后续可补充 `Avalonia.Headless.XUnit` 直接驱动真实窗口快捷键与焦点链路测试。
3. **局域网证书双向认证（mTLS）**：当前客户端已对服务端执行 SHA-256 证书指纹 Pinning 防止中间人攻击；后续可为每个下属设备签发客户端证书升级为 mTLS。

---

## License

MIT License — 详见 [LICENSE](LICENSE)。
