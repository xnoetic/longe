/-
# novel-batch-direction-gate：重大方向必须在动笔前由作者放行（M58 #1049 / #1055 场景 2）

## 对应 C# 源
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - `BuildStepPrompt`（`"plan"` 分支）：计划提示必须写明 `directionImpact`/`directionNotes`
    字段契约与 none/minor/major 判据，否则真实模型永远不会自报方向；
  - `ParsePlanDirection`：计划信封自报 `directionImpact`/`directionNotes`；缺省 = none，
    不可解析的计划或不可识别的取值一律 **major（fail closed）**；
  - `NormalizePlanText`：计划文本先过共享载荷提取（`NovelPayload.Extract`），一层外围
    代码围栏只是包装而不是内容；
  - `PauseForDirectionGateAsync`：`major ∧ StopOnGateRequired` 才在计划记账后暂停，
    写 `production.direction-gate`（pending）并把批次推进为 `Paused/GateRequired`；
  - `RequireDirectionReleaseAsync`：动笔前的第二道闸，`approved` **且指纹一致**才放行；
    指纹不符时用 CAS 把关卡改回 pending（换成当前影响记录的指纹与说明）并暂停；
  - `CommitStepAsync`：`production.direction-impact`（影响 + 指纹）与计划文档、提交标记
    同一事务，崩溃后仍能重建关卡材料；
  - `RunApplyCoreAsync`：计划步骤提交后评估关卡；`StopOnGateRequired=false` 时不暂停，
    但本章 brief 的 `OpenDecisions` 必须登记一条未决项。
- `src/Longe.Novel.Core/NovelPayload.cs`
  - `Extract`：去首尾空白；整段被**一层**代码围栏包住才取内部载荷，其余原样返回；
    `NovelEnvelopeJson.TryParse`/`TryParseArray`/`Canonicalize` 与 `NormalizePlanText` 共用它。
- `src/Longe.Novel.Production.Local/NovelProductionService.DirectionGate.cs`
  - `DecideDirectionGateAsync`：`RequireHuman`（agent/task 403）、章号 + 计划指纹绑定、
    同 requestId 幂等、异载荷 409；重放按裁决分派（见 `ApproveGateAsync`/`RejectGateAsync`）；
  - `ApproveGateAsync`：**只**写操作回执 + 关卡 CAS（阶段仍是 `Paused`），再
    `ResumeBatchAsync`；两步之间崩溃后，同 requestId 重放或普通 `batch-resume` 都能继续；
  - `RejectGateAsync`：`Cancelled` + `HoldDetail = direction-rejected:ch{n}` + 冻结任务中止；
    重放按回执冻结清单补发 `ApplyPendingAbortsAsync`。
- `src/Longe.Novel.Production.Local/NovelProductionService.cs`
  - `ResumeBatchAsync`：存在 pending 关卡时抛 `novel/gate-required`（409），续跑不能绕过裁决；
  - `MaterializeAsync`：只有 `hold == GateRequired` 且存在 pending 关卡记录时才对外暴露
    `PendingDirectionGate`（章号、影响、计划步骤、计划指纹、方向说明）。
- 回归用例：`tests/Longe.Novel.Production.Tests/NovelBatchDirectionGateTests.cs`、
  `tests/Longe.Novel.Core.Tests/NovelPayloadTests.cs`、
  `tests/Longe.Novel.Web.Tests/NovelWebRoutesTests.cs`（`batch-gate` 路由）、
  `tests/Longe.WebHost.Browser.Tests/novel-production-flow.test.mjs`（第 3 章真实关卡，
  作者在经典工作台里放行）。

## 建模
批次被抽象为一台确定性小机器：`plan`（计划记账并结算影响）、`planCrash`（计划事务已提交、
即时暂停被跳过）、`decide`（作者裁决）、`resume`（续跑命令）、`replay`（同 requestId 重放
时补的一次续跑）、`draft`（起草正文，含动笔前的第二道闸）。状态保留判定所需的维度：
`phase`、`gate`（关卡记录及 pending/approved/rejected）、`impact`（与计划同事务写入的
方向影响记录：章号 + 影响 + 指纹）、`planCalls`、`draftCalls`、`openDecisions`。

`parseImpact` 与实现逐一对应：缺省与显式 none 都映射 none，minor 映射 minor，major 映射
major，**不可识别 = major**。`extract` 把原始输出分成「无围栏 JSON / 一层围栏 JSON /
非 JSON」三类，前两类解析结果与指纹完全一致，非 JSON 落到 fail-closed 的 major。

三种策略对应 `StopOnGateRequired` 的两个取值与修复前的行为：`legacy`（修复前：不停、
不登记未决项，重大方向被静默吞掉）、`gateOff`（不停，但 brief 登记 1 条未决项）、
`gateOn`（停在动笔前，等作者放行）。

