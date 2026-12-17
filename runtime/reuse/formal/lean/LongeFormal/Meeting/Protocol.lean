/-
# 会议模式（Meeting Mode）：投影折叠、工具守卫、重开纪要围栏、只读 Git 校验与材料来源谱系（#897–#904）

## 1. Corresponding C# Files & Member Anchors
- `src/Longe.Meeting.Contracts/MeetingProjectionModels.cs`
  - `MeetingProjectionView` / `MeetingProjectionState`：视图与折叠内部状态（`View`、`AgendaRounds`、`InDeliberation`）。
- `extensions/longe-plugin-meeting/MeetingProjectionFold.cs`
  - `Apply` / `ApplyAgenda` / `ApplyVote` / `ApplyResolution` / `ApplyOutput`：
    事件纯函数折叠——新议程按 id 归并既有议题轮次与决议并重置 `Approved = false`、`Phase = "agenda"`；
    议程票 `agree` 推进 `Phase = "deliberating"`；议题票（含已决议议题重投 reopen，§4.3 规则 4）
    清空 `Resolution`、追加轮次并置 `Phase = "deliberating"`；产出落地置 `Phase = "minutes"` 或 `"outputs"`。
- `extensions/longe-plugin-meeting/MeetingToolsPlugin.cs`
  - `MeetingFunctionBase.RequireCurrentMinutes`：要求 `view.Phase is "minutes" or "outputs"` 且存在 `minutes` 产出；
    修复前 `MeetingReviseFunction.InvokeCoreAsync` 与 `MeetingHandoffFunction.InvokeCoreAsync` 只查
    `view.Outputs.LastOrDefault(o => o.Kind == "minutes")`，导致会议通过 `meeting_agenda` 或 `meeting_vote`
    重开回到 `agenda`/`deliberating` 后仍能拿重开前的旧纪要直接写修订稿或续改提示词并越相跳到 `outputs`。
  - `MeetingOutputs.NormalizeOutputDir` / `MeetingOutputs.WriteNewFileAsync`：工作区相对路径规范化（拒绝绝对路径、
    `..`/`.`、`.git` 及其尾点/尾空格别名）与 `CreateIfAbsent` 递增后缀防覆盖写盘。
  - `MeetingAgendaFunction.InvokeCoreAsync`：首次登记锁定 `outputDir`，后续修订禁止删除已投票或已决议议题（§4.3 规则 5），
    材料 `sessionId` 禁止为空白或指向当前会议自身。
  - `MeetingVoteFunction.InvokeCoreAsync` / `MeetingVoteFunction.MapAnswer`：前置校验记录 `votedRevision`，
    等待答复期间释放门、提交时复核 `latest.Agenda.Revision == votedRevision` 拦截跨修订过期票；
    答案映射固定三选一（同意/不同意/发表看法），发表看法与纯自定义必填文本，取消不记票。
  - `MeetingResolveFunction.InvokeCoreAsync`：`passed` 要求末轮 `agree`、`rejected` 要求末轮 `disagree`、
    `deferred` 要求非空 `note`（§4.3 规则 2）。
  - `MeetingMinutesFunction.InvokeCoreAsync`：非提前散会（`adjourned = false`）要求议程已批准且全部议题已有决议。
- `extensions/longe-plugin-git-read/GitReadPlugin.cs`
  - `GitReadTools.ValidateRevision`：拒绝 `-` 开头（防 flag 注入）、`:`（防 `rev:path` 绕过路径边界）与空白字符。
- `src/Longe.Web.Client/SessionWritersRemoteFace.cs`
  - `TopLevelSummaryAsync`：沿 `SubagentOrigin.ParentSessionId` 上溯顶层会话；修复前循环耗尽 `depth` 后直接返回
    `summary`，若子会话 `depth` 失真或存在自环会把非顶层子会话漏进推荐列表；修复后要求返回前 `SubagentOrigin is null`。
- `web/packages/longe/client-meeting/src/client/VoteBar.tsx`
  - `selectMeetingVote`：仅匹配单问 `id == "meeting-vote"` 且 3 个选项的挂起提问，其余让位给通用提问卡。
- **历史**：`web/packages/longe/client-harness-facts/src/client/service.ts` 的
  `effectiveMode` 曾承担"目标未注册回落 classic、晚注册自动恢复"；该模式面已随事实层
  退役（M57 收口），当前同一职责由 `LongeFormal.WebUi.ModeSelection` 的
  `select`（未就绪 → `effective = CLASSIC`）与 `waiting_settles_on_target`（等待目标
  登记即激活）承担。§8 保留旧规则定义作为历史证据。
- `tests/Longe.Meeting.Tests/MeetingToolsTests.cs`
  - `Reopen_after_minutes_returns_phase_to_deliberating`
- `tests/Longe.Web.Client.Tests/SessionWritersRemoteFaceTests.cs`
  - `Writers_maps_request_paths_to_writing_sessions_and_filters_outsiders`

## 2. Modeling Assumptions
- 会议阶段建模为归纳类型 `Phase`（`studying` / `agenda` / `deliberating` / `minutes` / `outputs`），
  议题状态建模为 `ItemStatus`（`pending` / `deliberating` / `passed` / `rejected` / `deferred`）。
- 议题列表与产出列表建模为有限 `List`，按议题 `id : String` 唯一键查找与归并。
- `MeetingToolGate` 的每会话互斥门建模为两阶段状态转移：`meeting_vote` 在 `beginVote` 快照 `votedRevision`，
  在 `commitVote` 复核最新状态；其余工具为单步原子守卫 + 事件折叠。
- 文件系统存在性建模为谓词 `exists : String → Bool`，验证 `WriteNewFileAsync` 的候选名生成与首个未占用槽位选择。

