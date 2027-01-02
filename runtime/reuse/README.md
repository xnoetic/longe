# 旧仓模块的复用批次

[旧仓模块的去留](../../docs/legacy-modules.md) · [复用纪律](../../docs/build-order.md#复用纪律) · [Cordis 运行时](../cordis/README.md) · [来源清单](upstream.json)

**从 longe-legacy 迁入的模块和它们的原测试，按批次放在这里。** 来源固定为 [longe-legacy 7d9f6a6](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4)，目录结构照旧仓的 `src/`、`extensions/`、`tests/` 排列。按 D-10 能原样用的原样迁入，依赖旧产品的地方拆掉，每处改动在[来源清单](upstream.json)里写明理由。

**宿主和工作台不引用这里的代码。** 接成应用的只有技能库（[D-78](../../semantics/decisions.md)、D-99）：引擎编进技能库应用自己的后台程序，跑在 Longe 之外的进程里。会议的投影折叠另放进了一个只供测试的后台程序，见[会议的边界验证](#会议的边界验证)。其余模块的安装、授权、数据归属和界面要等规则定下后再接。原测试通过只说明迁入的代码仍按旧测试描述的方式工作，不算场景的验收。

这里的每份 `longe-plugin.json` 都是旧格式的参考清单（`kind` 为 `assembly`，入口是 DLL），新产品的安装不接收：旧清单格式与宿主不兼容，加载 DLL 插件的声明在安装确认前就拒绝（D-51），旧仓格式的包按不是 Longe 的安装包拒绝（D-62）。哪个模块做成应用时，按宿主的清单重写。

宿主不引用这里的任何文件，本目录以外的其他工程也不引用。整套验证的 `legacy-reuse` 一步用 [`build/check-host-isolation.py`](../../build/check-host-isolation.py) 核对：从仓库里本目录以外的全部解决方案和工程文件出发（含 `Directory.Build.props`、`Directory.Build.targets`），跳过 `bin/`、`obj/`、`node_modules/` 这类生成目录，沿工程引用和导入逐层找。走到的文件里写的任何路径都算，不只工程引用，还有链接进来的源文件、`Content` 等条目、程序集引用的 `HintPath` 和其余属性、元素的值；通配符能匹配到这里的也算。碰到 `runtime/reuse/` 下的路径，或工程引用、导入里有展不开的属性，就不过，并写明哪个文件引了哪个路径。

M4 清单准入与 ABI 判定的 `packages` 批次已经删除（[#111](https://github.com/xnoetic/longe/issues/111) 条件 3，D-51）。宿主自己的封闭准入落地的同一个 PR 删掉了 Longe.PluginPackages、Longe.Evolution 两个工程和它们的原测试，以及对着它们的旧 Lean 模型 `Packages/Admission`、`Packages/SemVer` 和两份锚点。宿主只取纯逻辑：包 ID 规则在 [`VerifiedPackage`](../../host/Longe.Core/ArchivePackage.cs)（总长仍以 128 为限，旧规则是 214），版本与契约、依赖范围在 [`Version3`、`VersionRange`](../../host/Longe.Core/Admission.cs)。旧测试和旧模型里适用于宿主格式的用例移进了宿主测试（[包 ID](../../tests/Longe.Host.Tests/ManifestAdmissionTests.cs)、[版本与范围](../../tests/Longe.Host.Tests/VersionRuleTests.cs)），预发布、`^`、`~` 一类只属旧格式的用例没有移。ABI 判定 `RequireAbi` 和能力词表的 `http:<origin>` 规范化 M4 用不上，留在 git 历史里，见[旧仓模块的去留](../../docs/legacy-modules.md)。

里程碑编号是 [D-73](../../semantics/decisions.md) 改过的：本机执行者是 M7（原 M5），旧模式独立应用是 M8（原 M6），清单准入仍在 M4。

## 已迁入的批次

| 批次 | 迁入的工程 | 原测试 | 没有迁入 |
| --- | --- | --- | --- |
| 底层存储、协议帧与持久任务（`foundation`） | Longe.Storage、Longe.Storage.Json、Longe.Protocols、Longe.DurableTasks；longe-plugin-durable-tasks 的引擎、调度器、存储、服务和注册表 | Storage 34、Storage.Json 46、Protocols 8、DurableTasks 58（含 9 条本仓新增），均无跳过 | 持久任务的 HTTP 接口、Web 插件与面板资源、插件清单；会话耐久准入服务（依赖旧会话运行时，契约保留） |
| M7 进程桥与外部执行者（`agents`） | Longe.Http(.Host)、Longe.Subprocess(.Local)、Longe.Sandbox、Longe.Fs、Longe.Shell、Longe.ExternalAgents；Codex、Claude Code、ACP 三个执行者插件；测试用的假执行者 | Subprocess.Local 56（Linux 57，按平台跳过 2 / 1 条）、Http 28、ExternalAgents 4、执行者适配 70（含 5 条 #125 回归）；真实 Codex、Claude 模型调用 3 条按设计跳过 | CLI 通用适配、执行者注册表和审批桥（绑定旧 Agent 会话与审批服务）；Longe.Acp 与 Longe 作为 ACP 服务端的端到端测试（依赖旧 Agent 循环）；Http 的全仓构造点清单测试（扫描旧仓目录） |
| M8 命理的计算、历法与私密档案（`metaphysics`） | Longe.Metaphysics.Contracts；历法、私密档案，以及八字排盘、八字分析和紫微排盘的确定性服务；Longe.Core.Session（档案测试用的会话） | 契约 5、历法 13、计算与档案 12，均无跳过 | 给旧 Agent 用的四个工具插件和 Longe.Core.Tools（要访问 Cordis 的内部成员，M1 已收窄）；模型解释适配器（旧模型客户端 Longe.Llm）；命理 Web 路由与远征面板 |
| M8 会议的事件词汇与投影折叠（`meeting`） | Longe.Meeting.Contracts（议程、投票、决议、纪要的事件与投影模型）；longe-plugin-meeting 的投影折叠和状态插件；Longe.Session.Projection（折叠用的投影契约） | 折叠 14（含 1 条 #126 回归）、边界验证 3（本仓新增），无跳过 | 会议主持的七个工具（挂在 Core.Tools 上）及其测试；会议 Web 客户端 |
| M8 写作的作品库、上下文、生产、审校与导出（`novel`） | Longe.Novel.Core、Context、Production(.Local)、Review(.Local)、Export(.Local)；novel-core、novel-context、novel-production、novel-review、novel-export 五个插件；编译依赖 Longe.Llm（只含 ILlmClient、LlmCallConfig、LlmException 三个文件）、Longe.Storage.Gc.Contracts | 核心 83、上下文 69、生产 348、审校 128、导出 60（含 10 条本仓新增），均无跳过 | Longe.Novel.Tools（挂在 Core.Tools 上，并依赖媒体生成）；视觉参考 Novel.Media；写作与小说的 Web 客户端和经典文档入口 |
| M8 远征的定义、营地、蓝图与奖章目录（`expedition`） | Longe.Expedition.Definitions（账本、哨兵、营地与扩展来源的接口和模型）；Longe.Expedition.Logbook 只含蓝图校验、内建模板目录与六份官方蓝图、营地存储（布局、偏好、蓝图库与施工申请）、存储域与奖章目录 | 远征 11（旧仓 23 条里不经账本服务或插件的部分），无跳过 | 账本服务与插件、会话事件摄取（要读其他应用的会话，[逐应用迁移依赖](../../docs/legacy-apps.md)要求默认不订阅）；月报与交叉统计（旧测试只经账本服务调用）；蓝图提交工具（挂在 Core.Tools 上）与插件目录适配器（读全局插件目录）；哨兵 Longe.Expedition.Sensors（定时轮询与外发，凭据授权未定）；远征 Web 端点与客户端、expedition-example 示例包 |
| M8 技能库的中央库、本机发现、外部副本、Git 来源与技能库应用的后台程序（`skills`） | Longe.Skill.Library、Longe.Skill.Library.Local；Longe.Skill 只取解析 SKILL.md 的 SkillDocument 和它要的 SkillModel、SkillContent；Longe.Workspace.Contracts 原样整包迁入，引擎只用它的路径规整和异常类型；Longe.Skill.Worker 是本仓写的后台程序，把引擎接成技能库应用 | 引擎 68（含 15 条本仓新增）、后台程序 11（本仓新增），无跳过；Git 来源的用例调用本机的 git，要 2.32 以上 | 模型可调的 skill_get、技能注册表与运行时发现、会话投影和加载历史（D-78，[M3 来源清单](../../docs/m3-reference.md)判为不迁）；`/skills` 命令与集成插件、Web 插件与面板静态页（旧宿主的插件系统，面板按 DESIGN.md 重画）；Markdown 预览器 SkillMarkdown（要新加 Markdig 依赖；技能库的页面按原样显示全文，用不到） |
| 本地文件系统与操作系统沙箱（`sandbox`） | Longe.Fs.Local、Longe.Sandbox.Local（含 Linux Landlock 原生启动器 `native/longe-landlock-run.c`） | Fs 11、Fs.Local 27、Sandbox.Local 53（macOS 跑过 55 条、按平台跳过 1 条 Linux Landlock 用例；Linux 按平台跳过 2 条 macOS Seatbelt 用例） | 依赖旧 Agent 会话与审批的 `SessionSandboxTests`；依赖旧工具基类的 `Longe.Fs.Tools` 与 `Longe.Fs.Local.Tests` 里引用它的 4 份测试文件 |
| Office 转 PDF 转换队列与生命周期外壳（`office-to-pdf`） | Longe.OfficeToPdf.Contracts、Longe.OfficeToPdf | OfficeToPdf 67（含 9 条本仓新增的显式临时根约束用例），无跳过 | 未接入实际 `IOfficeConverter` 引擎与旧仓预览界面，缺省工厂仍按旧仓桩行为返回 `unavailable`（Office 预览与分发规则另定） |

Longe.Llm 是旧的模型客户端抽象，写作的生成模型和传记提取器通过它调用模型。这里只取写作用到的三个文件，旧的路由凭据描述（`apiKeyEnv`、`credentialId`）、逐次凭据地址 `credentialRecordKey` 和 Credentials 契约都不迁（[不能搬](../../docs/legacy-modules.md#不能搬)，R-8、D-30）；新工作台的模型接入另有实现，接线时要换成新的提供方。Longe.Core.Contracts 是旧 Agent 的契约词汇，原样整包迁入，只作为上面这些模块的编译依赖，新工作台不引用它。执行者插件里的会话描述、审批桥仍然说旧契约，接到新工作台的执行者接口要另做。

远征的 Definitions 原样整包迁入，账本、哨兵和扩展来源的接口一并带来，这里只有营地存储有实现。哨兵配方的 `GrantId` 指向旧 Credentials 的授权，解析它的哨兵实现没有迁入，接入前要按 R-8 重定凭据来源。哨兵配方里有两种不随类型一起接进来：定时运行命令的 `SensorRecipe.Command` 在 D-51 的拒绝名单里，带凭据授权外发的配方（如带 `GrantId` 的 `HttpJson`）也还没有规则，两种都要先定规则再接。

技能库的引擎照 D-72 放在技能库应用自己的后台程序 `Longe.Skill.Worker` 里（[技能库规则](../../semantics/skills/03-rules.md) R-7），Longe 的进程里没有它。迁入时按 #122 收紧了三处：库目录和导出记录目录只收绝对路径，本机发现在取不到绝对的用户主目录时不留相对路径的根。本机发现仍照旧仓读 `XDG_CONFIG_HOME`、`CODEX_HOME`、`CLAUDE_CONFIG_DIR`，后台程序拿不到这几个变量，所以应用里只看默认位置。按 D-133，用户级副本由技能库后台程序按安装位置管理，删除先移入私有目录，可恢复。原来的项目外部副本和 Git 来源的代码留在引擎里，后台程序没有接：副本是第二期的事，Git 来源照旧仓直接起 git 子进程，要等出站请求改经 Longe 发出（D-78 第④点）。

`OfficeToPdf` 迁入时按 #122 收紧了私有临时目录：`OfficeToPdfOptions` 新增显式 `ScratchBaseDirectory`，`OfficeToPdfProvider` 只接受宿主显式传入的绝对路径，拒绝空值、空白和相对路径，去掉旧实现里回退到 `LONGE_HOME`、`~/.longe` 与系统临时目录的路径。`Longe.Sandbox.Local` 只在 Linux 本机或显式指定 `LongeLinuxCc` 编译 `linux-*` 目标时构建 `longe-landlock-run`，macOS 上不会混入宿主产物。两批代码均未接入宿主和工作台。

Cordis 与 LocalStorage 不另存副本，[构建目标](Directory.Build.targets)把旧工程里指向 Cordis、Cordis.Loader、LocalStorage、PluginArtifacts 的相对引用改指 `runtime/cordis`，工程文件保持原样；其余找不到的引用直接报错。`runtime/cordis` 是 M1 迁入并改写过的版本，原测试在它上面运行。

### 会议的边界验证

D-72 第一点要用搬来的会议代码证明三件事，做法见宿主的[带工作进程的应用](../../semantics/host/03-rules.md#带工作进程的应用)。[Longe.Meeting.Worker](src/Longe.Meeting.Worker/Program.cs) 是会议测试应用的后台程序：一层薄的适配，把会议事件记在 Longe 给它的私有目录里，用原样迁入的折叠算出会议现状。它只编译折叠那一份源文件，不带旧插件外壳和 Cordis，打成一份 6 个程序集的归档。它只供测试，不随产品附带，也不是会议应用。

[Longe.Meeting.Worker.Tests](tests/Longe.Meeting.Worker.Tests/BoundaryTests.cs) 引用 `host/Longe.Core`，用真的宿主核心、签过名的包和真的进程核对：

| 要证明的 | 怎么核对 |
| --- | --- |
| Longe 的进程里没有会议的程序集 | 测试工程不引用会议的任何程序集。用过一遍以后，查这个进程各处实际加载的程序集，归档里的 6 个一个都不在 |
| 结束后台程序不影响 Longe 和别的应用 | 用系统信号结束它，另一款应用照常打开和保存；再问一次，换一个进程答复，会议还停在原处 |
| 导出不需要启动应用 | 停用和卸载以后各导出一次，压缩包里的文件与私有目录逐字节相同，系统的进程表里没有新的进程 |

起停、出错和升级这些各种程序都一样的行为，由宿主测试用一个专门出错的样例程序覆盖（[AppWorkerScenarios](../../tests/Longe.Host.Tests/AppWorkerScenarios.cs)）。

## 旧 Lean 模型

旧仓为上面这些代码写过 Lean 模型。**随代码迁入、现在留在这里的有 57 个，放在 [formal/lean](formal/lean/LongeFormal.lean)，只作建模参考。** 它们描述的是旧代码，不是 M7、M8 语义包的模型；新模型仍按语义包写（[AGENTS.md](../../AGENTS.md) 第 5 节），这里的检查通过不算任何场景的形式化验收。

| 对应批次 | 模型 | 定理 |
| --- | --- | --- |
| `foundation` | 持久任务的幂等、租约信号、扫描合并、已结算缓存、状态机、限时等待、卸载顺序 | 105 |
| `agents` | 子进程的终止围栏与输出收集（`Jobs/SubprocessFence`）；Claude 的权限路由、Codex 的外部 MCP 诊断脱敏；出站客户端跨源重定向的头集合（`Evolution/EgressRedirect`，对应 Longe.Http；模型里能力门面 `IPluginCapabilityScope.Http` 一处对应的 Longe.Evolution 已随 `packages` 批次删除） | 44 |
| `meeting` | 投影折叠（同一模型里的会议工具、只读 Git 和纪要围栏对应的代码没有迁入） | 30 |
| `novel` | 作品库、上下文、生产、审校与导出的 26 个模型 | 916 |
| `expedition` | 蓝图校验、内建模板、营地布局同步、展示偏好、施工申请（同一模型里蓝图提交工具、远征 Web 与客户端对应的代码没有迁入，读插件目录的 `PluginExpeditionCatalog` 已随 `packages` 批次删除） | 67 |
| `skills` | 外部副本的操作日志恢复（恢复不覆盖外部修改、恢复后清空待办、别名不分大小写、扫描预算不重复计数）；Git 版本检查固定在 C 语言环境 | 15 |
| `sandbox` | 沙箱类型、可写根、附加可写根、Linux Landlock 约束、策略解析、策略门禁与作用域收窄的 7 个模型（`Sandbox/Types` 等；其中 `AdditionalWritableRoots` 有 1 条锚点指向未迁入的 `apps/Longe.Headless`） | 113 |
| M1 随 Cordis 迁入的 LocalStorage | 仅属主权限、原子发布、DACL 来源、权限保持、安全打开 | 161 |

共 1451 条命名定理，其中 18 条 `private` 只在临时副本里公开后审计。每个模型保留旧仓的锚点文件（`anchors/`，369 条，其中 283 条指向本目录、41 条指向 `runtime/cordis`、45 条指向本仓没有的代码，即没迁入或已随 `packages` 批次删除的）。旧仓与这些模型配套的缺陷记录（59 份）没有搬过来：记录是评审时的原文，带着开发机上的本机路径，写作的几份还成段引用了一次真实试跑的模型输出。原件在旧仓 [7d9f6a6 的 `formal/lean/findings/`](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4/formal/lean/findings)：模型注释里按名字提到的记录（如 `durabletasks-completing-abort`）都在那里，按路径指向记录的注释已改指旧仓。写作测试里取自同一次试跑的样例已换成手写的合成样例并改名（见[改了哪些地方](#改了哪些地方)），这一替换只管测试，旧记录里的引文没有换过，所以不搬记录。锚点里的成员摘要是旧仓评审时的记录，这里不重算；检查只要求每条锚点声称的定理都在迁入的模型里。`DurableTasks/UnloadOrder` 锚在本仓改写过的 `DurableTasksPlugin.Apply` 上，模型里的会话耐久准入一步已不存在，接入前要复核。

没有迁入的模型：DurableTasks 的会话耐久准入两份（代码没迁）与托管运行一份（托管属「不能搬」）；Session、Credentials、Protocols 的其余模型（对应的实现没迁，或只迁了契约）；写作的 15 个客户端、Web、工具与媒体模型；远征的其余 39 个模型（账本、裁决、哨兵、统计与客户端，对应的代码没迁）；做差分测试的 `Differential`；技能的另外四个模型（目录完整性、发现边界、加载历史的流式折叠、模型可见的 JSON）和 Evolution 的技能影子评测，对应的运行时部件不迁（D-78）。`packages` 批次的清单准入与语义版本两个模型随代码删除（#111 条件 3），它们的锚点一并删除。

`bash build/reuse-model.sh` 在临时副本里用旧仓的 `leanprover/lean4:v4.34.1` 构建全部模型，用 XP 门禁逐条 `#print axioms`，只允许 `propext`、`Quot.sound`、`Classical.choice`，并核对每个模型的定理数与 [来源清单](upstream.json) 的 `lean` 一节一致。只装了 XP 的 4.24 时这一步报错退出：幂等模型和三个写作模型的证明在 4.24 上不能求值字符串字面量，这里不做兼容改写。`build/verify.sh` 的 `reuse-lean` 一步执行同样的检查，结果写入 `artifacts/verification/reuse-lean.json`。

## 改了哪些地方

| 文件 | 原因 |
| --- | --- |
| `Directory.Build.props`、`Directory.Build.targets`、`Directory.Packages.props` | 只留本目录用到的设置、测试辅助和包版本，测试辅助取自 `runtime/cordis/tests/TestSupport`；改指 `runtime/cordis` 的引用限定四个工程，单独还原或编译一个工程时也改，其余缺失的引用报错 |
| `extensions/longe-plugin-durable-tasks/longe-plugin-durable-tasks.csproj`、`DurableTasksPlugin.cs`、`DurableTaskPluginOptions.cs` | 去掉 Boot、旧会话持久化和 Web 依赖。组合来源只取显式选项，不再注入会话耐久准入。home 和任务目录只收宿主显式传入的绝对路径，没传、只有空白或是相对路径即拒绝启动，不回退到 `LONGE_HOME` 或 `~/.longe`，也不展开环境变量（#122）。新增 `ExplicitHomeTests.cs` 覆盖拒绝启动 |
| `tests/Longe.ExternalAgentProviders.Tests/Longe.ExternalAgentProviders.Tests.csproj`、`tests/Longe.ExternalAgents.Tests/Longe.ExternalAgents.Tests.csproj` | 去掉旧 Agent 循环、子 Agent 和 CLI 通用适配的测试依赖，只留本批能独立运行的测试 |
| `Directory.Build.targets` 的 `UseEphemeralKestrel` | Http 测试的回环 Kestrel 夹具，取自旧仓 `tests/TestSupport` |
| `Directory.Build.targets` 的 `UseEnvironmentScope` | 技能库 Git 来源测试用的进程环境变量快照夹具，取自旧仓 `tests/TestSupport` |
| `src/Longe.Subprocess.Local/LocalSubprocessRuntime.cs` | 修正旧实现的竞态：辅助进程写入失败阶段后立即退出时，读启动记录前的 `HasExited` 判断会丢掉已缓冲的阶段，只报「exited before」。`EnvelopeTests` 的 rlimit 用例单独运行 30 次失败 8 次，修正后 40 次全过 |
| `tests/Longe.Subprocess.Local.Tests/LocalSubprocessTests.cs`、`EnvelopeTests.cs` | 握手读取消用例的断言从确切的 `OperationCanceledException` 放宽为它及其子类（高负载下抛出的子类 `TaskCanceledException` 同属调用方取消）。另按 #125 第七项修正静默 `return`：两条 python3 握手用例改为按 `PATH` 查找并用 `UnixPython3Fact` 显式跳过；仅 Linux 的 rlimit 超限用例与仅 Windows 的控制管道用例改为 `LinuxOnlyFact` / `WindowsOnlyFact` 登记跳过 |
| `extensions/longe-plugin-agent-acp`（`AcpClientRuntime.cs`、`NdjsonPeer.cs`、`longe-plugin-agent-acp.csproj`）与 `tests/Longe.ExternalAgentProviders.*` | #125：① `session/request_permission` 按对方 `options[].kind`（`allow_once` / `reject_once`）回传对方给的 `optionId`，找不到匹配项回 `cancelled`，假执行者选项编号改为 `proceed_once` / `decline_once` 并补回归；④ 链接 `NativeMcpConfiguration.cs` 对对端更新、审批详情、畸形帧和 RPC 错误统一脱敏，并补回显请求头回归 |
| `extensions/longe-plugin-agent-claude/ClaudeRuntime.cs` 与 `tests/Longe.ExternalAgentProviders.Tests/ClaudeRuntimeTests.cs` | #125 ②：`ClaudeSessionHandle` 持会话取消源，`DisposeAsync` 先取消再终止进程并限时等读循环，审批请求与回写不再传 `CancellationToken.None`；新增审批挂起时关闭会话不死锁的回归用例 |
| `src/Longe.Core.Contracts/AssemblyInfo.cs`、`src/Longe.Core.Session/Longe.Core.Session.csproj`、`src/Longe.Session.Projection/Properties/AssemblyInfo.cs`（已删） | #125 ⑥：去掉 24 条指向未迁入程序集的 `InternalsVisibleTo` 声明（`AssemblyInfo.cs` 21 条、`Longe.Core.Session.csproj` 1 条、`Longe.Session.Projection` 2 条）（仅保留 `Longe.Core.Contracts` 对 `Longe.Core.Session` 的一条）与 `Longe.Core.Session.csproj` 里三条旧市场展示元数据 |
| `extensions/longe-plugin-bazi-chart/BaziChartService.cs`、`longe-plugin-ziwei-chart/ZiweiChartService.cs`、`longe-plugin-bazi-analysis/BaziAnalysisService.cs`、`src/Longe.Metaphysics.Contracts/Results.cs`（注释）、`tests/Longe.Metaphysics.Tests/`、`THIRD_PARTY_NOTICES.md` | #126 ①②：公开八字、紫微与分析结果离开私密边界时清空无盐 `CanonicalInputHash` 及派生 `CacheKey`，分析不再依赖它判有效，补模型请求与公开结果防泄漏断言；核对旧仓提交 `a350694b6` 确认紫微算法为传统规则公式、在 `ZiweiChartService` 注明 `Rules.Sources` 为参考文档；`THIRD_PARTY_NOTICES.md` 单列 `lunar-csharp`（1.6.8，MIT，Copyright (c) 2022 6tail）；`MetaphysicsInfrastructureTests` 的 `DateTimeOffset.Parse` 改用不变文化 |
| `extensions/longe-plugin-meeting/MeetingProjectionFold.cs`、`tests/Longe.Meeting.Tests/MeetingProjectionFoldTests.cs` | #126 ④：议程事件出现重复议题编号时保留首次出现，不再在 `ToDictionary` 抛异常卡死后续投影；补回归用例 |
| 八字排盘、八字分析、紫微排盘三个插件的工程文件与 `longe-plugin.json` | 去掉 Core.Tools、Longe.Llm 和工具基类，目录只留计算服务；私密档案只有工具插件注入，`requires` 随之去掉 metaphysics-profiles |
| `tests/Longe.Metaphysics.Tests` | 删去走旧 Agent 工具注册表的一条测试；档案作用域、容量与到期、会话结束清理保留原样 |
| `extensions/longe-plugin-meeting` 的工程文件与 `longe-plugin.json`、`tests/Longe.Meeting.Tests` 的工程文件 | 去掉会议工具及其依赖，只留状态与折叠 |
| `src/Longe.Meeting.Worker/`、`tests/Longe.Meeting.Worker.Tests/`（新增） | D-72 第一点、D-99：会议的边界验证，见[上文](#会议的边界验证) |
| `NovelCorePlugin.cs`、`NovelExportPlugin.cs` 及六个写作工程文件 | 去掉旧 Boot。作品和导出的根目录只取显式配置的绝对路径，未配置、只有空白或是相对路径即拒绝启动，不回退到 `LONGE_HOME` 或 `~/.longe`，也不展开环境变量（#122）；接入新宿主时由宿主传入。新增 `UnconfiguredRootTests.cs` 覆盖拒绝启动 |
| `src/Longe.Llm/Longe.Llm.csproj`、`LlmCallConfig.cs` | 只编译写作用到的三个文件；去掉逐次凭据地址 `credentialRecordKey`。Longe.Attachment、Longe.Credentials 与其余 Llm 类型不迁 |
| `src/Longe.Expedition.Logbook/Longe.Expedition.Logbook.csproj` | 只编译取来的蓝图校验、模板目录、营地存储与奖章目录，去掉 Cordis、Core.Tools、Session.Query、Workspace.Contracts、PluginPackages 等只供账本服务、会话摄取、插件和提交工具的依赖；内建蓝图照旧复制到输出 |
| `tests/Longe.Expedition.Logbook.Tests` 的工程文件、三份测试与 `TestDoubles.cs` | 删去要旧账本服务或插件的十条测试，以及会话查询、工作区登记和会话事件的替身，统计测试整份不取；营地与蓝图 7 条、存储与 JSON 3 条、奖章目录 1 条保留原样 |
| `tests/Longe.DurableTasks.Tests/DurableTasksTests.cs` | 旧测试有竞态：收尾计数先于调度器提交停车态递增，单独运行 15 次失败 6 次。改为等记录离开 Running 再断言，终态化或一直停在 Running 照样失败 |
| `tests/Longe.DurableTasks.Tests/Longe.DurableTasks.Tests.csproj`（新增） | 旧仓的持久任务测试放在 `Longe.PluginExtensions.Tests` 里，单独成工程，只引用本批工程 |
| `formal/lean/LongeFormal/LocalStorage/DaclProvenance.lean`、`PermissionPreservation.lean`、`formal/lean/LongeFormal/Novel/RevisionInput.lean`、`src/Longe.Core.Session/InMemorySession.cs` | 只改注释：去掉开发机上的本机路径，指向缺陷记录的地方改指旧仓 `formal/lean/findings/`（#124） |
| `formal/lean/LongeFormal/Novel/ModelEnvelopeShape.lean` | 反例里三章的标题与摘要、单串的世界规则取自旧仓一次真实试跑的模型输出，换成手写的合成文字；输出形状、定理和定理数不变（#124） |
| `formal/lean/LongeFormal/Novel/DirectionSeed.lean` | 五个反例的种子与承诺句子、主角名和职业词也取自旧仓真实试跑的模型输出，连同注释、`#eval` 和定理里的这些词换成手写的合成文字；输出形状与定理数不变，定理陈述只换了人名和职业词（#144） |
| `formal/lean/LongeFormal/Novel/ExclusionMatching.lean` 与它的锚点、`ExportCompletion.lean`、`RevisionInput.lean`、`TrialSeedRendering.lean`、`ReviewQuoteLocation.lean` | 反例和注释里还有取自旧仓真实试跑的文字：五种排除句式、导出正文的章标题与首行、修订样例的冲突说明、种子卷纲的三条事件，以及审校反例里的具体矛盾。前三类换成与对应测试相同的手写合成文字，种子事件换成海岛气象站的合成事件，审校那条改成不带试跑内容的说法；模型的形状、定理和定理数不变（#144 之后补查） |
| `formal/lean/lakefile.toml`、`formal/lean/LongeFormal.lean` | 只构建 LongeFormal 库，根文件只导入留在这里的 57 个模型；旧仓的 CheckAxioms 库和差分测试可执行文件依赖没迁入的模型，公理审计改由 `build/reuse-model.py` 完成 |
| 写作测试的样例：审校的 `tests/Longe.Novel.Review.Tests/Fixtures/review-sample/` 与 `ReviewSampleFixture.cs`，生产的 `tests/Longe.Novel.Production.Tests/Fixtures/` 四个样例与 `NovelDirectionSampleReplayTests.cs`（均为新增，替换旧仓的同类文件），以及引用它们或内联了试跑文字的 16 个测试与工程文件 | 所有者 2026-12-17 裁定：旧仓这些样例和测试里的句子取自真实试跑的模型输出，换成手写的合成样例。新样例只模仿当时的输出形态，不沿用当时的文字、人物和情节；断言钉住的行为和各工程的测试数不变，10 条测试随样例改名，逐个文件的理由见来源清单 |
| `src/Longe.Skill/Longe.Skill.csproj` | 只编译技能库用到的 SkillDocument、SkillModel、SkillContent，去掉 Cordis、Core.AgentLoop、Core.Tools、Session.Projection 四个只供 skill_get、技能注册表和会话投影的引用 |
| `src/Longe.Skill/SkillDocument.cs`、`src/Longe.Skill.Library/SkillDiscovery.cs`、`ISkillLibrary.cs` | D-78、D-100：给技能库应用加的，旧方法和旧测试不变。读出文档声明的名称、说明和版本；没列出来的条目带上原因的种类；登记多一个「已移出」标记 |
| `src/Longe.Skill.Library.Local/LocalSkillLibrary.cs`、`LocalSkillExports.cs` | #122：库目录、导出记录目录只收宿主显式传入的绝对路径，空白和相对路径会跟着进程的当前工作目录走，一律拒绝。新增 `tests/Longe.Skill.Library.Local.Tests/ExplicitRootTests.cs` 覆盖，换回旧仓原文件时其中 4 条失败，并在当前目录下建出目录。D-100：`LocalSkillLibrary.cs` 另加四处，旧方法的行为不变：收进来时核对用户看过的摘要并可同时启用，移出和恢复，清掉登记里不再引用的旧内容，存坏了重新存一份；由 `LibraryApplicationTests.cs` 覆盖 |
| `src/Longe.Skill.Library.Local/LocalSkillDiscovery.cs` | 只留绝对路径的扫描根：取不到绝对的用户主目录时，旧实现拼出相对路径，扫描会跟着当前工作目录走进项目里的技能目录，与技能库 R-1「不扫项目」冲突。同由 `ExplicitRootTests.cs` 覆盖 |
| `src/Longe.Skill.Worker/`、`tests/Longe.Skill.Worker.Tests/`（新增） | D-72、D-78、D-99。技能库应用的后台程序，以及使用真实宿主核心、签名包和进程的验收样例。#389 增加用户级目录复制、可恢复删除、本机查阅、随附创作技能和草稿确认。 |
| #389 本机发现、草稿来源与审查分析 | D-133、D-134。发现时记录目录身份和文档摘要，区分共享入口。用户确认草稿后以内容摘要标记来源。`SkillReviewAnalysis.cs` 只在本机统计文档特征。测试覆盖原始换行变化、同文档副本和重复指令。 |
| `src/Longe.Fs.Local/Longe.Fs.Local.csproj`、`src/Longe.Sandbox.Local/Longe.Sandbox.Local.csproj`、`formal/lean/LongeFormal/Sandbox/WritableRoots.lean` | 去掉旧市场展示元数据与指向未迁入 `Longe.Experimental.Worktree.Tests` 的友元声明；`WritableRoots.lean` 注释指向旧仓 `formal/lean/findings/`（不搬缺陷记录，同 #124） |
| `tests/Longe.Fs.Local.Tests/Longe.Fs.Local.Tests.csproj`、`tests/Longe.Sandbox.Local.Tests/`（工程文件、`LandlockAndProbeTests.cs`、`SandboxTests.cs`） | 去掉未迁入的工具与会话审批依赖（只留 3 份纯本地文件系统测试与 8 份独立沙箱测试）；仅 Linux Landlock 与仅 macOS Seatbelt 的 3 条用例改为 `LinuxLandlockFact` / `MacOSOnlyFact` 显式登记跳过，不再静默 `return` |
| `src/Longe.OfficeToPdf/`（工程文件、`OfficeToPdfOptions.cs`、`OfficeToPdfProvider.cs`）与 `tests/Longe.OfficeToPdf.Tests/`（`OfficeToPdfProviderTests.cs`、新增 `ExplicitScratchRootTests.cs`） | 去掉旧市场展示元数据；按 #122 新增显式 `ScratchBaseDirectory` 选项并要求宿主传入绝对路径，拒绝空值、空白与相对路径，去掉 `LONGE_HOME`、`~/.longe` 与系统临时目录回退；现有测试显式传入测试隔离目录，并新增 9 条显式临时根回归用例 |

## 怎样复核

在仓库根目录运行：

```sh
python3 -B build/check-reuse.py --legacy ../longe-legacy   # 用旧仓 Git 对象重算每个文件的上游摘要
bash build/verify-reuse.sh                                  # 来源核对、构建、逐个运行原测试
bash build/reuse-model.sh                                   # 在旧仓的 Lean 版本上构建旧模型并审计公理
```

`build/verify.sh` 的 `legacy-reuse` 一步执行同样的检查，结果写入 `artifacts/verification/reuse.json`。来源核对拒绝三种情况：原样文件与旧仓不同、改写文件没有理由或被再次改动、目录里出现清单外的文件。每个测试工程的通过数不得低于清单记录的数目，跳过的用例必须事先登记。

## 加一个批次

1. 用 `python3 -B build/reuse-take.py --legacy ../longe-legacy take <旧仓路径>` 从固定提交原样取文件，路径与旧仓一致，上游摘要自动记入 `upstream.json` 的 `files`。旧测试换了工程时加 `--to <本地路径>`。
2. 必须改的文件改完后运行 `reuse-take.py adapt <路径> "<原因>"`，新写的文件运行 `reuse-take.py add <路径> "<原因>"`，不要的运行 `reuse-take.py drop <路径>`。能拆掉旧依赖就不搬旧依赖。
3. 在 `batches` 里登记工程和每个测试工程的最少通过数，允许的跳过写进 `skips`，把工程加入 [Longe.Reuse.slnx](Longe.Reuse.slnx)。
4. 运行上面两条复核命令，再更新本页和[旧仓模块的去留](../../docs/legacy-modules.md)。