## 建模假设
- 关卡记录是唯一权威：进程崩溃后服务端从记录重建同一状态，因此「重启后仍然 pending」
  等价于「paused 状态里 gate 仍为 pending」。
- 审批事务与续跑事务各自原子（由 `StateTransitionAtomicity` 建模）；本模块只关心
  「谁能把批次从等待推进到动笔」这一条因果链。
- `resume` 在 pending 关卡下被服务层拒绝（409），模型里表现为状态不变；`replay` 只在
  已放行时补一次续跑（服务层的重放分支）。
- 影响记录只保留最近一章（批次逐章推进，起草只读当前章记录）。

## 抽象掉的东西
- 记录种类/编号、CAS 修订号、操作回执与幂等指纹的具体实现（见 `StateTransitionAtomicity`、
  `RevisionSafety`）。
- durable 任务的冻结与中止（见 `ResumeEpoch`）；这里只把拒绝建模为终态。
- 计划指纹的哈希算法与围栏语言标记的具体文本（`NovelHash.Sha256Hex` 在模型里只是可比较
  的自然数；围栏只区分「有一层」与「没有」）。
- 前端展示（经典面板的放行/否决按钮与「继续创作」、写作模式的等待提示）由
  `WorkflowPanel` / `WritingMode` 建模，这里只保证服务端语义。
-/

namespace LongeFormal.Novel.ProductionGate

/-! ## A. 计划自报影响的解析（fail closed）与围栏载荷提取 -/

/-- 计划 JSON 里出现的自报取值（`directionImpact`）。 -/
inductive Declared where
  | absent
  | declaredNone
  | declaredMinor
  | declaredMajor
  | unknown
  deriving DecidableEq, Repr

/-- 生效影响（对应 `PlanDirectionImpact`）。 -/
inductive Impact where
  | none
  | minor
  | major
  deriving DecidableEq, Repr

/-- 计划自报 → 生效影响：缺省 none；不可识别一律 major（绝不把「看不懂」当「没影响」）。 -/
def parseImpact : Declared → Impact
  | .absent => .none
  | .declaredNone => .none
  | .declaredMinor => .minor
  | .declaredMajor => .major
  | .unknown => .major

/-- 模型输出的原始形状（对应 `NovelPayload.Extract` 的判定结果）。 -/
inductive Raw where
  /-- 无围栏的 JSON 载荷。 -/
  | plainJson (declared : Declared) (fingerprint : Nat)
  /-- 整段被一层代码围栏包住的 JSON 载荷（围栏只是包装）。 -/
  | fencedJson (declared : Declared) (fingerprint : Nat)
  /-- 不是 JSON：共享提取原样返回，`TryParse` 失败。 -/
  | notJson
  deriving DecidableEq, Repr

/-- 取出一层围栏内部的载荷（对应 `NovelPayload.Extract`）。 -/
def extract : Raw → Raw
  | .fencedJson d f => .plainJson d f
  | other => other

/-- 信封解析结果（对应 `NovelEnvelopeJson.TryParse` 与 `Blocked` 判定）。 -/
inductive Envelope where
  | ok
  | invalid
  deriving DecidableEq, Repr

/-- 修复后：共享提取后能解析成信封。 -/
def parseEnvelopeFixed : Raw → Envelope
  | .plainJson _ _ => .ok
  | .fencedJson _ _ => .ok
  | .notJson => .invalid

/-- 修复前（main）：直接对原文反序列化，一层围栏被当成非法信封。 -/
def parseEnvelopeLegacy : Raw → Envelope
  | .plainJson _ _ => .ok
  | .fencedJson _ _ => .invalid
  | .notJson => .invalid

/-- 计划最终生效的影响：先提取得载荷，再按 fail-closed 规则解析。 -/
def effectiveImpact : Raw → Impact
  | .plainJson d _ => parseImpact d
  | .fencedJson d _ => parseImpact d
  | .notJson => .major

/-- 计划最终用于绑定的指纹：围栏不改变载荷，因此指纹也不变。 -/
def effectiveFingerprint : Raw → Nat
  | .plainJson _ f => f
  | .fencedJson _ f => f
  | .notJson => 0

/-! ## B. 批次小机器 -/

/-- 与计划同事务写入的方向影响记录（`production.direction-impact`）。 -/
structure ImpactRecord where
  chapter : Nat
  impact : Impact := .none
  fingerprint : Nat
  deriving DecidableEq, Repr

/-- 批次阶段（对应 `ProductionBatchState` 中参与判定的部分）。 -/
inductive Phase where
  | idle
  | paused
  | drafting
  | done
  | cancelled
  deriving DecidableEq, Repr

