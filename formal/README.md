# 形式化验证

这个目录是一条能独立跑通的链路：Lean 4 模型 → 性质定理 → 生成向量文件 → 在真实实现上回放 → 公理审计 → 一条门禁命令。

它检查的是「实现是否忠于已选定的意义」，不能替人判断概念对不对。能说的话只有三句：模型的性质成立；在这些向量上模型与实现一致；没覆盖的路径不保证。不能说「已验证安全」。

## 命令

在本机进入本目录，可以分别运行下面的命令。

| 做什么 | 命令 |
| --- | --- |
| 门禁：跑完全部检查，结论只有通过或不通过 | `gate/formal-gate.sh` |
| 只构建模型和证明 | `lake build` |
| 重新生成向量（写到 `vectors/`） | `lake exe vectors` |
| 只跑回放测试 | `dotnet test dotnet/Formal.Replay.Tests` |
| 门禁脚本自己的测试 | `python3 tests/test_formal_gate.py`、`tests/gate-selftest.sh` |

## 目录

| 路径 | 内容 |
| --- | --- |
| `lakefile.lean`、`lean-toolchain`、`lake-manifest.json` | Lean 工程。工具链钉死，不依赖第三方包，构建不联网 |
| `Formal.lean`、`Formal/` | 库入口和模型。`VectorKit.lean` 是向量框架，`ExhaustiveDomain.lean` 是有限域的穷尽证书，其余每个模型两个文件 |
| `Vectors.lean` | 向量生成入口，`manifest` 里每个模型一行 |
| `AxiomAudit.lean` | 公理审计，每条定理一行 |
| `vectors/` | 生成出来并提交的向量文件，一个模型一个 |
| `gate/` | 门禁脚本、检查用的 Python、`native_decide` 白名单 |
| `dotnet/Formal.Vectors/` | 向量加载器，回放测试用它读向量 |
| `dotnet/Formal.Replay.Tests/` | 回放测试和加载器的契约测试 |
| `Formal/Host.lean`、`Formal/HostVectors.lean` | 宿主 R-1 至 R-5、R-7、R-9、R-44 的决策模型与向量生成器，含 R-22 的重装同一版本：只在启用中、由用户发起，生效后仍为启用；随附应用只在工作台已打开时自动装，每款至多一次 |
| `Formal/Harness.lean`、`Formal/HarnessVectors.lean` | 工作台 R-3、R-12 的 Longe Agent 驱动模型：尝试收尾、日志检查和修复前写法的反例 |
| `Formal/Views.lean`、`Formal/ViewsVectors.lean` | 宿主 S-10、S-11 与工作台 R-15、R-17（D-72、D-77）的独立窗口与布局恢复模型：待连接/已显示/已关闭/已撤权四态、不复活、跨应用隔离、任务计数不变、仅由执行者推进、布局跳过未知/丢弃禁字段/应用非启用回管理页、终端无权隐藏与退出不重放、最后一窗直接离开且不触发停止/批准/重试、单轴显示区域收回 |
| `Formal/MemorySelection.lean`、`Formal/MemorySelectionVectors.lean` | 记忆 R-4、R-7（#284、#286）。压缩边界后的回放、中途置顶与同类去重共 40 条向量。实际模型绑定、取消和原子提交由集成测试验证。 |
| `Formal/Storage.lean`、`Formal/StorageVectors.lean` | 宿主 R-26 至 R-28 的存储健康模型：阈值、写满暂停、接纳、重新检查和快照新旧 |
| `Formal/Liupei.lean`、`Formal/LiupeiVectors.lean` | 工作台 D-38 与 R-28 至 R-32 的六辔 Agent 编排模型：内核准入拒绝、事实/假设隔离、五类立法闭集、双路平局与 D 组顺序、至多一次换框、五项退路核验、循名验实与受控起草门禁 |
| `Formal/LiupeiReins.lean`、`Formal/LiupeiReinsVectors.lean` | 工作台 D-47、D-58 与 R-34、R-36 第 6 款、R-40 至 R-43 的六辔 Agent 只读办事模型：第零关分流、八格与六辔读数、约定卡确认、升格门槛、留余与收束、交付卡徽章、察传与察今。对应的条文按 D-98 撤回，代码拆掉之前照旧回放 |
| `Formal/Admission.lean`、`Formal/AdmissionVectors.lean` | 宿主 R-11 至 R-15、R-22、R-24、R-29、R-37 的单包准入模型：各项都过才准入、答复原因的次序、不支持的声明逐项列出、只接受受信签名、已登记的试验接口，回环只接受本机签名和逐个批准的来源、契约版本范围不跨主版本且推出的版本唯一、接口声明写法与未登记 `longe.` 接口拒收、升级不改数据版本、卸载后重装与升级判定相同且数据版本不明又保存过内容时不生效（D-74）、打包与安装用同一判定、带工作进程的只收随附目录签名的（D-99） |
| `Formal/Dependencies.lean`、`Formal/DependenciesVectors.lean` | 宿主 R-16 至 R-21 的依赖模型：跨应用复核通过的每一步都保持依赖在场、无环；冲突的两个动作任意次序至多一方生效；启动复核不让依赖它的应用失去依赖 |
| `Formal/LocalPackage.lean`、`Formal/LocalPackageVectors.lean` | 宿主 R-13、R-22、R-25 的重装与复核。版本不变、摘要不同才重装，更高版本走升级，启动时复核旧清单和试验接口。`Formal/Host.lean` 核对安装类动作要求用户提交与停用状态跨重启保留。 |
| `Formal/LocalAgent.lean`、`Formal/LocalAgentVectors.lean` | 工作台 R-50、R-51、R-53 的本机 Agent 模型：由它做的回合，去向、许可和点名都是同一位，外壳在、程序在；这样的回合从不带写文件、技能、规则和计划；页面自己点不了名，受信界面点的只用一次；换回 Longe Agent 时许可收回。启动参数是不是真的只给了只读能力不在模型里 |
| `Formal/Wiring.lean`、`Formal/WiringVectors.lean` | 宿主 R-30 至 R-36 的接线模型：没有经用户确认的安装和启动都不改变接线指向谁、确认了的接替只指向新装的那一款、能不能用只由同意和两边当前的记录推出、作废的同意不复活、变宽就停下、迟到的结果不交付、接线不拦停用。向量在 `Longe.Core` 的接线判定上回放 |
| `Formal/AppWorker.lean`、`Formal/AppWorkerVectors.lean` | 宿主 R-38 至 R-40、R-43 的工作进程模型：至多一个、用到才拉起、旧的一代不作数、每次调用恰好有一个去处且不重发、连续三次起不来就等用户、打包时没有工作进程。和下面四个 Longe Worker 模型不是一回事 |
| `Formal/LiupeiGate.lean`、`Formal/LiupeiGateVectors.lean` | 工作台 R-45 至 R-48、D-98、D-147、D-148（#418、#456）的六辔 Agent 完整 13 格定局表（含第 3 格依据新不新、第 11 格收不回动作放行核对与第四版少干预开关）：每种情形唯一的走法、写「做成了」必有条件都齐、依据陈旧/不可得与待执行/未核对收不回动作永不落「做成了」、放行必有条件都齐且用户准许或受信确认、任何非收不回动作改动之后量过/挑过/放行归零（收不回动作自身本地变化保量与挑）、没有用户动作时尺子只增不减且盖过失败的检查不收、挑错至多三轮、同一条重错第二轮原样复发又没有反证就交人、第四版「不言」永不发催促提醒、全绿不免审必先复核、关闭第四版开关与第三版对照组逐点等价、程序自己办的重读/量/挑/放行/核对各让剩余度量严格变小。3,012 条组合穷举向量在 `LiupeiGateDecisions` 上回放；锚点匹配、引文验真、外部摘要核对与真实子进程执行由单元与集成测试覆盖 |
| `Formal/TurnCheck.lean`、`Formal/TurnCheckVectors.lean` | 工作台 T-94 至 T-98、D-89 的回合核对决策模型：不碰范围优先警示红、改后失败与无命令不落中性、计划内验证须改后退出 0 且无 Shell 降级或收窄参数包装、永不输出「通过」/标绿；绑定冻结计划的执行轮交卷前至多打回一次，只在计划内验证没过时打回，拒绝过审批、停止、计划模式、到了上限或沙箱不可用时不打回（#419） |
| `Formal/MemoryDelivery.lean`、`Formal/MemoryDeliveryVectors.lean` | 记忆 R-4、D-107（#283）。区分未发、拒收、结果未知与收到回复，证明切源水位下限。64 条向量回放 `MemoryDeliveryPolicy.Resolve`，传输结果分类和日志恢复另由桌面集成测试验证。 |
| `Formal/ColdReview.lean`、`Formal/ColdReviewVectors.lean` | 工作台 R-22、D-85、D-89 的独立冷复核准入与隔离模型：协议层在所有访问模式下仅放行三只读探针、按端点与模型家族三档判跨源且同家族必判同源、智能路由/阻塞/未确认降级/未确认跨目的地/未确认同源一律拒绝 |
| `Formal/WorkerIsolation.lean`、`Formal/WorkerIsolationVectors.lean` | Worker R-1、R-10、D-88、D-90 Q2 的多账户、跨客户端受控只读与租户硬隔离模型：跨租户/跨账户/非活跃/旧代次一律拒绝、个人记忆与会话写操作永不跨客户端放行、跨客户端会话只读当且仅当开关开启放行、管理员永不读取用户对话正文或个人记忆 |
| `Formal/WorkerConfig.lean`、`Formal/WorkerConfigVectors.lean` | Worker R-4、R-5、D-88、D-90 Q2 的配置修订锁定与边界只减不增模型：旧目录修订与摘要不匹配提交必拒、在途文案修订恒冻结、在途边界取受理与实时更严者（收紧即刻生效、放宽不扩权）、发布前逐模型别名试算固定头容量 |
| `Formal/WorkerTaint.lean`、`Formal/WorkerTaintVectors.lean` | Worker R-7、R-3、R-12、D-88、D-90 Q3/Q4 的会话级高敏水位与按源重判模型：缺或非法密级标签 fail-closed 抬升最高密级、会话水位单调不降并沿分叉/压缩/记忆传播、按当前实际来源重判出域、外部个人 MCP 强制最低档、高敏记忆不注入低信任目标、别名级别取各底层来源最小值、冷复核受会话水位约束 |
| `Formal/WorkerLifecycle.lean`、`Formal/WorkerLifecycleVectors.lean` | Worker R-9、R-11、D-88、D-90 Q1 的停用可恢复与离职不可恢复单调禁行模型：停用/离职阻断一切派发、离职不可逆且清数据、恢复严格加代次使停用前旧令牌/确认卡/迟到回调仍全拒、停用/离职期迟到回调仅记审计、例行在职复核不可达时 fail-closed 跳过且保全数据 |
| `Formal/MemoryPolicy.lean`、`Formal/MemoryPolicyVectors.lean` | 记忆 R-1、R-2、R-4、R-7、D-102（#209）的统一记忆系统策略模型：双端分区与桌面项目硬隔离、仅 `Active` 可注入与待确认转正水位下限、置顶与召回快照统一实时剔除门与冷复核零记忆、向量与过往会话全路径出域水位门禁、保守整理敏感水位单调不降与四表物理清零不可达 |
| `Formal/SessionDeletion.lean`、`Formal/SessionDeletionVectors.lean` | 工作台 R-12、R-58、D-113（#303）的会话删除两段占位与崩溃收尾模型：受信入口与已归档空闲准入（拒忙/未决操作/待决定/`STORAGE_PAUSED`）、占位期间拒绝写操作并放行只读、每步崩溃重启按 `.deleting` 干净收敛不报损坏、退出排空零悬空占位，以及跨会话共享附件引用绝不误删 |
| `Formal/AgUiProtocol.lean`、`Formal/AgUiProtocolVectors.lean` | M17（#399）Worker R-15 至 R-17 与工作台 R-69 的 AG-UI 1.0 协议模型：复用 `WorkerIsolation` 审查会话归属，证明入口关闭/版本不符/撤权/跨端/非专用会话恒拒、同号同参零新增执行与同号异参冲突、专用只读会话在首轮/续答/重试/旧入口全路径零写副作用、SSE 断线不停止任务、旧任务停止不中止新任务、终态单调、逐帧撤权、访谈单次消费与并发至多一续轮且写批准恒为 0，以及外部 AG-UI 受限交接与零本机副作用（25 条定理、329 条向量） |
| `tests/` | 门禁脚本的单元测试和自测 |

