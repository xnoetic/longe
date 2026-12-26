# 旧仓模块的去留

[构建顺序](build-order.md) · [逐应用迁移依赖](legacy-apps.md) · [Cordis 复用评审](cordis-review.md) · [工作台源码对照](workbench-reference.md) · [M3 来源清单](m3-reference.md) · [经典工作台](workbench-classic.md) · [项目裁定](../semantics/decisions.md)

**按现行规划，把 longe-legacy 已实现的模块分成四档：必须搬、最好搬、无所谓、不能搬。** 基线是 [longe-legacy 7d9f6a6](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4)，范围为 `src/` 的 277 个工程、`extensions/` 的 106 个包，以及 `web/packages/longe` 与 `web/packages/client` 的 99 个客户端包。依据是[全局规划](global-plan.md)、[构建顺序](build-order.md)、本目录的各份对照、裁定 D-1 至 D-41 和 M2、M3、M9（原 M7）的在办 Issue，截至本仓 `ce5621c`。

| 档 | 判定 |
| --- | --- |
| 必须 | 规划点名复用，对应里程碑不搬就无法验收，或所有者已裁定要搬 |
| 最好 | 规划要求参考或以后评估，或能明显减少 M3 至 M9 的工作，但不在关键路径上 |
| 无所谓 | 规划没提，也不与现有裁定冲突 |
| 不能 | 搬入即违反现有裁定、红线或已写明的「不迁」 |

本页的里程碑编号是 [D-73](../semantics/decisions.md) 改过的 M4 至 M9，旧号对照见[里程碑](../semantics/milestones.md)。

