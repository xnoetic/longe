# 协作底座：规则

M9 · [词表](01-glossary.md) · [场景](02-scenarios.md) · [验收](06-acceptance.md) · [待裁定](open-questions.md) · [进度](progress.md)

标记「要形式化」的规则必须先在 `formal/` 建立 Lean 模型、证完性质并生成确定性向量，再由真实实现回放对拍。

## CR-1 租约代次互斥与发布点复核（要形式化 · #71）

同一写入范围同一时刻至多有一个有效持有者。领取、到期重领与受控接手必须严格递增 `LeaseEpoch`；续约与交还仅限当前持有者凭当前代次执行。所有写入在发布点（临界区内提交前）再次核对持有者与当前 `LeaseEpoch`，旧代次迟到写入一律拒收。单文件写入与工作台 [R-7](../workbench/03-rules.md)、[D-25](../decisions.md) 共用同一占用锁目录与 `.pending` / `.proof` 凭据，不另建第二把发布锁；存在无有效回执的 `.pending` 占用时冻结目标，有匹配 `.proof` 回执时凭回执释放。

## CR-2 幂等重放与同号异参拒收（要形式化 · #71）

写入操作携带稳定 `OperationId` 与参数摘要 `ArgsDigest`。若该操作号已落权威结果且参数摘要相同，返回原回执（不重执行副作用）；若参数摘要不同，直接拒收冲突。回复丢失后只能按原操作号查回执，不换号重发；外部端不支持幂等或查询时停在 `unknown` 待核对，不宣称全局 exactly-once。

## CR-3 独立资源并行无全局锁（要形式化 · #71）

锁粒度为单个写入范围键（`<scopeKey>.lease.lock` 与 `<scopeKey>.pending`）。互不冲突的资源范围互不阻塞，可并行领取、续约、写入与释放。

## CR-4 中断终态不变与受控接手（要形式化 · #71）

原任务因崩溃、停止或中断进入终态（[R-3](../workbench/03-rules.md)）后永不重开或改写终态。跨执行者或跨模型接手同一工作项必须发起新请求、开新任务、重新冻结 `#63` 能力快照并重取授权；无合法交接引用或新授权时拒绝接手并保留可查状态。

## CR-5 跨角色预算原子预留、实结一次与未知用量人工结案（要形式化 · #71）

在既有 `GoLedger`（`meter.json` / `meter.lock`）上扩展跨角色行，不造第二套账本。整轮内发往任意提供方的每次请求均须在同一互斥锁内先原子比较余额并写 `pending` 预留，然后才准发出。收到精确回执仅结案一次（重复同回执幂等重放，异回执拒收冲突）。失败无用量、超时、崩溃、换代或重启时进入或保持 `unknown`，预留请求数与 token 数不得静默释放或当成可用余额；仅有两类合法出口：凭迟到精确回执结案，或按 [D-26](../decisions.md) 由所有者逐条确认按预留额计入（`assumed`，不归零）。可信未发生（有未发出证明）的 `pending` 尝试方可释放。

## CR-6 预算单位与看门狗缺席保守默认值（待裁定暂行 · #71、#72）

`#66` 待裁定 3（预算单位）尚未由所有者终局裁定时，代码采用可配置的保守安全默认：**确定性请求次数 + token 上限**（每家提供方均可精确核算，不依赖未经证实的单价）。`#72` 看门狗退出期间策略尚未终局裁定时，采用 **fail-closed** 默认：`watchdogOk = false` 时预算门禁拒绝新增付费预留，直到看门狗恢复健康。两项均已登记于[待裁定事项](open-questions.md)。

## CR-7 最小六角色与盲测隔离不可合并（要形式化 · #67）

首期最小角色为 `executor`、`informedReviewer`、`blindTester`、`supervisor`、`deterministicVerifier`、`humanApprover`，外加只读影子 `shadow`。`informedReviewer` 可读 diff 与 issue 结论，`blindTester` 严禁读取 issue 结论、作者日志、diff、持久记忆与历史会话。禁止将 `informedReviewer` 与 `blindTester` 合并，也禁止将 `executor` 与 `humanApprover` 或 `deterministicVerifier` 合并。

## CR-8 可执行宪章受信确认与 fail-closed 门禁（要形式化 · #67、D-70）

受版本控制的宪章声明须在受信界面由所有者明确确认并绑定 SHA-256 内容摘要后才生效；摘要变更、改宪章、扩大权限或过期均须重新确认。按 [D-70](../decisions.md) 第二点，宪章门禁与钩子严格区分：门禁评估发生任何错误、异常、格式损坏或超时，一律返回拒绝，不熔断、不降级放行。

## CR-9 职责分离硬约束（要形式化 · #67）

执行者不得自批（`approve` 恒拒，自批恒拒）；监督者不得越权写候选、发布或修改验收策略（仅可暂停与建议）；影子不得发布、写入、审批或修改验收策略；审批与发布必须具备有效证据；只有 `deterministicVerifier` 可产出确定性验收结论，只有 `humanApprover` 可作出人类采纳决定。

## CR-10 材料、技能与图谱边永不授权（要形式化 · #67）

App/项目元数据、任务正文、Agent 产出的技能、知识图谱边及项目说明文件（[R-5](../workbench/03-rules.md)、[D-23](../decisions.md)）均只是非授权材料，永不构成权限来源。即使某 App 声明某种数据类型，未授权对象、跨 App 读取、向模型外发与写入仍分别独立校验、分别拒收；M9 首期以合成替身验证跨 App 数据授权边界。

## CR-11 冻结验收策略防篡改与远端发布禁用（要形式化 · #67）

验收策略与夹具摘要按候选摘要冻结。执行者、影子、监督者、盲测体验与知情评审均不得修改同轮验收策略或验收夹具；策略或夹具摘要被篡改时门禁一律拒收。变更验收依据须独立审阅、所有者同意并生成新基线。采纳结论与向远端发布是两件事；首期禁用一切远端发布、自动合并、公网委托、收费或自动扩权。

## CR-12 交接引用契约（#71）

`HandoffRef` 仅引用 `#64` `checkpointId`、归属 `Turn`（`TaskId`）、来源修订、权限版本与未决操作列表，不承载自由文本摘要。缺少合法检查点或权限版本时暂停交接并保留可查状态。

## 规则与形式化模型映射

| 规则 | Lean 模型 | C# 决策实现 |
| --- | --- | --- |
| CR-1、CR-2、CR-3、CR-4 | `formal/Formal/WorkOwnership.lean` | `WorkOwnershipDecisions`（`WorkItemOwnership.cs`） |
| CR-5、CR-6 | `formal/Formal/WorkOwnership.lean` | `CrossRoleBudgetDecisions`（`CrossRoleBudgetLedger.cs`） |
| CR-7、CR-8、CR-9、CR-10、CR-11 | `formal/Formal/CharterGate.lean` | `CharterGateDecisions`（`ExecutableCharterGate.cs`） |
