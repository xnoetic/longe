# Longe 统一记忆系统设计

[全局规划](global-plan.md) · [应用架构 v2](app-architecture.md) · [构建顺序](build-order.md) · [默认 Agent](agent.md) · [Longe Worker 设计](longe-worker.md) · [演进护栏](agent-evolution-guardrails.md) · [裁定记录](../semantics/decisions.md) · [里程碑](../semantics/milestones.md) · [记忆系统语义包](../semantics/memory/02-scenarios.md)

> **文档性质**　本文记录 [D-102](../semantics/decisions.md) 立项的新里程碑 **M11 · 统一记忆系统** 的架构、边界、数据模型、安全门禁与分期实施路线，并已吸收 [#209](https://github.com/xnoetic/longe/issues/209) 至 [#217](https://github.com/xnoetic/longe/issues/217) 的全部首轮评审修订。所有者已确认三项核心裁定（**1A 桌面与服务端共享内核**、**2A 逐字直存与待确认队列双轨写入**、**3A 默认零依赖词法检索加可选受控向量增强**）；其余工程默认细项记入 [D-102](../semantics/decisions.md) 并可随时修订。当前处于语义定稿与建模准备阶段，尚未改动运行时代码；词表、场景、规则与验收样例以[记忆系统语义包](../semantics/memory/03-rules.md)为准，现状见[进度](../semantics/memory/progress.md)。

## 1. 背景、现状诊断与边界

### 1.1 现状诊断

在 M11 立项前，Longe 桌面工作台与服务端 `Longe.Worker` 的记忆能力存在结构性割裂：

1. **桌面工作台缺少个人记忆**：当前桌面版仅有项目目录与显式授权用户目录的双链钉固规范（[PinnedInstructions.cs](../runtime/workbench/Longe.Agent/PinnedInstructions.cs)，[D-83](../semantics/decisions.md)）及会话内手工转交（[ContextView.cs](../runtime/workbench/Longe.Agent/ContextView.cs)）。用户在日常协作中形成的个人偏好、项目经验与踩坑记录无法跨会话沉淀，除非手改 `AGENTS.md`。
2. **服务端 Worker 的一期记忆安全底座扎实，但能力偏初级**：[WorkerMemoryService.cs](../runtime/worker/Longe.Worker/Memory/WorkerMemoryService.cs) 与 [MemoryProvenanceVerifier.cs](../runtime/worker/Longe.Worker/Memory/MemoryProvenanceVerifier.cs)（[D-88](../semantics/decisions.md)、[D-90](../semantics/decisions.md)）已经建立了经 Lean 证明的多账户硬隔离、逐字原文防投毒、敏感水位继承、无痕隔离与冷复核剥离，但在实际使用中存在六处短板：
   - **先进先出硬截断**：按 `created_at_utc ASC` 顺排塞进 `min(32 KiB, 10%)` 预算，记忆增多后旧条目占满配额，最新记录反而被丢弃。
   - **系统提示词第 3 层注入破坏前缀缓存**：每回合把记忆重拼进 System Prompt 尾部，会话中途自动保存、编辑或撤销任一条记忆，或改为按轮召回，都会令整段长对话的 Prompt KV Cache 失效。
   - **仅支持单条逐字直存**：跨多句口语偏好、多轮敲定的项目结论、排障总结出的核对清单因无法连续逐字匹配单条用户发言而被拒收，难以沉淀。
   - **缺少时间锚定**：正文里的「下周三」「本月底」等相对时间随日期推移变成误导性旧信息。
   - **缺少分类、冲突消解与可还原整理**：用户改口后新旧条目长期并存打架，只增不减。
   - **缺少桌面项目分域与过往会话按需回查**：桌面多项目混用易串味；查询历史细节只能靠硬塞记忆，缺少受控只读回查工具。

### 1.2 三类长期信息的职责分工

统一记忆系统不替代既有规范文件和原始会话日志，三者边界固定：

| 类别 | 承载位置与机制 | 适合存放什么 | 禁止混淆的边界 |
| --- | --- | --- | --- |
| **规则与方法** | 桌面 `AGENTS.md` / `CLAUDE.md`（D-83）；服务端第 1 层管理员提示词与技能目录（Worker R-5、R-6） | 团队或项目铁律、操作流程、输出模板、业务规范 | 不进个人记忆库；记忆不得覆写规则或扩权 |
| **个人记忆（M11）** | 共享记忆内核管理的 `memories` 与 `memory_candidates` | 跨会话个人偏好、个人与项目背景、已确认的经验与避坑清单、带时效的阶段状态 | 永远是非授权参考数据（`authoritative="false"`），永不授予工具权限、不跳确认卡、不改变出域密级 |
| **过往会话原文** | 桌面会话日志与服务端 `sessions` / `session_entries` | 某次具体排障记录、过往讨论原文、历史错误码与依据 | 不主动整段塞进记忆；通过只读工具按需检索，并严格受隔离与敏感水位约束 |

### 1.3 吸收的工程做法与四条红线

设计时对照桌面与服务端实际需要，明确吸收项与拒绝项：

| 方向 | 采纳的做法 | 明确拒绝的红线 |
| --- | --- | --- |
| **注入与缓存** | System Prompt 保持静态；动态召回记忆作为每轮非授权参考块置于当轮消息前，并将召回快照写入会话日志原样回放 | 绝不为了保缓存放行已删除或超水位的历史记忆：安全永远高于缓存命中 |
| **写入与沉淀** | 保留 D-90 Q4 逐字原文直存 + 新增不打断对话的「建议记住」待确认队列，经人确认才生效 | 绝不允许工具返回、外部 MCP 输出、网页或第三方附件经模型静默总结写入正式记忆 |
| **检索与回查** | 默认零依赖词法检索（中英文分词 + 汉字二元组 + 时间衰减 + 项目加权）+ 只读过往会话检索 + 可选受控向量开关 | 绝不把高敏记忆无条件发往低信任外部向量接口；桌面不同项目间硬隔离而非软降权 |
| **整理与隐私** | 同分区去重、冲突合并、相对时间锚定与 30 天软归档还原链 | 合并绝不降敏（取所有来源最高水位）；不做屏幕录屏活动监控；不自动改写底座或扫描未授权磁盘目录 |

## 2. 总体架构：一套共享记忆内核，桌面与服务端共用

依据 **D-102（1A）**，记忆核心逻辑下沉至 `Longe.Agent.Core`，桌面 `Longe.Agent` 与服务端 `Longe.Worker` 共用同一套分区契约、来源门禁、词法检索、时间锚定、围栏投影、快照回放与保守整理状态机；两端各自提供存储适配、界面入口与运行期策略。

```mermaid
flowchart LR
  subgraph Hosts["双端宿主入口"]
    D["桌面工作台 Longe.Agent\n全局个人 + 项目隔离 · 本机 SQLite"]
    W["服务端 Longe.Worker\n(租户, 客户端, 账户) 硬隔离 · SQLite / PG"]
  end

  subgraph Core["Longe.Agent.Core 共享记忆内核"]
    PG["来源门禁 IMemoryProvenanceGate\n逐字原文直存 + 建议记住待确认队列"]
    RET["检索与排序 IMemoryRetrieverPort\n零依赖词法(CJK二元组/BM25/衰减) + 可选受控向量"]
    PROJ["投影与回放 IMemoryPromptProjector\n置顶 2 KiB + 按轮召回快照 + 撤权剔除"]
    ARCH["过往会话回查 ISessionArchiveSearchPort\n只读检索 · 无痕/跨端/项目/水位门禁"]
    CONS["保守整理 IMemoryConsolidator\n同分区去重 · 水位单调取max · 30天软归档"]
  end

  subgraph Store["持久化与安全闸门"]
    DB["memories · memory_candidates\nmemory_archive · memory_vectors(可选)"]
    GATE["隔离与水位门禁\nWorkerIsolation · WorkerTaint · MemoryPolicy"]
  end

  D --> PG
  D --> RET
  D --> PROJ
  D --> ARCH
  W --> PG
  W --> RET
  W --> PROJ
  W --> ARCH
  PG --> GATE
  RET --> GATE
  PROJ --> GATE
  ARCH --> GATE
  CONS --> GATE
  GATE <--> DB
```

### 2.1 下沉至 `Longe.Agent.Core` 的共享端口

在现有 6 个共享端口（[worker-agent-ports.md](worker-agent-ports.md)）基础上，记忆子系统新增清晰边界，确保共享核心程序集仍不依赖 `Longe.LocalStorage` 或具体数据库驱动：

| 端口 / 组件 | 职责 | 桌面端适配（`Longe.Agent`） | 服务端适配（`Longe.Worker`） |
| --- | --- | --- | --- |
| `IMemoryStorePort` | 正式记忆、待确认建议、30 天整理归档及可选向量缓存的原子读写与物理删除 | 本机受控目录内 SQLite，服从宿主 `IStorageGate`（存储暂停时拒写）与 D-24 目录校验 | 复用 `SqliteWorkerStore` / `PostgresWorkerStoreAdapter`，原子服从账户活跃态与离职清理 |
| `IMemoryProvenanceGate` | 校验 `save_memory` 用户逐字原文并生成锚点；受理 `propose_memory` 待确认建议 | 校验桌面会话 `Journal` 中用户键入记录 | 复用并演进 `MemoryProvenanceVerifier`，校验 `role="user"` 且 `IsTypedByUser` 记录 |
| `IMemoryRetrieverPort` | 零依赖词法召回、分类衰减、作用域过滤、确定性排序，以及可选向量混合融合 | 按「全局 + 当前绑定项目」过滤，其余项目硬排除 | 按 `(TenantId, ClientAppId, AccountId)` 硬过滤，可选分区内子标签 |
| `IEmbeddingProviderPort`（可选） | 可选语义向量计算接口，调用前强制过出域敏感水位门 | 对接本机向量端点或已确认外发目的地的向量提供方 | 对接模型池中已标注 `EgressTrustLevel` 的向量来源 |
| `IMemoryPromptProjector` | 置顶区组装、每轮召回块围栏渲染、会话日志召回快照持久化与安全优先回放剔除 | 接入 `ContextView` / `ModelProtocol`，与 `PinnedInstructions` 互不冲突 | 调整 `LayeredPromptAssembler` 与 `WorkerSessionService` 对话消息构建，保留冷复核剥离 |
| `ISessionArchiveSearchPort` | 只读按需检索过往会话摘录 | 检索本机非无痕会话（默认全局未绑定 + 当前项目，不跨项目） | 检索本端非无痕会话；跨客户端仅在 `crossClientSessionRead == true` 时只读可见 |
| `IMemoryConsolidator` | 同分区去重、过期标注、冲突合并建议与 30 天软归档还原 | 手动触发或闲时整理（不打断在途回合） | 手动触发或低峰整理，严格校验整理模型出域水位 |

### 2.2 双端分区与隔离模型

| 维度 | 桌面工作台（`Longe.Agent`） | 服务端（`Longe.Worker`） |
| --- | --- | --- |
| **硬隔离主键** | `(LocalProfile, Scope)`，其中 `Scope` 为 `Global` 或 `Project(ProjectIdentity)` | `(TenantId, ClientAppId, AccountId)`（严格延续 Worker R-1 与 D-90 Q2，任何开关下永不跨客户端） |
| **单轮允许读取范围** | 绑定项目 P 时：`Global ∪ Project(P)`；未绑定项目时：仅 `Global`。**项目 Q 的记忆绝不召回进项目 P** | 仅当前 `(TenantId, ClientAppId, AccountId)` 内记忆；分区内允许附带可选业务域标签做排序加权，不做跨端穿透 |
| **项目身份绑定** | 严格复用工作台 R-12 / D-24 项目身份摘要（[ProjectFiles.cs](../runtime/workbench/Longe.Agent/ProjectFiles.cs) 按规范化目录路径与 `LocalPathProbe` 文件系统身份算出的稳定摘要）：移除项目授权后停止自动召回，用户仍可在记忆页查看、导出或删除；**重新授权同一目录时自动重新挂回原项目记忆，不产生孤儿域** | 不适用（由 `ClientAppId` 与会话来源标识承担域隔离） |
| **模型出域信任级别映射** | 接入 `Longe.Agent.Core` 同一套 `EgressTrustLevel` 契约：**用户显式配置的 `egressTrustLevel` 一律优先遵循**（例如回环代理 `LiteLLM Proxy` 显式设为 `ExternalByok`）；仅在未显式配置时，本机练习或回环端点（`!External` 或 `IsLoopback`）默认映射为 `InternalOnly`（收至绝密），外部云端默认 `ExternalByok`（仅收公开）；智能路由模型组取全部底层来源最低级别，每次发送前按实际选中来源重判。桌面记忆默认 `Public`，显式标高或源自高敏会话的记忆按同一水位门禁拦截（D-107） | 沿用 Worker R-7（D-91）：各实际来源标 `internal-only` / `standard-cloud` / `external-byok`，逻辑别名取最低值并按实际来源重判 |
| **无痕会话** | 不读、不写、不产生待确认建议、不被过往会话检索命中 | 沿用 Worker R-3 §1：不读、不写、不产生待确认建议、不被过往会话检索命中 |
| **冷复核与六辔冷读** | 沿用 D-85 / D-98：剥离全部置顶记忆、历史召回快照与待确认建议 | 沿用 D-90 Q3 / R-3 §4 / R-13：剥离全部置顶记忆、历史召回快照与待确认建议 |

> 面向未来扩展：本阶段先在内核里把上述端口定清，不把记忆拆成跨进程独立应用；待 M4/M5 接口成熟后，桌面端可沿 [D-71](../semantics/decisions.md) 与 [D-101](../semantics/decisions.md) 开放由同契约 Longe App 接替记忆界面与存储。

## 3. 记忆数据模型、分类与时间锚定

### 3.1 四类记忆与衰减策略

每条正式记忆必须归属一个封闭枚举类别，决定默认排序权重与时效衰减：

| 类别（`MemoryCategory`） | 含义与典型内容 | 置顶支持 | 默认时效衰减 |
| --- | --- | --- | --- |
| `preference`（长期偏好） | 输出格式、语言、沟通风格、代码习惯（如「先给三行结论再给表」） | 支持（受 2 KiB 置顶总额度约束） | 无衰减（半衰期关闭） |
| `context`（个人与项目背景） | 角色、技术栈、架构约束、环境事实（如「本机禁用 Docker」） | 允许 | 低衰减（默认 180 天半衰期） |
| `lesson`（经验与避坑） | 排障结论、高频失误核对清单、项目踩坑记录 | 允许 | 低衰减（默认 180 天半衰期） |
| `status`（阶段状态） | 有明确有效期或阶段性的状态（如「本周五前冻结支付接口」） | 不建议默认置顶 | 快衰减（默认 14 天半衰期，过期后提示清理） |

### 3.2 生命周期状态机

```mermaid
flowchart LR
  C["待确认建议\nPendingCandidate\n绝不参与召回注入"] -->|"用户点「记住」"| A["正式记忆\nActive\n可检索可注入"]
  U["用户逐字原文直存 / 手动新增"] --> A
  C -->|"用户点「忽略」/ 离职清理"| P["物理删除\n不可恢复"]
  A -->|"用户删除 / 一键撤销 / 离职清理"| P
  A -->|"整理合并被新条目取代"| AR["软归档\nArchivedSuperseded\n保留30天 · 挂superseded_by"]
  AR -->|"用户一键还原"| A
  AR -->|"满30天到期 / 离职清理"| P
```

核心状态约束：
- **仅 `Active` 可进入注入集**：`PendingCandidate` 与 `ArchivedSuperseded` 在存储层、策略层与形式化模型中均硬排除，绝不参与任何回合的置顶或动态召回。
- **可逆与物理删除分清边界**：只有「整理合并替换下来的旧条目」进 30 天软归档可一键还原；用户主动删除、对自动保存点「一键撤销」、以及服务端离职清理（Worker R-9）一律**立即物理删除**（连同关联向量缓存与待确认建议一并清除；且因会话日志快照不存记忆正文，磁盘不残留可读取原文）。

### 3.3 时间锚定（`OriginAnchors`）

- 每条记忆落盘时记录精确的 `created_at_utc`、显式用户时区 `time_zone_id`（桌面取本机 IANA 时区，服务端取 Profile/请求 `timezone` 变量、缺省为 `UTC`）以及 `origin_anchors_json`。
- 程序解析器显式接收 `(anchorBaseUtc, timeZoneId)`，按用户本地日历日期（避免 UTC+8 凌晨 00:00–08:00 用 UTC 算错一天）用确定性规则扫描正文中的常见中英文相对时间表达（如「今天 / 明天 / 后天 / 昨天 / 本周五 / 下周三 / 本月底 / 下个月 / today / tomorrow / yesterday / next Friday」），将基准日期、时区与解析出的绝对日期一并写入 `origin_anchors_json`（如 `{"baseDate":"2026-12-25","timeZoneId":"Asia/Shanghai","anchors":[{"phrase":"本周五","resolvedDate":"2026-12-25"}]}`），**不改写 `content` 本身**，从而与逐字原文校验兼容。
- 对轨道二待确认建议（`PendingCandidate`），时间锚定以**提出时刻 `proposed_at_utc` 与当时时区**为基准解析并固化进候选记录（例如周一提出「明天发布」、周三才确认，仍锚定为周二而非周四），转正后沿用该锚定元数据（仅当用户在确认前改写了该相对时间短语时才重新解析）。
- 注入给模型时，每条记忆统一带记入日期前缀与锚定注记，例如：
  `- [mem_xxx | preference | 记于 2026-12-25] 以后发布说明先写影响面再列改动`
  `- [mem_yyy | status | 记于 2026-12-25，锚定：本周五=2026-12-25] 本周五前先冻结支付接口`

## 4. 双轨写入与防投毒门禁（D-102 2A）

**D-90 Q4 的防投毒红线完整保留，不降级。** 写入划分为三条互不混淆的路径：

### 4.1 轨道一：程序校验逐字原文直存（`save_memory`）

- 沿用 [Worker R-3 §2](../semantics/worker/03-rules.md) 与 [MemoryProvenanceVerifier.cs](../runtime/worker/Longe.Worker/Memory/MemoryProvenanceVerifier.cs)：
  - 必须指定当前会话一条已落盘、且确由用户本人键入（`role="user"` 且排除访谈选项文本与工具返回）的消息序号 `sourceSeq`；
  - 程序核对 `content`（仅作空白归一化）逐字匹配该条用户原文，并按匹配区间截取**用户原话片段**落盘；
  - 可附带 `category`（默认 `preference` 或 `context`）与 `scope`（桌面端为 `global` 或当前绑定项目，服务端固定当前分区）；
  - 继承保存当时的会话敏感水位 `WorkerTaintPolicy.SavedMemoryLevel(session.WatermarkLevel)`；
  - 落盘后随当轮事件立即发出 `memorySaved` 通知（仅面向本分区观众），附出处与**一键撤销（物理删除）**及编辑入口。
- 无痕会话或用户关闭自动保存时，直接拒收。

### 4.2 轨道二：「建议记住」待确认队列（`propose_memory`）

解决「跨多句偏好归纳」「多轮讨论定下的项目结论」「排障总结出的经验与避坑清单」无法逐字匹配单条用户发言的痛点，同时守住零静默投毒红线：

1. **触发、配额与队列满策略**：模型在会话中调用 `propose_memory(content, category, scope, sourceSeqs, reason)`，可引用多条用户消息或本回合工具回执；单回合默认最多提交 3 条建议，待确认队列按分区设上限 **50 条**。达到 50 条上限时**确定性拒绝新提案并返回明确错误码 `CANDIDATE_QUEUE_FULL`（提示用户先清理），绝不静默淘汰未审旧提案**（防止恶意工具刷屏顶掉正常建议）。
2. **水位、来源类型与时间锚定**：待确认建议落盘时自动继承**当前会话敏感水位**，按 `proposed_at_utc` 与用户时区固化 `origin_anchors_json`，并由程序确定性标出 `source_origin_kind`（`user_multi_turn` / `tool_or_external` / `mixed`），完整记录来源会话、消息序号与拟存理由。
3. **绝对隔离与转正水位下限**：建议条写入 `memory_candidates`，状态固定为 `PendingCandidate`。**程序硬约束：模型、例行任务或整理器永远不能自行把 `PendingCandidate` 提升为 `Active`，且 `PendingCandidate` 永不参与任何回合的召回与注入。** 用户编辑并确认转正时，程序强制锁定敏感水位下限：`confirmed.SensitivityLevel = max(requestedLevel ?? Public, candidate.SensitivityLevel)`，绝不因 UI 默认值或编辑操作静默降敏。
4. **不打断对话的确认交互与外部来源警示**：随当轮事件发出轻提示 `memoryProposed`（如界面角标或消息底部小条「有 1 条建议记住」），不弹阻断模态框。确认卡片须展示拟存正文、分类、作用域、出处与敏感级别；**凡 `source_origin_kind` 包含工具、外部 MCP、网页或附件来源者，卡片必须醒目标出「来自外部/工具输出，非你原话」警示**，降低用户疲劳误点风险。用户可：
   - **一键「记住」**（也可修改正文/分类/是否置顶后记住，水位受下限约束）：经用户显式动作提升为 `Active`；
   - **一键「忽略」**：立即物理删除该建议条。
5. 无痕会话下禁用 `propose_memory`；用户关闭「自动保存记忆」开关时，可单独控制是否仍允许产生「建议记住」（默认随自动记忆总开关一并关闭，不打扰不希望记忆功能介入的用户）。

### 4.3 轨道三：手动管理

用户在桌面工作台或服务端嵌入式工作台的「记忆管理」页随时查看全部 `Active` 记忆、`PendingCandidate` 建议与 30 天软归档，支持手动新增、编辑、切换置顶、切换类别、按范围导出 JSON/Markdown、物理删除、一键还原归档、开启/关闭自动记忆。

- 若用户在管理页手动把一条记忆关联到某个高敏会话，其敏感水位至少继承该会话水位（沿用 `WorkerMemoryService.CreateManualAsync` 现有行为）；对已落盘正式记忆执行普通编辑同样禁止原地降敏（`updated.SensitivityLevel >= existing.SensitivityLevel`，D-107），确需降级须删除后新建。
- 管理员与平台运维在服务端仍按 Worker R-1 / R-10 **零权限查看**任何用户的正式记忆、待确认建议或整理归档。

## 5. KV Cache 友好注入与历史快照回放

### 5.1 为什么迁出 System Prompt 第 3 层

此前 `LayeredPromptAssembler` 把全部个人记忆拼在 System Prompt 尾部。只要发生以下任意一种情况，整个会话的 System Prompt 字节序列就会变化，导致长对话的前缀 KV Cache 全部失效：
- 第 N 轮自动保存、确认、编辑或撤销了一条记忆；
- 从全量平铺升级为按当前问题动态召回 Top-K。

### 5.2 两层注入结构与预算分配

将系统提示词与个人记忆解耦，整份发模载荷中全部在途记忆块（置顶 + 压缩点后历史回放快照 + 当轮动态召回）累计总字节严守 `min(32 KiB, floor(EffectiveMaxInput × 10%))` 双上限（超额优先收紧当轮新召回保前缀缓存，仍超则按最老顺序淘汰历史召回快照，D-107）：

1. **System Prompt 保持静态前缀**：
   - 服务端固定为「第 0 层不可改安全底座 + 第 1 层管理员业务提示词 + 第 2 层常驻技能」（发布前容量试算仍按 R-5 对该固定头校验，与记忆体量解耦）；
   - 桌面端固定为底座指令与会话锁定快照（钉固指令 D-83 规则不变）。
2. **置顶核心层（Pinned Core，上限 `2 KiB`，占总记忆预算内）**：
   - 仅包含用户显式标记「置顶」的 `Active` 铁律（按置顶优先级与更新时间截断）；
   - 在会话第 1 轮开始时，将其有序引用列表记入首条 `pinned_memory_snapshot`（与下方召回快照共用同一种「仅存引用、不存正文」格式），作为首条非授权 `<pinned_memory authoritative="false">` 参考块发送；
   - 会话中途用户新置顶条目时，**不回头改写第 1 轮已发前缀**，而是在变更后的当轮按差量补充；若首轮固化的置顶条目被删除、撤销、取消置顶、编辑或超出当前模型出域水位，则**与动态快照共用同一套实时剔除门**（见 5.3）。
3. **按轮动态召回层（Per-Turn Recalled Context，占用总记忆预算余量，单轮默认最多 8 条）**：
   - 每轮收到用户消息后，检索器排除已在置顶核心层与**最近一次压缩摘要之后**的本会话近期轮次中已召回且 `contentSha256` 未变更的重复条目，选出与本轮问题最相关的 Top-K 记忆；
   - 将本轮召回条目装入显式非授权围栏 `<personal_memory authoritative="false" ...>`，**紧贴在当轮用户消息之前发送**（与现有 `WorkerSessionService` 放置 `compaction_summary` 和 `decision_result` 的非授权参考块模式一致）；
   - **会话哈希链快照仅存引用、不存记忆正文**：持久化写入会话哈希链日志的 `pinned_memory_snapshot` 与 `memory_recall_snapshot` **只记录有序条目引用 `[{memoryId, updatedAtUtc, contentSha256, sensitivityLevel}]`，绝不把记忆正文或 `rendered_text` 写进会话日志**。由此既保证单条物理删除或一键撤销后磁盘日志零原文残留，又不破坏会话哈希链 `VerifyChain` 完整性。

### 5.3 历史快照回放、已编辑口径与安全优先剔除

构建第 $N$ 轮的发模消息序列时，置顶快照（`pinned_memory_snapshot`）与全部历史召回快照（`memory_recall_snapshot`）统一过同一实时核验门：

1. **常态原样回放（保 KV Cache）**：对历史快照中的每条引用，程序按 `memoryId` 查实时 `memories` 表；只要该条此刻**仍为 `Active`、`live.contentSha256 == snapshot.contentSha256`、仍归属当前合法分区与项目，且 `live.SensitivityLevel <= targetModelMaxLevel`**（对置顶快照另要求仍处于 `pinned = true`），就用确定性纯函数渲染出逐字节一致的围栏文本——新增记忆或编辑未在本会话前序召回过的记忆时，前 $N-1$ 轮的消息前缀与 System Prompt 完全不变，最大化前缀缓存命中。
2. **安全优先剔除与已编辑条目口径（Hard Override）**：实时核验不通过时，程序**确定性剔除该条引用**（若整块清空则省去该参考块，绝不留空壳或旧正文）：
   - **已删除 / 一键撤销 / 离职清空 / 软归档**：活库已无该条或非 `Active`，立即剔除；因日志未存正文，磁盘亦零残留；
   - **模型降级超水位**：`live.SensitivityLevel > targetModelMaxLevel` 时立即剔除，并累计 `skippedHighSensitivityCount` 向界面提示「少带了 N 条」；
   - **已编辑（`live.contentSha256 != snapshot.contentSha256`）**：因日志不留旧正文，程序**确定性剔除历史快照中的旧引用**（接受一次缓存重算，确保被用户改掉或删去的旧字句绝不残留在上下文中），同时解除该条的去重屏蔽，使新编辑后的正文可从当轮起按相关度（或置顶差量）重新召回生效；
   - **跨项目不匹配（防御性校验）**：桌面会话绑定项目与记忆项目不一致时立即剔除。
3. **与会话水位、压缩及冷复核的联动**：
   - 新回合起始水位沿用 `WorkerTaintPolicy.TurnStartLevel`：`max(会话历史水位, 本轮实际注入置顶与召回记忆的最高水位, 附件最高水位)`；
   - **压缩摘要后重置去重状态**：压缩摘要（`compaction_summary`）折叠旧轮次后，旧轮次的 `<personal_memory>` 正文已不在上下文中；因此动态召回的去重集合仅统计**最新一次 `compaction_summary` 序号之后**的 `memory_recall_snapshot`，压缩前的记忆在后续相关时可再次被召回，同时会话敏感水位保持单调不降；
   - 服务端独立冷复核（D-90 Q3）、桌面独立冷复核（D-85）与六辔冷读（D-58/D-79/R-13）强制剥离全部 `pinned_memory_snapshot` 与 `memory_recall_snapshot`。

## 6. 零依赖词法检索、过往会话回查与可选向量增强（D-102 3A）

### 6.1 默认零依赖词法检索引擎

内置于 `Longe.Agent.Core`，不依赖原生扩展、不依赖容器、不依赖外部模型 API，离线与企业内网开箱即用，且结果**确定性可复现**：

1. **分区与水位前置硬过滤**：检索只扫描当前合法分区内 `status = Active` 且 `sensitivityLevel <= targetModelMaxLevel` 的记忆（被水位滤掉的条数单独计数，用于前端提示）。
2. **中英文混合分词**：
   - 英文、数字、代码标识符按小写词元切分（保留 `snake_case` / `camelCase` 拆词）；
   - 连续汉字提取单字与相邻二元组（CJK bigrams），无需外部词典即可稳定匹配中文短语与复合词（如「发版检查」「支付接口」「签名公证」）。
3. **综合打分公式**：
   - 词法相关性：BM25（基于当前分区语料动态计算 IDF，避免高频虚词干扰）；
   - 类别时效衰减：$decay(\Delta t) = 2^{-\Delta t / H_c}$（`preference` 恒为 `1.0`；`context`/`lesson` 半衰期 `180` 天；`status` 半衰期 `14` 天）；
   - 作用域加权：桌面端命中当前绑定项目的记忆加权（如 `× 1.25`），全局个人记忆为 `× 1.0`，其他项目在步骤 1 已硬排除；
   - 确定性平局排序：分数相同时按 `updated_at_utc DESC`，再按 `memory_id ASC`。
4. **零关键词退化保护**：用户只说一句极短追问（如「继续」「好」）导致词法匹配全为 0 时，不胡乱塞无关记忆——置顶核心层依然生效，动态召回层返回空（0 条），既省上下文又不污染缓存。

### 6.2 可选语义向量增强（默认关闭，严格过水位门）

- 通过 `IEmbeddingProviderPort` 提供可选开关，支持两类来源：
  1. **本机向量端点**（如用户本机自运行兼容接口，信任级别等同本地/高敏可用）；
  2. **已授权模型提供方的向量端点**（每个实际来源标注 `EgressTrustLevel`，与对话模型共用同一套水位规则）。
- **出域水位硬门禁**：
  - 写入/回填记忆向量前，程序校验 `canEgress(memory.SensitivityLevel, embeddingSource.MaxSensitivity)`；不够级别的记忆**绝不发送至向量端点**，保持无向量状态，仅靠词法检索命中；
  - **查询向量化须纳入当轮输入与附件密级**：计算 `queryLevel = max(session.WatermarkLevel, currentTurnUserInputSensitivity, maxCurrentAttachmentsSensitivity)`，并校验 `canEgress(queryLevel, embeddingSource.MaxSensitivity)`；即使新会话第 1 轮历史水位为公开，若当轮用户输入或附件属于高敏，仍拒绝发往低信任外部向量端点并直接走纯词法检索；
  - 当向量端点不可达、超时（预算默认 800 ms）或连续失败（触发短时熔断）时，自动回退到纯词法检索，不阻塞对话回合。
- **版本隔离与混合融合**：`memory_vectors` 强制记录 `embedding_provider`、`embedding_model_id` 与 `vector_dim`（及可选模型版本），向量检索只比对与当前激活向量配置三元组完全匹配的向量行，严禁混算不同模型或不同维度的余弦相似度；切换向量模型后，对满足水位的 `Active` 记忆按需后台重建向量，未就绪条目自动退回词法分。同时具备词法分与余弦相似度时，采用 Reciprocal Rank Fusion（RRF）融合排序，确保精准关键词（错误码、函数名、缩写）与近义语义召回兼得。

### 6.3 过往会话只读检索工具（`search_past_sessions`）

把「找上周聊过的具体细节」与「个人长期记忆」拆开，向 Agent 提供只读工具 `search_past_sessions(query, limit?)`：

- **只读、非授权与输出长度上限**：参数仅接受 `query` 与有界 `limit`（默认 5，上限 10）；单条摘录按 UTF-8 符文边界截断至最多 **1 KiB**，单次工具输出总量上限 **8 KiB**，防止单次历史回查撑爆当前上下文。返回结果包裹在非授权参考数据围栏内，永不计入用户原文来源（不能直接传给 `save_memory` 的 `sourceSeq`）。
- **强制边界校验**：
  - 无痕会话永不建索引、永不返回；
  - **桌面项目范围不由模型参数控制**：默认仅检索「当前绑定项目 + 未绑定项目会话」；是否允许跨项目回查**只能由用户在界面/会话设置中显式勾选并由宿主策略注入，绝不暴露为 `search_past_sessions` 的工具参数让模型自行开启**；
  - 服务端严格受 Worker R-1 / D-90 Q2 约束：`crossClientSessionRead == false` 时仅查本客户端会话；开启时可只读返回他端会话并显式标明 `originClientAppId` 与 `readOnly: true`；
  - **敏感水位过滤、水位回灌与分区内计数**：自动排除当前会话自身，仅返回 `session.WatermarkLevel <= currentModel.EffectiveMaxSensitivity` 的会话，跳过的数量通过 `skippedHighSensitivitySessions` 如实告知；该计数**仅统计当前已授权分区与作用域内因水位被跳过的会话数**，绝不统计他项目、他客户端或他账户的会话以防泄露存在性；命中高敏历史会话返回摘录时，立即单调抬升当前会话水位至 `max(sessionWatermark, maxMatchedSessionWatermark)`（D-107）。

## 7. 保守整理、冲突消解与 30 天软归档还原链

避免后台黑盒重写篡改用户原意或造成密级漂移，整理机制遵循「同分区、守水位、可还原」三原则：

1. **触发方式与显式排除项**：支持用户在记忆管理页手动点击「整理记忆」，也可开启保守闲时整理（仅在无在途回合、距上次整理满足冷却间隔时运行）。自动与批量整理**仅扫描 `status = Active && pinned = false` 的记忆**，显式排除全部 `PendingCandidate` 待确认建议与用户手动置顶（`Pinned`）核心记忆，避免整理改动待审项或悄悄取消置顶。
2. **两阶段整理**：
   - **第一阶段（确定性规则，0 模型调用）**：空白归一化完全重复条目去重（保留最新时间戳，合并后敏感水位取 `max`）；标出已超期的 `status` 类记忆供用户确认归档。
   - **第二阶段（可选模型辅助合并/冲突消解）**：按分区内词法/向量高相似度聚成小簇，识别矛盾（例如旧条「汇报别用表格」与新条「以后汇报一律用表格」）或高度重叠条目。**调用整理模型前必须逐簇校验 `canEgress(max(cluster.sensitivities), consolidatorModel.MaxSensitivity)`**，任何包含高敏条目的簇绝不发往低信任模型。
3. **敏感水位单调不降**：任何合并产生的新条目，`SensitivityLevel = max(所有来源条目的 SensitivityLevel)`，绝不允许通过整理把机密/绝密记忆洗白为公开或内部。
4. **软归档、向量清理与还原前置校验**：
   - 合并生效时（或用户确认整理建议后），原条目移入软归档（状态 `ArchivedSuperseded`，记录 `superseded_by = mergedMemoryId`、`consolidation_batch_id` 与 `archived_at_utc`），保留 30 天；**转入 `ArchivedSuperseded` 时立即删除该条目的 `memory_vectors` 向量行**（且向量查询亦绑定 `memories.status = 'active'`），避免误扫归档向量，若后续还原再按需重建；
   - **还原前置校验（LIFO 与人工修改保护）**：用户对批次 A 点「还原」时，若批次 A 的合并产物 M 已被更晚批次 B 再次合并（`M.status == ArchivedSuperseded`），程序拒绝跳过批次 B 直接还原 A，并提示须按逆序先还原批次 B；若 M 在批次 A 之后已被用户手动编辑，还原前须显式提示差异并经用户确认，再在同一事务内原子撤销 M 并恢复全部来源条目为 `Active`；若用户主动删除合并产物 M，按 D-107 与 S-9 同步物理清除其关联的全部软归档源条（含多批链式旧源），不留回收站；
   - 满 30 天由例行清理任务物理清除；服务端账户离职清理（Worker R-9）立即物理清空会话（含快照记录）、`memories`、`memory_candidates`、`memory_archive` 与 `memory_vectors`。

## 8. 存储模式与向后兼容迁移

### 8.1 逻辑表结构（SQLite 一期 + PostgreSQL 适配同步）

在现有 `Longe.Worker` `memories` 表基础上前向演进，桌面工作台复用同一套模式（桌面 `tenant_id = "local-desktop"`、`client_app_id = "desktop-workbench"`、`account_id = <localProfileId>`）：

- **`memories`（正式记忆表）**：保留既有 `memory_id`、`tenant_id`、`client_app_id`、`account_id`、`content`、`source_session_id`、`source_seq`、`sensitivity_level`、`auto_saved`、`created_at_utc`、`updated_at_utc`，新增：
  - `scope_kind`（`global` / `project`）、`scope_id`（桌面严格复用 R-12 项目身份摘要或空串，服务端可留空或存子域标签）；
  - `category`（`preference` / `context` / `lesson` / `status`）；
  - `pinned`（`0` / `1`）、`pin_order`；
  - `time_zone_id`、`origin_anchors_json`（含基准日期、时区与锚定绝对日期的结构化元数据）；
  - `content_sha256`（正文归一化摘要，供快照回放一致性核对与向量失效检测）；
  - `status`（`active` / `archived_superseded`）、`superseded_by`、`consolidation_batch_id`、`archived_at_utc`；
  - `tokens_text`（预计算归一化词元与 CJK 二元组，支撑快速倒排/词法扫描）。
- **`memory_candidates`（待确认建议表）**：`candidate_id`、分区键、作用域、`content`、`category`、`reason`、`source_origin_kind`（`user_multi_turn` / `tool_or_external` / `mixed`）、`source_session_id`、`source_refs_json`、`sensitivity_level`、`time_zone_id`、`origin_anchors_json`、`proposed_at_utc`。
- **`memory_vectors`（可选向量缓存表）**：`memory_id`（外键级联删除）、`embedding_provider`、`embedding_model_id`、`vector_dim`、`vector_blob`、`content_sha256`、`updated_at_utc`（按 `(embedding_provider, embedding_model_id, vector_dim)` 严格隔离检索，进入软归档或物理删除时立即删除）。
- **会话日志新增条目类型**：`pinned_memory_snapshot` 与 `memory_recall_snapshot`（**仅存有序引用 `[{memoryId, updatedAtUtc, contentSha256, sensitivityLevel}]`，不存记忆正文或 `rendered_text`**，纳入会话哈希链，兼顾 KV Cache 稳定回放与单条物理删除零原文残留）。

### 8.2 兼容性与存储健康保护

- **M10 Worker 平滑迁移**：启动时自动执行幂等 DDL 迁移，已存的旧 `memories` 记录自动补全 `scope_kind = 'global'`、`category = 'context'`、`pinned = 0`、`status = 'active'`，并异步/按需补建 `tokens_text`，既有 API 响应字段保持向后兼容。
- **桌面端存储护栏**：本机 SQLite 文件存放在 Longe 受保护的个人数据目录内，受宿主 `IStorageGate` 约束（磁盘异常暂停写入时所有记忆写、建议提交与整理均明确拒绝，不破坏既有库），绝不写入项目工作区目录。

## 9. 形式化先证项与实施路线（里程碑 M11）

沿用 [AGENTS.md](../AGENTS.md)「先模型、后实现」纪律，在改动运行时代码前先在 `formal/Formal/` 新增 `MemoryPolicy.lean`（并与现有 `WorkerIsolation.lean`、`WorkerTaint.lean` 对齐），完成以下四条核心性质的 Lean 证明与确定性向量生成：

1. **分区与项目硬隔离（记忆 R-1）**：不同租户、账户、客户端应用之间恒不可读写；桌面端绑定项目 P 时仅允许访问 `Global ∪ Project(P)`，任意其他项目 Q 的记忆恒不可见、不可注入、不可跨项目合并。
2. **待确认与归档隔离、防静默提升及转正水位下限（记忆 R-2）**：仅 `Active` 可进入注入集，`PendingCandidate` 与 `ArchivedSuperseded` 恒不进入任何回合的置顶或动态召回集合；非人工显式确认动作（模型工具、例行任务、整理器）恒不能将候选提升为 `Active`；人工编辑并转正时 `confirmed.level >= candidate.level` 恒成立。
3. **保守整理敏感水位单调不降（记忆 R-7）**：合并产物的敏感水位恒不低于任一来源条目的敏感水位；跨分区/跨项目合并及对 `PendingCandidate`/`Pinned` 的自动整理恒被拒；整理模型出域级别低于簇内最高水位时恒拒发；物理删除与离职清理后四类表均不可达。
4. **全路径出域水位门禁与置顶/快照统一实时剔除（记忆 R-4）**：置顶快照与历史召回快照共用同一实时剔除门，已删除、撤销、已编辑失配或超水位的条目在后续轮次回放时恒被剔除；可选向量嵌入（含当轮输入与附件水位）与过往会话检索均受目标出域级别约束；冷复核与冷读恒剥离全部记忆。

### 里程碑 M11 分步实施切片（任务索引 [#217](https://github.com/xnoetic/longe/issues/217)）

| 切片 | 目标与交付 | 对应主线 / 规则 | 直接依赖 |
| --- | --- | --- | --- |
| [**01 · 形式化先证**](https://github.com/xnoetic/longe/issues/209) | `formal/Formal/MemoryPolicy.lean` 四组性质证明（含仅 `Active` 注入、置顶与快照共用实时剔除门、转正水位下限）、公理审计与确定性向量集 | R-1、R-2、R-4、R-7 | 无，可立即启动 |
| [**02 · 共享记忆内核与端口**](https://github.com/xnoetic/longe/issues/210) | 在 `Longe.Agent.Core` 落定记忆数据模型、端口、显式时区相对时间锚定器与零依赖词法检索引擎（CJK 二元组 / BM25 / 衰减 / 项目硬隔离） | F-1、F-3 | 01 |
| [**03 · 双轨写入与待确认队列**](https://github.com/xnoetic/longe/issues/211) | 统一 `save_memory` 逐字门禁与 `propose_memory` 待确认队列（满 50 拒收、按 `proposed_at_utc` 锚定、外部来源警示、转正水位下限）与一键撤销 | F-2、R-2 | 01、02（可与 04、05 并行） |
| [**04 · KV Cache 友好注入与安全回放**](https://github.com/xnoetic/longe/issues/212) | 置顶 2 KiB + 按轮非授权围栏 + 仅存引用的哈希链快照 + 置顶/快照统一实时剔除（含已编辑失配）+ 压缩重置去重 + 冷复核剥离 | F-1、R-3、R-4 | 01、02（可与 03、05 并行） |
| [**05 · 过往会话只读检索工具**](https://github.com/xnoetic/longe/issues/213) | `search_past_sessions` 工具实现（无痕排除、桌面跨项目不由模型参数控制、分区内跳过计数、1 KiB/8 KiB 上限与水位过滤） | F-3、R-6 | 01、02（可与 03、04 并行） |
| [**06 · 保守整理与软归档还原链**](https://github.com/xnoetic/longe/issues/214) | 同分区整理（排除 `PendingCandidate` 与 `Pinned`）、受水位门禁冲突消解、水位单调合并、软归档清向量与 LIFO/手改还原前置校验 | F-4、R-7 | 01、02、03 |
| [**07 · 桌面工作台接入与界面**](https://github.com/xnoetic/longe/issues/215) | 桌面 `Longe.Agent` 本机 SQLite 记忆库（受 `IStorageGate` 保护）、R-12 项目身份复挂、`EgressTrustLevel` 映射与记忆管理/待确认/整理界面 | F-1 至 F-4 | 02 至 06 |
| [**08 · 服务端 Worker 升级与可选向量开关**](https://github.com/xnoetic/longe/issues/216) | `Longe.Worker` 平滑迁移、离职全表与快照清理回验、嵌入式工作台交互与可选 `IEmbeddingProviderPort`（按模型/维度隔离、查询含当轮输入与附件水位） | F-1 至 F-5 | 02 至 06 |

### 本里程碑明确不做（留待后续）

- 桌面多设备云同步与账号漫游（留待桌面云同步专项再议）。
- 屏幕活动录屏/系统级桌面行为监控记忆。
- M7 本机外部 Agent（Claude Code / Codex / Pi）的双向记忆透传与写入桥接（待 M7 协议与逐次批准成熟后另议）。
- 按 [D-71](../semantics/decisions.md) 把记忆界面/存储开放给第三方 Longe App 接替（本里程碑先在内核固定端口契约，接替协议等有首个外部替换方时再定）。