## 3. What Is Abstracted Away
- JSON 序列化格式、UTF-8 流式解码与 Markdown 文本拼接排版细节。
- `SemaphoreSlim` 异步等待队列与 `AskUserQuestion` 通道传输细节。
- 物理文件系统的 POSIX/Windows 句柄级权限与 `Lstat` 符号链接系统调用。
-/

namespace LongeFormal.Meeting

-- ============================================================
-- 1. 领域词汇与投影折叠状态机（MeetingProjectionFold）
-- ============================================================

/-- 会议阶段（对应 `MeetingProjectionView.Phase`）。 -/
inductive Phase where
  | studying
  | agenda
  | deliberating
  | minutes
  | outputs
  deriving DecidableEq, Repr

/-- 议题状态（对应 `MeetingItemView.Status`）。 -/
inductive ItemStatus where
  | pending
  | deliberating
  | passed
  | rejected
  | deferred
  deriving DecidableEq, Repr

/-- 投票立场（对应 `MeetingProjectionFold.Stances`）。 -/
inductive Stance where
  | agree
  | disagree
  | comment
  deriving DecidableEq, Repr

/-- 决议结论（对应 `MeetingProjectionFold.Outcomes`）。 -/
inductive Outcome where
  | passed
  | rejected
  | deferred
  deriving DecidableEq, Repr

/-- 决议结论映射到议题状态。 -/
def Outcome.toItemStatus : Outcome → ItemStatus
  | .passed => .passed
  | .rejected => .rejected
  | .deferred => .deferred

/-- 产出类别（对应 `MeetingProjectionFold.OutputKinds`）。 -/
inductive OutputKind where
  | minutes
  | revised
  | handoff
  deriving DecidableEq, Repr

/-- 单轮投票记录。 -/
structure RoundView where
  motion : String
  stance : Stance
  text : Option String
  deriving DecidableEq, Repr

/-- 议题决议记录。 -/
structure ResolutionView where
  outcome : Outcome
  note : Option String
  deriving DecidableEq, Repr

/-- 议题视图（对应 `MeetingItemView`）。 -/
structure ItemView where
  id : String
  title : String
  source : String
  status : ItemStatus
  rounds : List RoundView
  resolution : Option ResolutionView
  deriving DecidableEq, Repr

/-- 议程提交中的单条议题规格。 -/
structure AgendaItemInput where
  id : String
  title : String
  source : String
  deriving DecidableEq, Repr

/-- 材料条目（含 #903 可选 `sessionId`）。 -/
structure MaterialData where
  ref : String
  title : String
  sessionId : Option String
  deriving DecidableEq, Repr

/-- 产出视图（对应 `MeetingOutputView`）。 -/
structure OutputView where
  kind : OutputKind
  path : String
  docRef : Option String
  text : Option String
  deriving DecidableEq, Repr

/-- 议程状态（对应 `MeetingAgendaView`）。 -/
structure AgendaView where
  revision : Nat
  approved : Bool
  deriving DecidableEq, Repr

/-- 投影视图（对应 `MeetingProjectionView`）。 -/
structure ProjectionView where
  title : String
  startedAt : Option Nat
  outputDir : Option String
  phase : Phase
  materials : List MaterialData
  agenda : AgendaView
  items : List ItemView
  outputs : List OutputView
  deriving DecidableEq, Repr

/-- 投影内部折叠状态（对应 `MeetingProjectionState`）。 -/
structure ProjectionState where
  view : ProjectionView
  agendaRounds : Nat
  inDeliberation : Bool
  deriving DecidableEq, Repr

/-- 初始空视图（对应 `MeetingProjectionView.Empty`）。 -/
def ProjectionView.empty : ProjectionView :=
  { title := ""
    startedAt := none
    outputDir := none
    phase := .studying
    materials := []
    agenda := { revision := 0, approved := false }
    items := []
    outputs := [] }

/-- 初始折叠状态（对应 `MeetingProjectionState.Empty`）。 -/
def ProjectionState.empty : ProjectionState :=
  { view := ProjectionView.empty
    agendaRounds := 0
    inDeliberation := false }

/-- 按议题 id 在列表中查找。 -/
def findItem? (items : List ItemView) (id : String) : Option ItemView :=
  items.find? (fun i => i.id == id)

/-- 议题列表是否存在指定 id。 -/
def hasItem (items : List ItemView) (id : String) : Bool :=
  items.any (fun i => i.id == id)

/-- 按议题 id 归并单条新议程项（对应 `ApplyAgenda` 的 `prior.TryGetValue` 分支）。 -/
def mergeAgendaItem (prior : List ItemView) (input : AgendaItemInput) : ItemView :=
  match findItem? prior input.id with
  | some kept => { kept with title := input.title, source := input.source }
  | none =>
      { id := input.id
        title := input.title
        source := input.source
        status := .pending
        rounds := []
        resolution := none }

/-- 折叠 `meeting/agenda` 事件（对应 `MeetingProjectionFold.ApplyAgenda`）。 -/
def applyAgenda
    (state : ProjectionState)
    (evtTime : Nat)
    (revision : Nat)
    (title : String)
    (outputDir : String)
    (materials : List MaterialData)
    (inputs : List AgendaItemInput) : ProjectionState :=
  let rev := max revision 1
  let merged := inputs.map (mergeAgendaItem state.view.items)
  let nextView : ProjectionView :=
    { state.view with
      title := title
      startedAt := state.view.startedAt <|> some evtTime
      outputDir := some outputDir
      phase := .agenda
      materials := materials
      agenda := { revision := rev, approved := false }
      items := merged }
  { view := nextView, agendaRounds := 0, inDeliberation := false }

/-- 对匹配的议题追加一轮投票并 reopen（清空 `resolution`，状态回 `deliberating`）。 -/
def reopenItemWithRound (item : ItemView) (round : RoundView) : ItemView :=
  { item with
    status := .deliberating
    resolution := none
    rounds := item.rounds ++ [round] }