/-- 关卡记录状态。 -/
inductive GateStatus where
  | pending
  | approved
  | rejected
  deriving DecidableEq, Repr

/-- 关卡记录：章号 + 计划指纹绑定，状态是唯一权威。 -/
structure Gate where
  chapter : Nat
  fingerprint : Nat
  status : GateStatus := .pending
  deriving DecidableEq, Repr

/-- 机器状态。 -/
structure St where
  phase : Phase := .idle
  gate : Option Gate := none
  impact : Option ImpactRecord := none
  planCalls : Nat := 0
  draftCalls : Nat := 0
  openDecisions : Nat := 0
  deriving DecidableEq, Repr

/-- 关卡策略：修复前 / 关闭关卡但登记未决项 / 关卡生效。 -/
inductive Policy where
  | legacy
  | gateOff
  | gateOn
  deriving DecidableEq, Repr

/-- 作者裁决（对应 `DirectionGateDecision`）。 -/
inductive Verdict where
  | approve
  | reject
  deriving DecidableEq, Repr

/-- 动笔前的放行判定：关卡存在且已 approved，且指纹与当前影响记录一致。 -/
def approvedFor (gate : Option Gate) (record : ImpactRecord) : Bool :=
  match gate with
  | some g => if g.status = .approved ∧ g.fingerprint = record.fingerprint then true else false
  | none => false

/-- 计划步骤：计划调用记账，并把方向影响记录写进同一份状态。 -/
def planStep (p : Policy) (chapter fingerprint : Nat) (declared : Declared) (s : St) : St :=
  match s.phase with
  | .idle =>
      let record : ImpactRecord := { chapter := chapter, impact := parseImpact declared, fingerprint := fingerprint }
      let counted : St := { s with planCalls := s.planCalls + 1, impact := some record }
      match parseImpact declared with
      | .major =>
          match p with
          | .gateOn =>
              let g : Gate := { chapter := chapter, fingerprint := fingerprint }
              { counted with phase := .paused, gate := some g }
          | .gateOff => { counted with phase := .drafting, openDecisions := counted.openDecisions + 1 }
          | .legacy => { counted with phase := .drafting }
      | .minor => { counted with phase := .drafting }
      | .none => { counted with phase := .drafting }
  | _ => s

/-- 崩溃路径：计划事务（调用记账 + 影响记录）已提交，即时暂停还没写就崩了。 -/
def planCrashStep (chapter fingerprint : Nat) (declared : Declared) (s : St) : St :=
  match s.phase with
  | .idle =>
      let record : ImpactRecord := { chapter := chapter, impact := parseImpact declared, fingerprint := fingerprint }
      { s with phase := .drafting, planCalls := s.planCalls + 1, impact := some record }
  | _ => s

/-- 作者裁决：放行只改关卡状态（阶段仍是等待），否决进入终态。 -/
def decideStep (chapter fingerprint : Nat) (verdict : Verdict) (s : St) : St :=
  match s.phase, s.gate with
  | .paused, some g =>
      match g.status with
      | .pending =>
          if g.chapter = chapter ∧ g.fingerprint = fingerprint then
            match verdict with
            | .approve => { s with gate := some { g with status := .approved } }
            | .reject => { s with phase := .cancelled, gate := some { g with status := .rejected } }
          else s
      | _ => s
  | _, _ => s

/-- 续跑命令：pending 关卡下被服务层拒绝（409）；否则回到起草。 -/
def resumeStep (s : St) : St :=
  match s.phase, s.gate with
  | .paused, some g => match g.status with
      | .pending => s
      | .approved => { s with phase := .drafting }
      | .rejected => s
  | .paused, none => { s with phase := .drafting }
  | _, _ => s

/-- 同 requestId 重放（对应 `ReplayApprovalAsync`）：只在“放行已落盘、续跑未发生”的崩溃
    窗口里补一次续跑。模型只有一个关卡槽，因此代码里的另外三个条件（暂停原因仍是方向关卡、
    当前没有待裁决关卡、本次请求那一章的关卡已 approved）在这里等价于“paused 且关卡 approved”：
    后续章节停下等新裁决时关卡槽是 pending，手动暂停时不是方向关卡暂停。 -/
def replayStep (s : St) : St :=
  match s.phase, s.gate with
  | .paused, some g => match g.status with
      | .approved => { s with phase := .drafting }
      | _ => s
  | _, _ => s

/-- 该作者已否决这一版方向（终态）：任何路径都不得据此起草。 -/
def gateRejected (s : St) : Bool :=
  match s.gate with
  | some g => if g.status = .rejected then true else false
  | none => false

/-- 动笔前的第二道闸（对应 `RequireDirectionReleaseAsync`）：
    重大方向必须有一致指纹的 approved 关卡；关卡已否决时**什么都不改**（代码直接
    `Incomplete("direction-rejected:…")`，不改回 pending、不改状态、不动笔）；
    其余情况（缺失 / pending / 指纹不符的旧放行）补写或改回 pending 并暂停。 -/
