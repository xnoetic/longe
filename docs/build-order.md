# Longe 的构建顺序

[全局规划](global-plan.md) · [应用架构 v2](app-architecture.md) · [M1 看板](board.md) · [Cordis 复用评审](cordis-review.md) · [任务](https://github.com/xnoetic/longe/milestone/1) · [验收场景](../semantics/host/02-scenarios.md) · [M1 实现 PR #7](https://github.com/xnoetic/longe/pull/7)

## M1 要交付什么

**打开 Longe 就能管理应用。安装第二个应用时，宿主不用再改一行代码。** 空机器可以离线启动，管理页面不依赖任何应用。装上两个不同的应用之后，能看清谁在运行、能用哪些能力、出了问题如何恢复。移除其中一个，另一个继续工作。

早期方案只证明一个签名包在同一套界面上可恢复。包名、版本、入口和数据文件都写死。这个结果保留为回归用例。D-9 至 D-11 将 M1 扩展为下面六步，**验收按依赖顺序，不能按已交付页面数量或通过的测试数量放行**。

| 顺序 | 要交付的结果 | 验收失败的反例 | 负责的任务 |
| --- | --- | --- | --- |
| 1. 运行时 | 固定旧仓和 DSH 源码，带回 .NET、浏览器、控制台、测试与证明。服务、依赖、事件、作用域、配置、加载、热替换和故障监督逐项对照。 | 只把源码放进仓库，启动时没有用它，或只靠旧测试就宣布对齐。 | [#8](https://github.com/xnoetic/longe/issues/8) · [#13](https://github.com/xnoetic/longe/issues/13) |
| 2. 宿主与契约 | 一个写入者记录用户决定。包声明身份、入口、版本、兼容性和能力。作者能在 Host 之外制作第二个包。 | 新应用要求加一个模式枚举，或旧市场、账号服务变成启动必需。 | [#2](https://github.com/xnoetic/longe/issues/2) · [#3](https://github.com/xnoetic/longe/issues/3) · [#10](https://github.com/xnoetic/longe/issues/10) |
| 3. 安装与运行 | 预检与确认分开。每个身份有独立的内容、安装修订、运行作用域与操作记录。校验、就绪、切换、停止、回退均可观察。 | 看过 A 却能换成 B，或者 A 停用令 B 刷新或丢失内容。 | [#4](https://github.com/xnoetic/longe/issues/4) · [#11](https://github.com/xnoetic/longe/issues/11) |
| 4. 边界与恢复 | 最小能力检查在实际调用和提交处生效。双窗、崩溃、损坏、迟到结果、卸载与重装有确定结论。 | 改一个应用 ID 就读到别人的内容，或刷新后重复切换。 | [#5](https://github.com/xnoetic/longe/issues/5) · [#6](https://github.com/xnoetic/longe/issues/6) · [#12](https://github.com/xnoetic/longe/issues/12) |
| 5. 应用管理中心 | 启动器、根地址和独立页统一打开应用列表。可添加、打开、管理、查看运行状态和处理故障。诊断按需打开。 | 空档案有示例应用、虚构更新或工作台，或要先启动坏掉的应用才能修它。 | [#9](https://github.com/xnoetic/longe/issues/9) |
| 6. 承载验收 | 从真实入口走完下列交接。保留签名、模型、实现、窗口、设备和未验证项的独立证据。 | 用静态原型、库层测试或一次浏览器跑通替代整体交付。 | [#1](https://github.com/xnoetic/longe/issues/1) · [#14](https://github.com/xnoetic/longe/issues/14) |

## M1 放行前的交接

1. **给使用者**　全新档案打开管理中心。选择本地包，核实来源、身份、能力和版本，取消后没有安装。重新确认后实际打开。管理页能在没有 Agent、网络和账号时工作。
2. **给第二位作者**　按同一契约做不同身份、不同入口的 B，宿主不加分支。两者同时启用。分别写入并重启。拒绝同代次跨应用访问和未声明的能力。
3. **给维护者**　使 A 的候选启动失败，B 仍能运行。损坏 A、恢复、停用、卸载、重启两次、重装。数据保留，旧代次和旧凭据持续失效。空档案和无法读取的档案分别验收。
4. **给窗口和工具**　两窗争用同一修订。丢失响应后按原请求取回结果。界面、`lg` 与运行时报告一致。查看和刷新不新增回执。实机断网、桌面入口与回环浏览器分别记录。
5. **给 M2**　核实服务发现、事件清理、会话取消、可撤销能力、界面入口和故障恢复足以让 Agent 作为消费者接入。缺能力先补 Host，不为 Agent 加旁路。逐项对拍 DSH，缺口留在 M1。

## 后续阶段如何接入

[逐应用复用清单](legacy-apps.md)列出旧组合包、服务来源和各应用迁出前要验证的反例。

| 阶段 | 从旧仓先审什么 | 新版要证明什么 |
| --- | --- | --- |
| M2 · Longe Agent 与 Agent 工作台 | `Longe.Core.AgentLoop`、`Longe.Core.Agent`、`Longe.Session.*`、`Longe.Workspace`、会话界面和审批组件 | 第一个默认应用通过同一宿主契约接入。真实模型完成选择工作区、计划、预览、批准或拒绝、取消、恢复。此时才交付工作台。 |
| M3 · 语义创作和多窗口 | `Longe.Skill*`、`client/ui-*`、会话投影和布局。XP 教程独立固定版本。 | 内置定需求、挑漏洞和做验收三项 Skills。教程、审批、会话可拆窗。升级前看差异，旧任务可复现。 |
| M4 · 应用清单与应用间调用 | `PluginPackages` 里的版本范围比较和包 ID 规则，按 D-51 只取纯逻辑 | 清单只认契约版本范围的新写法，依赖按在场拦，作者在开发者模式里打包试装。两款本地应用经用户同意完成一次调用，任一边停用、升级或卸载即失效。 |
| M5 · 可替换的工作台模块 | 不从旧仓另取，沿用工作台现有的模型配置、用量和终端 | 工作台的三块挂到接口后面。一款不碰密钥的测试应用接替其中一块，停用或卸载后回到工作台自带的。密钥仍只在受信界面录，终端先不开放接替。 |
| M6 · 开放分发与笔记 | `Longe.PluginArtifacts`、`PluginRegistry`、`PluginPublishing.Local` 的签名、清单、暂存和版本检查 | 先做拾页的本地闭环，再把本地包契约扩展到来源 URL。作者直链与第三方店同一确认。单本只读，拒绝跨本、写入和重装继承。无官方目录。 |
| M7 · 本机执行者 | `Longe.ExternalAgents`、进程桥、会话和审批协议 | 分别验证已安装和缺失 Codex，再验 Claude Code、Pi、Kimi Code。登录和权限限制可见，遵循[演进护栏](agent-evolution-guardrails.md)。第一步按 [D-101](../semantics/decisions.md) 只看不写，逐次批准接上以后再说能不能动手。 |
| M8 · 独立应用 | `client-mode-writing`、`client-meeting`、`Longe.Meeting.Contracts`、`Longe.Expedition.*`、`client-expedition-metaphysics-*`、`Longe.Skill.Library*`（D-78） | 复用领域实现与测试。工作进程的边界已经用会议的代码核对过，接着做技能库（D-99）。逐个移除旧模式路由、全局设置和账号假设。写作、会议、远征、命理和技能库各自拥有可升级包和数据边界。 |
| M9 · Agent 协作与狗粮闭环 | `AgentTeams`、`Takeover`、`ExecutionPolicy`、`Longe.Eval`，见[旧仓模块的去留](legacy-modules.md) | 只依赖 M2 的 #60 至 #64 的部分先做。看门狗的视图和异构对照等 M7，前置防线见[演进护栏](agent-evolution-guardrails.md)。 |
| M10 · Longe Worker 服务端运行时 | 不搬旧仓私有客户托管代码，直接复用并抽离本仓 `Longe.Agent` 核心的 6 个端口，见[Longe Worker 设计](longe-worker.md)（D-88、D-90） | 跨账户与个人记忆硬隔离（含跨客户端会话只读管理员开关）、服务端统一配置（文案冻结与边界收紧即刻生效）、按实际来源重判的会话级高敏水位、停用可恢复与离职单调禁行四条核心性质先经 Lean 证明，再推进一期后端服务与二期例行/自助 MCP/嵌入工作台。 |
| M11 · 统一记忆系统 | 不搬旧仓，基于本仓 `Longe.Agent.Core` 共享端口与 M10 `WorkerMemoryService` 演进重构，见[统一记忆系统设计](memory-system.md)（D-102） | 分区与项目硬隔离、待确认队列隔离、整理水位单调与全路径出域水位门禁四组性质先经 Lean 证明；先建共享内核、双轨写入、缓存友好回放、词法/过往会话检索与保守整理，再同步接入桌面工作台与升级服务端 Worker 及可选向量开关。 |
| M12 · 原生桌面外壳、二期 NativeAOT 与性能基线 | 不搬旧仓 PhotinoX 与 `Longe.Updater` 代码，仅取 `NavigationGate` 用例与关停观察点，按 [D-76](../semantics/decisions.md) 与[桌面客户端规划](desktop-app-plan.md)新建 Swift 薄外壳并演进 Host | 先立 PR-0 桌面 `.events` 大库与 M11/Worker SQLite `EXPLAIN QUERY PLAN` 门禁，再按 P0 至 P4 依次证明正式档案、全双工双管道交接、独立 `WKContentWorld` 桥与 `/api/wiring/follow` WS 提前续期、S-10 原生窗、D-77 退出、含 D-99 工作进程的 Sparkle 本机更新撤回演练与 `EndpointDataSource` 全路由契约下的 NativeAOT 切换。 |
| M13 · 团队主机与端到端远程接入 | 不搬旧仓私有协作实现，结合 M4 双链指针、M2 状态账本、M11 记忆隔离与零知识加密原语全新规划 | 动代码前经所有者裁定（D-xx）并先由 Lean 证明「草稿不出机」、单向无反向 RPC、撤权即失效与个人桌面远端隧道能力上界；跨语言向量验证 `≥ 128-bit` `relayE2E` 握手、独立双向 AEAD 帧序与防 CRIME/BREACH，中继层零明文业务字段。 |

第一条完整产品路径是 M1 至 M4，再加 M6。成圣验证独立窗口与存档，Xenda 验证租户权限。M1 先定义接入边界，暂缓远程不可信程序、交易、真实模型和旧模式整包接入。当前没有对外部署或发布安排。M4 至 M9 的编号和先后按 [D-73](../semantics/decisions.md) 定，旧号对照见[里程碑](../semantics/milestones.md)，依赖见[应用架构 v2](app-architecture.md) 第 7 节。

## 复用纪律

按 [D-10](../semantics/decisions.md) 从 [longe-legacy 固定提交](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4) 取源码和测试，不关联旧 Git 历史。每一批先看调用者和依赖，再看关键实现与失败路径，保留许可证、来源、修改理由和回归证据。能够原样使用的原样迁入。依赖旧产品的部分先拆适配器。只有原语义冲突、有明确缺陷或有更小的等价实现时才替换，并记录反例。

旧仓各模块该搬、最好搬、无所谓还是不能搬，见[旧仓模块的去留](legacy-modules.md)。