/-- 折叠 `meeting/vote` 事件（对应 `MeetingProjectionFold.ApplyVote`）。 -/
def applyVote
    (state : ProjectionState)
    (target : String)
    (motion : String)
    (stance : Stance)
    (text : Option String) : ProjectionState :=
  let round : RoundView := { motion := motion, stance := stance, text := text }
  if target == "agenda" then
    let approved := decide (stance = .agree)
    let nextPhase := if approved then Phase.deliberating else Phase.agenda
    let nextView :=
      { state.view with
        agenda := { state.view.agenda with approved := approved }
        phase := nextPhase }
    { view := nextView
      agendaRounds := state.agendaRounds + 1
      inDeliberation := approved }
  else if hasItem state.view.items target then
    let nextItems := state.view.items.map (fun item =>
      if item.id == target then reopenItemWithRound item round else item)
    { view := { state.view with items := nextItems, phase := .deliberating }
      agendaRounds := state.agendaRounds
      inDeliberation := true }
  else
    state

/-- 折叠 `meeting/resolution` 事件（对应 `MeetingProjectionFold.ApplyResolution`）。 -/
def applyResolution
    (state : ProjectionState)
    (itemId : String)
    (outcome : Outcome)
    (note : Option String) : ProjectionState :=
  if hasItem state.view.items itemId then
    let nextItems := state.view.items.map (fun item =>
      if item.id == itemId then
        { item with
          status := outcome.toItemStatus
          resolution := some { outcome := outcome, note := note } }
      else item)
    { state with view := { state.view with items := nextItems } }
  else
    state

/-- 折叠 `meeting/output` 事件（对应 `MeetingProjectionFold.ApplyOutput`）。 -/
def applyOutput
    (state : ProjectionState)
    (kind : OutputKind)
    (path : String)
    (docRef : Option String)
    (text : Option String) : ProjectionState :=
  let nextPhase := match kind with
    | .minutes => Phase.minutes
    | .revised | .handoff => Phase.outputs
  let out : OutputView := { kind := kind, path := path, docRef := docRef, text := text }
  { view :=
      { state.view with
        outputs := state.view.outputs ++ [out]
        phase := nextPhase }
    agendaRounds := state.agendaRounds
    inDeliberation := false }

/-- 会议事件代数类型（对应 `MeetingEvents.All`）。 -/
inductive MeetingEvent where
  | agenda
      (evtTime : Nat)
      (revision : Nat)
      (title : String)
      (outputDir : String)
      (materials : List MaterialData)
      (items : List AgendaItemInput)
  | vote
      (target : String)
      (motion : String)
      (stance : Stance)
      (text : Option String)
  | resolution
      (itemId : String)
      (outcome : Outcome)
      (note : Option String)
  | output
      (kind : OutputKind)
      (path : String)
      (docRef : Option String)
      (text : Option String)
  deriving DecidableEq, Repr

/-- 单步事件折叠（对应 `MeetingProjectionFold.Apply`）。 -/
def applyEvent (state : ProjectionState) : MeetingEvent → ProjectionState
  | .agenda t rev title dir mats items => applyAgenda state t rev title dir mats items
  | .vote target motion stance text => applyVote state target motion stance text
  | .resolution itemId outcome note => applyResolution state itemId outcome note
  | .output kind path docRef text => applyOutput state kind path docRef text

/-- 事件序列折叠。 -/
def foldEvents (events : List MeetingEvent) : ProjectionState :=
  events.foldl applyEvent ProjectionState.empty

-- ============================================================
-- 2. 投影折叠核心不变式与定理
-- ============================================================

/-- 状态不变式：`inDeliberation` 恒等价于 `decide (view.phase = .deliberating)`。 -/
def PhaseDeliberationInvariant (s : ProjectionState) : Prop :=
  s.inDeliberation = decide (s.view.phase = .deliberating)

/-- GREEN：初始状态满足 `inDeliberation` 与 `phase = .deliberating` 等价不变式。 -/
theorem empty_satisfies_phaseDeliberationInvariant :
    PhaseDeliberationInvariant ProjectionState.empty := by
  rfl

/-- GREEN：任意单步事件折叠保持 `PhaseDeliberationInvariant`。 -/
theorem applyEvent_preserves_phaseDeliberationInvariant
    (s : ProjectionState) (e : MeetingEvent)
    (hInv : PhaseDeliberationInvariant s) :
    PhaseDeliberationInvariant (applyEvent s e) := by
  cases e with
  | agenda t rev title dir mats items =>
      rfl
  | vote target motion stance text =>
      simp only [applyEvent, applyVote]
      split
      · cases stance <;> rfl
      · split
        · rfl
        · exact hInv
  | resolution itemId outcome note =>
      simp only [applyEvent, applyResolution]
      split <;> exact hInv
  | output kind path docRef text =>
      cases kind <;> rfl

/-- GREEN：从初始状态折叠任意事件序列恒满足 `PhaseDeliberationInvariant`。 -/
theorem foldEvents_satisfies_phaseDeliberationInvariant (events : List MeetingEvent) :
    PhaseDeliberationInvariant (foldEvents events) := by
  unfold foldEvents
  suffices ∀ s, PhaseDeliberationInvariant s →
      PhaseDeliberationInvariant (events.foldl applyEvent s) by
    exact this ProjectionState.empty empty_satisfies_phaseDeliberationInvariant
  induction events with
  | nil =>
      intro s hs
      exact hs
  | cons e es ih =>
      intro s hs
      exact ih (applyEvent s e) (applyEvent_preserves_phaseDeliberationInvariant s e hs)

/-- GREEN：新议程修订总是将阶段拉回 `agenda`、重置 `approved = false` 且 `agendaRounds = 0`（历史产出不再拖相）。 -/
theorem applyAgenda_resets_approval_and_phase
    (s : ProjectionState) (t rev : Nat) (title dir : String)
    (mats : List MaterialData) (items : List AgendaItemInput) :
    let s' := applyAgenda s t rev title dir mats items
    s'.view.phase = .agenda ∧
    s'.view.agenda.approved = false ∧
    s'.agendaRounds = 0 ∧
    1 ≤ s'.view.agenda.revision := by
  simp [applyAgenda]
  omega