def gatedDraft (s : St) : St :=
  match s.impact with
  | some r =>
      match r.impact with
      | .major =>
          if approvedFor s.gate r then { s with phase := .done, draftCalls := s.draftCalls + 1 }
          else if gateRejected s then s
          else
            let g : Gate := { chapter := r.chapter, fingerprint := r.fingerprint }
            { s with phase := .paused, gate := some g }
      | .minor => { s with phase := .done, draftCalls := s.draftCalls + 1 }
      | .none => { s with phase := .done, draftCalls := s.draftCalls + 1 }
  | none => { s with phase := .done, draftCalls := s.draftCalls + 1 }

/-- 起草步骤：关卡生效时先过第二道闸，其余策略照常动笔。 -/
def draftStep (p : Policy) (s : St) : St :=
  match s.phase with
  | .drafting =>
      match p with
      | .gateOn => gatedDraft s
      | .gateOff => { s with phase := .done, draftCalls := s.draftCalls + 1 }
      | .legacy => { s with phase := .done, draftCalls := s.draftCalls + 1 }
  | _ => s

/-- 影响记录被改写（同一章写入了新的影响记录，指纹随之改变）。 -/
def reimpactStep (chapter fingerprint : Nat) (declared : Declared) (s : St) : St :=
  let record : ImpactRecord := { chapter := chapter, impact := parseImpact declared, fingerprint := fingerprint }
  { s with impact := some record }

/-- 章节循环：本章收工后回到下一章的空闲状态（引擎按章推进）。 -/
def nextChapterStep (s : St) : St :=
  match s.phase with
  | .done => { s with phase := .idle }
  | _ => s

/-- 动作集合。 -/
inductive Action where
  | plan (chapter fingerprint : Nat) (declared : Declared)
  | planCrash (chapter fingerprint : Nat) (declared : Declared)
  | decide (chapter fingerprint : Nat) (verdict : Verdict)
  | reimpact (chapter fingerprint : Nat) (declared : Declared)
  | resume
  | replay
  | next
  | draft
  deriving DecidableEq, Repr

/-- 单步语义（按动作分派，避免用 `if` 隐藏结构）。 -/
def apply (p : Policy) : Action → St → St
  | .plan chapter fingerprint declared, s => planStep p chapter fingerprint declared s
  | .planCrash chapter fingerprint declared, s => planCrashStep chapter fingerprint declared s
  | .decide chapter fingerprint verdict, s => decideStep chapter fingerprint verdict s
  | .reimpact chapter fingerprint declared, s => reimpactStep chapter fingerprint declared s
  | .resume, s => resumeStep s
  | .next, s => nextChapterStep s
  | .replay, s => replayStep s
  | .draft, s => draftStep p s

/-- 一串动作的净效果。 -/
def run (p : Policy) : List Action → St → St
  | [], s => s
  | a :: rest, s => run p rest (apply p a s)

/-! ## C. 解析：围栏不是内容，非 JSON 一律 major -/

/-- 不可识别的自报取值判为 major。 -/
theorem unknown_declaration_is_major : parseImpact .unknown = .major := by decide

/-- 一层代码围栏只是包装：提取后的影响与无围栏完全相同。 -/
theorem fence_preserves_impact (d : Declared) (f : Nat) :
    effectiveImpact (.fencedJson d f) = effectiveImpact (.plainJson d f) := by
  cases d <;> simp [effectiveImpact, parseImpact]

/-- 围栏也不改变指纹：同一份计划围栏与不围栏绑的是同一版方向。 -/
theorem fence_preserves_fingerprint (d : Declared) (f : Nat) :
    effectiveFingerprint (.fencedJson d f) = effectiveFingerprint (.plainJson d f) := by
  rfl

/-- 修复前的反例：一层围栏的计划/正文信封被判非法（main 上表现为整章 `Blocked`）。 -/
theorem legacy_fenced_envelope_is_rejected :
    parseEnvelopeLegacy (.fencedJson .declaredMajor 7) = .invalid
      ∧ parseEnvelopeLegacy (.fencedJson .absent 7) = .invalid := by
  exact ⟨rfl, rfl⟩

/-- 修复后：共享载荷提取让围栏信封与无围栏信封一样被接受。 -/
theorem fixed_fenced_envelope_is_accepted :
    parseEnvelopeFixed (.fencedJson .declaredMajor 7) = .ok
      ∧ parseEnvelopeFixed (.plainJson .declaredMajor 7) = .ok := by
  exact ⟨rfl, rfl⟩

