# TodoAgent

[![CI](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml/badge.svg)](https://github.com/aneigeer/TodoAgent/actions/workflows/ci.yml)

一个基于 **Avalonia 11 + .NET 8 + SQLite FTS5** 构建的 **Local-first 桌面端待办应用**，内置**受控的 Human-in-the-loop AI 规划助手**。

> **零配置即可完整体验**：默认内置 `DemoLlmClient` 本地引擎与首次启动演示数据，**无需任何 API Key**，克隆后一条 `dotnet run` 即可完整走通「只读 Tool Calling → 门禁校验 → Diff 提案勾选 → 单事务落库 → Trace 诊断 → 一键整批撤回」全链路；也随时可在设置中切换为任意 OpenAI 兼容接口（DeepSeek / 通义千问 / OpenAI / 本地 Ollama）。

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

Todo List 是最常见的客户端题型，但真实软件与课堂 CRUD 作业的分水岭在于**高频交互的顺手度、数据安全边界，以及不确定能力的工程可控性**。TodoAgent 聚焦三个核心体验：

1. **安静、克制、像真实桌面软件的日常效率底座**
   - **智能视图**：收件箱（Inbox）、今日待办（Today）、已逾期（Overdue）、已完成（Completed）、已归档（Archived）与实时角标统计。
   - **毫秒级全文检索**：SQLite FTS5（`trigram` 分词）+ 触发器实时同步 + 短词回退，支持中/日/英跨标题、备注、标签实时过滤。
   - **桌面级操作手感**：快捷键（`Ctrl+N` 快速录入、`Ctrl+F` 实时检索、`Ctrl+S` 保存详情、`Ctrl+Z` 智能撤回）、删除与批量变更后底部 **5 秒 Undo Toast**、深浅色双主题切换、自动记忆窗口位置与尺寸、结构化滚动日志（Serilog）。
2. **把不确定的 LLM 关进确定性工程笼子的 AI 规划助手**
   - **架构级只读工具**：Agent 只能调用 `search_tasks`、`list_overdue_tasks`、`get_workload_summary` 三个只读工具，从编译期类型系统杜绝静默改库。
   - **确定性校验门禁（`ActionPlanValidator`）**：拦截畸形 JSON、幻觉 Task ID、非法日期、无效状态流转、空更新及单次超限批量操作，并带结构化错误信息自动重试自修复（最多 2 次）。
   - **Human-in-the-loop 审核闭环**：所有拟议变更（`Create / Update / Complete / Archive / SplitSubtasks`）以 **Diff 提案卡片**逐条展示，支持用户自由勾选/取消，点击确认后走单 SQLite 事务落库，并支持整批一键 `Ctrl+Z` 撤回。
   - **会议录音转文字 → 自动提取待办**：Windows 支持 **WASAPI Loopback（系统会议声音）+ 麦克风双路混音**（16kHz 单声道 WAV），支持 **本地离线 Whisper.net 按需下载模型**（不污染 Git 仓库）、**OpenAI 兼容 `/audio/transcriptions` 云端转写** 与 **零下载示例会议演示**；提取链路强制限制为 `Create-only` 门禁防止会议语音注入篡改旧任务。
   - **企业团队协作与局域网实时下发（真实身份校验）**：默认安静个人模式；开启「企业协作」后无任何硬编码假团队，由用户亲自填写姓名并选择「**创建领导身份（设置 PBKDF2-SHA256 加盐口令）**」或「**下属实名通过配对码加入**」。AI 通过只读工具 `list_team_members` / `get_team_workload` 实现**技能匹配 + 负载均衡拆分派发**，Diff 卡片支持**行内微调指派人**；局域网同步主机（`TcpListener`）只允许配对码注册普通下属并签发专属随机 `MemberSessionToken`，服务端只认 Token 映射身份、严禁冒充领导。
   - **可观测性（Trace 诊断面板）**：折叠面板完整呈现每一步的 `LLM / TOOL / GATE / RETRY` 耗时、入出参摘要、重试次数与 Token 估算。
3. **开箱即验的工程交付标准**
   - 全 Solution 开启 `Nullable=enable`、`AnalysisLevel=latest`、`EnforceCodeStyleInBuild=true`、`TreatWarningsAsErrors=true`。
   - 90 组自动化测试用例（79 个测试方法）覆盖四层架构边界、领域规则、SQLite FTS5 与事务取消回滚、Agent 门禁与同任务互斥/累计校验、429/5xx 瞬态重试、会议转写待办提取、本地 Whisper 完整性校验、团队负载均衡派发、PBKDF2 领导口令校验、设备凭证防同名接管与防覆盖局域网同步，以及 ViewModel 端到端交互，由 GitHub Actions 在 **Ubuntu + Windows** 双平台自动守护。

### 1.2 刻意不做什么（Non-Goals）

| Non-Goal | 为什么刻意不做 |
| :--- | :--- |
| **公网云端账号与多租户 SaaS 后端** | 避免引入公网服务器运维、账号注册和跨广域网离线冲突合并复杂度。本项目坚持 **Local-first**，即使开启「企业协作与局域网实时下发」也完全通过内置轻量主机 + 配对码在本地/局域网完成，零外部数据库与云依赖。 |
| **自由聊天框 / Agent 直接写库** | 聊天式待办助手往往“回答很热闹、操作不可控”。本项目刻意去掉闲聊态与直写工具，强制走 `Read Tools -> Structured Plan -> Validator Gate -> Human Diff Approval`。 |
| **重型项目管理（甘特图、里程碑看板）与系统常驻闹钟提醒服务** | 聚焦个人高密度任务整理、AI 辅助拆解与轻量级局域网任务派发的核心主路径，避免界面堆砌低频图表与后台常驻守护进程导致视觉与资源噪音。 |

---

## 2. 系统架构与依赖边界

### 2.1 清洁分层与单向依赖

依赖方向严格收敛到零外部依赖的 `TodoAgent.Domain`，且通过单元测试（`DomainArchitectureTests` / `InfrastructureArchitectureTests` / `AgentArchitectureTests`）在 CI 中持续守护，防止反向耦合。

```mermaid
flowchart TD
    Desktop["TodoAgent.Desktop<br/>Avalonia 11 UI + CommunityToolkit.Mvvm<br/>Composition Root"]
    Agent["TodoAgent.Agent<br/>TaskPlanningAgent + TodoReadTools<br/>ActionPlanValidator + ILlmClient"]
    Infra["TodoAgent.Infrastructure<br/>SqliteTodoRepository (FTS5)<br/>AppSettingsStore + Serilog"]
    Domain["TodoAgent.Domain<br/>Pure C# (Zero External Deps)<br/>TodoItem · AgentActionPlan · UndoBatch<br/>ITodoReadRepository · ITodoRepository"]

    Desktop --> Agent
    Desktop --> Infra
    Desktop --> Domain
    Agent -->|"Only ITodoReadRepository (Compile-time Read-Only)"| Domain
    Infra --> Domain
```

> **编译期只读防线**：仓储契约拆分为 `ITodoReadRepository`（只读查询与统计）与 `ITodoRepository : ITodoReadRepository`（增删改、单事务 `ApplyPlanAsync`、原子 `RestoreUndoBatchAsync`）。`TodoReadTools` 与 `ActionPlanValidator` 仅注入 `ITodoReadRepository`，确保 Agent 层在**类型系统层面**就无法调用任何写操作。

### 2.2 AI 规划状态机与门禁闭环

```mermaid
flowchart LR
    U["用户指令 / 一键示例"] --> S["TaskPlanningAgent<br/>组装 System Prompt + 当地日期"]
    S --> L["ILlmClient<br/>Demo / OpenAI-Compatible"]
    L -->|"Tool Calls (最多 4 轮)"| T["TodoReadTools (只读)<br/>search / overdue / summary"]
    T -->|"真实 SQLite JSON 结果"| L
    L -->|"ActionPlan JSON"| V["ActionPlanValidator<br/>Schema · 真ID · 日期 · 批量上限"]
    V -->|"不通过 & 重试 < 2"| R["回传结构化错误<br/>请求自修复"]
    R --> L
    V -->|"校验通过"| D["UI Diff 审核卡片 + Trace 面板"]
    D -->|"用户勾选并确认"| TX["SQLite 单事务 ApplyPlanAsync<br/>含 ExpectedUpdatedAt 乐观并发校验"]
    TX -->|"生成 UndoBatch 快照"| UNDO["IUndoService + 5s Undo Toast<br/>支持整批 Ctrl+Z 原子撤回"]
```

---

## 3. 关键技术选型（ADR）

### ADR-01：SQLite + FTS5（`trigram`）+ 短词回退
- **背景**：桌面 Todo 应用需要离线可靠持久化、原子批量写入，以及中/日/英混合关键词的实时检索。
- **决策**：使用 `Microsoft.Data.Sqlite`（启用 `WAL` 模式与 `foreign_keys = ON`），主表 `todo_items` 与独立子任务表 `todo_subtasks` 级联关联；建立 `todo_items_fts`（`tokenize='trigram'`）虚拟表及 `AFTER INSERT / UPDATE / DELETE` 同步触发器。
- **细节取舍**：SQLite 默认 `unicode61` 对中文/日文不切词，而 `trigram` 原生支持中日英 ≥3 字符的任意子串索引；对于 1–2 字符的短搜索词（如 `"周报"`、`"AI"`），仓储层透明回退至参数化 `LIKE ... ESCAPE '\'` 查询，兼顾中文体验与索引性能。

### ADR-02：Avalonia 11 + `CommunityToolkit.Mvvm` + 全量 Compiled Bindings
- **背景**：需要在 Windows / macOS / Linux 下提供原生质感、深浅色双主题切换与可单元测试的 MVVM 架构。
- **决策**：选用 Avalonia `11.3.23`（开启 `<AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>`）配合 `CommunityToolkit.Mvvm 8.4.2`。所有视图严格标注 `x:DataType`，绑定错误在编译期暴露；ViewModel 不依赖任何 Avalonia 视觉对象，可直接用 xUnit 快速覆盖交互流程。

### ADR-03：确定性校验门禁 + 乐观并发检查（Human-in-the-loop）
- **背景**：LLM 存在输出非法 JSON、编造不存在的 Task ID、越权批量归档等不确定性风险；同时用户可能在“生成提案”与“点击确认”之间手动编辑任务。
- **决策**：
  1. `ActionPlanValidator` 统一解析 JSON（兼容 Markdown code fence）、批量回查 SQLite 验证目标 ID 真实性、拦截越界日期/空更新/非法状态流转，以及单批上限（默认最多 10 条操作、最多 5 条归档）。
  2. 校验通过时，从数据库回填 `TargetTaskTitleSnapshot` 与 `ExpectedUpdatedAt`；最终 `ApplyPlanAsync` 在单事务内校验 `ExpectedUpdatedAt`，若任务已被修改则整批回滚并提示 `STALE_TASK_CONFLICT`。
  3. 默认 `DemoLlmClient` 严格走完同一套 Tool Calling 协议（读真实 SQLite 任务并动态生成合法 ID 提案），而非返回写死的假数据。

### ADR-04：快照式原子 `UndoBatch`
- **背景**：同时支持「撤回单条删除」与「撤回包含新增/更新/完成/归档/拆分子任务的整批 Agent 变更」。
- **决策**：采用 Memento 快照模型 `UndoBatch(PreviousStates, CreatedTaskIds)`，而非脆弱的逆操作推算。每次 `ApplyPlanAsync` 在修改同一任务前仅捕获一次深拷贝快照，撤回时在单 SQLite 事务中删除新建项并恢复全部旧快照（含子任务列表），且恢复失败时不弹出撤回栈。

### ADR-05：`.NET 8 TimeProvider` + `DateOnly`
- **背景**：任务截止日期本质是用户本地日历日期，直接使用 `DateTime.Now` 容易引发跨时区偏差与不可复现的单元测试。
- **决策**：`DueDate` 使用 `DateOnly?`，审计时间戳（`CreatedAt / UpdatedAt / CompletedAt`）统一 UTC `DateTimeOffset` 存储；所有逾期与今日判定注入 `.NET 8` 原生 `TimeProvider`，单元测试可精确模拟 JST/UTC 等时区边界。

### ADR-06：会议录音（WASAPI Loopback）+ 按需下载本地 Whisper + Create-only 门禁
- **背景**：线上会议（Zoom / Teams / 腾讯会议）中对方声音来自系统扬声器，单纯录麦克风无法采集；且离线语音模型体积在 75~466 MB，超过 GitHub 单文件 100 MB 限制。
- **决策**：
  1. 录音层通过 `NAudio.Wasapi` 同时采集 `WasapiLoopbackCapture`（系统回环音频）与 `WasapiCapture`（麦克风），停止录音后统一重采样混音为 Whisper 原生 16 kHz / 16-bit / Mono PCM WAV；非 Windows 平台编译零警告并优雅降级至 WAV 文件导入与 Demo。
  2. 本地离线识别采用 `Whisper.net`（`whisper.cpp`），模型权重不入库，由设置页按需下载到 `LocalApplicationData/TodoAgent/models/`（临时文件原子落盘，带实时进度条）；同时提供 `OpenAiCompatibleSpeechToTextService` 与零配置 `DemoSpeechToTextService`。
  3. `MeetingTranscriptPlanner` 将会议转写文本严格视为不可信数据，并在校验门禁中**硬性限制只允许生成 `Create` 提案**，防止语音内容中的 prompt injection 触发修改或归档现有任务。

### ADR-07：零管理员权限局域网实时下发（`TcpListener`）+ 负载感知 AI 派单
- **背景**：企业场景中领导需要把大目标或会议纪要拆解并实时下发到不同下属电脑，同时不希望为了演示强行要求面试官部署云端数据库或以 Windows 管理员身份配置 `netsh urlacl`。
- **决策**：
  1. `SqliteTodoRepository` 启动时自动通过 `PRAGMA table_info` 无损迁移 `assignee_id / assignee_name / assigned_by_id / assigned_by_name` 与 `team_members` 表，老数据库零数据丢失。
  2. 新增只读工具 `list_team_members` 与 `get_team_workload`，`TeamDelegationPlanner` 按技能匹配与当前活跃/逾期负载生成派发提案，`ActionPlanValidator` 验证每个 `assigneeId` 真实存在防幻觉；领导可在 Diff 卡片中行内改派后再统一落库并整批撤回。
  3. 同步主机 `LanTeamSyncHost` 基于 `System.Net.Sockets.TcpListener(IPAddress.Any, port)` 实现，无需管理员权限即可同时监听本机回环（`127.0.0.1`）与局域网 Wi-Fi IP。领导身份在本机采用 **PBKDF2-SHA256（100,000 次迭代 + 随机盐）** 口令哈希验证与锁定；局域网接入采用双凭证隔离——6 位配对码仅允许外部端实名调用 `POST /api/team/join` 注册为 `Member`（严禁冒充 `Leader`，返回 `403`），注册后由主机签发 256-bit 随机 `MemberSessionToken`，后续快照与更新接口只认服务端 Token 身份，彻底杜绝伪造请求体 `ActorMemberId` 越权。

---

## 4. 快速开始与体验指南

### 4.1 环境要求
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows / macOS / Linux 均可）

### 4.2 一键克隆、测试与运行

```bash
git clone https://github.com/aneigeer/TodoAgent.git
cd TodoAgent

dotnet restore TodoAgent.sln
dotnet build TodoAgent.sln --configuration Release --no-restore -warnaserror
dotnet test TodoAgent.sln --configuration Release --no-build
dotnet run --project src/TodoAgent.Desktop
```

### 4.3 推荐 60 秒体验路径（无需 API Key）

1. **查看预置场景**：首次启动会自动写入 6 条贴近真实工作流的演示任务（含逾期、今日、无子任务的复杂任务和已完成项）。
2. **体验快速交互**：
   - 按 `Ctrl+N` 输入标题回车快速添加；按 `Ctrl+F` 搜索 `"周报"` 或 `"SQLite"` 验证实时检索；
   - 点击侧栏标签，或在搜索框输入 `#work` 精确筛选。再次点击相同标签即可取消筛选。
   - 点击「新建便签」写下内容，按 `Ctrl+S` 保存。再次编辑时，未保存的标题和正文仅在本次运行中保留。
   - 选中正文中的几行，点击「提取待办」，勾选后点击「添加到清单」。无选区时使用整篇正文。默认本地模式按行和标点拆分，启用 API 模式后会将选区或正文发给配置的模型。一次最多建议 8 条待办。
   - 展开清单下方的属性栏即可设置状态、优先级、截止日期和标签。按 `Ctrl+S` 保存属性，子任务的增删和勾选即时生效。
   - 将鼠标移到任务行上，点击右侧的垃圾桶图标删除。可在 5 秒内点击提示中的「撤回」，也可以按 `Ctrl+Z` 恢复。
3. **体验受控 AI 规划与会议录音转待办闭环**：
   - 点击右上方的 **「会议录音」** 或 **「AI 助手」**；
   - **会议转待办**：可直接点 **「试用示例会议」** 零配置体验，或在 Windows 开会时选择「系统会议音 + 麦克风」点击 **「开始会议录音」**（也可导入本地 `.wav` 文件），停止后自动转写会议纪要并弹出 **Diff 审核卡片**（还可一键「存为便签」保留完整纪要）；如需完全离线识别真实录音，可在 **「设置 → 会议语音转写」** 一键下载本地 Whisper 模型；
   - **企业团队派发与局域网实时下发**：点击左侧栏 **「开启企业协作」→「身份与联机设置」**：
     - **领导端**：填写你自己的姓名、技能并设置领导管理口令 → 创建领导身份后，可添加下属或启动局域网派发主机（获取本机局域网地址与 6 位配对码），并在 AI 面板使用 **「AI 拆分并推荐指派」** 与 Diff 行内改派下发；
     - **下属端**（另一台同局域网电脑，或本机带 `--profile=member` 参数启动第二个实例）：填写自己姓名与技能，输入领导端地址与 6 位配对码实名加入并获取专属会话 Token，实时接收领导派发任务并回传完成进度！
   - **任务规划**：点击 **「整理逾期任务，重排今日优先级」** 或 **「把最复杂的任务拆成可执行的子任务」**；
   - 在生成的 **Diff 审核卡片**中勾选/取消任意条目，点击 **「确认应用所选变更」**；
   - 展开下方 **「运行详情」** 查看本次执行的每步 Tool Call、门禁校验耗时与 Token 估算；
   - 点击 Toast 或按 `Ctrl+Z`，验证整批 Agent 变更可一键原子撤回。
4. **接入真实 LLM（可选）**：
   - 推荐通过环境变量注入 API Key（优先级：`TODOAGENT_API_KEY` > `OPENAI_API_KEY` > 本地设置文件）：
     ```powershell
     $env:TODOAGENT_API_KEY = "sk-your-key"
     dotnet run --project src/TodoAgent.Desktop
     ```
   - 点击左下角 **「设置」**，取消勾选「使用本地演示引擎」，填写任意 OpenAI 兼容端点（如 OpenAI、DeepSeek `https://api.deepseek.com/v1`、通义千问或本地 Ollama `http://localhost:11434/v1`）与模型名即可生效。

### 4.4 快捷键与本地数据路径

| 快捷键 | 行为 |
| :--- | :--- |
| `Ctrl+Shift+N` / `Cmd+Shift+N` | 新建便签，标题留空时使用正文首行。返回后草稿仅在本次运行中保留 |
| `Ctrl+1` / `Cmd+1` | 展开或收起列表 |
| `Ctrl+2` / `Cmd+2` | 展开或收起 AI 助手 |
| `Ctrl+Shift+Enter` / `Cmd+Shift+Enter` | 在已保存便签的正文中从选区或全文提取待办，勾选后添加到清单 |
| `Ctrl+N` / `Cmd+N` | 聚焦列表底部的快速录入框（回车直接保存） |
| `Ctrl+F` / `Cmd+F` | 聚焦列表搜索框 |
| `Ctrl+S` / `Cmd+S` | 保存任务详情 |
| `Ctrl+Z` / `Cmd+Z` | 撤回最近一次删除或整批 AI 提案（在文本框内输入时保留原生文本撤回） |

本地数据统一存放在用户应用数据目录（`LocalApplicationData/TodoAgent/`）：
- 数据库：`todoagent.db`（WAL 模式）
- 配置文件：`settings.json`（原子替换写入）
- 滚动日志：`logs/todoagent-YYYYMMDD.log`（保留最近 14 天）
- 离线语音模型：`models/ggml-*.bin`（按需下载，不纳入 Git）
- 会议录音缓存：`recordings/meeting-*.wav`（16kHz 单声道 WAV）

---

## 5. 项目结构与测试策略

```text
TodoAgent/
├── Directory.Build.props                 # 统一 Nullable、latest 分析规则、WarningsAsErrors
├── TodoAgent.sln
├── .github/workflows/ci.yml              # Ubuntu + Windows 双平台自动构建与测试门禁
├── src/
│   ├── TodoAgent.Domain/                 # 纯 C# 聚合根、规则、提案与撤回契约、只读/读写仓储接口
│   ├── TodoAgent.Infrastructure/         # SQLite + FTS5 仓储、种子数据、原子配置读写、Serilog
│   ├── TodoAgent.Agent/                  # 只读 Tools、ActionPlanValidator、状态机、双实现 LLM 客户端
│   └── TodoAgent.Desktop/                # Avalonia 11 视图、深浅色主题、MVVM ViewModels、设置弹窗
└── tests/
    └── TodoAgent.Tests/
        ├── Domain/                       # 零依赖守卫、状态流转、TimeProvider 时区逾期、撤回栈测试
        ├── Infrastructure/               # CRUD、FTS5 中英检索与触发器同步、事务失败回滚、配置优先级测试
        ├── Agent/                        # 坏 JSON 自修复、幻觉 ID 拦截、批量超限、超时、Demo 端到端测试
        └── ViewModels/                   # 智能视图筛选、快速录入、删除撤回、Diff 部分勾选与整批撤回测试
```

当前共 **90 组自动化测试用例（79 个测试方法）**，全部在 CI 每次 Push / PR 时自动执行并强制 0 编译警告。

---

## 6. 已知局限与演进方向

1. **API Key 本地存储安全边界**：当前强烈建议通过环境变量 `TODOAGENT_API_KEY` / `OPENAI_API_KEY` 注入密钥；若用户选择在设置弹窗中持久化保存，目前仍以本地用户目录 JSON 文件存放。后续可按平台接入 Windows DPAPI / macOS Keychain / Linux Secret Service 加密存储。
2. **超大规模任务的短词检索与列表虚拟化**：当本地任务超过数万条时，1–2 字短词回退 `LIKE` 查询可进一步结合分词预处理或内存前缀索引优化。
3. **演进为 MCP Server**：由于 `TodoReadTools`（只读工具）与 `ActionPlanValidator`（强类型提案门禁）已完全脱离 UI 封装在 `TodoAgent.Agent` 中，后续可以极低成本增加 `TodoAgent.McpServer` 宿主项目，将同一套“只读查询 + 提案待审核队列”能力暴露给外部 IDE / AI Agent 客户端安全调用。
4. **端到端 UI Headless 测试与流式输出**：后续可引入 `Avalonia.Headless.XUnit` 覆盖窗口快捷键与对话框交互，并支持真实 LLM 规划阶段的 SSE 进度流式反馈。

---

## License

MIT License — 详见 [LICENSE](LICENSE)。