/-- GREEN：`startedAt` 一旦在首条议程确定，后续任何议程修订都不会覆盖它。 -/
theorem applyAgenda_preserves_startedAt
    (s : ProjectionState) (t0 t rev : Nat) (title dir : String)
    (mats : List MaterialData) (items : List AgendaItemInput)
    (hStarted : s.view.startedAt = some t0) :
    (applyAgenda s t rev title dir mats items).view.startedAt = some t0 := by
  simp [applyAgenda, hStarted]

/-- GREEN：§4.3 规则 5 归并——既有议题在新议程修订中保留其历史 `rounds`、`resolution` 与 `status`，仅更新 `title` 和 `source`。 -/
theorem mergeAgendaItem_preserves_history
    (prior : List ItemView) (input : AgendaItemInput) (kept : ItemView)
    (hFound : findItem? prior input.id = some kept) :
    let merged := mergeAgendaItem prior input
    merged.rounds = kept.rounds ∧
    merged.resolution = kept.resolution ∧
    merged.status = kept.status ∧
    merged.title = input.title ∧
    merged.source = input.source := by
  simp [mergeAgendaItem, hFound]

/-- GREEN：§4.3 规则 4 reopen——对任意议题再投一轮票，清空当前 `resolution`、状态回到 `deliberating`、轮次严格 +1 且保留全部历史轮次前缀。 -/
theorem reopenItemWithRound_clears_resolution_and_appends
    (item : ItemView) (round : RoundView) :
    let reopened := reopenItemWithRound item round
    reopened.status = .deliberating ∧
    reopened.resolution = none ∧
    reopened.rounds.length = item.rounds.length + 1 ∧
    item.rounds <+: reopened.rounds := by
  simp [reopenItemWithRound]

/-- GREEN：已命中议题的 `applyVote` 将会议整体阶段拉回 `deliberating`（即使此前已在 `minutes` 或 `outputs`）。 -/
theorem applyVote_item_sets_deliberating_phase
    (s : ProjectionState) (target motion : String) (stance : Stance) (text : Option String)
    (hNotAgenda : (target == "agenda") = false)
    (hHas : hasItem s.view.items target = true) :
    (applyVote s target motion stance text).view.phase = .deliberating := by
  simp [applyVote, hNotAgenda, hHas]

/-- GREEN：`applyResolution` 只更新目标议题决议，不改变会议 `phase` 与 `agendaRounds`。 -/
theorem applyResolution_preserves_phase_and_agendaRounds
    (s : ProjectionState) (itemId : String) (outcome : Outcome) (note : Option String) :
    (applyResolution s itemId outcome note).view.phase = s.view.phase ∧
    (applyResolution s itemId outcome note).agendaRounds = s.agendaRounds := by
  simp only [applyResolution]
  split <;> simp

-- ============================================================
-- 3. 工具前置守卫与重开纪要围栏（MeetingToolsPlugin）
-- ============================================================

/-- 议题是否已被投票或已有决议（§4.3 规则 5 锁定谓词）。 -/
def isItemLocked (item : ItemView) : Bool :=
  !item.rounds.isEmpty || item.resolution.isSome

/-- `meeting_agenda` 守卫：
    1) 若已有 `outputDir`，新给的规范化目录必须与之相同；
    2) 所有已锁定的议题 id 必须仍在新 `inputs` 中；
    3) 材料 `sessionId` 若给出，不得为空且不得等于当前会议 `selfSessionId`。 -/
def canSubmitAgenda
    (selfSessionId : String)
    (view : ProjectionView)
    (suppliedDir : Option String)
    (materials : List MaterialData)
    (inputs : List AgendaItemInput) : Bool :=
  let dirOk := match view.outputDir, suppliedDir with
    | none, some d => !d.isEmpty
    | none, none => false
    | some _, none => true
    | some locked, some d => d == locked
  let lockedItemsKept := view.items.all (fun i =>
    !isItemLocked i || inputs.any (fun inp => inp.id == i.id))
  let materialsOk := materials.all (fun m =>
    !m.ref.isEmpty && !m.title.isEmpty &&
    match m.sessionId with
    | none => true
    | some sid => !sid.isEmpty && sid != selfSessionId)
  dirOk && lockedItemsKept && materialsOk

/-- GREEN：一旦议程通过首次登记锁定了 `outputDir`，任何通过 `canSubmitAgenda` 的后续修订都不能将 `outputDir` 改为其他目录。 -/
theorem canSubmitAgenda_locks_outputDir
    (selfId : String) (view : ProjectionView) (locked candidate : String)
    (mats : List MaterialData) (inputs : List AgendaItemInput)
    (hLocked : view.outputDir = some locked)
    (hOk : canSubmitAgenda selfId view (some candidate) mats inputs = true) :
    candidate = locked := by
  unfold canSubmitAgenda at hOk
  rw [hLocked] at hOk
  simp only [Bool.and_eq_true, beq_iff_eq] at hOk
  exact hOk.1.1

/-- GREEN：通过 `canSubmitAgenda` 的议程修订不会丢弃任何已投票或已决议的议题（§4.3 规则 5）。 -/
theorem canSubmitAgenda_retains_locked_items
    (selfId : String) (view : ProjectionView) (dir : Option String)
    (mats : List MaterialData) (inputs : List AgendaItemInput)
    (hOk : canSubmitAgenda selfId view dir mats inputs = true)
    (item : ItemView) (hMem : item ∈ view.items) (hLocked : isItemLocked item = true) :
    ∃ inp ∈ inputs, inp.id = item.id := by
  unfold canSubmitAgenda at hOk
  simp only [Bool.and_eq_true] at hOk
  have hAll := List.all_eq_true.mp hOk.1.2 item hMem
  simp [hLocked] at hAll
  rcases hAll with ⟨inp, hInpMem, hIdEq⟩
  exact ⟨inp, hInpMem, hIdEq⟩

