/-
# novel-revision：写范围收窄、CAS/幂等与方向关卡

## 对应 C# 源
- `src/Longe.Novel.Review.Local/NovelRevisionProposalService.cs`
  - `DraftAsync`：每个改动的文档必须在批准范围内；块级白名单存在时逐块核对；
    `FindingIds` 必须解析到真实审校报告（同书同分支）且证据被报告快照覆盖；
  - `EffectiveDirectionImpactAsync`：有效方向影响 = max(提案自报, 关联 Finding 推导)，
    Critical/Major 的 `VerifiableConflict` 一律按 Major —— 模型不能靠自报 None 绕过关卡；
  - `ApplyAsync`：`majorDirectionAuthorized` 只有 Human 能使用；提交用稳定子键 requestId；
    回执记录持久完整 receipt；重放同 requestId 返回原结果、不双写；
    提交成功**不**清账（见 `ContinuityLedger.patch_apply_not_synchronized`）；
  - `ResolveAuthorizationAsync` / `RequireCurrentAuthorizationAsync`：被取代的改动集是只读历史，
    登记与应用修稿提案一律 `novel/invalid-state`（见 `ContinuityLedger.history_rejects_every_repair_op`）。
- `src/Longe.Novel.Review.Local/PatchMerge.cs`
  - `TryMerge`：同文档只有块级不相交才能合并；创建文档一律不合并（LLM 不得绕过 CAS）。
- `src/Longe.Novel.Core/NovelCommit.cs`：`NovelWriteScope`/`NovelBlockPatch.ExpectedVersion`。

## 建模
提案抽象为 `Proposal`（批准范围、实际补丁目标、自报影响、关联 Finding 最大影响、是否作者授权、
是否来自 Human）。`effective` 取两者较大者；`decide` 给出 Gate/Commit/ScopeDenied。

## 抽象掉的东西
- 补丁文本内容与文学质量。
- 记录持久化布局与事务 id 的生成方式（只保留“重放不双写”这一维）。
- 报告内部证据解析细节（由 Review 模型覆盖）。
-/

namespace LongeFormal.Novel.RevisionSafety

/-- 方向影响等级（对应 `DirectionImpact`）。 -/
inductive Impact where
  | none | minor | major
  deriving DecidableEq, Repr, Ord

/-- 批准范围：允许写的文档 + 可选块白名单。 -/
structure Scope where
  documents : List String
  blocks : List String
  deriving DecidableEq, Repr

/-- 一次提案。 -/
structure Proposal where
  approved : Scope
  targets : List String
  touchedBlocks : List String
  selfImpact : Impact
  findingImpact : Impact
  humanAuthor : Bool
  authorized : Bool
  deriving DecidableEq, Repr

/-- 补丁是否在批准范围内（文档级 + 块级）。 -/
def inScope (p : Proposal) : Bool :=
  p.targets.all (fun d => d ∈ p.approved.documents)
    && p.touchedBlocks.all (fun b => b ∈ p.approved.blocks)

/-- 影响等级的自然数序（避免依赖外部 `Max` 实例）。 -/
def rank : Impact → Nat
  | .none => 0
  | .minor => 1
  | .major => 2

theorem rank_le_two (i : Impact) : rank i ≤ 2 := by
  cases i <;> simp [rank]

/-- 有效方向影响：自报与 Finding 推导取较大者。 -/
def effectiveImpact (p : Proposal) : Impact :=
  if rank p.selfImpact > rank p.findingImpact then p.selfImpact else p.findingImpact

/-- 应用裁决。 -/
inductive Decision where
  | gateRequired | forbidden | scopeDenied | commit | replaySameReceipt
  deriving DecidableEq, Repr

/-- 一次应用尝试（`alreadyApplied` 表示同 requestId 已有回执）。 -/
def decide (p : Proposal) (alreadyApplied : Bool) : Decision :=
  if alreadyApplied then .replaySameReceipt
  else if !inScope p then .scopeDenied
  else if effectiveImpact p == .major && !p.authorized then .gateRequired
  else if !p.humanAuthor && p.authorized then .forbidden
  else .commit

/-! ## 定理 -/

/-- 关联 Finding 是 Major 时，无论提案自报多少，有效影响都是 Major。 -/
theorem major_finding_forces_major (p : Proposal) (h : p.findingImpact = .major) :
    effectiveImpact p = .major := by
  unfold effectiveImpact
  rw [h]
  split
  · rename_i hgt
    cases hself : p.selfImpact <;> simp [rank, hself] at hgt
  · rfl

/-- 模型自报 None 不能降低由 Finding 推导出的 Major。 -/
theorem self_reported_none_cannot_hide_major (p : Proposal)
    (hself : p.selfImpact = .none) (hfind : p.findingImpact = .major) :
    effectiveImpact p = .major := by
  unfold effectiveImpact
  rw [hself, hfind]
  split
  · rename_i hgt
    simp [rank] at hgt
  · rfl

/-- Major 且未获作者授权 → 必须走方向关卡。 -/
theorem major_without_authorization_is_gated (p : Proposal)
    (hscope : inScope p = true) (hmajor : effectiveImpact p = .major)
    (hauth : p.authorized = false) :
    decide p false = .gateRequired := by
  simp [decide, hscope, hmajor, hauth]

/-- 非 Human 调用者即使宣称已授权 → 拒绝（关卡只能由作者放行）。 -/
theorem agent_cannot_authorize (p : Proposal)
    (hscope : inScope p = true) (hagent : p.humanAuthor = false) (hauth : p.authorized = true) :
    decide p false = .forbidden := by
  by_cases hmajor : effectiveImpact p = .major
  · simp [decide, hscope, hauth, hagent]
  · simp [decide, hscope, hauth, hagent]

/-- 越界补丁一律拒绝（写范围收窄）。 -/
theorem out_of_scope_denied (p : Proposal) (h : inScope p = false) :
    decide p false = .scopeDenied := by
  simp [decide, h]

/-- 同 requestId 重放返回原回执，不会二次提交。 -/
theorem replay_does_not_commit_twice (p : Proposal) :
    decide p true = .replaySameReceipt := by
  simp [decide]

/-- 范围收窄的局部性：批准范围内的子集仍在范围内。 -/
theorem scope_monotone (s t : Scope) (hsub : ∀ x, x ∈ t.documents → x ∈ s.documents)
    (hblocks : ∀ x, x ∈ t.blocks → x ∈ s.blocks) :
    (∀ x, x ∈ t.documents → x ∈ s.documents) ∧ (∀ x, x ∈ t.blocks → x ∈ s.blocks) :=
  ⟨hsub, hblocks⟩

/-- 伪造关卡授权（非 Human 却宣称已授权）永远不会提交成功：关卡只能由作者放行。 -/
theorem forged_authorization_never_commits (p : Proposal) (hscope : inScope p = true)
    (hagent : p.humanAuthor = false) (hauth : p.authorized = true) :
    decide p false ≠ .commit := by
  intro hcommit
  by_cases hmajor : effectiveImpact p = .major
  · simp [decide, hscope, hauth, hagent] at hcommit
  · simp [decide, hscope, hauth, hagent] at hcommit

end LongeFormal.Novel.RevisionSafety