/-- 非 JSON 仍然非法：提取不改写不是围栏的文本。 -/
theorem non_json_envelope_stays_invalid :
    parseEnvelopeFixed .notJson = .invalid ∧ parseEnvelopeLegacy .notJson = .invalid := by
  exact ⟨rfl, rfl⟩

/-- 围栏的 major 计划与无围栏一样停在动笔前，关卡指纹也相同。 -/
theorem fenced_major_plan_pauses_like_plain :
    (run .gateOn [.plan 3 7 .declaredMajor] {}).phase = .paused
      ∧ (run .gateOn [.plan 3 7 .declaredMajor] {}).gate
          = some { chapter := 3, fingerprint := 7 } := by
  decide

/-- 围栏的普通计划照常无人值守推进。 -/
theorem fenced_ordinary_plan_runs_unattended :
    (run .gateOn [.plan 3 7 .declaredNone] {}).phase = .drafting := by
  decide

/-- 围栏正文信封修复后正常提交：信封接受即进入起草（不是 `Blocked`）。 -/
theorem fenced_envelope_reaches_drafting :
    parseEnvelopeFixed (.fencedJson .absent 0) = .ok
      ∧ (run .gateOn [.plan 1 1 .absent] {}).phase = .drafting := by
  decide

/-! ## D. 三种策略：修复前 / 关闭关卡 / 关卡生效 -/

/-- 修复前（`legacy`）第 3 章自报 major，计划之后照常起草：正文真的被写了。 -/
theorem legacy_major_drafts_without_gate :
    (run .legacy [.plan 3 7 .declaredMajor, .draft] {}).phase = .done
      ∧ (run .legacy [.plan 3 7 .declaredMajor, .draft] {}).draftCalls = 1 := by
  decide

/-- 反例的另一半：修复前不但照常起草，brief 里也没有任何未决项 —— 方向被静默吞掉。 -/
theorem legacy_swallows_major_direction :
    (run .legacy [.plan 3 7 .declaredMajor, .draft] {}).openDecisions = 0 := by
  decide

/-- `StopOnGateRequired=false`（`gateOff`）不暂停，但 brief 必须登记一条未决项。 -/
theorem gateOff_registers_open_decision :
    (run .gateOff [.plan 3 7 .declaredMajor, .draft] {}).phase = .done
      ∧ (run .gateOff [.plan 3 7 .declaredMajor] {}).openDecisions = 1 := by
  decide

/-- `gateOn` 下同一串动作停在等待：计划已记账、正文零字。 -/
theorem gateOn_pauses_before_draft :
    (run .gateOn [.plan 3 7 .declaredMajor, .draft] {}).phase = .paused
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .draft] {}).draftCalls = 0
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .draft] {}).planCalls = 1 := by
  decide

/-- 普通细节（none/minor）照常无人值守推进，不打扰作者。 -/
theorem ordinary_plans_run_unattended :
    (run .gateOn [.plan 1 1 .declaredNone, .draft] {}).phase = .done
      ∧ (run .gateOn [.plan 1 1 .declaredMinor, .draft] {}).phase = .done
      ∧ (run .gateOn [.plan 1 1 .declaredMinor, .draft] {}).gate = none := by
  decide

/-- 完全读不到自报（`absent`）按 none 处理：不暂停、不登记未决项。
    注意与非 JSON 计划区分：那是 `notJson`/`unknown`，走 fail-closed 的 major。 -/
theorem absent_declaration_runs_unattended :
    (run .gateOn [.plan 1 1 .absent, .draft] {}).phase = .done
      ∧ (run .gateOn [.plan 1 1 .absent] {}).openDecisions = 0 := by
  decide

/-- 因此不可识别的计划同样被关卡拦下（fail closed）。 -/
theorem gated_unknown_plan_pauses :
    (run .gateOn [.plan 1 1 .unknown, .draft] {}).phase = .paused := by
  decide

/-! ## E. 动笔前的第二道闸：崩溃窗口与指纹绑定 -/

/-- 崩溃窗口：计划已入账、即时暂停被跳过，重启进起草步必须补写 pending 关卡并暂停。 -/
theorem draft_guard_writes_pending_gate_after_crash :
    (run .gateOn [.planCrash 3 7 .declaredMajor, .draft] {}).phase = .paused
      ∧ (run .gateOn [.planCrash 3 7 .declaredMajor, .draft] {}).gate
          = some { chapter := 3, fingerprint := 7 }
      ∧ (run .gateOn [.planCrash 3 7 .declaredMajor, .draft] {}).draftCalls = 0
      ∧ (run .gateOn [.planCrash 3 7 .declaredMajor, .draft] {}).planCalls = 1 := by
  decide