/-- GREEN：通过 `canSubmitAgenda` 的材料绝不会把当前会议自身 `selfId` 登记为来源会话（防「发回原会话」自环）。 -/
theorem canSubmitAgenda_rejects_self_session_material
    (selfId : String) (view : ProjectionView) (dir : Option String)
    (mats : List MaterialData) (inputs : List AgendaItemInput)
    (hOk : canSubmitAgenda selfId view dir mats inputs = true)
    (m : MaterialData) (hMem : m ∈ mats) :
    m.sessionId ≠ some selfId := by
  unfold canSubmitAgenda at hOk
  simp only [Bool.and_eq_true] at hOk
  have hMat := List.all_eq_true.mp hOk.2 m hMem
  intro hSelf
  rw [hSelf] at hMat
  simp at hMat

/-- 投票卡片选项（对应 `MeetingVoteFunction.LabelAgree/Disagree/Comment`）。 -/
inductive VoteOption where
  | agree
  | disagree
  | comment
  deriving DecidableEq, Repr

/-- `MeetingVoteFunction.MapAnswer`：单选答案与自定义文本到 `(Stance × Option String)` 的映射。 -/
def mapVoteAnswer (selected : List VoteOption) (custom : Option String) :
    Option (Stance × Option String) :=
  let nonBlankCustom := match custom with
    | some c => if c == "" then none else some c
    | none => none
  match selected with
  | [.agree] => some (.agree, nonBlankCustom)
  | [.disagree] => some (.disagree, nonBlankCustom)
  | [.comment] =>
      match nonBlankCustom with
      | some c => some (.comment, some c)
      | none => none
  | [] =>
      match nonBlankCustom with
      | some c => some (.comment, some c)
      | none => none
  | _ :: _ :: _ => none

/-- GREEN：取消卡片（无选项且无文字）或多选在 `mapVoteAnswer` 下均返回 `none`（不记票）。 -/
theorem mapVoteAnswer_cancelled_or_multi_returns_none
    (o1 o2 : VoteOption) (rest : List VoteOption) :
    mapVoteAnswer [] none = none ∧
    mapVoteAnswer [] (some "") = none ∧
    mapVoteAnswer (o1 :: o2 :: rest) (some "x") = none := by
  refine ⟨rfl, rfl, ?_⟩
  simp [mapVoteAnswer]

/-- GREEN：产出 `comment` 立场时必携带非空用户原话。 -/
theorem mapVoteAnswer_comment_requires_text
    (selected : List VoteOption) (custom : Option String) (txt : Option String)
    (h : mapVoteAnswer selected custom = some (.comment, txt)) :
    ∃ s : String, txt = some s ∧ s ≠ "" := by
  unfold mapVoteAnswer at h
  cases selected with
  | nil =>
      cases custom with
      | none => simp at h
      | some c =>
          by_cases hc : c = ""
          · simp [hc] at h
          · have hBeq : (c == "") = false := beq_eq_false_iff_ne.mpr hc
            simp [hBeq] at h
            exact ⟨c, h.symm, hc⟩
  | cons a tail =>
      cases tail with
      | nil =>
          cases a
          · simp at h
          · simp at h
          · cases custom with
            | none => simp at h
            | some c =>
                by_cases hc : c = ""
                · simp [hc] at h
                · have hBeq : (c == "") = false := beq_eq_false_iff_ne.mpr hc
                  simp [hBeq] at h
                  exact ⟨c, h.symm, hc⟩
      | cons b rest =>
          simp at h

/-- `meeting_vote` 前置校验（过门读取当前视图并快照 `votedRevision`）。 -/
def beginVote (view : ProjectionView) (target : String) : Option Nat :=
  if target == "agenda" then
    if view.agenda.revision ≥ 1 then some view.agenda.revision else none
  else
    if view.agenda.revision ≥ 1 && view.agenda.approved && hasItem view.items target then
      some view.agenda.revision
    else
      none

/-- `meeting_vote` 答复到达后重新进门提交（复核 `latest.agenda.revision == votedRevision`）。 -/
def commitVote
    (state : ProjectionState)
    (votedRevision : Nat)
    (target : String)
    (motion : String)
    (stance : Stance)
    (text : Option String) : Option (ProjectionState × Nat) :=
  let latest := state.view
  if target == "agenda" then
    if latest.agenda.revision ≥ 1 && latest.agenda.revision == votedRevision then
      let round := state.agendaRounds + 1
      some (applyVote state target motion stance text, round)
    else
      none
  else
    match findItem? latest.items target with
    | some item =>
        if latest.agenda.revision ≥ 1 && latest.agenda.approved && latest.agenda.revision == votedRevision then
          let round := item.rounds.length + 1
          some (applyVote state target motion stance text, round)
        else
          none
    | none => none

/-- GREEN：跨议程修订的过期投票（无论投 agenda 还是投 item，即使新修订已重新批准）在提交阶段必被拒绝。 -/
theorem commitVote_rejects_stale_revision
    (state : ProjectionState) (votedRevision : Nat)
    (target motion : String) (stance : Stance) (text : Option String)
    (hStale : state.view.agenda.revision ≠ votedRevision) :
    commitVote state votedRevision target motion stance text = none := by
  unfold commitVote
  by_cases hTarget : target == "agenda"
  · simp [hTarget, hStale]
  · simp [hTarget]
    cases findItem? state.view.items target <;> simp [hStale]

