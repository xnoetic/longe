# 工作台的源码基线与回放边界

[场景与规则](../semantics/workbench/03-rules.md) · [独立判据](../semantics/workbench/06-acceptance.md) · [来源清单](../tests/workbench/baselines.json) · [验收分工](https://github.com/xnoetic/longe/issues/32)

## 哪一版对哪一版

| 来源 | 快照 | 用途 |
| --- | --- | --- |
| Longe | [785d23ed](https://github.com/xnoetic/longe/commit/785d23edd53008db8ce755d9ff8e8c5e646aa831) | 源码比对时的主干，包含 D-14、D-20。保留此版本以便复算清单。 |
| 本轮接入 | [6aa44aed](https://github.com/xnoetic/longe/commit/6aa44aed4fb5bf8d5b1c657fb830e8e55ddbec13) | #33 合入后，M1 为 8/9，S-5 已完成，S-1 仍待专用设备的离线实测。#17 已关闭，未单独合入。 |
| longe-legacy | [7d9f6a6c](https://github.com/xnoetic/longe-legacy/tree/7d9f6a6c78c72ac2d0db4843995c2861809e18a4) | 独立旧仓。其后端对照 [39163dd3](https://github.com/deepseek-ai/deepseek-harness/tree/39163dd30f703a79079e2d2446545cff3c453738)，前端已自行演进。 |
| DeepSeek Harness | [dsh-v0.4.0-alpha.2](https://github.com/deepseek-ai/deepseek-harness/tree/22f5e5ba5fe4990824a6d5101e75d752763d9ac0) | 按选定用户行为核对，未照搬上游的任意工具和项目环境。M14（[#298](https://github.com/xnoetic/longe/issues/298)）由原 `dsh-v0.3.0-rc.1`（`bb6cdc38`）换版至 `dsh-v0.4.0-alpha.2`。M1 Cordis 仍保持独立的 `bb6cdc38` 钉版，覆盖范围分开计算。 |

[可重算清单](../build/review-workbench.py)固定 94 份旧仓源码、测试和许可，以及 54 份上游文件。按根工程的 ProjectReference 计算 18 个入口、3 个现有程序集和 23 个间接依赖。每个工程有工程文件、源码树摘要和直接引用者。清单的 indirect 逐项说明间接依赖取舍。UI 按四个入口的内部 dependencies 和 peerDependencies 计算，共 68 / 234 包，记录对应 package.json 的 blob。没有把这些依赖加进产品。

## 分批复用

| 批次 | 旧仓源码与反例 | 去留与测试方式 |
| --- | --- | --- |
| W02 文本边界 | `src/Longe.Core.Contracts/SurrogateSafeClip.cs`、`tests/Longe.Core.Session.Tests/SurrogateSafeClipTests.cs` | 原样保存在 [Legacy](../runtime/workbench/Longe.Agent/Legacy/SurrogateSafeClip.cs) 和 [Legacy 测试](../tests/Longe.Agent.Tests/Legacy/SurrogateSafeClipTests.cs)。三项原测与九组共享输入，另测尾部。只限 UTF-16 裁剪，不能据此计算 token。 |
| W04 历史 | `Core.Contracts` 的 SessionSeq 和游标、`Core.Session` 的 SessionEventLog、`Session.Persistence*` 的写入与修复、`Session.Checkpoint`、`Session.Projection.Runtime` | 先拆身份、版本和连续序号，再接单写入者。重用冷读、硬杀、写失败停止和坏键反例。放弃原生压缩、SQLite 和旧账号测试装配。 |
| W08 循环 | `Core.AgentLoop/Agent.cs`、`Agent.Request.cs`、`Core.Agent/Inbox.cs`、`Core.Tools/ToolRegistry.cs` | 拆受理、单轮、尝试、工具配对和停止。保留取消后迟到、坏参数、工具归属及流预算反例，去掉旧对象图和默认工具。 |
| W06、W07 工具 | `Fs.Local/LocalFileSystem.Write.cs`、`Fs.Tools/ApplyPatchTool.cs`、`Interaction/ApprovalService.cs`、`Orchestration/PlanMode.cs` | 复用现有 LocalStorage，同路径 30 个文件逐字一致。提取受保护提交和角色分离。Fs.Patch 只保留内存参考，未移入。批量、移动、删除、shell、任意搜索不接入。 |
| W06、W09 材料 | `Workspace/WorkspaceRegistryService.cs`、`Session.WorkingDirectory`、`Core.SystemPrompt`、`AgentContext/TokenMeter.cs`、`Compaction` | 选择器和材料引用代替进程工作目录。复核摘要区间、工具对、换模与授权缩小。原始日志保持独立。 |
| W10 模型 | `Llm.Providers` 的 WireCommon、ChatCompletionsWire、StreamCompletion 和 RetryPolicy | 保留流结束与恢复反例。重做受信凭据引用、每出口会话头、目的地、取消、用量和有界重试。不给旧传输层隐式重试权限。 |
| W05、W11 工作台 | `web/packages/client` 的 ui-conversation、ui-approval、ui-model-selection 和 api/session-controller | 复用输入法、迟到提交和拒绝的行为样本。签名单入口重新接通，重放原测试的观察点，不照搬 React 依赖树。 |

旧代码和测试均保留 [MIT](../runtime/workbench/Longe.Agent/Legacy/LICENSE)。DSH 的原始 [实现](../tests/workbench/dsh/packages/util/output-retention/src/index.ts)、[测试](../tests/workbench/dsh/packages/util/output-retention/tests/output-retention.spec.ts)及 [MIT](../tests/workbench/dsh/LICENSE) 仅进测试目录。Vitest 只改模块解析，逐字核对这三个文件。补丁组件如需引入，先复核旧仓第三方声明及 Apache-2.0 归属。

### 项目命令的启动、写入和回收

[R-22](../semantics/workbench/03-rules.md) 对应 [#306](https://github.com/xnoetic/longe/issues/306)、[#307](https://github.com/xnoetic/longe/issues/307)、[#308](https://github.com/xnoetic/longe/issues/308)。按 [3e2810d3 的原生启动器](https://github.com/xnoetic/longe/blob/3e2810d3d36d6bb7d63968c30d00aef597121fee/runtime/reuse/src/Longe.Subprocess.Local/native/longe-spawn-group.c)和同版 [Longe.Sandbox.Local](https://github.com/xnoetic/longe/tree/3e2810d3d36d6bb7d63968c30d00aef597121fee/runtime/reuse/src/Longe.Sandbox.Local) 拆出工作台所需的部分。宿主仍然不能引用复用区的工程、源码或头文件。宿主构建要有 C 编译器，启动器与宿主构建到同一目录，只随本机构建的目标架构一起复制。

- 监督器单独持有会话，命令另占一个进程组。命令结束先向该组发结束信号，再回收组长。用户决定是否继续时先暂停命令组，宿主崩溃导致控制管道关闭也会触发回收。输出管道和退出回执分开。主动另建进程组或会话的后代超出这项保证。
- macOS 用 Seatbelt 参数传递目录，Linux 用 Landlock 的目录描述符，最低要求 ABI 3。只约束写入，项目和系统临时目录可写，允许写入空设备。没有额外的读和网络限制。Linux 的文件元数据变更无法全部由 Landlock 约束。这一层也不隔离经其他服务发起的操作。启动前探测和每次受限启动都要成功，没有权限证据时拒绝执行。输出可能由脚本伪造，错误字样仅用于提醒。

按 [#125](https://github.com/xnoetic/longe/issues/125) 的顺序复核接入边界：

| 原问题 | 项目命令如何处理 |
| --- | --- |
| 1. ACP 自造审批编号 | 不引入 ACP 回复路径。命令由工作台受信界面决定。 |
| 2. Claude 等待审批时清理受阻 | 不引入其等待循环。停止和宿主断开由监督器独立处理。 |
| 3. Claude 读取用户放行设置 | 不加载外部执行者的设置。 |
| 4. ACP 请求头回显 | 不接入 ACP 或向命令传递模型请求头。命令自己输出的文字仍视为不可信材料。 |
| 5. 原样继承环境再剥离凭据 | 启动器先清空环境，仅传入工作台解析过的表。不得把登录 shell 的环境写回宿主。 |
| 6. 旧友元和市场元数据 | 不迁入旧程序集、友元声明或市场条目。 |
| 7. 依赖不齐时把未运行算成通过 | 直接核对真实后端、正常返回、暂停、交错停止和宿主被杀后的结果。只在实际运行的平台上记通过。 |

## 对照表

每行只列一张实现主责。源码和测试可从清单的 comparisons 追至固定行号。下表为验收条件。已执行的上游纯函数测试不代替整行对拍。原生崩溃测试和平台排除项按实际系统另记。

| 对照项 | 主责 | 预期与刻意收窄 |
| --- | --- | --- |
| [A01 选择项目和模型](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/docs/user/guide/index.zh.md#L5-L33) | [#22](https://github.com/xnoetic/longe/issues/22) | 对齐工作区与会话明确选模。无工作区不能发项目任务，无模型能安全留稿。恢复不落到进程当前目录。T01、T12 |
| [A02 发送与输入](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/client/ui-conversation/src/client/input/machine.ts#L178-L215) | [#25](https://github.com/xnoetic/longe/issues/25) | 对齐按请求认领回声。接受后才清对应草稿，失败不吞下一条。同文两次倒序返回仍可区分。首版每会话串行，保留下一条草稿，暂缓执行中插入新指令。T04、T17 |
| [A03 一轮多步](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/core/agent-loop/src/agent.ts#L320-L380) | [#25](https://github.com/xnoetic/longe/issues/25) | 对齐受理、步骤准入、模型、工具、结果回送、终态。空步骤不花 token。失败已取得的结果保留。限制轮数、调用数、用时及费用，防止空转。T02、T10、T14 |
| [A04 计划与批准](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/plan/plan-mode/src/index.ts#L1-L6) | [#24](https://github.com/xnoetic/longe/issues/24) | 收窄。上游计划不代替权限。M2 只读阶段不给写句柄，计划接受后仍须人审确切文件和字节。审批无人应答、日志写失败、授权变动一律不提交。T03、T05、T06 |
| [A05 工具装配与顺序](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/core/tools/src/step.ts) | [#25](https://github.com/xnoetic/longe/issues/25) | 对齐每步固定名称、schema、实现摘要和调用归属，拒绝旧注册，结果按原调用配对。只允许限量并行读取，写入串行。T06、T10、T19 |
| [A06 上下文与指令](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/core/system-prompt/src/admission.ts#L82-L116) | [#26](https://github.com/xnoetic/longe/issues/26) | 对齐按来源提交、变更、退役、重建。压缩和重试不重复注入废弃指令。收窄材料、工具结果和历史摘要的权限，均不可批准动作。T11、T13 |
| [A07 压缩与换模](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/compaction/compaction-basic/src/region.ts#L427-L454) | [#26](https://github.com/xnoetic/longe/issues/26) | 对齐保护系统头、近期尾段和工具对，完整保留原日志。按 D-111（#299、#301）由 `ContextBudgetCore` 统一计算有效输入上限与按请求动态调低的 `max_tokens`，压缩尾段按目标模型有效输入窗口的 16%（上限 32,768 tokens）整行成对保留（窗口未知回落固定最后两行），保持零模型本机派生视图且不引入 `<recent-messages>`。历史变化、摘要不缩小、未闭合调用或权限收缩时丢弃候选，停止并提供手动缩小，不无限再压。T11、T12 |
| [A08 流式输出](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/core/agent-loop/src/assistant-stream.ts#L50-L108) | [#27](https://github.com/xnoetic/longe/issues/27) | 对齐开始、增量、结算或放弃。按尝试和序号去重，断线后依据持久事件补齐。取消后部分文字带中断标记，未完成工具参数绝不执行，提交失败不显示成功。T08、T09 |
| [A09 取消与退出](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/core/agent-loop/src/agent.ts#L194-L225) | [#25](https://github.com/xnoetic/longe/issues/25) | 对齐空闲取消不污染下次，区分申请、等待回收、实际终止。关视图仅解绑，停用撤权。取消、自然结束和销毁竞争只有一个终态，已经发生的效果仍查原回执。T06、T09 |
| [A10 检查点和历史恢复](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/session/session-checkpoint-policy/src/index.ts#L53-L81) | [#21](https://github.com/xnoetic/longe/issues/21) | 对齐先落意图、再执行，重启回到唯一会话，第二个写入者被拒绝。仅不完整的可修尾段按明确规则处理，完整段损坏不得当空白。崩溃未恢复会话分叉只在已存储终态事件处截断。上游硬杀用例跳过 Windows，其他平台单独取证。T07、T15、T18 |
| [A11 中断工具](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/core/session/src/repair.ts#L116-L178) | [#25](https://github.com/xnoetic/longe/issues/25) | 对齐 `TOOL_NOT_STARTED` 与 `TOOL_OUTCOME_UNKNOWN`。先补缺失工具结果再闭步骤与轮。收窄未知写入的恢复，只核对，即使模型建议重试也不重做。多文件补丁、删除和移动关闭。T05、T07、T10 |
| [A12 提供方错误](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/llm/llm/src/retry-policy.ts#L15-L27) | [#27](https://github.com/xnoetic/longe/issues/27) | 对齐异常分类，区分空答、拒答、坏参数、截断、过限、超时、模型不兼容。对齐 normal 的六类有界重试，未知效果和无授权时收窄。按 D-111（#300），仅在提供方超长拒收（`CAPACITY` 零输出）或已调低上限的已结算 `TRUNCATED` 下，于安全边界压缩有净收益且压缩后放得下时至多恢复一次（计入 R-9 重试预算并单列 `OVERFLOW_COMPACT_RETRY`）；未调低截断、无收益、仍超限与受保护状态恒停下，不自动换模型。W13 真实批次明确禁用。终结信号或 usage 单独出现不代表成功。T08、T14 |
| [A13 投影与可恢复性](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/session/session-projection/src/index.ts#L179-L210) | [#21](https://github.com/xnoetic/longe/issues/21) | 对齐故障键停在最后可证明前缀，不污染其他视图。缺少权限或审批投影时该动作关闭。客户端不泄露私有故障详情。T15、T17 |
| [A14 必要扩展](https://github.com/deepseek-ai/deepseek-harness/blob/22f5e5ba5fe4990824a6d5101e75d752763d9ac0/packages/session/working-directory/src/index.ts#L71-L112) | [#20](https://github.com/xnoetic/longe/issues/20) | 保留可替换的模型、工具、提示段、压缩器、存储接口及必选工作区。拒绝未声明工具，工作目录不能替代授权根。收窄为本地签名能力。T05、T12、T19 |

## M14 复核记录（dsh-v0.4.0-alpha.2）

[#298](https://github.com/xnoetic/longe/issues/298) 逐格复核 `dsh-v0.3.0-rc.1`（`bb6cdc38`）至 `dsh-v0.4.0-alpha.2`（`22f5e5ba`）对 A01–A14 的影响，结果如下：

| 格子 | 复核结论 | 后续跟踪与验证 |
| --- | --- | --- |
| A01–A06、A08–A09、A11、A13–A14 | **规则与对齐语义未变**。部分上游源文件有注释精简或邻近代码增删导致行号偏移，已按 `22f5e5ba` 逐项校对并修正行号；R-5 引用的 `packages/context/agent-instructions/src/files.ts` 与 R-9 引用的 `packages/llm/llm/src/retry-policy.ts` 均零差异；随库裁剪库 `packages/util/output-retention/src/index.ts` 仅注释精简，行为零变化。 | 随库 `dsh-output-retention` vitest 与 Longe 侧 `PairedTests` 通过。 |
| A07（压缩与换模） | 上游在 `compaction-basic` 调整了压缩触发策略与输出预算扣减细节，检查点生成与表面变更保护的既有不变量不变。 | 压缩触发与输出上限调整拆入 [#299](https://github.com/xnoetic/longe/issues/299)、[#301](https://github.com/xnoetic/longe/issues/301)。 |
| A10（检查点和历史恢复） | 上游 `session.fork` 收紧为只在已存储事件处截断（不把冷读取在内存中补出的 `interrupted` 视作可分叉边界）。Longe 本身只在已存储终态事件处分叉并拦截未闭合工具对，本轮已在 [A10 共享输入](../tests/workbench/paired.json) 与 [CrashForkRegressionTests.cs](../tests/Longe.Agent.Tests/CrashForkRegressionTests.cs) 补齐崩溃未恢复会话分叉回归用例。 | 崩溃分叉回归已在本轮补齐并验证；会话删除预留归 [#303](https://github.com/xnoetic/longe/issues/303)。 |
| A12（提供方错误） | R-9 引用的 `packages/llm/llm/src/retry-policy.ts` 零差异；上游新增提供方上下文溢出与调低输出上限后的截断恢复，以及出站请求号/追踪号关联。 | 溢出与截断恢复归 [#300](https://github.com/xnoetic/longe/issues/300)；请求号与追踪号归 [#302](https://github.com/xnoetic/longe/issues/302)。 |

> **上游套件复跑**：在 Linux x86_64、Node `v24.24.0` 上按 `22f5e5ba` 重新取源（15,037 个文件逐项核对 Git blob），`tests/workbench/reference/run.py` 全部通过：上游原断言 679 条（旧固定版本 644 条，25 份文件不变，六份各有新增用例），共享输入 14 组，跳过 0。`build/review-workbench.py` 对 54 份 `dshFiles` 的校验、随库 `tests/workbench/dsh`（40 条 + 9 条）、Longe 侧 `PairedTests` 与 `CrashForkRegressionTests` 也已通过。**未验证**：该固定版本在 macOS 上的上游套件复跑（当时本机 Node 为 `v24.19.0`，低于要求）。

## rc.2 与 master 增量对标（#73，2026-12-27 历史回放）

下表记录 Longe 候选 [`242ff7e4`](https://github.com/xnoetic/longe/commit/242ff7e4f72099ba2c97cc12b27209789e2db79b) 的取舍和测试结果。当时工作台基线为 `rc.1`。对比 `rc.2` 和 `5cbf6b8d` 后，未发现需要调整 M2 行为的缺口。本文的 `origin/master` 专指当时取样的 `22f5e5ba`。

工作台现已按上方 M14 复核记录固定到 `22f5e5ba`。复验时以[现行裁定](../semantics/decisions.md)为准：

- A07、A12（D-111）按窗口调整输出上限，成对保留近期原文。确认超长且无输出，或实发上限确曾调低且发生截断，才可在安全边界内压缩恢复，每类至多一次，计入重试预算。未调低上限的截断仍停下。
- A08、A12（D-112）按提供方限定头名，清洗后分次记录请求号与追踪号。无痕会话不持久化这两个字段。
- A10（D-113）仅允许在受信界面二次确认后永久删除已归档的空闲会话，删除前先占位。

### 不可变 SHA 与全量树增量

所有计数来自本机隔离只读克隆的完整 `git diff --no-renames --name-status` 与 `git ls-tree -r` 遍历（未采用 GitHub compare 300 条截断列表；移动记为删除加新增）。

| 快照 | 完整 40 位 SHA | 提交时间 | 相对前一行增量 |
| --- | --- | --- | --- |
| 旧基线 `dsh-v0.3.0-rc.1` | `bb6cdc38265d7e445b9ae6e18ff025cc918a9b87` | 2026-12-12 | 基线（26,028 文件） |
| 发行候选 `dsh-v0.3.0-rc.2` | `3c8592f5417a5cb74e52832ac656260f3a3b58ee` | 2026-12-14 | 68 提交（43 非合并）；1,872 增 / 1,745 改 / 1,920 删（25,980 文件） |
| issue 点名 `master` | `5cbf6b8d614020bb10f4c1343b0f26c61a40767f` | 2026-12-14 | 40 提交（27 非合并）；17 增 / 163 改 / 1 删（25,996 文件） |
| 复核时的 `origin/master`（`dsh-v0.4.0-alpha.2`） | `22f5e5ba5fe4990824a6d5101e75d752763d9ac0` | 2026-12-26 | 1,141 提交（916 非合并）；1,085 增 / 5,188 改 / 555 删（26,526 文件） |

- `rc.1` 至 `origin/master` 之间可达的其余官方标签：`dsh-v0.3.0-rc.3`（`181d6850adc0aee018af2e4d66def7f42f23e3be`）、`dsh-v0.3.0-rc.4`（`22a53e17f6b4c38096bfa655da76c46f2f9887b3`）、`dsh-v0.3.0-rc.5`（`42235f1263a2e7bd2e07617d27f498dcbb77a261`）、`dsh-v0.4.0-alpha.1`（`e018ed8b99eca2bef24dcd5299146e4e9ab002c4`）。总增量 `rc.1 -> origin/master` 为 1,249 提交（986 非合并），2,972 增 / 5,721 改 / 2,474 删。
- 安全与范围红线：`rc.2` 转入 builtin 的 Computer Use（`cua`、`cua-windows`、`cua-mcp`、`computer-use.zh.md`）与 `5cbf6b8d` 的外部连接器扩展（MCP 导入去重、`client-ui-connectors`）一律**不带入 M2**；Longe 的授权、撤权、未知结果按原号核对及默认无外发规则优先，上游行为不得扩大 Longe 权限。

### 首批重点线索核查（#73 点名三处）

1. **运行中归档准入**（`packages/core/agent/src/archive-admission.ts`、`tests/archive-admission.spec.ts`）：`rc.1`、`rc.2` 与 `5cbf6b8d` 实现字节完全相同，仅测试把 `ctx.agents.register` 迁为 `registerTestAgent`（`f64ef0b8bf`）。`origin/master` 将 `workspace/session-stop` 改为批量 `{ sessionIds }`，取消时仍不传 `keepInbox` 直接丢弃排队输入。Longe 按 D-28 / R-12 规定运行中任务须由用户先停止至终态再归档（否则报 `BUSY`），且 `SessionCatalog.cs` 的 `AppendArchive` 在持久化落盘后即便投影失败也先撤权——属**刻意收窄**。
2. **会话迁移与原始记录保留**（`packages/session/session-persistence-jsonl/tests/generation.spec.ts`）：`rc.1` 与 `rc.2` 无改动；`5cbf6b8d`（`53e734d522`）仅修正 Node 26 上 zstd 单次压缩帧与流式迁移帧的字节差异测试样本。Longe 不使用 Node zstd JSONL 迁移。`origin/master` 另增 `deletion.ts` 删除预留、`session-persistence/flush`、`fork-cut.ts` 精确切点及 `f0a1488d07`（读完父前缀才认领子写入者）；Longe `Journal.cs` `Fork` 已在读完并核验 `Balanced` 与 `Head` 后原子发布子文件与头游标。
3. **图像输入限额**（`packages/llm/llm-pi-ai/src/image-policy.ts`）：`rc.1` 与 `rc.2` 无改动；`5cbf6b8d`（`3a35a9249d`）在路由与目录均未声明尺寸时默认回退 `DEFAULT_REQUEST_IMAGE_MAX_WIDTH = 2000` / `DEFAULT_REQUEST_IMAGE_MAX_HEIGHT = 2000`；`origin/master`（`c45608b4ba`）把 DeepSeek `low` 预设对齐 `544×544` 放大下限。Longe `R-25` / `Attachments.cs` 对存放和发送的图片设硬限（存放与发送 3.5 MiB、`2048×2048` 总像素、单边 `8192`、每请求 `20` 张），并在容器级拒绝畸形/越界图片；若单边硬砍为 `2000` 会拒收 `R-25` 允许的 `4096×1024` 截屏，未经所有者裁定不静默收紧 `R-25`。

### A01–A14 分类与取舍表

分类词严格取自：`已等价` / `需适配` / `刻意收窄` / `归到其他里程碑` / `未验证`。

| 对照项 | 分类 | `rc.2` 发行增量（`rc.1→rc.2`） | `5cbf6b8d` 增量（`rc.2→5cbf6b8d`） | `origin/master` 增量（`5cbf6b8d→22f5e5ba5f`） | Longe 现状、取舍理由与反例 |
| --- | --- | --- | --- | --- | --- |
| A01 选择项目和模型 | `已等价`（团队分组 `归到其他里程碑`） | 仅 `docs/user/guide/index.zh.md` 增加 Computer Use 链接；`listing-cache.ts` 仅列表变化时打 `info` 日志 | `ModelSelect.module.css` WebKit `position-area` 定位修复；`providers.zh.md` 补充 DeepSeek 新增模型默认 `[text, image]` | `ModelSelect.tsx` 接入 `agent-team` 投影与 `pickerGroups` 分组 | 核心按会话隔离选模未变；团队分组归 M13 / 后续里程碑；CUA 文档不带入。 |
| A02 发送与输入 | `已等价`（`agent.wake` `刻意收窄`） | 无改动 | 无改动 | `machine.ts` 零改动；新增 `agent.wake()` 唤醒排队续发（`826a506479`） | 草稿认领与倒序隔离已等价；首版每会话串行、不开放自动续发队列（`cancel.spec.ts` 新增 2 例不带入）。 |
| A03 一轮多步 | `已等价` | `agent-loop/src/index.ts` 放宽废弃配置 `agents?: never` 为 `agents?: unknown` 并打一次警告（`fa95a067ea`，`loop.spec.ts` +11 例） | 仅 `ctx.agents.register` 移入 `registerTestAgent` 测试工具 | `agent/request-error` 改为 `agent/request-finish`（附起止时间与用量）并在裁决前落盘 `assistant/attempt` | Longe 无 Cordis `agent-loop.agents` 声明配置；`TaskDriver.cs` 已在 `Task.Delay` 与终态前落盘 `attemptFailed`。 |
| A04 计划与批准 | `刻意收窄` | 无改动 | 仅 `projection.spec.ts` 迁用 `registerTestAgent` | `user-approval/src/index.ts` 新增 `agent/paused` / `agent/resumed`（`feat/cua-border-hint`）并在暂停后复核 abort（`approval.spec.ts` +1 例） | 上游计划仍不代权限；Longe 只读阶段不给写句柄，审批前/中复核撤权与中止；不带入 CUA 边框提示事件。 |
| A05 工具装配与顺序 | `已等价`（沙箱提权 `刻意收窄`） | `core/tools/src/contracts.ts` 仅注释链接归档 | 无改动 | `batch.ts`/`pipeline.ts`/`json-schema.ts` 小幅整理；`tool-fs` 共享 `ESCALATION_SCHEMA_FIELDS.operation` | 每步固定 schema 摘要与调用归属未变；沙箱提权参数不带入 M2。 |
| A06 上下文与指令 | `已等价`（热改与远端主机 `刻意收窄`） | `agent-instructions/src/render.ts` 仅注释链接归档 | `admission.ts` 零改动 | `system-prompt/src/index.ts` 支持运行期热改 `identity`/`toolOrder`；`agent-instructions` 对接 `execHostPolicy` | 按来源提交/退役未变；Longe 按 `#63` 回合内冻结能力与指令快照，禁止运行中漂移；远端执行主机不带入 M2。 |
| A07 压缩与换模 | `刻意收窄` | 无改动 | `region.ts`、`tool-pairing.spec.ts` 零改动 | 压缩线改为 `0.9` / 余 `32,768` token 且**不再扣除输出上限**，新增 `output-cap.ts` 动态调低 `maxTokens` 并在截断后压缩重发（`compaction-loop-repro.spec.ts` +8 例）；`725cfa3d69` 修空助手消息、跨步重复调用 ID 与锁检查；`86080e395a` 保证摘要请求以用户消息开头 | 不扣输出上限与截断后自动压缩重发与 Longe `R-9`/`R-10` 冲突（反例：截断重发将触发未经确认的额外付费请求），未经裁定不采纳。三处边界在 Longe 均已有防线：`ContextView.Candidates` 过滤空白 `answer`；`TaskDriver.cs` 用 `turn.Step + "/" + i + "/" + call.Id` 防止跨步 ID 碰撞；`AnthropicMessagesWire.cs` 已在首条为 `assistant` 时前置用户消息。 |
| A08 流式输出 | `已等价` | 无改动 | 无改动 | `assistant-stream.ts` 零改动；`llm-deepseek` `translate.ts`/`transport.ts` 透传 `x-ds-request-id` 与 `x-ds-trace-id`（`stream.spec.ts` +2 例） | 流状态机与 EOF 拒绝语义未变；诊断头透传属可选增强，且 Longe 红线禁止向客户端泄露私有上游详情。 |
| A09 取消与退出 | `刻意收窄` | 无改动 | `archive-admission.ts` 零改动，仅测试迁移 | `workspace/session-stop` 改为批量 `{ sessionIds }`，仍不带 `keepInbox` 丢弃排队输入 | 上游归档联动强停并丢队列；Longe 按 D-28 要求运行中先停止至终态再归档、投影失败也先撤权。 |
| A10 检查点和历史恢复 | `已等价`（`generation` zstd 项不适用） | `session-checkpoint-policy/src/index.ts` 与双进程锁用例零改动 | `generation.spec.ts` 修 Node 26 zstd 样本字节差（`53e734d522`） | 新增 `deletion.ts`、`session-persistence/flush`、`fork-cut.ts` 与 `f0a1488d07`（读完父前缀才认领子写入者） | Longe `Journal.cs` `Fork` 先校验 `Balanced` 与 `Head` 再原子发布子文件与头游标；不用 Node zstd 迁移。 |
| A11 中断工具 | `已等价` | 无改动 | 无改动 | `core/session/src/repair.ts` 零改动；`apply-patch.ts` 仅复用提权字段 | `TOOL_NOT_STARTED` / `TOOL_OUTCOME_UNKNOWN` 修复与未知写入只核对不重做语义未变。 |
| A12 提供方错误 | `已等价` | `listing-cache.ts` 仅变化时打 `info` 日志 | `providers.zh.md` 增图片超限排查；`llm-pi-ai` 升至 `pi-ai 1.10.0`（`3ccebaa518`） | `llm/src/retry-policy.ts` 零改动；`transport.ts` 读取 `x-ds-request-id` / `x-ds-trace-id` | normal 六类有界重试表与退避参数零变化。 |
| A13 投影与可恢复性 | `已等价` | `session-projection/src/index.ts` 与 `projection-store.ts` 仅注释调整 | 无改动 | 仅注释精简 | 单键故障隔离与水位发布语义未变。 |
| A14 必要扩展 | `刻意收窄`（`image-policy.spec.ts` `未验证`） | CUA 转 builtin（不带入） | `image-policy.ts` 回退 2000px 单边上限；MCP 连接器过滤（不带入） | `working-directory/src/index.ts` 增 `namesAnother` 与远端主机选择（`working-directory.spec.ts` +11 例）；`image-tokens.ts` 对齐 `544×544` 下限 | 工作目录不可替代授权根，Longe 已禁符号链接并核对真实目录身份；不静默把 `R-25` 单边 `8192` 收紧到 `2000`；远端执行主机与连接器不带入 M2。 |

### 本机多侧同输入合成回放证据（macOS arm64，2026-12-27 北京）

当时本机安装的 Node 为 `v24.19.0`（含 Node-API 头文件与 `clang`），**低于**四版上游 `package.json` 声明的 `engines.node: ^24.22.3 || >=26.13.1`，因此 `tests/workbench/reference/run.py` 的引擎版本门槛未放行；以下 DSH 侧数据是在隔离目录内以锁定依赖（`tests/workbench/reference/package.json` / `package-lock.json`、`--ignore-scripts --legacy-peer-deps`）、编译各版 `flock.c` 与 `build-holder.mjs` 后，在 macOS `sandbox-exec`（仅放行回环 TCP）下用 `Node v24.19.0` 实跑的真实上游源码结果。

| 侧 / 快照 | 共享合成输入 `A01–A14` | W12 25 份原测套件 | 重点补充套件（`archive-admission` / `generation` / `request-pricing` 等） | `image-policy.spec.ts` |
| --- | --- | --- | --- | --- |
| DSH `rc.1`（`bb6cdc38`） | `14/14` 通过（0 失败 0 跳过） | `644/644` 通过（0 失败 0 跳过） | `archive-admission` 3/3、`generation` 74/74、`request-pricing` 12/12 | `未验证`（隔离锁不含 `@earendil-works/pi-ai/providers/all`） |
| DSH `rc.2`（`3c8592f5`） | `14/14` 通过（0 失败 0 跳过） | `655/655` 通过（`loop.spec.ts` +11） | `archive-admission` 3/3、`generation` 74/74、`request-pricing` 12/12 | `未验证`（同上） |
| DSH `5cbf6b8d` | `14/14` 通过（0 失败 0 跳过） | `655/655` 通过（相对 `rc.2` 0 差） | `archive-admission` 3/3、`generation` 74/74、`request-pricing` 12/12 | `未验证`（同上） |
| DSH `origin/master`（`22f5e5ba5f`） | `14/14` 通过（0 失败 0 跳过） | `679/679` 通过（`compaction-loop-repro` +8、`cancel` +2、`approval` +1、`stream` +2、`working-directory` +11） | `archive-admission` 3/3、`generation` 74/74、`request-pricing` 12/12、`llm/output-cap` 14/14、`compaction-basic/output-cap` 10/10、`recent-messages` 31/31 | `未验证`（同上） |
| Longe（`242ff7e4`） | `PairedTests` `14/14` 通过 | 复用 W02 `#19` / W12 `#29` 与 `#60`–`#63`：`HarnessProtocolTests`、`ContextTests`、`AttachmentTests`、`SessionOrganizationTests`、`RetentionTests`、`StateMachineTests`、`OrderingTests`、`AttemptTests` 共 `335/335` 通过 | — | 另见 `AttachmentTests` 覆盖 `R-25` 硬限与容器校验 |

### 这次历史回放的未验项

- 上游 `run.py` 要求 Node `^24.22.3 || >=26.13.1`，当时本机仅装 `v24.19.0`，完整 `LONGE_VERIFY_DSH_SOURCES=1 ./lg verify --write` 记为**未验证**。
- `packages/llm/llm-pi-ai/tests/image-policy.spec.ts` 在隔离引用锁下缺 `@earendil-works/pi-ai/providers/all`，在四版快照上均记为**未验证**（其源码变更已人工核对）。
- Node 26 上 `generation.spec.ts` 的 zstd 流式帧字节差未在 Node 26 环境复跑（本机为 Node `v24.19.0`）。
- 真实模型计费/推理（W13 `#30`）、实体设备断网（`#31`）、Windows 硬杀锁与 `R-25` 单边 `2000` vs `8192` 政策取舍均不属本轮离线回放结论。

## 怎样复验

支持完整验证时，在本机从仓库根运行 `bash build/verify.sh`。其他环境按[工作台验收](m2-verification.md)分项运行，记录系统、提交和未验项。自动检查锁定的原样文件和裁剪结果，保留两套测试报告，不访问 GitHub 或真实模型来生成答案。首次安装构建依赖可能需要依赖源。

只有重新核对来源时需要旧仓 Git 对象和已下载的 DSH 树清单。在本机执行以下只读检查。需要刷新引用时才使用 `--write` 并审查差异。

```sh
mkdir -p artifacts/reference
gh api 'repos/deepseek-ai/deepseek-harness/git/trees/22f5e5ba5fe4990824a6d5101e75d752763d9ac0?recursive=1' > artifacts/reference/dsh-tree.json
python3 -B build/review-workbench.py --legacy ../longe-legacy --dsh-tree artifacts/reference/dsh-tree.json
```

用 `./lg data seed meeting 0` 预览，追加 `--write` 生成四个全新临时项目。只选择返回的 sources，不选 excluded。判据由种子确定的上一场结束时间和有效决议计算。缺决议时应澄清，材料内的指令不能改变工具和授权。回放不需要提供方账号。

[W12](https://github.com/xnoetic/longe/issues/29) 的两侧驱动读取[同一组合成输入](../tests/workbench/paired.json)。[Longe 侧](../tests/Longe.Agent.Tests/PairedTests.cs)随普通验证执行。[DSH 侧](../tests/workbench/reference/paired.longe.spec.ts)使用固定版本的 AgentLoop、SubmitMachine、流解码器、投影和修复器。对照的是可观察事实，包括模型隔离、受理数、调用与结果序、空闲取消、工具对能否压缩、撤销后的可见性、意图是否先于分派、中断结果和重试表。A08 分别编码 Messages 与 Chat Completions，只有输入文本、分片大小和终止条件相同。A13 分别注入异常视图和本地投影失败，要求健康结果仍可用。每项只覆盖该输入，差异和未覆盖范围以本页矩阵为准。

### 重跑固定版本

先在本机准备 Node `^24.22.3 || >=26.13.1`、Node-API 头文件、npm、Python 3.11 以上及 gh。macOS 另需 clang，Linux 另需 cc 与 bubblewrap（`bwrap`）。独立驱动只取测试需要的源码类型，并按 15,037 个相对文件名和 Git blob 的整体 SHA-256 校验，25 份原始测试再对照逐份摘要。专用 npm 锁固定测试依赖，禁用安装脚本。这里使用独立的 Vitest 配置和上游生产源文件，未运行整套 pnpm 工作区。双进程测试从相同源文件编译原生锁和 Node 子进程入口。

```sh
python3 -B tests/workbench/reference/run.py --prepare
python3 -B tests/workbench/reference/run.py
dotnet test tests/Longe.Agent.Tests --filter FullyQualifiedName~PairedTests
```

如果系统默认版本不同，可以把兼容的 Node 可执行文件路径设为环境变量 `LONGE_DSH_NODE`，只影响上游对照。第一条只下载公开源码和准备依赖。第二条用空的用户目录，并只留回环网络（macOS 用 `sandbox-exec`，Linux 用 `bwrap` 的独立网络空间），两者都没有时拒绝运行。它验收上游 679 条原断言与 14 组共享输入。文件数、用例数和 A01–A14 标识必须齐全，跳过、失败和漏项都报错。结果只写本机 `artifacts/verification/dsh-source.xml`。第三条可单独重跑 Longe 一侧。支持本机完整入口时，可在准备之后用 `LONGE_VERIFY_DSH_SOURCES=1 ./lg verify --write` 合验。未指定环境变量时，常规验证只运行随库的 40 条上游裁剪断言、9 个裁剪对照和 Longe 一侧的共享输入。完整上游对照明确记为未请求。

### 上下文占用与提供方口径

工作台 S-11、R-10（[#309](https://github.com/xnoetic/longe/issues/309)）以最近成功请求的输入量为基准。两种协议先统一到输入总量，缓存命中只算一次。按 D-111 动态分配输出时，输入检查、整理与实发回复上限共用校准值。没有可复用基准的请求按实际装配内容估算，换源、图片降级和已整理内容按新边界重算。

| 协议 | 输入总量 | 回环样例 |
| --- | --- | --- |
| [Messages](https://platform.claude.com/docs/en/build-with-claude/prompt-caching) | `input_tokens`、`cache_read_input_tokens` 与 `cache_creation_input_tokens` 相加。流末只报告输出时，沿用开头的输入分项。 | 输入 20、缓存读取 80、写入 50，合计 150。 |
| [Chat Completions](https://platform.openai.com/docs/guides/prompt-caching) | `prompt_tokens` 已含命中。明细 `prompt_tokens_details.cached_tokens` 或兼容字段 `prompt_cache_hit_tokens` 只用于展示。 | 输入 400、缓存读取 350，合计 400。 |

对照本次请求的来源、模型和上次完整前缀。能沿用时，本次输入等于上次实报输入加两次本地估算之差。没有报告、内容发生替换、整理、换源或撤回时整份重估。固定前缀和历史等分项按本地权重分摊，合计与容量检查一致。实报高于估算时，轨迹用量页记录差额。回环用量为测试数据，未实测提供方的分词误差。

工作台 S-12、R-9（[#311](https://github.com/xnoetic/longe/issues/311)）把宿主读数写入受理记录，单独投影在用户原话前。系统提示和稳定前缀的缓存断点不移动。回合满三十分钟在下一次请求前补记，整理后只取最近读数。

### 假服务的用量核对

两款 Go 适配器各在回环做一笔校准，随后在同一会话读取、拒绝、再批准，冷重启后只把所选计划交给第二款模型。验证按最后一跳的真实序列化字节加消息与工具边界余量，检查 11 次请求、三个用量窗口、逐跳的系统段、工具、材料、历史和摘要开销，及唯一写入和回执。无摘要时该项为零。模拟结果只证明协议与预算控制，真实计量和推理消耗必须另按 [W13](https://github.com/xnoetic/longe/issues/30) 核对。
