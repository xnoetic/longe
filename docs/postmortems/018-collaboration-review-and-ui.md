# 018 - 协作模式可切本机 Agent 绕过工具剥离、路径租约未接通及界面违背视觉规范

日期：2027-01-02 | 来源：#232 / #233 复核 | 模块：Agent 工作台 | 相关规则：CR-30、CR-32、CR-35、CR-37、CR-39

## 现象

1. Lead 会话在工作台切换为本机 Agent（如 `agent:codex`）或其他执行者后仍可提交，直接绕过五项协调工具剥离。
2. 真实 `AgentDesk` 运行时中，同目录非重叠路径租约并行派发全部被拒；子线程首次启动失败后发起 `follow_up` 会误按已建会话读取而报错或绕过总预算上限。
3. 协作编排弹窗将里程碑编号、`#68` 议题号与工程术语直接暴露在界面，且存在三层卡片套娃、五个空桶铺满视口、受信配置窗不回填已有设置、`.ownerChoice` 缺失样式及工作树选择暴露原生单选控件等问题；无阵型直接宿主验收被错标为 `relay`。

## 原因

- `AgentDesk.Submit` 仅在 `executor == "longe"` 时计算 `leadMode`，未拦截已配置 Lead 会话切换 `LocalAgent` 或其他执行者。
- `LeadLegionDesk.GetOrCreateLead` 构造 `LeadCoordinatorService` 时未传入 `WorkItemOwnership` 与注入时钟，`LaunchLeadChildTurnLocked` 仅以 `Revision == 0` 判断子会话是否落盘，且 `FollowUp` 未对 `FailLaunch` 退还过的预算重新核对扣减。
- `LegionSquadService` 内存字典仅按裸 `squadId` 键存，`LegionState` 将缺失 `Formation` 的验收回执默认回退为 `Relay` 且未透出受保护修改路径。
- 前端未复用宿主自研控件体系（`picker` / `.ownerChoices`），并直接将规范原文与空分组铺进多层边框容器。

## 修法

- 在 `AgentDesk.Submit` 拒绝 Lead 会话使用 `LocalAgent` 或非 `longe` 执行者（`LEAD_EXECUTOR_UNSUPPORTED`）；为 `AgentDesk` 接通共用 `effects` 目录的 `WorkItemOwnership` 与注入时钟。
- `LaunchLeadChildTurnLocked` 改为按 `log.Occupied(id)` 判定读写子会话；`LeadChildRef` 增加 `BudgetReleased` 标记，`FollowUp` 重启前重新校验并扣回预算。
- `LegionSquadService` 按 `(projectRoot, squadId)` 隔离内存编制；`LegionSettlementReport` 保留可空 `Formation` 并透出 `TouchedProtectedPaths` 与 `CandidateCommitSha`；移除 `RevRoleBoundaryNote` 中的 `#68`。
- 按 `DESIGN.md` 宣纸清琉令牌重构协作弹窗与宿主受信表单：扁平发丝分隔、空态引导、按需折叠边界说明、可点击直达子会话、自动回填已保存配置，全部改用自研 `picker` 与 `.ownerChoices` 控件，并重签工作台开发包。

## 防再犯

- `tests/Longe.Agent.Tests/LeadCoordinatorTests.cs` 新增 `CA38_LeadSessionRejectsLocalAgentAndNonLongeExecutor`、`CA40_LiveDeskWiresWorkItemOwnershipForDisjointLeaseParallelWrites`、`CA41_FollowUpAfterPreCreateLaunchFailureCreatesChildAndReclaimsBudget`。
- `tests/Longe.Agent.Tests/LegionSquadTests.cs` 新增 `CA44_SquadsWithSameIdAcrossDifferentProjectsDoNotOverwriteEachOther`、`CA49_DirectVerifyReportLeavesFormationNullAndSurfacesTamperedPaths`。
- `tests/browser/lead-legion.test.mjs` 锁定无 `M9`/`#68` 文案泄露、无原生 `<select>`、自研控件回填与双主题窄宽视口无溢出。