/-- GREEN：议程未批准时，任何议题投票在 `beginVote` 与 `commitVote` 均被拒绝（§4.3 规则 1）。 -/
theorem itemVote_requires_approved_agenda
    (state : ProjectionState) (votedRev : Nat) (target motion : String)
    (stance : Stance) (text : Option String)
    (hNotAgenda : (target == "agenda") = false)
    (hUnapproved : state.view.agenda.approved = false) :
    beginVote state.view target = none ∧
    commitVote state votedRev target motion stance text = none := by
  constructor
  · simp [beginVote, hNotAgenda, hUnapproved]
  · simp [commitVote, hNotAgenda, hUnapproved]
    cases findItem? state.view.items target <;> simp

/-- `meeting_resolve` 守卫（对应 `MeetingResolveFunction.InvokeCoreAsync`，§4.3 规则 2）。 -/
def canResolve
    (view : ProjectionView)
    (itemId : String)
    (outcome : Outcome)
    (hasNote : Bool) : Bool :=
  if !view.agenda.approved then false
  else
    match findItem? view.items itemId with
    | none => false
    | some item =>
        match outcome with
        | .passed =>
            match item.rounds.getLast? with
            | some r => decide (r.stance = .agree)
            | none => false
        | .rejected =>
            match item.rounds.getLast? with
            | some r => decide (r.stance = .disagree)
            | none => false
        | .deferred => hasNote

/-- GREEN：`passed` 决议当且仅当议程已批准且该议题最后一轮投票为 `agree`。 -/
theorem canResolve_passed_iff
    (view : ProjectionView) (itemId : String) (hasNote : Bool) :
    canResolve view itemId .passed hasNote = true ↔
      view.agenda.approved = true ∧
      ∃ item r,
        findItem? view.items itemId = some item ∧
        item.rounds.getLast? = some r ∧
        r.stance = .agree := by
  unfold canResolve
  cases hApp : view.agenda.approved
  · simp
  · simp only [Bool.not_true, Bool.false_eq_true, ↓reduceIte, true_and]
    cases hItem : findItem? view.items itemId with
    | none => simp
    | some item =>
        cases hLast : item.rounds.getLast? with
        | none => simp [hLast]
        | some r => simp [hLast]

/-- GREEN：`deferred` 决议不要求投票轮次，但强制要求非空 `note`。 -/
theorem canResolve_deferred_requires_note
    (view : ProjectionView) (itemId : String) :
    canResolve view itemId .deferred false = false := by
  unfold canResolve
  cases view.agenda.approved <;> simp
  cases findItem? view.items itemId <;> rfl

/-- `meeting_minutes` 守卫（对应 `MeetingMinutesFunction.InvokeCoreAsync`）。 -/
def canWriteMinutes (view : ProjectionView) (adjourned : Bool) : Bool :=
  view.agenda.revision ≥ 1 &&
  view.outputDir.isSome &&
  (adjourned || (view.agenda.approved && view.items.all (fun i => i.resolution.isSome)))

/-- GREEN：非提前散会（`adjourned = false`）写纪要时，议程必须已批准且每个议题都有决议。 -/
theorem canWriteMinutes_nonAdjourned_requires_all_resolved
    (view : ProjectionView)
    (hOk : canWriteMinutes view false = true) :
    view.agenda.approved = true ∧
    ∀ item ∈ view.items, item.resolution.isSome = true := by
  unfold canWriteMinutes at hOk
  simp only [Bool.false_or, Bool.and_eq_true] at hOk
  exact ⟨hOk.2.1, fun item hMem => List.all_eq_true.mp hOk.2.2 item hMem⟩

-- ============================================================
-- 4. 缺陷 1：重开后旧纪要穿透 `meeting_revise` / `meeting_handoff`
-- ============================================================

/-- 修复前：`MeetingReviseFunction` / `MeetingHandoffFunction` 只检查 `view.Outputs` 里是否存在 `minutes`。 -/
def canWriteDerivedOutputOld (view : ProjectionView) : Bool :=
  view.outputDir.isSome && view.outputs.any (fun o => decide (o.kind = .minutes))

/-- 修复后（`MeetingFunctionBase.RequireCurrentMinutes`）：
    不仅要求存在 `minutes` 产出，还要求当前 `view.phase` 处于 `.minutes` 或 `.outputs`；
    一旦通过 `meeting_agenda` 或 `meeting_vote` 重开回到 `.agenda` 或 `.deliberating`，
    必须重新执行 `meeting_minutes` 生成新纪要后才能写修订稿或交接提示词。 -/
def canWriteDerivedOutputNew (view : ProjectionView) : Bool :=
  view.outputDir.isSome &&
  (decide (view.phase = .minutes) || decide (view.phase = .outputs)) &&
  view.outputs.any (fun o => decide (o.kind = .minutes))

/-- 重开场景构造：议程通过 → 写出 `minutes.md` → 议题投票 reopen 回到 `deliberating`。 -/
def reopenedAfterMinutesTrace : List MeetingEvent :=
  [ .agenda 1000 1 "评审会" "meetings/design"
      [{ ref := "docs/plan.md", title := "方案", sessionId := none }]
      [{ id := "i1", title := "目标", source := "§1" }]
  , .vote "agenda" "按此议程" .agree none
  , .vote "i1" "按原目标" .agree none
  , .resolution "i1" .passed none
  , .output .minutes "meetings/design/minutes.md" none none
  , .vote "i1" "重开改方案 B" .comment (some "再议")
  ]

/-- RED：在 `minutes.md` 产出后通过 `meeting_vote` 重开议题，会议阶段已回到 `deliberating` 且议题 `i1` 无决议，
    但旧守卫 `canWriteDerivedOutputOld` 仍放行 `meeting_revise` / `meeting_handoff`；
    新守卫 `canWriteDerivedOutputNew` 拒绝该调用。 -/
theorem counterexample_old_allows_revise_after_reopen :
    let v := (foldEvents reopenedAfterMinutesTrace).view
    v.phase = .deliberating ∧
    canWriteDerivedOutputOld v = true ∧
    canWriteDerivedOutputNew v = false := by
  decide