/-- 放行后该章影响记录被改写：指纹不符的旧放行不能起草，关卡改回 pending 并带新指纹。 -/
theorem draft_guard_rejects_stale_approval :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .resume,
      .reimpact 3 11 .declaredMajor, .draft] {}).phase = .paused
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .resume,
          .reimpact 3 11 .declaredMajor, .draft] {}).gate
          = some { chapter := 3, fingerprint := 11 }
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .resume,
          .reimpact 3 11 .declaredMajor, .draft] {}).draftCalls = 0 := by
  decide

/-- 反例：去掉第二道闸（照 `legacy` 的起草规则）就会在没有任何放行的情况下写出正文。 -/
theorem dropping_trace_guard_drafts_without_approval :
    (draftStep .legacy (run .gateOn [.planCrash 3 7 .declaredMajor] {})).draftCalls = 1 := by
  decide

/-- 关卡未裁决时续跑与起草都不产生正文：正文仍是零字、批次仍在等待。 -/
theorem resume_and_draft_cannot_bypass_pending_gate :
    (run .gateOn [.plan 3 7 .declaredMajor, .resume, .draft, .resume] {}).draftCalls = 0
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .resume, .draft, .resume] {}).phase = .paused := by
  decide

/-- 章号不符的裁决既不放行也不否决。 -/
theorem mismatched_chapter_keeps_gate_pending :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 4 7 .approve, .draft] {}).phase = .paused := by
  decide

/-- 多章推进：第 2 章放行后正常起草，第 3 章新的 major 计划立刻拦住后续起草。 -/
theorem later_major_chapter_blocks_further_drafts :
    (run .gateOn [.plan 2 5 .declaredMajor, .decide 2 5 .approve, .resume, .draft, .next,
      .plan 3 9 .declaredMajor, .draft] {}).phase = .paused
      ∧ (run .gateOn [.plan 2 5 .declaredMajor, .decide 2 5 .approve, .resume, .draft, .next,
          .plan 3 9 .declaredMajor, .draft] {}).draftCalls = 1 := by
  decide

/-! ## F. 放行分两步：裁决落盘与续跑 -/

/-- 放行事务只把关卡改成 approved，批次仍停在等待（续跑是第二步）。 -/
theorem approval_keeps_batch_paused :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve] {}).phase = .paused
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve] {}).gate
          = some { chapter := 3, fingerprint := 7, status := .approved } := by
  decide

/-- 第二步续跑后完成本章：不重跑计划、不加费用，只写一次正文。 -/
theorem approval_resumes_without_replanning :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .resume, .draft] {}).phase = .done
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .resume, .draft] {}).planCalls = 1
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .resume, .draft] {}).draftCalls = 1 := by
  decide

/-- 两步之间崩溃后，同一 requestId 的重放补一次续跑即可继续，计划调用仍是一次。 -/
theorem replay_after_approval_crash_resumes :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .replay, .draft] {}).phase = .done
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .replay, .draft] {}).planCalls = 1
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .replay, .draft] {}).draftCalls = 1 := by
  decide

/-- 同一窗口里普通「继续创作」（`batch-resume`）也能恢复：两条路径到达同一状态。 -/
theorem plain_resume_after_approval_crash_resumes :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .resume, .draft] {})
        = (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .replay, .draft] {}) := by
  decide

/-- 重放只在批次仍停在等待态时才补续跑：已在执行/完成/取消的批次重放不改阶段
    （对应 `ReplayApprovalAsync` 只对 `Paused` 发续跑，避免与在飞任务抢同一 claim）。 -/
theorem replay_when_not_paused_keeps_phase (s : St) (hp : s.phase ≠ .paused) :
    (replayStep s).phase = s.phase := by
  cases hph : s.phase
  case paused => exact absurd hph hp
  all_goals simp [replayStep, hph]

/-- 完成之后的重放不回头：章节仍已完成，正文计数不再变化。 -/
theorem replay_after_completion_keeps_done :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .resume, .draft, .replay] {}).phase
        = .done
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .resume, .draft, .replay] {}).draftCalls
        = 1 := by
  decide

/-- 重复放行是幂等的：第二次裁决不改变状态，之后照常完成且计划只花一次。 -/
theorem repeated_approval_is_idempotent :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .decide 3 7 .approve] {}).phase
        = .paused
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .decide 3 7 .approve] {}).gate
          = some { chapter := 3, fingerprint := 7, status := .approved }
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .decide 3 7 .approve,
          .resume, .draft] {}).phase = .done
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .approve, .decide 3 7 .approve,
          .resume, .draft] {}).planCalls = 1 := by
  decide

/-- 设关卡不扩大预算：放行路径与修复前花掉同样多的计划调用。 -/
theorem gate_adds_no_model_call :
    (run .gateOn [.plan 3 7 .declaredMajor] {}).planCalls
      = (run .legacy [.plan 3 7 .declaredMajor] {}).planCalls := by
  decide

