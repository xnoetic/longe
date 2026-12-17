状态：fixed（issue [#1049](https://github.com/xnoetic/longe/issues/1049)、[#1047](https://github.com/xnoetic/longe/issues/1047)；回归测试 `Longe.Novel.Production.Tests.NovelBatchStateActionTests`、`Longe.Novel.Tools.Tests.NovelAgentAuthorityTests`、`Longe.Novel.Web.Tests.NovelWebRoutesTests`；形式化 `LongeFormal/Novel/AgentAuthority.lean`）

# novel-agent-authority —— agent 可以取消批次，且能用落后快照编译上下文（#1049 / #1047）

## Severity
Medium（两处都是「模型能越过作者权威」的越权，而不是崩溃）：
- #1049：`novel_batch_cancel` 是模型可见工具，而 `CancelBatchAsync` 只校验 scope/actor 归属、
  不校验 actor 种类，于是 agent 一次工具调用就能把作者批准过的批次推到终态 Cancelled，
  并为冻结的任务清单发出 durable abort；此时作者无从恢复，只能重新立项。
- #1047：agent 用旧快照编译上下文不会被拒，产出的包读集钉在旧修订上；只要包依赖的文档
  已在 head 上前进，后续 `novel_commit` 必然被读集 CAS 拒绝——一次模型起草与一段草稿白花，
  且失败信息指向「冲突」而不是「基线过期」，模型倾向于反复重试同一份旧快照。

## Source location
- `src/Longe.Novel.Production.Local/NovelProductionService.cs`
  - `CancelBatchAsync`（约 639 行）：修复前方法体第一句是 `ReadStateForActionAsync`，
    actor 只用于 `NovelCaller` 的归属判定（`caller.Scope`/`caller.Actor`），没有
    `RequireHuman`。修复点是在方法体最前面插入
    `caller.RequireHuman(nameof(CancelBatchAsync));`，使拒绝发生在任何读、回执写、
    状态 CAS 与 durable abort 之前。
- `src/Longe.Novel.Production/NovelShared.cs`
  - `NovelCaller.RequireHuman`（26 行）：非 `NovelActorKind.Human` 抛
    `NovelException(NovelErrorCodes.Forbidden, …)`。
- `src/Longe.Novel.Tools/NovelWorkflowTools.cs`
  - `RegisterWorkflow`：修复前注册 `novel_batch_cancel`（原第 42 行）。修复后该行删除，
    `novel_batch_pause` 保留（暂停可恢复，属于模型可以采取的降级动作）。
- `src/Longe.Novel.Tools/NovelToolsPlugin.cs`
  - `Apply` 的 `novel_context` 注册：修复前直接
    `Require<INovelContextService>(context).CompileAsync(r, s, a, ct)`。
  - 新增 `RequireAgentFreshSnapshotAsync`：`NovelActorKind.Agent` 时读取分支 head 快照，
    请求快照的分支修订或任一被钉住的文档修订落后即抛
    `NovelErrorCodes.StaleRevision`，提示先用 `novel_snapshot` 重新取基线。
    覆盖是否完整（`NovelContextPack.Staleness.IsCurrent`）不参与判定。

## Defect

### A. 取消的 actor 门（#1049）

工具调用永远以 `NovelActor(NovelActorKind.Agent, "session:…")` 构造 actor
（`NovelToolFunction.InvokeCoreAsync`），批量引擎则用 `NovelTaskActor.ForTask(...)`。
`BatchStateMachine.CanAct` 只回答「这个状态能不能取消」，不回答「谁能取消」，
所以修复前 `novel_batch_cancel` 在 Running/Paused/Blocked 上全部可成功：
状态落 Cancelled、写一条 `production.operation` 回执、对冻结任务清单逐个
`AbortAsync`。恢复定理的对称性被破坏：Pause 让作者可以继续，
Cancel 是不可逆终态，却不需要作者。

### B. agent 旧快照上下文（#1047）

`NovelContextCompiler` 只把过期表达成 `NovelContextPack.Staleness`：
`IsCurrent = 修订一致 && 覆盖完整`。它既拒绝不了调用，也区分不了
「包过期」与「覆盖有缺口」——后者是常态（未派生/未索引），必须照常返回并显式呈现。
于是 agent 拿到一个 `IsCurrent = false` 的包时无法判断这是「该重新取快照」
还是「索引还没建好」。

## Lean model / counterexample
`LongeFormal/Novel/AgentAuthority.lean`（A 段取消 actor 门 + 工具面，B 段快照新鲜度门）。

- 修复前反例（`decide`，即修复前规则下的最小反例）：
  - `(legacyCancel .agent .running ["task-1"] "cancel-1").state = .cancelled`，
    `records = ["cancel-1"]`，`aborts = ["task-1"]` —— agent 取消 Running 批次「成功」。
  - `.cancelBatch ∈ legacyModelTools` —— 该能力确实是模型可见的。
  - `legacyContext ⟨r5, 覆盖完整⟩ .agent ⟨r4⟩ = .compiled true` ——
    agent 用落后快照编译成功。
- GREEN（回归定理）：
  - `non_human_cancel_leaves_no_trace`：任意非 Human actor、任意状态、任意任务清单，
    终态不变、无记录、无 abort（拒绝发生在任何写入之前）。
  - `author_cancel_reaches_terminal` / `author_cancel_freezes_receipt_and_tasks`：
    作者在可取消状态上照常到 Cancelled，且冻结的正是本次请求回执与既有任务清单。
  - `author_cancel_terminal_is_noop`：终态上的作者取消不改变任何东西——
    actor 门只减 actor，不改变 `CanAct` 允许的状态集（不放宽、不收紧）。
  - `cancel_not_model_visible` / `pause_remains_model_visible` /
    `legacy_exposed_cancel`：工具面修复前后差异被钉住。
  - `restored_cancel_tool_would_still_be_refused`：即使取消工具被误恢复，
    模型调用仍以 Agent 身份被门拒绝（工具面与领域门互为兜底）。
  - `agent_stale_context_rejected` / `agent_current_context_compiles` /
    `agent_rejection_iff_stale`：拒绝的唯一判据就是「快照落后」，没有隐藏的第二条件。
  - `incomplete_coverage_is_not_staleness`：当前快照 + 覆盖不完整照常编译
    （这就是不能用 `IsCurrent` 做判定的原因）。
  - `author_context_never_rejected` / `system_context_never_rejected`：
    人类历史修订查询与 Task 身份的系统路径不受影响。
  - `gate_rejects_every_doomed_pack`：core 读集 CAS 是依赖级的（无关文档变化不阻塞）；
    在修订单调假设下，凡是包依赖的文档已前进（提交注定被 CAS 拒绝）的请求，门都在编译前拒绝。
  - `gate_stricter_than_read_set_cas`：门按分支修订判定，比依赖级 CAS 更保守——分支修订
    前进而依赖文档未变时（例如新建了一篇无关文档），提交本可通过，门仍要求重读快照。
    这是一次额外读取的代价，不改变 core 接受哪些提交。
  - `reread_snapshot_passes` / `stale_request_never_compiles`：重新读取快照后门必然放行；
    落后的请求不产出任何编译结果。
  - 审核更正（Lead，2026-10-31）：初版用 head 级读集比对（`headLevelReadSetAccepts := ¬behind`）
    抽象 core 并据此声称「提前拒绝不放宽也不收紧可提交集合」。这与 `ValidateReadSetAndBase`
    的依赖级规则不符（N01 明确禁止仅以整书 head 不同无差别拒绝），属于建模失真；
    已改为依赖级 `readSetAccepts`，并把「更保守」作为显式定理记下。

## Reproduction
- `scripts/run-tests.sh Longe.Novel.Production.Tests`：
  `Agent_cancel_is_forbidden_and_leaves_no_record_state_or_abort`（RED 于修复前：
  agent 取消返回成功、状态变 Cancelled、多出一条 `production.operation` 记录、
  出现 `user-cancel` abort）、
  `Agent_cancel_is_forbidden_even_when_the_state_machine_allows_cancel`（Paused 这一
  `CanAct` 允许取消的状态上依然必须 Forbidden），随后作者取消照常成功。
- `scripts/run-tests.sh Longe.Novel.Tools.Tests`：
  `Cancel_is_not_a_model_visible_tool_but_pause_is`、
  `Agent_context_call_with_a_stale_snapshot_is_rejected_before_compiling`（RED 于修复前：
  编译被调用且返回包；领域码必须是 `novel/stale-revision`，且编译器调用计数为 0）、
  `Agent_context_call_with_a_current_snapshot_compiles`、
  `Agent_context_call_with_incomplete_coverage_is_not_rejected`。
- `scripts/run-tests.sh Longe.Novel.Web.Tests`：作者侧回归钉子——
  `batch-cancel` 路由仍到达领域并成功（探针断言 `NovelCaller` 是 Human）、
  作者用旧快照查询历史上下文仍然编译成功（200，编译器被调用一次）。

## Fix
- `CancelBatchAsync` 第一行 `caller.RequireHuman(nameof(CancelBatchAsync))`；
  `novel_batch_cancel` 从工具注册表删除（`novel_batch_pause` 保留）。
- `novel_context` 在 `CompileAsync` 之前过 `RequireAgentFreshSnapshotAsync`；
  判定只用修订向量（分支修订 + 每个被钉住的文档修订），不看 `IsCurrent`；
  非 Agent actor 直接放行。
- 文档与 persona：`site/pages/novel.md` 与
  `extensions/longe-bundle-novel/profile/novel.patch.yml` 说明「取消只归作者、
  模型只能暂停」「快照落后要先重新读取 `novel_snapshot`」。

## Residual / not covered
- 本门只覆盖「请求快照修订落后于分支 head」。作者基线指针（Canon/Intent）的
  重钉不在判定内：那类变化由 commit 的基线检查单独拒绝，语义上是「基线不是同一个」
  而不是「快照过期」，混进来会把两种失败压成一个错误码。
- 覆盖缺口（未派生/未索引）刻意不拒绝：缺口是包的内容，不是请求的错；
  拒绝它会让冷启动阶段完全无法取上下文。
- 历史修订查询（作者）与批量引擎的固定快照编译都刻意放行：前者是作者显式请求，
  后者由批次批准时钉住的快照决定；若将来允许引擎在快照过期后继续写稿，
  需要的是批次级重新对齐（已有 `repinned_baseline_rejects` 一族），不是这里的门。