/-- GREEN：在新守卫 `canWriteDerivedOutputNew` 下，凡会议处于 `studying`、`agenda` 或 `deliberating`
    （含新议程重开或投票重开），`meeting_revise` 与 `meeting_handoff` 均被拒绝。 -/
theorem derivedOutput_rejected_when_reopened
    (view : ProjectionView)
    (hReopened : view.phase = .studying ∨ view.phase = .agenda ∨ view.phase = .deliberating) :
    canWriteDerivedOutputNew view = false := by
  unfold canWriteDerivedOutputNew
  rcases hReopened with h | h | h <;> simp [h]

/-- GREEN：重开后只要重新执行 `meeting_minutes`（追加 `.output .minutes`），
    `canWriteDerivedOutputNew` 即恢复放行，且随后连续执行 `revised`/`handoff`（阶段进入 `.outputs`）同样保持放行。 -/
theorem derivedOutput_allowed_after_fresh_minutes
    (s : ProjectionState) (dir path : String)
    (hDir : s.view.outputDir = some dir) :
    let sMinutes := applyOutput s .minutes path none none
    let sRevised := applyOutput sMinutes .revised "meetings/design/plan.md" none none
    canWriteDerivedOutputNew sMinutes.view = true ∧
    canWriteDerivedOutputNew sRevised.view = true := by
  simp [applyOutput, canWriteDerivedOutputNew, hDir]

-- ============================================================
-- 5. 产出目录规范化与不覆盖序号分配（MeetingOutputs）
-- ============================================================

/-- `MeetingOutputs.WriteNewFileAsync` 的第 `attempt` 次候选文件名。 -/
def candidateFileName (stem ext : String) (attempt : Nat) : String :=
  if attempt == 0 then
    s!"{stem}.{ext}"
  else
    s!"{stem}-{attempt + 1}.{ext}"

/-- 在有界步数内寻找首个不在 `existing` 中的文件名。 -/
def pickFreshFileName (existing : List String) (stem ext : String) : Nat → Nat → String
  | 0, attempt => candidateFileName stem ext attempt
  | fuel + 1, attempt =>
      let cand := candidateFileName stem ext attempt
      if cand ∈ existing then
        pickFreshFileName existing stem ext fuel (attempt + 1)
      else
        cand

/-- GREEN：当 `minutes.md` 已存在而 `minutes-2.md` 不存在时，`pickFreshFileName` 选出 `minutes-2.md` 且绝不覆盖 `minutes.md`。 -/
theorem pickFreshFileName_skips_existing_minutes :
    let existing := ["minutes.md"]
    let chosen := pickFreshFileName existing "minutes" "md" 2 0
    chosen = "minutes-2.md" ∧ chosen ∉ existing := by
  decide

-- ============================================================
-- 6. 只读 Git revision 参数守卫（GitReadTools.ValidateRevision）
-- ============================================================

/-- 单字符是否属于 `ValidateRevision` 禁止的冒号、空白或控制字符。 -/
def isForbiddenRevChar (c : Char) : Bool :=
  c == ':' || c.isWhitespace || decide (c.toNat < 32)

/-- `GitReadTools.ValidateRevision`：空串合法（表示省略）；非空串首字符不得为 `'-'`，且任意字符不得为 `':'`、空白或控制字符。 -/
def validGitRevision (rev : String) : Bool :=
  match rev.toList with
  | [] => true
  | c :: _ => c != '-' && !rev.toList.any isForbiddenRevChar

/-- GREEN：任何以 `'-'` 开头的 flag 注入（如 `"--output=/tmp/x"`、`"-c"`）或含 `':'` 的对象路径寻址
    （如 `"HEAD:../secret"`）均被 `validGitRevision` 拒绝。 -/
theorem validGitRevision_rejects_flags_and_colon_paths :
    validGitRevision "--output=/tmp/x" = false ∧
    validGitRevision "-c" = false ∧
    validGitRevision "HEAD:../secret" = false ∧
    validGitRevision "HEAD~5" = true ∧
    validGitRevision "main..feature" = true := by
  decide