/-! ## G. 否决与终态 -/

/-- 指纹不符的放行不能打开另一版方向：批次仍在等待，关卡仍 pending。 -/
theorem mismatched_fingerprint_keeps_gate_pending :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 8 .approve, .draft] {}).phase = .paused
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 8 .approve, .draft] {}).gate
          = some { chapter := 3, fingerprint := 7 } := by
  decide

/-- 具体轨迹：否决之后起草与续跑都不再产生正文。 -/
theorem rejection_is_terminal :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .reject] {}).phase = .cancelled
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .reject, .draft, .resume] {}).phase
          = .cancelled
      ∧ (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .reject, .draft, .resume] {}).draftCalls
          = 0 := by
  decide

/-- 否决保留已花的调用：计划那一次仍然记账（成本不被抹掉）。 -/
theorem rejection_keeps_spend :
    (run .gateOn [.plan 3 7 .declaredMajor, .decide 3 7 .reject] {}).planCalls = 1 := by
  decide

/-- 等待中的关卡一定是 pending（记录是唯一权威，重启后从记录重建同一状态）。 -/
theorem paused_state_holds_pending_gate :
    (run .gateOn [.plan 3 7 .declaredMajor] {}).gate
      = some { chapter := 3, fingerprint := 7 } := by
  decide

/-! ## H. 安全性质：起草正文只能发生在指纹一致的放行之后 -/

/-- 放行判定为真时，关卡确实存在、已 approved，且指纹与影响记录一致。 -/
theorem approvedFor_sound (gate : Option Gate) (record : ImpactRecord)
    (h : approvedFor gate record = true) :
    ∃ g, gate = some g ∧ g.status = .approved ∧ g.fingerprint = record.fingerprint := by
  cases gate with
  | none => simp [approvedFor] at h
  | some g =>
      by_cases hc : g.status = .approved ∧ g.fingerprint = record.fingerprint
      · exact ⟨g, rfl, hc⟩
      · simp [approvedFor, hc] at h

/-- 反向：指纹一致的 approved 关卡一定通过放行判定。 -/
theorem approvedFor_complete (g : Gate) (record : ImpactRecord)
    (hs : g.status = .approved) (hf : g.fingerprint = record.fingerprint) :
    approvedFor (some g) record = true := by
  simp [approvedFor, hs, hf]

theorem non_draft_preserves_draft_calls (p : Policy) (a : Action) (s : St) (hd : a ≠ .draft) :
    (apply p a s).draftCalls = s.draftCalls := by
  cases a with
  | draft => exact absurd rfl hd
  | plan c f d =>
      cases hs : s.phase
      · simp only [apply, planStep, hs]
        cases parseImpact d <;> cases p <;> rfl
      all_goals simp only [apply, planStep, hs]
  | planCrash c f d =>
      cases hs : s.phase
      · simp only [apply, planCrashStep, hs]
      all_goals simp only [apply, planCrashStep, hs]
  | decide c f v =>
      cases hs : s.phase
      case paused =>
        cases hg : s.gate with
        | none => simp only [apply, decideStep, hs, hg]
        | some g =>
            cases hgs : g.status
            case pending =>
              by_cases hb : g.chapter = c ∧ g.fingerprint = f
              · simp [apply, decideStep, hs, hg, hgs, hb]; cases v <;> rfl
              · simp [apply, decideStep, hs, hg, hgs, hb]
            case approved => simp only [apply, decideStep, hs, hg, hgs]
            case rejected => simp only [apply, decideStep, hs, hg, hgs]
      all_goals simp only [apply, decideStep, hs]
  | reimpact c f d => simp [apply, reimpactStep]
  | resume =>
      cases hs : s.phase
      case paused =>
        cases hg : s.gate with
        | none => simp only [apply, resumeStep, hs, hg]
        | some g =>
            cases hgs : g.status
            case pending => simp only [apply, resumeStep, hs, hg, hgs]
            case approved => simp only [apply, resumeStep, hs, hg, hgs]
            case rejected => simp only [apply, resumeStep, hs, hg, hgs]
      all_goals simp only [apply, resumeStep, hs]
  | replay =>
      cases hs : s.phase
      case paused =>
        cases hg : s.gate with
        | none => simp only [apply, replayStep, hs, hg]
        | some g =>
            cases hgs : g.status
            case pending => simp only [apply, replayStep, hs, hg, hgs]
            case approved => simp only [apply, replayStep, hs, hg, hgs]
            case rejected => simp only [apply, replayStep, hs, hg, hgs]
      all_goals simp only [apply, replayStep, hs]
  | next =>
      cases hs : s.phase
      case done => simp only [apply, nextChapterStep, hs]
      all_goals simp only [apply, nextChapterStep, hs]