## 加一个模型

以应用的启停和安装为例。下面用 `<模型>` 代表模型名，例如 `Host`。

顺序是先模型、后实现：第 1 到 5 步在写实现之前做，映射表先只写对应的规则编号，等实现有了再补全；第 6 步的回放要等实现写好。门禁不接受没证完的定理，还没证完的性质先留在分支上。

1. **模型**：`Formal/<模型>.lean`，命名空间 `Formal.<模型>`。
   - 头注释两节。「实现到模型的映射表」：实现里的每个函数对应模型里的哪个定义。「方向前提」：模型成立要靠哪些前提，哪些输入或路径不在模型里。
   - 至少一条独立的性质定理（当且仅当、子集、不交、单调之类）。把函数定义展开一遍不算。
   - 修缺陷时，把旧算法也写成一个定义，加一条「旧算法失败、新算法通过」的证词。
   - 不写 `private theorem`，审计文件引用不到它。
2. **向量清单**：`Formal/<模型>Vectors.lean`。每条向量用 `vec` 构造，期望值由模型算出，不手写；文件末尾定义 `vectorFile`，文件名用 `<模型的短横线写法>-vectors.json`。输入域有限且小的操作，用 `exhaustiveVectors` 覆盖整个域，写法见 `Formal/ExhaustiveDomain.lean` 的头注释。
3. **登记**：`Formal.lean` 加这两个文件的 `import`；`Vectors.lean` 加向量清单的 `import`，并在 `manifest` 里加一行。
4. **审计**：`AxiomAudit.lean` 给每条定理加一行 `#print axioms <定理全名>`。
5. **生成**：`lake exe vectors`，把 `vectors/` 下新出现的文件一起提交。
6. **回放测试**：照 `HostFormalVectorTests` 写。用 `FormalVectors.Load(文件名, op)` 取向量，逐条在真实实现上跑，断言结果等于向量里的期望值；再断言文件里的每个 op 都被回放了。回放测试写在别的测试项目里时，那个项目要引用 `Formal.Vectors`，并把项目路径加进 `gate/formal-gate.sh` 的 `REPLAY_TESTS`。
7. **跑门禁**：`gate/formal-gate.sh`，最后一行是 `formal gate: pass` 才算完成。