**搬运不是拷贝。** 按 D-10 和[复用纪律](build-order.md#复用纪律)，每批先看调用者和依赖，记下来源，再决定原样迁入、拆适配或替换。前端只取交互行为和测试观察点，不引入旧版的 React 依赖树。D-33 要求旧工作台的成熟功能按批次搬入，每批单列规则、验收和未搬部分。本页只做归类，不代替逐批评审。

## 必须搬

### 已经搬入

| 旧模块 | 用在哪里 | 现状 |
| --- | --- | --- |
| Cordis、Cordis.Loader、Cordis.Hmr、Cordis.PluginLoading、Cordis.Scripting、Cordis.Supervision、Cordis.Console；Longe.Extensions(+Contracts)、LocalStorage、PluginArtifacts、Web.CordisConsole；`web/vendor`、十个 client-cordis-* 面板、客户端基础包、boot/hmr；17 个 Cordis Lean 模型 | M1 运行时 | 已迁入，见[运行时来源](../runtime/cordis/README.md) |
| client-ui-brand 的标识与字标 | 宿主和工作台品牌 | 已迁入，见[品牌资源](../web/brand/README.md) |
| Core.Contracts、Core.Session、Core.Agent、Core.AgentLoop、Core.Tools、Core.SystemPrompt；Session.Persistence(.Jsonl/.Coordinator)、Session.Checkpoint、Session.Projection(.Runtime)、Session.WorkingDirectory；Workspace(+Contracts)；AgentContext；Compaction | M2 会话、循环、恢复与压缩 | 已拆适配（W04、W08、W09），见[工作台源码对照](workbench-reference.md) |
| Llm、Llm.Providers | D-30 多提供方 | 已改写，见[模型提供方](model-providers.md)。D-35 的智能路由取自 Cindy，不取旧仓 |
| Fs.Local、Fs.Tools、Fs.Search、Shell、Interaction 的审批与提问、Orchestration 的计划模式、todo | D-36、D-40 的项目工具、四档权限、提问与待办 | 新仓已有对应实现（R-22、R-27） |
| Terminal、Terminal.Local、Terminal.Autosuggest(.Llm)、Cli.Commands 的 ShellIntegration、ui-sidebar-terminal | R-23 用户终端与补全 | 已改写。标签改名、Windows、终端内链接和给 Agent 的终端工具未搬 |
| ui-workspace、ui-session、ui-chat、ui-conversation、ui-trajectory、ui-tool、ui-approval、ui-plan、ui-user-questions、ui-model-selection、ui-message-feedback、ui-sidebar-files、ui-sidebar-documentpreview、ui-attachment、ui-reference、ui-commands、ui-shortcuts、client-classic-details、client-harness-facts、api/session-controller；Feedback、Attachment | D-28、D-33、D-39 的经典工作台 | 新仓已有对应界面，差别见[经典工作台](workbench-classic.md)。Office 预览未搬 |
| Skill 中 ScopedSkillRuntimeCatalog 的两条判定和撤销反例 | R-13 随附技能目录 | 已沿用。技能库的引擎按 D-78 另行迁入，见本表技能库一行；其余部件仍归入「不能」 |
| Storage、Storage.Json、Protocols、DurableTasks，以及 longe-plugin-durable-tasks 的引擎、调度器和存储 | M7、M8 的底层 | 已迁入 [runtime/reuse](../runtime/reuse/README.md) 并跑通原测试，未接入产品 |
| ExternalAgents、agent-codex、agent-claude、agent-acp，Subprocess(.Local)、Http、Sandbox、Fs、Shell，以及作为编译依赖整包迁入的 Core.Contracts | M7 本机执行者 | 已迁入 [runtime/reuse](../runtime/reuse/README.md) 并跑通原测试，未接入产品。会话描述与审批桥仍说旧契约 |
| 命理：Metaphysics.Contracts、metaphysics-calendar、metaphysics-profiles，bazi-chart、bazi-analysis、ziwei-chart 的计算服务 | M8 命理 | 已迁入 [runtime/reuse](../runtime/reuse/README.md) 并跑通原测试，未接入产品 |
| 会议：Meeting.Contracts，longe-plugin-meeting 的投影折叠与状态插件 | M8 会议 | 已迁入 [runtime/reuse](../runtime/reuse/README.md) 并跑通原测试，未接入产品。折叠另放进一个只供测试的后台程序，做过[边界验证](../runtime/reuse/README.md#会议的边界验证)（D-99） |
| 写作：Novel.Core、Context、Production、Review、Export（含 .Local）与对应五个插件，编译依赖旧模型客户端 Longe.Llm 的三个类型（不含凭据描述） | M8 写作 | 已迁入 [runtime/reuse](../runtime/reuse/README.md) 并跑通原测试，未接入产品 |
| PluginPackages 的 PackageAdmission、PackageAdmission.Abi 与所需清单类型，Evolution 的能力词表 | M4 清单准入 | 曾迁入 [runtime/reuse](../runtime/reuse/README.md) 并跑通原测试，已按 [#111](https://github.com/xnoetic/longe/issues/111) 条件 3 删除。按 [D-51](../semantics/decisions.md) 不整体接入宿主：旧清单没有 name、api、data，能力名不许带 @，宿主另写封闭准入，只取纯逻辑：包 ID 规则（[VerifiedPackage](../host/Longe.Core/ArchivePackage.cs)，总长仍以 128 为限，旧规则是 214）和版本范围比较（[Version3、VersionRange](../host/Longe.Core/Admission.cs)）。旧测试和旧模型 Packages/Admission、Packages/SemVer 里适用于宿主格式的用例移进了宿主测试，之后两个工程、它们的原测试和这两个模型一并删除。ABI 判定 `RequireAbi`（`runtime/reuse/src/Longe.PluginPackages/PackageAdmission.Abi.cs`）和能力词表的 `http:<origin>` 规范化（`runtime/reuse/src/Longe.Evolution/CapabilityTypes.cs` 的 `CapabilityVocabulary.HttpCapabilityFor`、`TryParseHttpOrigin`、`SuggestHttpCapability`）M4 用不上，没有移，原样留在 git 历史里，可从迁入它们的提交 `8a66ad5` 取（此后到删除前没有改动）。源规范化留给以后凭证盲注入的代理绑定目的地时再取。Evolution 其余部件归入「不能」 |
| 远征：Expedition.Definitions，Expedition.Logbook 的蓝图校验、内建模板、营地存储与奖章目录 | M8 远征 | 已迁入 [runtime/reuse](../runtime/reuse/README.md) 并跑通原测试，未接入产品。迁入的部分不读会话 |
| 技能库：Skill.Library、Skill.Library.Local（中央库、本机发现、外部副本、Git 来源），Longe.Skill 的 SkillDocument、SkillModel、SkillContent，Workspace.Contracts（引擎用它的路径规整） | M8 技能库（D-78） | 已迁入 [runtime/reuse](../runtime/reuse/README.md) 并跑通原测试，未接入产品。按 #122 收紧了库目录、导出记录目录和本机发现的路径 |
| 上面各批与「最好搬」中已迁入沙箱批次对应的旧 Lean 模型 52 个（持久任务、子进程、执行者协议、出站重定向、会议、写作、远征、技能库、沙箱 7 个）及 M1 LocalStorage 的 5 个，共 57 个，连同锚点。清单准入与语义版本两个模型随 M4 批次删除 | M1、M7、M8 | 已迁入 [runtime/reuse](../runtime/reuse/README.md#旧-lean-模型)，在旧仓的 Lean 版本上构建并审计公理，只作建模参考。配套的缺陷记录没有搬，原件留在旧仓 |

### 还要搬

| 旧模块 | 里程碑 | 依据 | 取哪些 |
| --- | --- | --- | --- |
| ui-layout（WindowViews）、ui-dockkit | M3 | [M3 来源清单](m3-reference.md) | S-10 已参照反例，S-11 布局恢复（#51）还要用 |
| PluginRegistry、PluginPublishing.Local | M6 | [逐应用迁移依赖](legacy-apps.md)第 4 步 | 签名身份建在旧账号保险库和 EVM 账户上，拆掉账号后剩下的不多；发布者信任要按 D-15 的轮换证明重做，再看能复用哪些清单与暂存检查 |
| longe-plugin-external-agents 的 CLI 通用适配、执行者注册表和审批桥 | M7 | 构建顺序、同上第 5 步、D-40 | 绑定旧 Agent 会话与审批服务，要按新工作台的执行者接口重接后再迁。「每个提供方自动成为子 Agent」不随之搬 |
| 写作：Novel.Tools、Novel.Web、novel-web、client-novel、client-mode-writing | M8 | 全局规划、逐应用迁移依赖 | 工具要经应用契约重新暴露；client-mode-writing 只取视图，不取模式注册 |
| 会议：会议主持的七个工具、meeting-web、client-meeting | M8 | 同上 | 以会议 ID 恢复投票，读 Git、搜文件和导出纪要分别授权。工具要经应用契约重新暴露 |
| 远征：Expedition.Logbook 的账本服务与插件、会话事件摄取、月报与交叉统计、蓝图提交工具和插件目录适配器，Expedition.Sensors、Expedition.Web，client-expedition、expedition-example | M8 | 同上 | 默认不订阅其他应用的会话，切断对 Session.Query 的直接读取 |
| 命理：metaphysics-web、四个 client-expedition-metaphysics-*；八字、紫微的 Agent 工具与模型解释 | M8 | 同上 | 计算、保存档案和请求外部解释分开授权。工具与解释要经应用契约重新暴露，不走旧工具注册表和旧模型客户端 |
| 技能库：Skill.Library.Web 的 SkillMarkdown 与面板静态页 | M8 | [D-78](../semantics/decisions.md)、[技能库界面](../semantics/skills/05-ui.md) | 引擎已迁入复用区。预览器 SkillMarkdown 要新加 Markdig 依赖，放在界面一侧还是工作进程一侧等界面定。面板静态页约 820 行只取栏目和交互，按 DESIGN.md 重画 |

M8 的依赖比看上去重。远征四个工程按工程引用展开后共 110 个工程，含旧账号、EVM 和旧 Web 客户端，搬之前先切适配层。已迁入的远征两个工程按同样口径展开，只另需 Core.Contracts、Storage、LocalStorage 和 Cordis 四个工程；技能库四个工程只另需 Core.Contracts、Http、Subprocess 和 LocalStorage 四个工程。旧 Lean 模型只作建模参考：随代码迁入、现在留下的 57 个（含写作 26 个、沙箱 7 个、远征 5 个、技能库 2 个）在 [runtime/reuse](../runtime/reuse/README.md#旧-lean-模型) 构建并审计公理，不算任何场景的形式化验收；远征其余 39 个模型对应的代码没迁，技能另外 4 个模型对应的运行时部件按 D-78 不迁。新模型按语义包写（[AGENTS.md](../AGENTS.md) 第 5 节）。

## 最好搬

| 类别 | 旧模块 | 理由与前提 |
| --- | --- | --- |
| D-33 后续批次候选 | Subagent(+Definitions/Bridge)、ui-subagent；Goal(+RoundDriver)、ui-goal；Schedule、Routines、Jobs、Workflow、Webhook、file-trigger 及其界面；client-project-board；OfficeToPdf；Session.Title；memory、persona、Presets、ui-agent-preset；compaction-recipes；notify；git-read、git-checkpoint；crash-continue | 都是旧工作台功能，[经典工作台](workbench-classic.md)列为未接入。由所有者按批确认成熟度后升为「必须」。其中 `OfficeToPdf(.Contracts)` 纯代码与原测试已按 #122 收紧临时目录后迁入 [runtime/reuse](../runtime/reuse/README.md) 并跑通，未接入产品 |
| 先补规则才能接 | Mcp、Mcp.OAuth.*、mcp-approval、connector-notion、connector-slack；Web.Tools；BrowserUse、browser-playwright | 会把内容发往第三方。R-22 的工具清单和 R-10 的外发确认尚未覆盖 |
| | auto-review | D-40 写明 AI 审批器实现后再加入四档权限。现行[执行者接口](../semantics/workbench/04-agent.md)仍拒绝自动批准，要先改规则 |
| | Sandbox.Local、guardrails、Hooks | 完全访问目前没有沙箱（R-22）。旧版用系统机制约束路径和命令，不起容器。`Fs.Local` 与 `Sandbox.Local`（含 Linux Landlock 启动器、原测试与 7 个 Sandbox 旧 Lean 模型）已迁入 [runtime/reuse](../runtime/reuse/README.md) 并跑通，仍未接入产品，接入前需先补规则 |
| M9 | AgentTeams、Takeover(.Core)、Experimental.Worktree、Evolution.Shadow 与 apps/Longe.ShadowHost（只取影子隔离）、apps/Longe.Eval 与 `evals/`、ExecutionPolicy、Deliverables | [#66](https://github.com/xnoetic/longe/issues/66) 要求先审旧仓资产。M9 仍是规划提案 |
| 调试与回放 | Debug(.Host/.Replay)、Diagnostics、Session.Query、Session.TurnOutline、Session.Stats、client-debug | 供 `lg` 和 #69 参考。#66 要求不另建运行日志 |
| 底层 | Credentials 的接口与错误码、Artifacts.Core、Storage.Gc、storage-gc、Spill | 工作台长命令输出落盘与存储清理已由新仓自研方案落地（[D-84](../semantics/decisions.md)、[D-86](../semantics/decisions.md)、[#152](https://github.com/xnoetic/longe/issues/152)、[#160](https://github.com/xnoetic/longe/issues/160)）；其余后续应用需要时再评估 |
| 发行（第 ⑨ 项暂缓） | Desktop.PhotinoX、Desktop.Web、apps/Longe.Desktop；Update(.Local)、apps/Longe.Updater、`workers/updates`、client-ui-system-update | S-10 已用浏览器独立窗口完成，原生外壳不再是 M3 的前提。正式发行时再评估。[D-76](../semantics/decisions.md) 定了 Swift 外壳和 Sparkle 2。[桌面客户端规划](desktop-app-plan.md)提议这几项不搬、只取测试观察点，改判待所有者裁定（该文第 9 节第 4 条） |
| 候选应用 | chengsheng 全组；canvas 全组与 client-canvas；MediaGen、MediaAssets、MediaOps、MediaLibrary、MediaBudget 与各 media-* 插件、client-media-gen、CinePresets、Novel.Media | [应用与开放分发](apps.md)：成圣验证全屏和存档，画布、看板、媒体生成按独立任务和数据边界逐一评估，首发不预装 |

## 无所谓

- **多 Agent 社交**：rooms、roster、AgentRoster、Lanes、lanes-index、lanes-web、client-lanes、frontier。
- **开发者工具**：Lsp、Roslyn、Typert、Wasm.*、PtcRuntime.*、Sdk.* 与 `sdk/python`、apps/Longe.SdkHost、Attach.*、Evidence、`spikes/`、`templates/`。
- **Longe 作为 ACP 服务端**：Longe.Acp 与 apps/Longe.AcpHost 让编辑器驱动旧 Agent 循环，M7 只要 Longe 驱动外部执行者，用不上。
- **已被新 Host 取代的旧外壳**：Web.Client、WebServer、Web.Http、Api、Cli.Commands 的其余部分、apps/Longe.Headless、apps/Longe.Cli、apps/Longe.WebHost。WebHost 仍用作经典模式的对照运行版。Http 不在此列：Longe.Http(.Host) 是执行者插件的出站与回环依赖，已随 M7 批次迁入。
- **与新实现重复**：Interaction 中的 PermissionPresets 与 ui-permission-presets（D-40 按 Cindy 实现四档）；llm-failover 与 client-llm-failover（D-35 的智能路由取自 Cindy）；Session.Chain（会话日志已有哈希链）；client-ui-themes（D-29、D-32 的视觉系统）；`web/packages` 下仿 DSH 的 TS 后端（本仓直接锁定 DSH 原版作对照）。
- **其他**：local-inference（已有本机推理模板）、Usage.* 与 client-usage（其中要粘贴 Claude、Codex OAuth 令牌的提供方不要带）、client-ui-sharing。
- **渠道**：Channels、channel-telegram、channel-wechat、channel-feishu、Lark、lark、lark-cli-tools。规划只要求没有渠道账号也能用，以后要做就按独立应用接入。

## 不能搬

| 旧模块 | 依据 |
| --- | --- |
| Accounts、Accounts.Cli、Accounts.Evm、Accounts.Hosting、Accounts.Local、Accounts.Protocol、Accounts.Runtime；Identity；ConfigSealing.* | 构建顺序把「旧市场、账号服务变成启动必需」列为失败反例 |
| PluginMarket(.Local/.Tools/.Web)、client-plugin-market、PluginManager.Tools、PluginInventory、client-ui-plugin-inventory、ui-plugin-manager、ui-settings-plugins、ui-settings-plugin-inventory | M1 不导入旧市场，不自动信任旧发布者，首发不设官方目录 |
| Evm(.Rpc/.Wallets)、Payments(.Evm/.Protocol)、Names(.Cli/.Evm/.Hosting/.Protocol)、`contracts/` | 首版不连接钱包、链或真实资金 |
| Hosting.Audit 等 11 个托管工程、11 个 hosted-* 插件、apps/Longe.HostedCtl、Sdk.Server 的托管方法 | 本机桌面产品。#66 写明企业权限、身份和审计归 Xenda |
| 企业业务系统集成：`src/Longe.Hosting.Embedded` 及其中的客户适配、`extensions/longe-plugin-<客户>`、对应 Lean 模型 | 私有客户业务，本仓公开（D-21、红线） |
| Bundles(.Core/.Web)、Boot、Profiles、Settings.Profile、Composition 的 profile 补丁、Web.ClientModules、ui-modes、example-mode、各 longe-bundle-* 的 profile patch | D-1 不沿用旧模式注册，新增应用不改宿主的模式枚举，不承诺任意代码热替换 |
| Credentials.Local 的环境变量与 `.env` 取值层，Llm 设置里的 `apiKeyEnv`、`credentialId`、`credentialRecordKey` | R-8、D-30 |
| Skill 的 SkillPlugin（模型可调的 `skill_get`）、LocalSkillProvider、SkillRegistry；Skill.Library.Integration 的插件与 `/skills` 命令，Skill.Library.Web 的 Web 插件，client-skill-library | R-13 由用户逐条选用，模型不自己调技能，不扫描项目目录；新架构没有这套插件系统（D-1、D-69）。[M3 来源清单](m3-reference.md)已判放弃，D-78 另行迁入的技能库引擎已列在「已经搬入」 |
| Evolution（能力词表除外）、Evolution.Local、Evolution.Tools、Evolution.Web | 执行者自写插件并装进宿主进程，违反「普通包不得取得程序集载入权」和「不承诺任意代码热替换」 |
| Terminal.Tools | R-23：Agent 和签名页都用不了用户终端 |

## 需要所有者确认

1. D-33 的后续批次按什么顺序、哪些算「比较成熟」。「最好搬」第一行只是候选。
2. MCP、网页工具和浏览器自动化要不要进项目工具，外发目的地怎样确认。
3. AI 审批器进入四档权限之前，执行者接口中「拒绝自动批准」怎样修订。
4. 正式发行要不要原生桌面外壳，还是继续用浏览器独立窗口。已由 [D-76](../semantics/decisions.md) 定为 macOS 原生外壳，见[桌面客户端规划](desktop-app-plan.md)。旧仓对应模块的去留还没定，见该文第 1.4 节和第 9 节第 4 条。

## 核对范围

本页读了旧仓 7d9f6a6 的工程引用、插件清单和关键源码注释，以及本仓 `ce5621c` 的规划、裁定、语义包和 Issue。没有构建或运行旧模块，依赖闭包只按工程引用计算。「已迁入」「已改写」「新仓已有对应实现」以本仓文档和源码为准，不代表逐行等价。规划或裁定变化后按同一口径重排。