/-- GREEN：通过 `validGitRevision` 的非空 revision 首字符绝不为 `'-'`，且不含 `':'`。 -/
theorem validGitRevision_sound (rev : String) (c : Char) (cs : List Char)
    (hChars : rev.toList = c :: cs)
    (hValid : validGitRevision rev = true) :
    c ≠ '-' ∧ ':' ∉ rev.toList := by
  unfold validGitRevision at hValid
  rw [hChars] at hValid
  simp only [Bool.and_eq_true, bne_iff_ne, Bool.not_eq_true', List.any_eq_false] at hValid
  refine ⟨hValid.1, ?_⟩
  intro hColon
  rw [hChars] at hColon
  have hForb := hValid.2 ':' hColon
  simp [isForbiddenRevChar] at hForb

-- ============================================================
-- 7. 缺陷 2：`SessionWritersRemoteFace.TopLevelSummaryAsync` 谱系上溯守卫
-- ============================================================

/-- 会话摘要最小模型：`origin = none` 表示顶层会话，`origin = some (parentId, depth)` 表示子会话。 -/
structure WriterSessionSummary where
  id : String
  cwd : String
  origin : Option (String × Nat)
  deriving DecidableEq, Repr

/-- 沿 `ParentSessionId` 步进 `fuel` 次的辅助函数。 -/
def climbAncestors (lookup : String → Option WriterSessionSummary) :
    Nat → WriterSessionSummary → Option WriterSessionSummary
  | 0, current => some current
  | fuel + 1, current =>
      match current.origin with
      | none => some current
      | some (parentId, _) =>
          match lookup parentId with
          | none => none
          | some parent =>
              if parent.origin.isNone then some parent
              else climbAncestors lookup fuel parent

/-- 修复前：`TopLevelSummaryAsync` 按初始 `depth` 走完循环后直接返回 `summary`，未复核 `summary.origin.isNone`。 -/
def topLevelSummaryOld
    (lookup : String → Option WriterSessionSummary)
    (sessionId : String) : Option WriterSessionSummary :=
  match lookup sessionId with
  | none => none
  | some s =>
      let depth := match s.origin with
        | none => 0
        | some (_, d) => d
      climbAncestors lookup depth s

/-- 修复后：循环结束后复核 `summary.Header.SubagentOrigin is null ? summary : null`，
    确保深度失真或自环子会话绝不作为「顶层会话」返回。 -/
def topLevelSummaryNew
    (lookup : String → Option WriterSessionSummary)
    (sessionId : String) : Option WriterSessionSummary :=
  match topLevelSummaryOld lookup sessionId with
  | some s => if s.origin.isNone then some s else none
  | none => none

/-- 双节点环 / 深度失真子会话反例表：`s-cycle-a` 的 `parentId = "s-cycle-b"` 且 `depth = 1`，`s-cycle-b` 仍为子会话。 -/
def cyclicLookup (id : String) : Option WriterSessionSummary :=
  if id == "s-cycle-a" then
    some { id := "s-cycle-a", cwd := "/ws", origin := some ("s-cycle-b", 1) }
  else if id == "s-cycle-b" then
    some { id := "s-cycle-b", cwd := "/ws", origin := some ("s-cycle-a", 1) }
  else
    none

/-- RED：当子会话谱系存在环或 `depth` 小于实际祖先链长度时，旧实现 `topLevelSummaryOld`
    把仍带 `origin = some ...` 的子会话当作顶层会话返回；新实现 `topLevelSummaryNew` 返回 `none`。 -/
theorem counterexample_old_topLevel_leaks_subagent :
    (topLevelSummaryOld cyclicLookup "s-cycle-a").map (fun s => s.origin.isNone) = some false ∧
    topLevelSummaryNew cyclicLookup "s-cycle-a" = none := by
  decide

/-- GREEN：对任意查询表与会话 id，凡 `topLevelSummaryNew` 返回 `some root`，`root.origin` 必为 `none`（严格顶层会话）。 -/
theorem topLevelSummaryNew_always_root
    (lookup : String → Option WriterSessionSummary)
    (sessionId : String) (root : WriterSessionSummary)
    (h : topLevelSummaryNew lookup sessionId = some root) :
    root.origin = none := by
  unfold topLevelSummaryNew at h
  cases hOld : topLevelSummaryOld lookup sessionId with
  | none =>
      rw [hOld] at h
      contradiction
  | some s =>
      rw [hOld] at h
      cases hOrig : s.origin with
      | none =>
          simp [hOrig] at h
          subst h
          exact hOrig
      | some val =>
          simp [hOrig] at h

-- ============================================================
-- 8. 前端外壳模式回落（`effectiveMode`，**历史**：成员已退役）与投票栏选择器
--    （`selectMeetingVote`）
--
-- 现存实现见 `WebUi/ModeSelection.lean`：`select` 对未就绪目标保持 classic 并进入
-- waiting，`waiting_settles_on_target` 在目标登记时激活。本节定理只复现**退役前**的
-- 派生规则，保留历史身份，不映射现存成员。
-- ============================================================

/-- 历史（退役前）`client-harness-facts` 的 `effectiveMode`：目标模式未注册时回落
`"classic"`，不擦除记住的 `target`。 -/
def effectiveMode (target : String) (registered : List String) : String :=
  if target == "classic" || registered.contains target then target else "classic"

/-- GREEN：当记住的 `target = "meeting"` 在插件尚未挂载时回落 `"classic"`，插件挂载注册 `"meeting"` 后自动恢复为 `"meeting"`。 -/
theorem effectiveMode_falls_back_and_restores_meeting :
    effectiveMode "meeting" ["expedition"] = "classic" ∧
    effectiveMode "meeting" ["expedition", "meeting"] = "meeting" := by
  decide

/-- GREEN：任何未在 `registered` 中登记的非 `"classic"` 模式均安全回落到 `"classic"`。 -/
theorem effectiveMode_unregistered_is_classic
    (target : String) (registered : List String)
    (hNotClassic : target ≠ "classic")
    (hNotReg : target ∉ registered) :
    effectiveMode target registered = "classic" := by
  simp [effectiveMode, hNotClassic, hNotReg]

/-- 挂起交互的最小结构（对应 `VoteBar.tsx` 的 `selectMeetingVote` 输入）。 -/
structure PendingInteractionShape where
  isQuestion : Bool
  hasCallIdAndAnswer : Bool
  questionIds : List String
  firstOptionCount : Nat
  deriving DecidableEq, Repr

/-- `selectMeetingVote` 判定谓词：仅当单问、`id == "meeting-vote"` 且恰好 3 个选项时命中投票栏。 -/
def matchesMeetingVote (p : PendingInteractionShape) : Bool :=
  p.isQuestion &&
  p.hasCallIdAndAnswer &&
  match p.questionIds with
  | [qid] => qid == "meeting-vote" && p.firstOptionCount == 3
  | _ => false

/-- GREEN：普通单问（`id != "meeting-vote"`）、多问卡片或选项数不为 3 的卡片均不命中 `matchesMeetingVote`，让位给通用提问卡。 -/
theorem matchesMeetingVote_strict_isolation :
    matchesMeetingVote ⟨true, true, ["meeting-vote"], 3⟩ = true ∧
    matchesMeetingVote ⟨true, true, ["other-question"], 3⟩ = false ∧
    matchesMeetingVote ⟨true, true, ["meeting-vote", "q2"], 3⟩ = false ∧
    matchesMeetingVote ⟨true, true, ["meeting-vote"], 2⟩ = false ∧
    matchesMeetingVote ⟨false, true, ["meeting-vote"], 3⟩ = false := by
  decide

end LongeFormal.Meeting