`native_decide` 只用于具体反例（缺陷证词、见证），用了要把定理全名加进 `gate/axiom-whitelist.txt`。

## 门禁查什么

| 环节 | 拦住什么 |
| --- | --- |
| 构建 | 模型或证明编不过。`Formal/` 下还没被引用的文件也会编 |
| 向量连续生成两次 | 两次的输出不是逐字节相同 |
| 与 `vectors/` 比较 | 改了模型或向量清单却没有重新生成；`vectors/` 里多了或少了文件 |
| 公理审计 | 定理依赖 Lean 三条标准公理（`propext`、`Quot.sound`、`Classical.choice`）以外的公理，包括 `sorry` 带来的 `sorryAx` |
| 源码检查 | `sorry`、`admit`、`axiom`、`unsafe`、`opaque`、`extern`、`implemented_by` 等写法；白名单以外的 `native_decide`；没有审计条目的定理；`private theorem`；白名单里已经不存在的定理名；向量文件不是 `{"vectors":[{"op":…,"name":…,…}]}` 这一种形状，或者同一个文件里 `op` 加 `name` 重复 |
| 回放测试 | 实现与向量不一致；一条测试都没跑；有测试被跳过。结论读测试结果文件，不只看退出码 |

向量生成到临时目录再比较，门禁不改动工作区，也不依赖 git。

