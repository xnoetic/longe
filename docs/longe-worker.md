# Longe Worker：服务端多账户 Agent 运行时设计

[全局规划](global-plan.md) · [应用架构 v2](app-architecture.md) · [构建顺序](build-order.md) · [默认 Agent](agent.md) · [演进护栏](agent-evolution-guardrails.md) · [应用与开放分发](apps.md) · [裁定记录](../semantics/decisions.md) · [里程碑](../semantics/milestones.md) · [Worker 语义包](../semantics/worker/02-scenarios.md)

> **文档性质**　本文记录 [D-88](../semantics/decisions.md) 与 [D-90](../semantics/decisions.md) 定稿的新模块 **Longe Worker** 的架构、边界、协议与分期路线，同时回应 [Xenda 提案 #183](https://github.com/xnoetic/longe/issues/183)，并已吸收 [#184](https://github.com/xnoetic/longe/issues/184) 至 [#192](https://github.com/xnoetic/longe/issues/192) 的全部评审修订与所有者裁定。程序尚未实现；业务规则、词表、场景与验收样例以[语义包](../semantics/worker/03-rules.md)为准，二/三期延后事项见[待裁定清单](../semantics/worker/open-questions.md)。

## 1. 定位与边界

桌面版 Longe（`Longe Host`）面向本机单人，监听 `127.0.0.1`，使用单用户档案、本机目录与 OS 钥匙串，无法直接作为多用户服务端部署。**Longe Worker** 是独立于桌面宿主的**服务端多账户 Agent 运行时模块**，面向私有化单机或企业服务端部署，让接入客户端在浏览器或其他终端使用完整的 Longe Agent 能力。

| 模块 | 唯一负责方与定位 | 不做什么 |
| --- | --- | --- |
| **Longe Host**（桌面端） | 本机启动、签名包安装、本地目录绑定、OS 钥匙串、用户终端与离线恢复 | 不暴露公网监听，不承担多账户服务端托管 |
| **Longe Agent**（共享引擎） | 回合状态机（`HarnessProtocol`）、对话循环、结构化确认卡、选择题访谈、六辔确定性内核、独立冷复核、多提供方路由 | 不绑定单一宿主形态，桌面与服务端共用一套引擎 |
| **Longe Worker**（服务端） | 多账户与客户端隔离、个人记忆、服务端统一配置面（System Prompt、Skills、模型池、策略）、受控 MCP 网关、盲凭证代理、停用与离职清理、例行调度 | 不内置任何特定客户（如 Xenda）的私有业务表、组织角色或审批流程，不违反 [D-21](../semantics/decisions.md) 公开仓红线 |
| **接入客户端 / 宿主系统**（如 Xenda） | 业务真相源、组织身份认证与实时换票、实时权限裁决、数据密级标注、乐观版本校验与业务工具暴露（经标准认证 + MCP Streamable HTTP） | 不重复建设第二套 Agent Harness；Longe 侧同意绝不放大业务侧权限（[apps.md](apps.md)） |

与 [旧仓模块的去留](legacy-modules.md) 的关系：旧仓中耦合私有客户与旧账号体系的 `Hosting.Embedded`、`longe-plugin-<客户>` 仍归入「不能搬」；Longe Worker 只提供中立、可复用的服务端 Agent 运行时与标准协议契约。

## 2. 总体架构：一套内核，两个宿主

```mermaid
flowchart LR
  subgraph Clients["接入客户端（各自独立账户）"]
    C1["企业宿主 Web（如 Xenda）"]
    C2["独立浏览器工作台 / API 客户端"]
    C3["后续：桌面版 Longe 远端接入"]
  end

  subgraph Admin["服务端管理面 Control Plane"]
    AD["租户级管理员令牌（绑定不可伪造 TenantId）\nPrompt · Skills · Profile · 模型池 · 跨端只读开关 · 停用/离职\n默认不可见用户对话正文与个人记忆"]
  end

  subgraph Worker["Longe Worker（服务端运行时）"]
    AUTH["主体认证与操作白名单\nOIDC/JWT 或 宿主签名票据"]
    CFG["统一配置：文案冻结 + 边界收紧即刻生效"]
    CORE["共享 Longe.Agent 核心引擎\nHarnessProtocol · 对话循环 · 确认卡 · 六辔 · 服务端冷复核"]
    MEM["个人记忆库 Memory\n程序校验用户原文自动保存 + 一键撤销 · 继承会话水位"]
    STORE["多账户隔离存储\n会话归属创建客户端（管理员开关放行跨端只读）\n记忆严格按 (TenantId, ClientAppId, AccountId) 隔离"]
    PROXY["盲凭证出站代理 & MCP 网关\n按实际来源重判出域 · 实时单次换票 · 防 SSRF"]
    SCHED["服务端例行调度器（二期）\n幂等 · 打散 · 三态在职复核"]
  end

  subgraph External["外部系统"]
    LLM["企业模型池 / 外部模型提供方"]
    EMCP["企业业务 MCP（单次委托凭据 + 密级 + 期望版本/幂等键）"]
    PMCP["员工自配远程 MCP（默认禁内网 + 逐条网段例外 + 建连复核 IP）"]
  end

  Clients -->|"数据面 HTTP + SSE"| AUTH
  AUTH --> CORE
  AD -->|"独立管理面"| CFG
  CFG --> CORE
  CORE <--> MEM
  CORE <--> STORE
  CORE --> PROXY
  SCHED --> CORE
  PROXY --> LLM
  PROXY -->|"按次换票 + 实时鉴权"| EMCP
  PROXY -->|"仅低敏 + 白名单"| PMCP
```

### 2.1 在现有 `Longe.Agent` 上抽离 6 个端口

现行 [AgentDesk.cs](../runtime/workbench/Longe.Agent/AgentDesk.cs) 与 [HarnessProtocol.cs](../runtime/workbench/Longe.Agent/HarnessProtocol.cs) 已经具备完整的回合、资源、游标、授权、能力快照与检查点状态机（均已由 Lean 模型校验）。同时，当前 `Longe.Agent` 共有 20 个源文件直接引用 `Longe.LocalStorage`（含 `ProviderHub.cs`、`DocumentService.cs`、`UsageService.cs`、`StorageMaintenance.cs` 等），且 `AgentDesk.Invoke` 只靠单一布尔值 `trusted` 区分桌面宿主页面与应用页面。

因此 Longe Worker **不复制粘贴第二套循环**，而是在 `Longe.Agent` 上抽离 **6 个端口**，并先盘点全部 20 处 `Longe.LocalStorage` 引用（归类为「走端口抽象」或「留在桌面专用程序集、服务端不装配」），使共享核心引擎程序集不再引用 `Longe.LocalStorage`：

| 端口 | 桌面现有实现 | Longe Worker 实现 | 共同守住的不变量 |
| --- | --- | --- | --- |
| **1. 存储与闸门端口** | [Journal.cs](../runtime/workbench/Longe.Agent/Journal.cs)、`ArtifactStore`、`Attachments`、`DocumentService`、`ProviderHub` 设置文件、`IStorageGate`（全靠 `Longe.LocalStorage`） | 多账户持久化存储（一期 SQLite + PostgreSQL 适配接口、对象/隔离卷存大产物与附件、服务端提供方设置仓储与存储健康闸门；桌面专用文档/本机目录部件不装配） | 单调序号、请求幂等指纹、哈希链完整性、乐观并发校验 |
| **2. 盲凭证库端口** | [DeviceKeychain.cs](../runtime/workbench/Longe.Agent/DeviceKeychain.cs)（macOS 钥匙串 / Linux Secret Service，`IDeviceSecret`） | 服务端信封加密库（主密钥来自 KMS/HSM 或挂载密钥文件，禁止生产回退明文环境变量，支持多槽位与主体 AAD 绑定） | 沿用 R-8：只写不回显、不进日志与提示词、内存用后清零 |
| **3. 技能来源端口** | [Skills.cs](../runtime/workbench/Longe.Agent/Skills.cs)（3 个编译内嵌 `SKILL.md`） | 服务端统一技能目录（版本化、内容摘要、目录修订号、手工与常驻两模式） | 沿用 R-13/R-14：技能只说明做法、永不赋权；旧修订提交拒收且保留草稿 |
| **4. 提示词与冷复核端口** | [ModelProtocol.cs](../runtime/workbench/Longe.Agent/ModelProtocol.cs)（静态常量）+ [PinnedInstructions.cs](../runtime/workbench/Longe.Agent/PinnedInstructions.cs) + [ColdReview.cs](../runtime/workbench/Longe.Agent/ColdReview.cs)（仅提取项目文件变更与计划） | 分层提示词装配器（第 0 层底座 + 第 1 层业务 Prompt + 技能 + 个人记忆）+ 服务端冷复核材料包提取器（本轮问题、结论、工具原文与对象引用，零历史零记忆，受会话敏感水位约束；D-90 Q3 选 A） | 固定头发布前试算容量防 `Fits` 死锁；冷复核零偏置且不越敏感水位 |
| **5. 工具与执行网关端口** | 本机 `ProjectTools`（本地文件与命令） | 企业受控 MCP 网关（Streamable HTTP + 实时单次换票 + 乐观版本/幂等键 + 密级水位）+（二期）员工自配远程 MCP +（三期）按账户隔离服务端沙箱 | 写操作与外部副作用一律走绑定目标版本与载荷哈希的结构化确认卡 |
| **6. 操作来源与权限白名单端口** | `AgentDesk.Invoke` 单一 `trusted` 布尔门禁（把 `decide`、`route`、`provider`、`credential`、`grant` 绑在同一面） | 显式操作白名单：逐操作划归「账户本人（数据面）/ 租户管理员（管理面）/ 仅桌面宿主」，未列入者默认拒绝 | 数据面只放行本人确认卡决定、停止、访谈回答、冷复核、选逻辑模型别名与记忆管理，绝不放行改提供方、改密钥或本机目录授权 |

## 3. 多账户隔离、跨客户端只读开关、后台换票与生命周期模型

1. **数据面不可伪造主体（Principal）**：每个数据面请求经 OIDC/JWT 或宿主签名短期票据解析出 `(TenantId, ClientAppId, AccountId, AuthGeneration)`，绝不信任请求体自报的租户、客户端或账号。
2. **管理面同样绑定租户身份**：管理面令牌经认证解析出不可伪造的 `TenantId`（与平台级跨租户运维角色严格分离）。租户管理员的一切配置、审计、停用与离职操作仅作用于本租户，对其他租户的同名工号一律按不存在拒绝。
3. **会话与记忆分区及跨客户端只读开关（D-90 Q2 选 B + 管理员开关）**：
   - **跨账户硬隔离**：不同 `AccountId` 或不同 `TenantId` 之间，全部会话、草稿、附件、待审决定、例行与个人记忆一律互不可见、不可操作，不暴露存在性。
   - **个人记忆严格按 `(TenantId, ClientAppId, AccountId)` 隔离**：同一账号在不同客户端应用间，个人记忆永远互不可见、不串味。
   - **会话归属创建客户端 + 管理员跨客户端只读开关**：每个会话固定归属创建它的客户端应用（`OriginClientAppId`）。管理面提供 `crossClientSessionRead` 开关（按租户或客户端对配置，默认关闭，属 R-4 边界策略，关闭即刻生效）：
     - **开关关闭时**：客户端 B 不可见、不可查、不可读客户端 A 的任何会话（按不存在拒绝）；
     - **开关开启时**：同账号在客户端 B 可**只读查看、搜索与导出**自己在客户端 A 创建的会话，界面与接口明确标明来源客户端与只读状态；但**严禁跨客户端续聊、存草稿、改附件、分叉、批准确认卡、显式停止或自动注入客户端 B 的新回合上下文**。
4. **后台与离线调用企业工具的实时单次换票**：Worker **绝不缓存用户长期登录票据**，也绝不改用服务账号代替员工查询业务数据。无论是用户关页后继续运行的后台回合，还是定时例行在无人在线时触发，每次调用企业 MCP 前，Worker 均以自身受信任服务身份携带 `(TenantId, AccountId, AuthGeneration, TargetTool, Purpose[interactive|routine], RoutineId?)` 向企业侧实时换取一张**单次、极短有效期、绑定该工具与用途的委托凭据**，由企业侧当场裁决权限（企业侧可单独拒绝 `routine` 用途）。换票失败时不调用工具、不静默降级：交互回合停下并提示「需重新登录后继续」（保留已完成步骤），例行则跳过本次。
5. **管理员隐私边界**：管理面默认只能管理配置和查看脱敏审计（主体、时间、模型别名、工具名、用量、成败码），**不可查看用户会话正文、草稿、附件与个人记忆**。可选「合规留存 + 双人复核调阅」留作三期，开启时须在客户端常驻醒目提示。
6. **区分「临时停用」与「永久离职」两态（D-90 Q1 选 A）**：
   - **临时停用（可恢复）**：立即使当前主体代次失效、中止在途回合、作废未发出确认卡、停跑例行，但**保留**会话、记忆与已保存配置；恢复时 `AuthGeneration` 严格加一，停用前签发的旧令牌、旧确认卡与旧回调仍然全部拒收。
   - **永久离职（不可恢复）**：在立即禁行的基础上，销毁个人 BYOK 密钥、个人 MCP 凭据与运行缓存，并按租户策略清除或只读封存会话与个人记忆，返回可核验清理回执。
   - **已发出写入的审计留痕**：沿用 [Decisions.cs](../runtime/workbench/Longe.Agent/Decisions.cs) 的 `OperationState.Unknown` 语义——停用或离职到达时已经发往企业系统的写请求，其迟到回调**绝不推动回合继续、绝不触发新调用**，但必须记入审计；清理回执单列「已发出、结果未知」的写操作清单（工具名、对象引用、幂等键）供企业侧对账，收到迟到结果后更新该审计条目终态。

## 4. 个人记忆（Memory）与服务端冷复核

当前新仓 `Longe.Agent` 尚无跨会话记忆模块，Longe Worker 将其立为一等能力：

- **归属与隔离（D-88 1A + D-90 Q2）**：按 `(TenantId, ClientAppId, AccountId)` 严格隔离托管，同一员工在同一客户端应用的不同浏览器/设备间记忆自动跟随，离线定时例行可读到该记忆；不同账户、不同客户端应用间永不共享。
- **程序校验来源的自动保存与一键撤销（D-90 Q4 选 B）**：
  - 模型可调用 `save_memory` 自动保存个人偏好与背景，但**「是否来自用户本人发言」必须由 Worker 程序确定性核对，绝不信任模型自报**：
    1. 写入请求必须绑定当前会话中一条已落盘的 `role="user"` 消息序号（`sourceSeq`）；
    2. Worker 程序确定性校验待保存的核心正文**逐字取自该条用户本人发言原文**（空白归一化），绝不采信工具结果、企业/外部 MCP 返回、助手回复或第三方附件里的文字（类似六辔 `quotes` 逐字摘录校验），不匹配一律拒收；
    3. 写入自动继承保存时的**会话敏感水位**与来源消息引用；
  - 每次自动保存均随当轮事件发出显式 `memorySaved` 通知（含条目 ID、原文与来源），客户端立即提示并提供**一键撤销（删除）与编辑**入口；用户随时可在记忆管理页查、改、删、导出，可关闭自动记忆保存（退回仅手动添加），亦可开启单会话「无痕模式（不读、不写记忆）」。
- **预算、非授权围栏与高敏记忆过滤**：
  - 每回合注入受 `min(32 KiB, floor(EffectiveMaxInput × 10%))` 双上限约束，并置于显式非授权参考数据围栏内，记忆文本永不能授予权限、跳过确认卡或覆盖安全底座；
  - 注入前逐条比对记忆记录的敏感水位与当前目标模型出域级别：**目标模型级别不够的记忆条跳过不注入，并提示用户少带了几条**；注入了高敏记忆的回合，其会话敏感水位同步抬升至不低于已注入记忆的最高水位。
- **服务端独立冷复核（D-90 Q3 选 A）**：现有桌面 `ColdReview.cs` 依赖本地项目文件变更或计划，一期服务端无项目目录，因此为服务端单独定义独立冷复核材料包——包含本轮问题、待复核结论、本轮工具返回原文与可核验对象引用，**强制剥离全部聊天历史与个人记忆**；所选复核模型同样受当前会话敏感水位约束（读过高敏数据的会话不得选用外部低信任模型冷复核）。六辔冷读（D-58/D-79）同样强制剥离全部个人记忆。

## 5. 服务端统一配置面（Control Plane）

服务端配置按 **Agent Profile** 组织（如「全员通用助手」「HR 业务助手」），每次发布生成不可变 `ConfigRevision` 与内容摘要。配置变更对在途回合明确分为两类：

- **「怎么说」类**（第 1 层自定义 System Prompt、技能正文）：回合受理时冻结修订，在途回合始终按受理版本跑到终态，轨迹记原摘要。
- **「能做什么 / 边界」类**（可用工具清单、提供方与密钥有效性、来源出域级别、员工自配 MCP 总开关、域名/网段白名单、`crossClientSessionRead` 跨客户端只读开关）：**收紧即刻对在途回合与活跃会话生效，放宽仅对新回合或新请求生效**。每次模型或工具外发前，取「受理冻结允许范围」与「当前实时允许范围」中更严的一侧。

### 5.1 System Prompt 四层装配与发布前容量试算

提示词按固定次序组装，下层不得覆写上层硬约束：

1. **第 0 层 · 不可改安全与协议底座**（Longe Worker 固定提供）：数据/记忆/工具输出不扩权、禁止伪造执行结果、结构化确认卡与 `ask_user` 访谈契约；助手称呼开放受控白标变量。
2. **第 1 层 · 服务端自定义 System Prompt**（管理员全权编辑）：角色定位、语气、业务规则、合规提醒与白名单变量（当前日期、时区、租户名），支持版本历史、差异预览与一键回滚。
3. **第 2 层 · 服务端统一 Skills**：本次激活的技能正文（见 5.2）。
4. **第 3 层 · 账户个人记忆与会话上下文**：仅当前 `(TenantId, ClientAppId, AccountId)` 的有界记忆快照。

**发布前容量试算**：对「第 0 层底座 + 第 1 层自定义提示词 + Profile 常驻技能」设置明确固定头上限（默认不超过 `64 KiB` 且至少为最小对话与工具输出保留 `40%` 有效输入窗口）。管理员发布提示词、修改常驻技能或向 Profile 新增模型别名时，程序逐一按该 Profile 允许的**每个模型别名（及其最小窗口来源）**试算固定头体量，任一别名放不下即拒绝发布，并明确指出是哪个别名、超出多少字节。

### 5.2 统一 Skills 目录（D-88 推荐默认 2A）

- 管理员通过管理面导入、更新、停用或回退 `SKILL.md` 技能包（严格校验名称、版本、说明、大小与无符号链接/特殊文件），每次变更推进 `SkillCatalogRevision`。
- 每个技能支持两种触发模式：`manual`（用户在 `/` 面板逐条消息点选，不跨消息延续）与 `always_on`（绑定到指定 Profile 自动生效并在客户端配置面板中明示）；暂不开放模型黑盒自动召回。
- 技能只提供方法与输出结构，**绝不授予工具权限、不放宽出域分级、不跳过结构化确认卡**。带过期目录修订的提交被拒且原样保留用户草稿。

### 5.3 统一模型池、受控 MCP 与会话级高敏水位

- **统一模型池与按来源重判出域**：复用 [ProviderHub.cs](../runtime/workbench/Longe.Agent/Llm/ProviderHub.cs) 的 43 家模板、双线协议与智能路由。**出域级别（`internal-only` > `standard-cloud` > `external-byok`）标在每个实际模型来源上**，逻辑模型别名的出域级别由程序取其全部底层来源中的**最低信任级别**自动计算，管理员不可手填拔高。每次真正发送前（包括重试与智能路由自动切换来源后），按当前实际来源的出域级别重过敏感水位门；级别不够的来源直接跳过，全部不够则报错拒发。可选员工 BYOK 受管理员开关控制（按账户 AAD 加密、只写不回显、固定最低出域档位、限频不占企业配额）。
- **企业预置 MCP（实时换票 + 乐观版本 + 幂等键 + 默认密级）**：
  - 按标准 MCP Streamable HTTP 接入（JSON 与 SSE 两种响应都支持），禁用 3xx 重定向，按第 3 节第 4 条实时单次换票；密级、期望版本、幂等键和版本冲突怎么传，见 [6.2](#62-企业-mcp-服务端契约)；
  - 注册企业工具时**必填默认密级**；返回结果缺密级标签或标签不可识别时，fail-closed 取「工具默认密级与最高密级中的较高者（即按最高密级处理）」；
  - 工具按风险标为 `read_only`、`write_confirm`、`external_side_effect`；**写入类/外部副作用工具注册时必须声明「期望对象版本（`expectedVersion`）」和「幂等键（`idempotencyKey`）」参数契约**（纯新建或发邮件等无旧版本动作须显式标明无版本，但仍必填幂等键；未声明者禁止注册为写入类）。执行前一律暂停于绑定对象版本与精确载荷 SHA-256 哈希的结构化确认卡（不设免批档位）；执行时携带版本与决定号，若企业侧返回版本冲突，Worker 作废旧卡并按新版本重新出卡。
- **员工自配 MCP（二期，D-90 Q5 选 A）**：受管理员全局总开关控制（关闭即刻禁止在途与新调用）；仅允许远程 Streamable HTTP（响应可为 JSON 或 SSE；MCP 已弃用的独立 HTTP+SSE 旧传输不接受），**严禁 `stdio` 与宿主机命令**；禁用 3xx 重定向；**默认阻断全部内网，管理员可按「域名 + 端口 + 允许网段」逐条开例外，回环、链路本地与云元数据地址永远不可开，且每次实际建立网络连接时按解析后的真实目标 IP 复核**（防 DNS Rebinding）。个人凭据按账户 AAD 加密、只写不回显。
- **高敏数据出域水位线（Taint Gate，会话级传播）**：敏感水位**跟着内容走**，不是单回合清零——
  - 会话级水位单调不降；分叉（`Fork`）、压缩摘要（`Summary`）与从该会话保存的个人记忆全部继承当时会话水位；
  - 新回合起始水位 = `max(会话历史水位, 本轮注入记忆最高水位, 附件密级)`；
  - 任一外发前，若当前水位高于目标实际模型来源或外部 MCP 允许的出域级别，确定性拒绝外发；需要使用低信任模型时，须另开不含高敏内容的新会话。

## 6. 接入协议与嵌入认证方式

数据面（`/v1/...`）与管理面（`/admin/v1/...`）分离鉴权与监听边界，详见[接入契约](../semantics/worker/04-protocol.md)：

- **流式续读与显式取消分离**：回合提交带幂等 `requestId` 与期望序号；SSE 订阅沿用 `HarnessProtocol` 的 `AttachCursor`（`Delta` / `SnapshotResync`）。断网、刷新或关页面不中止后台回合，只有显式调用 `stop` 才终止。
- **浏览器嵌入认证分两种场景（二期 #191）**：
  - **同域反向代理**（如挂载在宿主同域 `/assistant`）：走常规同域登录会话；
  - **跨域嵌入**（宿主与 Worker 不同域名）：不在 iframe 内拉起 SSO、**不依赖第三方 Cookie**；由宿主页面经严格核对双向 `origin` 的 `postMessage` 交付一次性短期票据（严禁将票据放入 URL 查询串或片段），换取的会话令牌仅留页面内存；临期或过期向宿主静默续换，续换失败保留草稿并提示从企业系统重新登录；严格配置 `frame-ancestors` 白名单拒嵌未授权站点。
  - **部署配置**：每个宿主客户端单独登记票据密钥与所属租户（`LongeWorker:EmbedClients:<clientAppId>:SecretBase64`、`:Tenants`），未登记的客户端一律拒收，不回退到数据面主密钥；票据里的租户必须属于该客户端。同源豁免只认部署配置的 `LongeWorker:PublicOrigin` 且浏览器带来相同的 `Origin` 头，不看请求的 Host 头；不带 `tenantId` 打开工作台时不返回任何租户的嵌入来源，`frame-ancestors` 只有 `'self'`。

### 6.1 启动配置

只有 `ASPNETCORE_ENVIRONMENT=Development` 允许用临时数据库和临时密钥启动。其他环境一律按生产处理：下表标「必填」的缺一项，或任何一项写错（布尔值、整数、地址），服务都拒绝启动，不会悄悄换成默认值。

| 配置（前缀 `LongeWorker:`） | 要求 | 说明 |
| --- | --- | --- |
| `SqliteDbPath` | 必填 | 数据库文件路径 |
| `MountedKeyFilePath` | 必填 | 挂载的 32 字节主密钥文件；生产环境不接受环境变量里的主密钥 |
| `SigningKeyBase64` | 必填 | 令牌签名密钥，至少 32 字节 |
| `IsProduction` | 可省略 | 非 Development 环境只能为 `true` |
| `TokenExchangeEndpointUrl` | 按需 | 企业实时换票端点 |
| `TokenExchangeServiceAssertionToken` | 配了换票端点即必填 | Worker 向换票端点证明自己身份的凭据 |
| `ModelEndpointUrl` | 按需 | 部署级模型端点，只给**一个模型来源都没配**的租户用 |
| `ModelEndpointTrustLevel` | 可省略 | `internalOnly`、`standardCloud` 或 `externalByok`。不写按 `externalByok` 处理，只能发公开内容；内置别名的出域级别不会高于它 |
| `ByokTemplates:<模板名>` | 按需 | 员工自带密钥可用的提供方及其端点；没列出的模板拒绝登记和调用 |

- **模型调用**：租户配置的来源各用自己的端点、模型名和密钥。租户只要配置过一个来源，内置别名和部署级端点就对它失效；需要保留 `internal-default` 这类名字时，在租户的模型池里建同名别名。
- **接口格式**：端点使用 Longe 自己的 JSON / NDJSON 模型接口，密钥放在 `Authorization: Bearer` 头。厂商原生接口需要前置兼容网关，尚未对任何公有云提供方实测。
- **端点地址**：企业 MCP、模型提供方、个人密钥模板和换票端点除回环外都必须用 https，不跟随 3xx，并拒绝链路本地与云元数据地址，每次建立连接时按解析结果再核对一次。
- **配置清单**：首次发布配置时没写的工具和常驻技能清单按「无」处理；只有从未发布过的 `default` 配置不限制工具和常驻技能。

### 6.2 企业 MCP 服务端契约

企业预置 MCP 与员工自配 MCP 共用一个客户端，按 [MCP 2025-11-25](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports) 的 Streamable HTTP 通信。

- **协议版本**：握手时请求 `2025-11-25`，也接受服务端答 `2025-06-18` 或 `2025-03-26`；其他版本拒绝。**只支持 `2026-07-28` 无状态版本的服务端目前接不上**，因为该版本取消了握手和会话。
- **会话**：每次工具调用单独握手（`initialize`、`notifications/initialized`、`tools/call`，最后 `DELETE` 会话），不复用、不共享。服务端发来的采样、询问和根目录请求一律拒绝，只应答 `ping`。
- **上限**：企业端单个响应 4 MiB、每个请求 30 秒；员工自配端 1 MiB、20 秒；一次响应最多 1000 个事件。

标准 MCP 没有规定密级、期望版本和幂等键，企业服务端要在标准消息的 `_meta` 里实现下面的约定。

**请求头**：`Authorization: Bearer <单次凭据>`，以及 `X-Longe-Tenant-Id`、`X-Longe-Account-Id`、`X-Longe-Auth-Gen`。一张单次凭据覆盖**一次工具调用的全部请求**（握手、调用、续读和关闭会话），所以凭据应按「一次 `tools/call`」核销，不能按「一个 HTTP 请求」核销。

**写入请求**：`params.arguments` 就是员工在确认卡上批准的载荷，Worker 不增删内容。`params._meta` 另带：

```json
{
  "io.github.xnoetic.longe/write": {
    "targetRef": "contract/c-1",
    "expectedVersion": "v1",
    "idempotencyKey": "……",
    "decisionId": "dec_……"
  }
}
```

登记为「无版本」的工具，`expectedVersion` 可能不出现。服务端须按 `idempotencyKey` 去重，并在写入的同一事务里核对 `expectedVersion`。

**结果**：正文放标准的 `content` 或 `structuredContent`。`result._meta["io.github.xnoetic.longe/result"]` 可带：

| 字段 | 含义 |
| --- | --- |
| `sensitivity` | 本次内容的密级：`public`、`internal`、`confidential`、`secret`。缺失或不认识按最高密级处理，工具报错的正文也一样 |
| `objectRefs` | 可核验对象引用的数组 |
| `currentVersion`、`targetRef` | 对象当前版本与标识 |
| `errorCode` | 与 `isError: true` 同用。`VERSION_CONFLICT`：版本已变，同时给出 `currentVersion`，Worker 作废旧卡并按新版本重新出卡；没给 `currentVersion` 就停下，不重新出卡。`FORBIDDEN`：无权限，正文原样给员工看 |
| `executed` | 工具报错时填 `false`，表示**确定没有写入**。上面两种 `errorCode` 已含此意 |

**写入结果怎么认定**：

| 企业端的回答 | 确认卡 |
| --- | --- |
| 正常结果 | 完成 |
| `VERSION_CONFLICT`、`FORBIDDEN`、`executed: false`，HTTP 403，其他 4xx（408 与带会话的 404 除外），JSON-RPC 错误 `-32700`、`-32600`、`-32601`、`-32602` | 确定没写入；版本冲突重新出卡，其余失败 |
| 断线、超时、5xx、408、3xx、会话失效的 404、其他 JSON-RPC 错误、没写 `executed` 的工具报错、不合规或超限的响应 | 结果未知，列入对账，**绝不自动重发** |
| 握手阶段就失败（403 除外） | 没有发出写入，确认卡退回待确认 |

读取遇到会话失效时，重新换票、重新握手并只重试一次。例行的前置检查和员工自配 MCP 不重试。流中断时按规范用 `GET` 和 `Last-Event-ID` 续读结果，这不会重发调用。

HTTP 403 的正文原样给员工看：用 JSON-RPC 错误的 `message`（可在 `data.errorCode` 给出错误码），或 `text/plain` 正文。其他错误只显示通用说明，免得带出内部地址。

**参数定义**：注册工具时可选填 `inputSchema`（JSON Schema 对象，最大 16 KiB、20 层，`$ref` 只能指向文档内部），它会交给模型。需要期望版本的写工具，必须在其中声明字符串 `expectedVersion`。参数定义只用来提示模型，服务端仍要自己校验。

**员工自配 MCP**：不使用上面的 `_meta` 约定，服务端给的密级不采信。工具说明和参数定义取自 `tools/list`，按不可信外部数据处理并限长。个人 MCP 没有确认卡，所以模型只能调用服务端标明只读（`readOnlyHint: true`）的工具。直接调用接口必须带 `sessionId`，用来核对会话水位。

以上只在本机用合成服务端验证过，未接真实企业 MCP 或第三方 MCP 服务。

## 7. 定时例行与按账户隔离工作空间（二、三期规划）

- **定时例行（Routines，二期）**：员工用自然语言起草个人定时任务或每日简报，经结构化确认卡启用。调度器按租户时区排程、高峰打散、以 `(routineId, slotTime)` 幂等去重、停机跨多槽位仅补最近一次、超新鲜度窗口跳过、目标会话活跃时排队不打断、空待办前置短路（0 模型调用）。管理员可配每人活跃上限、最小间隔、连续失败自动暂停与并发配额。
  - **排程与确认卡**：排程存为时区加「每天或每周几的时刻」，或固定间隔。看不全懂的文字直接拒绝，不猜。确认卡给出规整后的排程、时区和首次运行时间，哈希覆盖这些内容；首次运行时间过了要重新起草。夏令时跳过的时刻顺延到下一个有效时刻，重复的时刻只跑第一次。「工作日」指周一至周五，不看法定节假日。
  - **前置检查工具只读**：写入类工具不能作前置检查，起草、确认和每次运行都核对。
  - **部署配置**：在职核验接口用 `LongeWorker:EmploymentStatus:EndpointUrl`（可选 `:ServiceToken`、`:TimeoutSeconds`）配置。开发环境之外没有配置时，在职状态一律未知，例行跳过。调度用 `LongeWorker:Routines:Enabled`、`:PollIntervalSeconds`（默认 15）与 `:MaxConcurrentRuns`（默认 16，单个租户最多占一半）配置。
  - **在职核验结果严格三分**：① **明确在职**才执行，并在调用企业工具前按第 3 节第 4 条实时换取该员工本人的单次短期凭据（注明 `Purpose=routine` 及 `RoutineId`，企业侧可单独拒绝例行用途，绝不改用服务账号）；② **明确停用或离职**才按 R-9 停用/离职处理；③ **超时、报错或非法响应**一律 fail-closed 跳过本次（零业务读取、零模型调用），绝不销毁凭据与记忆，在新鲜度窗口内重试，过窗提示员工「未能核实账号状态」，且不计入用户例行的「连续失败自动暂停」而改为提醒管理员。
- **按账户隔离轻量工作空间（三期）**：为文档生成、表格处理与数据分析提供服务端按 `(TenantId, ClientAppId, AccountId)` 隔离的受限沙箱与配额卷，不依赖员工本机文件系统，不向普通用户暴露宿主机环境。

## 8. 形式化先证项与三期路线

遵循 [AGENTS.md](../AGENTS.md) 第 5 节与 [D-73](../semantics/decisions.md) 第六点，**动代码前先在 `formal/` 用 Lean 证完 4 条改变实现形状的核心性质**并生成确定性向量：

1. **多账户、跨客户端受控只读与租户硬隔离（R-1）**：不同 `AccountId` 或不同 `TenantId` 之间一切读写与管理操作恒被拒；同 `(TenantId, AccountId)` 跨 `ClientAppId` 时——个人记忆读写恒被拒，他端会话的一切写/续聊/审批/分叉/停止恒被拒，他端会话只读查/搜/导仅当 `crossClientSessionRead == true` 放行且开关关闭后立即拒绝。
2. **配置与技能修订锁定及权限只减不增（R-4）**：任意配置发布、技能停用与提交交错时，带旧目录修订的提交恒被拒且不改写历史；在途回合的提示词/技能正文修订单调不变，而工具、提供方、出域级别、个人 MCP 总开关与跨客户端只读开关等边界权限**只减不增**（收紧即刻生效，放宽仅对新回合生效）。
3. **高敏数据出域水位线跨回合传播与按源重判（R-7）**：会话级水位单调不降并沿压缩、分叉与记忆传播；缺失或非法密级标签按最高密级处理；前一回合摄入高敏数据后，后续任意回合向低信任实际来源（含路由切换后）或外部个人 MCP 外发恒被拒；高于目标模型级别的记忆条不注入。
4. **停用可恢复与离职不可恢复单调禁行（R-9）**：账号进入已停用或已离职态后，任意并发在途审批、迟到回调或例行派发不产生新的外部读、写或模型调用；停用恢复时 `AuthGeneration + 1`，停用前旧令牌、旧确认卡与旧回调仍恒被拒；离职态不可逆。

### 三期交付切片（里程碑 M10）

| 期次 | 交付内容 | 退出证据（本机零容器可验） |
| --- | --- | --- |
| **一期（MVP，D-88 默认 3A）** | 4 组 Lean 先证模型（#184）+ `Longe.Agent` 6 端口抽离（#185）+ `Longe.Worker` 服务骨架、跨端只读开关与实时换票（#186）+ 程序核验自动保存个人记忆与服务端冷复核（#187）+ 统一 Prompt / Skills / 模型池盲凭证库（#188）+ 企业受控 MCP 网关、高敏水位、确认卡、停用与离职清理（#189） | 4 组 Lean 证明与向量回放通过；桌面 `build/verify.sh` 零回归；验收样例 **A-1 至 A-12、A-13a、A-14** 全量通过 |
| **二期（#183 完整闭环）** | 服务端定时例行（含三态在职复核与离线单次换票）、员工自助 MCP（含网段例外与建连 IP 复核）、可选 BYOK 与离职清理二期回验（#190）+ 可嵌入浏览器工作台与跨域 `postMessage` 认证（#191） | 验收样例 A-13b、A-15、A-16、A-18 通过；A-17 通过，其中 BYOK 用员工本人密钥外发只在回环服务上验证，未对公有云提供方实测 |
| **三期（重型工作空间与协同）** | 按账户隔离服务端轻量沙箱 + 可选合规留存与双人复核调阅 + 桌面版 Longe 远端接入 | 沙箱越界攻防清单通过；合规留存常驻提示与双人复核审计通过；桌面与服务端复用同一契约 |

## 9. 留待二、三期的事项

一期 Q1 至 Q5 已由 [D-90](../semantics/decisions.md) 全部定案，二/三期延后事项见 [Worker 待裁定](../semantics/worker/open-questions.md)。