theorem draft_step_requires_matching_approval (s s' : St) (record : ImpactRecord)
    (hr : s.impact = some record) (hmajor : record.impact = .major)
    (hs' : s' = apply .gateOn .draft s) (h : s'.draftCalls = s.draftCalls + 1) :
    ∃ g, s.gate = some g ∧ g.status = .approved ∧ g.fingerprint = record.fingerprint := by
  subst hs'
  cases hp : s.phase
  case idle => simp only [apply, draftStep, hp] at h; omega
  case drafting =>
    by_cases hok : approvedFor s.gate record = true
    · exact approvedFor_sound s.gate record hok
    · exfalso
      cases hrj : gateRejected s
      · simp [apply, draftStep, hp, gatedDraft, hr, hmajor, hok, hrj] at h
      · simp [apply, draftStep, hp, gatedDraft, hr, hmajor, hok, hrj] at h
  case paused => simp only [apply, draftStep, hp] at h; omega
  case done => simp only [apply, draftStep, hp] at h; omega
  case cancelled => simp only [apply, draftStep, hp] at h; omega

/-- 关卡已否决时，动笔前的守卫不改写状态、不动笔、不改关卡
    （对应 `RequireDirectionReleaseAsync` 的 `Incomplete("direction-rejected:…")` 分支）。 -/
theorem rejected_gate_guard_keeps_state (s : St) (record : ImpactRecord) (g : Gate)
    (hp : s.phase = .drafting) (hr : s.impact = some record) (hmajor : record.impact = .major)
    (hg : s.gate = some g) (hgr : g.status = .rejected) :
    apply .gateOn .draft s = s := by
  simp [apply, draftStep, hp, gatedDraft, hr, hmajor, approvedFor, gateRejected, hg, hgr]

/-- 后续章节停在新关卡等裁决时，重放早先那次放行只返回当前批次：不动笔、不改关卡、不闯新关卡。 -/
theorem replay_while_later_gate_pending_keeps_state :
    (run .gateOn [.plan 2 5 .declaredMajor, .decide 2 5 .approve, .resume, .draft, .next,
      .plan 3 9 .declaredMajor, .replay] {}).phase = .paused
      ∧ (run .gateOn [.plan 2 5 .declaredMajor, .decide 2 5 .approve, .resume, .draft, .next,
          .plan 3 9 .declaredMajor, .replay] {}).gate
          = some { chapter := 3, fingerprint := 9 }
      ∧ (run .gateOn [.plan 2 5 .declaredMajor, .decide 2 5 .approve, .resume, .draft, .next,
          .plan 3 9 .declaredMajor, .replay] {}).draftCalls = 1 := by
  decide

/-- 任意轨迹、任意一步：只要这一步真的写下正文，当时该章的影响记录必有指纹一致的 approved 关卡。
    轨迹是若干步的串联，因此这条逐帧性质覆盖任意动作序列的任意位置（见 `run` 的递归定义）。 -/
theorem any_prefix_draft_step_requires_approval
    (before : List Action) (a : Action) (s : St) (record : ImpactRecord)
    (hr : (run .gateOn before s).impact = some record) (hmajor : record.impact = .major)
    (h : (apply .gateOn a (run .gateOn before s)).draftCalls
          = (run .gateOn before s).draftCalls + 1) :
    ∃ g, (run .gateOn before s).gate = some g ∧ g.status = .approved
      ∧ g.fingerprint = record.fingerprint := by
  cases a with
  | draft => exact draft_step_requires_matching_approval _ _ record hr hmajor rfl h
  | plan c f d =>
      have hp := non_draft_preserves_draft_calls .gateOn (.plan c f d) (run .gateOn before s) (by simp)
      rw [hp] at h
      omega
  | planCrash c f d =>
      have hp := non_draft_preserves_draft_calls .gateOn (.planCrash c f d) (run .gateOn before s) (by simp)
      rw [hp] at h
      omega
  | decide c f v =>
      have hp := non_draft_preserves_draft_calls .gateOn (.decide c f v) (run .gateOn before s) (by simp)
      rw [hp] at h
      omega
  | reimpact c f d =>
      have hp := non_draft_preserves_draft_calls .gateOn (.reimpact c f d) (run .gateOn before s) (by simp)
      rw [hp] at h
      omega
  | resume =>
      have hp := non_draft_preserves_draft_calls .gateOn .resume (run .gateOn before s) (by simp)
      rw [hp] at h
      omega
  | replay =>
      have hp := non_draft_preserves_draft_calls .gateOn .replay (run .gateOn before s) (by simp)
      rw [hp] at h
      omega
  | next =>
      have hp := non_draft_preserves_draft_calls .gateOn .next (run .gateOn before s) (by simp)
      rw [hp] at h
      omega

end LongeFormal.Novel.ProductionGate