门禁不查这几样，要靠写模型的人：概念本身对不对；定理是不是被悄悄改弱了；有没有该建模却没建模的逻辑。定理名是用正则从源码里认出来的，`theorem` 要写在行首（前面可以有属性和修饰符）。

## 向量在哪里找

加载器从测试的输出目录往上找，第一个含有标志文件的目录当作根，再接上向量目录的相对路径。默认的标志文件是 `lean-toolchain`，相对路径是 `vectors`，对应回放测试放在本目录里的情况。回放测试放在别处时，改 `dotnet/Formal.Vectors/Formal.Vectors.csproj` 里的 `FormalRootMarker` 和 `FormalVectorsPath`（例如仓库根的解决方案文件名和 `formal/vectors`），或者用环境变量 `FORMAL_VECTORS_DIR` 直接给出向量目录。

## Longe Host 的覆盖范围

从仓库根在 Linux（x86_64、arm64）或 macOS（arm64） 本机运行 `bash build/verify.sh`。仅核对模型时用 `bash formal/gate/model-check.sh`，取证见 [AGENTS](../AGENTS.md)。模板的预订示例已移出项目。

- [工作台模型](Formal/Workbench.lean)针对[请求、任务、操作与撤权](../semantics/workbench/03-rules.md)。34 条性质覆盖去重、互斥、停止、冷恢复边界、聊天选择（含 D-149 随附工作台升级域与非随附应用隔离）和目的地核对、压缩配对和结果未知时不得重新发出。其中 4 条对任意长度的序列成立：同一请求号无论收到多少次发送或作废，至多受理或封存一次；终态不被迟到信号改变；停止中只会走到已终止或已中断。[回放](dotnet/Formal.Replay.Tests/WorkbenchFormalVectorTests.cs)逐条调用 [C# 决策](../runtime/workbench/Longe.Agent/Decisions.cs)，检查 48 个受理、81 个任务和 162 个操作输入。另在[上下文视图](../runtime/workbench/Longe.Agent/ContextView.cs)与[聊天选择绑定](../runtime/workbench/Longe.Agent/Llm/ChatSelection.cs)复验 341 个工具配对顺序、4 个恢复边界、18 个聊天选择组合、8 个随附/非随附聊天域组合及 16 个目的地集合组合。工具顺序穷举两个标识、零至四条事件，配对定理适用于任意长度的事件列表。身份、文件版本、发出前持久化和权威回执属于独立集成验证。
- [驱动模型](Formal/Harness.lean)针对 [R-3、R-12](../semantics/workbench/03-rules.md) 的尝试记录。Longe Agent 驱动抽象成 400 个状态、13 种动作（发起请求或在发出前失败、流式文本、完整回复、工具调用、可重试或不可重试的模型报错、发出后的非模型故障、取消生效、驱动对结果的反应、用户停止、撤权或停用、等待中被停止），每个状态上的每个动作都经内核判定核对一遍，由此推出任意长度、任意交错的动作序列都写出能通过尝试检查的日志：尝试先登记后结束、交替出现，只在运行中发起，尝试进行中只接受停止请求，任务结束时没有未结束的尝试，停止后不再记「收到回复」，阶段转换都是 R-3 表中的合法转换。修复前的写法定义为 `legacy`，三条证词分别给出首帧前停止、发出前失败和流式输出中撤权时留下未结束尝试的序列。[回放](dotnet/Formal.Replay.Tests/HarnessFormalVectorTests.cs)在 [C# 决策](../runtime/workbench/Longe.Agent/Decisions.cs)上穷尽检查 8 个收尾标签、10 个文本留存和 270 个检查器单步输入，[集成测试](../tests/Longe.Agent.Tests/AttemptTests.cs)用同一个检查器核对真实日志。模型不含步骤号、工具读取、文档操作和写盘失败，它们分别由配对检查、操作模型和崩溃恢复测试覆盖。
- [Harness 协议模型](Formal/HarnessProtocol.lean)针对 [#60–#64](../semantics/workbench/06-acceptance.md) 在 R-2、R-3、R-5、R-6、R-7、R-10 下的协议加固。24 条性质覆盖回合规范终态与代次隔离、执行资源证据与冲突保留、单调输出游标重新附着、统一授权来源一次性消费、能力快照验证与显式降级、单回合分段检查点安全边界与收益门禁。[回放](dotnet/Formal.Replay.Tests/HarnessProtocolFormalVectorTests.cs)在 [HarnessProtocol](../runtime/workbench/Longe.Agent/HarnessProtocol.cs) 上穷尽复验 `harness-protocol-vectors.json` 全部 672 条向量。
- [模型](Formal/Host.lean)针对 [R-1 至 R-5](../semantics/host/03-rules.md)。八条性质分别覆盖停用或移除后的任意次重启、Agent 无权变更安装、准入所需全部证据、失败升级保持原状态、新代次排除旧实例、执行要求和待核对时禁止再次执行。另有三条针对 [R-44](../semantics/host/03-rules.md#随附应用)：随附应用当且仅当工作台已打开、它从没装过、档案可信时自动装；离开「从没装过」以后，任意多步都回不去；所以每款至多自动装一次。
- [视图模型](Formal/Views.lean)针对宿主 S-10 与工作台 [R-15](../semantics/workbench/03-rules.md)。十一条性质分别覆盖待连接不等于已显示、交付须处于活跃且匹配当前代次、终态视图不可复活且保留首个终态原因、关闭视图只影响目标视图、应用撤权命中所有旧代次且不波及他应用、任意视图开闭撤权序列不改变任务/请求/决定/写入计数、全部视图关闭后任务仍仅由执行者事件推进，以及一条把关窗错写成停止任务的反例证词。[回放](dotnet/Formal.Replay.Tests/ViewsFormalVectorTests.cs)穷尽核对 `ViewPhase × ViewAction × Bool` 全部 32 条向量，调用 [ViewLifecycle](../host/Longe.Core/ViewRegistry.cs)。
- [六辔编排模型](Formal/Liupei.lean)针对工作台 [D-38](../semantics/decisions.md) 与 [R-28 至 R-32](../semantics/workbench/03-rules.md)。十八条性质覆盖仅研究/未接入内核拒绝、假设不入已证事实、五类立法闭集优先序与待补证/闭集外弃权、双路平局不压过成本或排除力、结果未知禁换框与至多一次换框、五项先验退路核验、循名验实裁决优先序及受控起草门禁。[回放](dotnet/Formal.Replay.Tests/LiupeiFormalVectorTests.cs)在 [LiupeiDecisions](../runtime/workbench/Longe.Agent.Core/Liupei/LiupeiDecisions.cs) 上穷尽复验 `liupei-vectors.json` 全部 460 条向量。
- [存储健康模型](Formal/Storage.lean)针对宿主 [R-26 至 R-28](../semantics/host/03-rules.md)。十九条性质覆盖写满记录优先、读不到空间不当作正常、写满后只有重新检查能解除、暂停期间不接纳新请求与写变更但放行零新增写入清理（`cleanup`，D-86）且清理后未重检仍保持暂停、严重时只停自动重试、检查开始后的写满不被解除和旧快照不覆盖新快照，另有一条反例说明按旧探测恢复会误接纳。[回放](dotnet/Formal.Replay.Tests/StorageFormalVectorTests.cs)在 [StorageDecisions](../host/Longe.Core/StorageHealth.cs) 上核对全部 462 条向量。系统调用怎样报告写满靠集成测试。
- [六辔只读办事模型](Formal/LiupeiReins.lean)针对工作台 [D-47、D-58](../semantics/decisions.md) 与 [R-34、R-36 第 6 款、R-40 至 R-43](../semantics/workbench/03-rules.md)。三十九条性质覆盖七类话题和普通核对永不启内核、名契锁定前内核不入场、任何读数下都不提供命令和直写、没有归格的工具不提供、收缰不会开门、只有用户接受才锁名契、执行者不能重锁或改名契、关系只经实测/人定/冷读升为事实、起草的回合不能冷读、一条关系只冷读一次、被否的原样再交不受理、模型的话不进事实区、快照只追加、探查不占留余、收束不可逆、徽章不看模型的话、同源转述只计一源、截面一变即撤。[回放](dotnet/Formal.Replay.Tests/LiupeiReinsFormalVectorTests.cs)在 [LiupeiReins](../runtime/workbench/Longe.Agent.Core/Liupei/LiupeiReins.cs) 上穷尽复验 `liupei-reins-vectors.json` 全部 1422 条向量。账本怎样用这些决策（摘录逐字、预期先写、冷读另起回合）由[集成测试](../tests/Longe.Agent.Tests/LiupeiLoadingTests.cs)覆盖，不在模型里。这些条文按 [D-98](../semantics/decisions.md) 撤回，原文见[提交 74145c0](https://github.com/xnoetic/longe/blob/74145c0/semantics/workbench/03-rules.md)；桌面代码拆掉之前模型和回放先留着，之后只留企业端还在用的七类话题和升格门槛。新的定局表（R-45）还没有模型。
- [回合核对模型](Formal/TurnCheck.lean)针对工作台 [D-89](../semantics/decisions.md) 与 [T-94 至 T-98](../semantics/workbench/01-glossary.md)（#175、#177、#180）。十一条性质覆盖不碰范围命中必为警示红、改后失败与缺失计划内验证绝不落入中性态、改前历史命令与非零退出及 Shell 降级/收窄包装均不满足验证要求。[回放](dotnet/Formal.Replay.Tests/TurnCheckFormalVectorTests.cs)在 [TurnCheckDecisions](../runtime/workbench/Longe.Agent/TurnCheck.cs) 上穷尽复验 `turn-check-vectors.json` 全部 182 条向量。具体 Shell 命令行解析与工作区 Git 只读探针由对抗性合成故障探针和集成测试覆盖。
- [独立冷复核模型](Formal/ColdReview.lean)针对工作台 [D-85、D-89](../semantics/decisions.md) 与 [R-22](../semantics/workbench/03-rules.md)（#159、#176、#180）。十一条性质覆盖任意访问模式下仅放行三只读探针、同家族经不同代理仍判同源、以及智能路由/阻塞/未确认降级/未确认跨目的地/未确认同源全部 fail-closed 拒绝。[回放](dotnet/Formal.Replay.Tests/ColdReviewFormalVectorTests.cs)在 [ColdReviewDecisions](../runtime/workbench/Longe.Agent/ColdReview.cs) 与 [ProjectTools.Evaluate](../runtime/workbench/Longe.Agent/ProjectTools.cs) 上穷尽复验 `cold-review-vectors.json` 全部 308 条向量。零历史包组装、外发审计账与引用逐字核验由集成测试覆盖。
- [Worker 隔离模型](Formal/WorkerIsolation.lean)针对 [Worker R-1、R-10](../semantics/worker/03-rules.md) 与 [D-88、D-90](../semantics/decisions.md)（#184，动代码前形式化先证）。十一条性质覆盖跨租户/跨账户/非活跃或旧代次数据面一律拒绝、同账号跨客户端一切会话写与个人记忆操作恒被拒、跨客户端会话只读当且仅当 `crossClientSessionRead == true` 放行且关开关即刻拒绝、跨租户管理操作恒被拒、管理员永不可读用户正文与个人记忆；[回放](dotnet/Formal.Replay.Tests/WorkerIsolationFormalVectorTests.cs)在 [WorkerIsolationPolicy](../runtime/worker/Longe.Worker/Policy/WorkerIsolationPolicy.cs) 上穷尽复验 `worker-isolation-vectors.json` 全部 292 条向量。这里证的是单次访问判定；R-1 的存储状态不变式（归属字段写入后不变、每条会话与记忆始终只属于一个分区）没有建模，靠集成测试。
- [Worker 配置模型](Formal/WorkerConfig.lean)针对 [Worker R-4、R-5](../semantics/worker/03-rules.md) 与 [D-88、D-90](../semantics/decisions.md)（#184，动代码前形式化先证）。十二条性质覆盖旧目录修订与摘要不匹配提交必拒、在途回合文案修订冻结、边界收紧即刻生效且放宽不扩大在途权限（幂等与单调）、以及 Profile 任一模型别名超 60% 或超上限或空别名列表时发布必拒；[回放](dotnet/Formal.Replay.Tests/WorkerConfigFormalVectorTests.cs)在 [WorkerConfigPolicy](../runtime/worker/Longe.Worker/Policy/WorkerConfigPolicy.cs) 上穷尽复验 `worker-config-vectors.json` 全部 300 条向量。
- [Worker 高敏水位模型](Formal/WorkerTaint.lean)针对 [Worker R-7、R-3、R-12](../semantics/worker/03-rules.md) 与 [D-88、D-90](../semantics/decisions.md)（#184，动代码前形式化先证）。十四条性质覆盖缺失/非法工具密级标签 fail-closed 升至最高密级、会话水位跨任意低敏追加/分叉/压缩/新回合单调不降并阻断低信任实际来源与外部个人 MCP 外发、高敏记忆不注入低信任目标、逻辑模型别名出域级别不高于任一底层来源、服务端独立冷复核受会话水位约束；[回放](dotnet/Formal.Replay.Tests/WorkerTaintFormalVectorTests.cs)在 [WorkerTaintPolicy](../runtime/worker/Longe.Worker/Policy/WorkerTaintPolicy.cs) 上穷尽复验 `worker-taint-vectors.json` 全部 221 条向量。工具给出的密级是字符串，回放同时核对两个调用方 `WorkerTaintPolicy.ClassifyRawToolOutputTag` 与 [SensitivityPolicy.ParseFailClosed](../runtime/workbench/Longe.Agent.Core/Ports/CorePrimitives.cs) 走同一个解析器并得到相同结果。
- [Worker 生命周期模型](Formal/WorkerLifecycle.lean)针对 [Worker R-9、R-11](../semantics/worker/03-rules.md) 与 [D-88、D-90](../semantics/decisions.md)（#184，动代码前形式化先证）。十三条性质覆盖停用与离职阻断一切运行时派发、离职态与数据清除在任意后续动作下不可逆、停用保数据且恢复严格加代次使停用前旧令牌/确认卡/迟到回调在恢复及任意后续变迁后仍恒被拒、停用/离职迟到写回调仅记审计、以及例行在职复核不可达时 fail-closed 跳过且保全数据；[回放](dotnet/Formal.Replay.Tests/WorkerLifecycleFormalVectorTests.cs)在 [WorkerLifecyclePolicy](../runtime/worker/Longe.Worker/Policy/WorkerLifecyclePolicy.cs) 上穷尽复验 `worker-lifecycle-vectors.json` 全部 201 条向量。账号变更在存储里的原子性没有建模，靠集成测试。
- [统一记忆策略模型](Formal/MemoryPolicy.lean)针对 [记忆 R-1、R-2、R-4、R-7](../semantics/memory/03-rules.md) 与 [D-102](../semantics/decisions.md)（#209，动代码前形式化先证）。定理覆盖双端分区与桌面项目硬隔离（含服务端跨客户端零穿透、桌面 `Global ∪ Project(P)` 边界与无痕全拒）、仅 `Active` 可注入与待确认/归档硬排除、仅用户显式转正且转正敏感水位下限 `confirmed.level >= candidate.level`、逐字用户原文直存与队列满 50 确定性拒收、置顶快照与动态召回快照统一实时剔除门与冷复核/六辔冷读零记忆、向量写入与查询（含当轮输入与附件水位）及过往会话全路径出域水位门禁、保守整理排除 `PendingCandidate`/`Pinned` 与敏感水位单调取 `max`、LIFO 与手改还原前置校验，以及物理删除与离职清理四表不可达。#287 证明跨批次的反向替代关系传递闭包，覆盖分叉、成环和无关记录保留。导出 `memory-policy-vectors.json` 全部 1111 条确定性向量供 `Longe.Agent.Core` 对拍回放。存储事务原子性、词法分词排序与快照引用磁盘零正文残留由核心单测及双端验收测试覆盖。
- 四个 Worker 模型证的都是逐步执行的判定与状态变换，没有并发。请求并发、事务边界、会话占用、事件流续读与重启恢复都没有证明，由 [Worker 集成测试](../tests/Longe.Worker.Tests/)覆盖。
- [接线模型](Formal/Wiring.lean)针对宿主 [R-30 至 R-36](../semantics/host/03-rules.md)，先于实现写成。D-73 第六点要求先证的两条是 `only_the_user_redirects`（连同 `unmarked_keeps_direction`）和 `usable_iff`、`status_is_local`。此外证明任意多步之后作废的同意不复活、任一边卸载或撤掉接口/收窄为单提供方均令同意作废、清理落盘的作废同意不影响判定、任一边保持或回到同意过的范围时自动恢复、只接一个的接口至多一条有效同意、受理在先的调用在任一边换代后永不交付、撤回的接线除非用户自己再接上，在任意次重启、升级、装卸之后都不回来，应用装成过一次以后，再过任意多步，恢复都不接替（D-93），接替的应用停用或需修复时只有自己带着这一块的使用方用回自己的、不会改由第三款承接（D-71），`second_write_revives` 是把作废写成第二次写入时旧同意复活的反例。[向量](vectors/wiring-vectors.json) 274 条：169 条能不能用、22 份接替清单、14 条由谁承接、51 串动作和 18 次交付。向量在 [`Wiring.cs`](../host/Longe.Core/Wiring.cs) 上回放。51 串动作里的 49 串另在真实的签名包和安装记录上走一遍，换钥的两串等 D-15 实现。清单准入的三个新字段（R-29）在准入模型里。页面关闭时的在途调用、由自带的那一块承接的在途调用、不持锁和存储原子性不在模型里，由[集成测试](../tests/Longe.Host.Tests/WiringScenarios.cs)核对。
- [工作进程模型](Formal/AppWorker.lean)针对宿主 [R-38 至 R-40、R-43](../semantics/host/03-rules.md#带工作进程的应用)，先于实现写成。一款应用的工作进程抽象成一个状态和 13 种事件：启用、停用、受理调用、就绪、答复、超时、闲置、到时没就绪、停得太慢、退出、「重试」、开始和结束导出。性质对任意长度的事件序列成立，条目见规则那一节。[回放](dotnet/Formal.Replay.Tests/AppWorkerFormalVectorTests.cs)在 [WorkerMachine](../host/Longe.Core/AppWorkerMachine.cs) 上核对 1178 个单步、23 条完整流程和 8 项承接判定，共 1209 条向量。宿主只在这一处改状态，看管者照它给出的事去办。证明的前提是宿主如实报告进程退出和就绪；时限的长短、文件锁和进程本身不在模型里，由[真的进程](../tests/Longe.Host.Tests/AppWorkerScenarios.cs)核对。
- [向量](vectors/host-vectors.json)覆盖 7 项启动判定、240 项状态与操作者组合、32 项准入证据组合、32 项请求判定和 36 项随附应用要不要自动装。回放直接调用 [Lifecycle](../host/Longe.Core/Lifecycle.cs) 的函数。独立验收数据另由 [SemanticExamples](../tests/Longe.Host.Tests/SemanticExamples.cs) 读取。
- 证明的前提是 Host 正确提供了身份、签名、摘要、兼容性、就绪和记录事实。密码学实现、原子换文件、并发互斥和跨进程行为需要[集成证据](../docs/m1-verification.md)。R-6 的只读性质通过副作用计数验证。

技能库 R-5 的选择失效与一次受理由 `Formal.LibrarySkill` 建模。32 个受理组合和 8 个目录展示组合在工作台的纯判定上回放；接线序号、代次不复用和工作进程文件校验由真实 Host 和后台程序测试核对。

## 工作台回答里的白瓷（R-68）

[GeneratedUi.lean](Formal/GeneratedUi.lean) 枚举提供绘图工具的条件，以及接纳、修正、退回文字和丢弃的分支。两张布尔表各 16 条。[回放](dotnet/Formal.Replay.Tests/GeneratedUiTests.cs) 对照宿主决定。模型不证明组件解析、视觉结果或隔离实现，这些另有协议样例和工作台浏览器场景。

## 交互界面副本（R-104）

[SurfaceCopy.lean](Formal/SurfaceCopy.lean) 对照 [SurfaceCopyPolicy](../host/Longe.Core/SurfaceCopyPolicy.cs)。32 条输入组合覆盖来源有效、用户确认、可写、送到白板和已选目标，具体的回答身份、控件变更、并发修订和写入结果另由集成测试核对。

## 交互界面做成应用（R-111）

[SurfaceApp.lean](Formal/SurfaceApp.lean) 对照 [SurfaceAppPolicy](../host/Longe.Core/SurfaceAppPolicy.cs)。104 条穷举向量覆盖用满 3 次提醒判定（40 条，只读界面、不足 3 次、已忽略或已安装永不提醒）以及机械打包与安装确认判定（64 条，非受信、无效、只读、存储暂停、打包不可用永不打包，未确认永不安装）；实际按钮剔除、签名包构造、试运行与数据持久化另由宿主单测和浏览器集成测试核对。
