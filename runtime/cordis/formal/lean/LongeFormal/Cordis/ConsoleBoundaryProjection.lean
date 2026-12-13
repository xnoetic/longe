/-
# LongeFormal.Cordis.ConsoleBoundaryProjection —— #1030 R04 边界/证据投影的消费语义模型

## 对应源
- src/Cordis.Console/ConsoleApi.cs：`ConsoleApi.ProjectBoundary`、
  `ConsoleApi.ProjectInvocationEvidenceAsync`、`BoundaryStateName`（可用性缺席/不支持的
  显式语义、两轴透传、条目只含声明字段）。
- src/Cordis.Console/ConsoleBoundaryProjection.cs：`ConsoleBoundaryProjection.Version`、
  `ConsoleInvocationEvidenceSnapshot`（`Available`/`UnavailableReason`/`HistoryRetained`）。
- src/Longe.Web.CordisConsole/ConsoleInvocationEvidenceBridge.cs：严格枚举读取
  （`ReadEnum`）、版本校验、`ProjectionResult`（跳过旧事件 / 解析成功 / 不可信拒绝）。
- web/packages/longe/client-cordis-health/src/client/boundary-view.ts：
  `boundaryAvailability`、`evidenceAvailability`、`boundaryStateBadge`、
  `evidenceEntryView`、`evidenceBoundaryStatus`。
- web/packages/longe/client-cordis-health/tests/boundary-view.client.spec.ts：同一组
  反例的 JS 侧回归。

## 建模假设
- 只建模“消费/展示契约”的判定语义，不建模 JSON 解析、C# 枚举名匹配或 React 渲染：
  1. 可用性缺席/不支持时不得暴露任何条目（更不会渲染 ok）；
  2. execution certainty 只有显式 DefinitelyNotDispatched 才展示“未派发”，未知/未来值
     保守按 Unknown 且 may-have-executed = true；
  3. 两轴不合并：completed 的业务完成不会因交付失败被改写成“远端未执行”，Unknown 永不
     渲染成功，也不产生自动重试动作；
  4. 关联判定：exact instance 下 mount、activation generation 与 connection epoch 全部
     已知且相等才 current；任一已知不同即 stale；任一未知即 unverified。换 token 的旧实例
     只能沿稳定 mount 判为 stale，不按逻辑名伪关联；
  5. 证据来源不可用时 historyRetained 是“无声明”（noClaim），不得展示成“历史未保留”。
- 抽象掉：具体字符串格式、UI 文案、CSS 徽章颜色、HTTP/认证与真实 authority 读取。

## 抽象掉了什么
- 候选边界已按 adapter kind 过滤；模型不重复携带 kind，跨适配器的同名 mount 不在候选集内。
- `Option String`/`Option Nat` 代替 wire 上的 null；`Identity` 不含 contract version
  （与关联判定无关）；事件时间/排序与条目上限不建模（属实现细节，由 C#/TS 单测覆盖）。
-/
namespace LongeFormal.Cordis.ConsoleBoundaryProjection

/-! ## 投影可用性：不可用不是空集成功 -/

/-- 边界/证据投影在消费侧的可用性。`absent` = 来源缺席，`unsupportedVersion` = 版本未知。 -/
inductive Availability where
  | absent
  | unsupportedVersion
  | available
  deriving DecidableEq, Repr

/-- 渲染徽章；只有 ready 是 ok。 -/
inductive Badge where
  | ok
  | info
  | warn
  | bad
  | muted
  deriving DecidableEq, Repr

/-- 边界生命周期状态；未识别值单独建模，不落回某个已知状态。 -/
inductive LifecycleState where
  | starting
  | ready
  | retiring
  | unavailable
  | disposed
  | unrecognized
  deriving DecidableEq, Repr

/-- 徽章是否为 ok。 -/
def Badge.isOk : Badge → Bool
  | .ok => true
  | _ => false

/-- 生命周期状态到徽章的展示映射（对应 TS `boundaryStateBadge`）。 -/
def badgeOf : LifecycleState → Badge
  | .ready => .ok
  | .starting => .info
  | .retiring => .warn
  | .unavailable => .bad
  | .disposed => .muted
  | .unrecognized => .warn

/-- 只有 available 暴露条目；absent/unsupportedVersion 一律隐藏。 -/
def exposed (a : Availability) (entries : List LifecycleState) : List LifecycleState :=
  match a with
  | .available => entries
  | .absent => []
  | .unsupportedVersion => []

theorem absent_hides_entries (entries : List LifecycleState) : exposed .absent entries = [] := rfl

theorem unsupported_hides_entries (entries : List LifecycleState) :
    exposed .unsupportedVersion entries = [] := rfl

/-- ok 只可能来自 ready：未知状态永远不会被渲染为成功。 -/
theorem exposed_ok_only_from_ready
    {a : Availability} {entries : List LifecycleState} {s : LifecycleState}
    (_hs : s ∈ exposed a entries) (hok : (badgeOf s).isOk = true) : s = .ready := by
  cases a with
  | absent => simp [exposed] at _hs
  | unsupportedVersion => simp [exposed] at _hs
  | available => cases s <;> simp [badgeOf, Badge.isOk] at hok ⊢

/-! ## execution certainty：只有显式未派发才展示未派发 -/

/-- 消费侧读到的执行确定性；`unrecognized` 覆盖未来枚举/非法形状（保守未知）。 -/
inductive Certainty where
  | definitelyNotDispatched
  | outcomeUnknown
  | completed
  | unrecognized
  deriving DecidableEq, Repr

/-- 展示处置。 -/
inductive Disposition where
  | notDispatched
  | outcomeUnknown
  | completed
  | completedDeliveryFailed
  | unknownCertainty
  deriving DecidableEq, Repr

/-- 是否可能已执行（远端可能已执行）。 -/
def mayHaveExecuted : Certainty → Bool
  | .definitelyNotDispatched => false
  | _ => true

/-- 单条证据的展示处置（对应 TS `evidenceEntryView`）；`delivered` 只影响 completed 的交付轴。 -/
def disposition (c : Certainty) (delivered : Bool) : Disposition :=
  match c with
  | .definitelyNotDispatched => .notDispatched
  | .outcomeUnknown => .outcomeUnknown
  | .completed => if delivered then .completed else .completedDeliveryFailed
  | .unrecognized => .unknownCertainty

theorem only_explicit_not_dispatched (delivered : Bool) :
    disposition .definitelyNotDispatched delivered = .notDispatched := rfl

theorem unrecognized_is_unknown_and_may_have_executed (delivered : Bool) :
    disposition .unrecognized delivered = .unknownCertainty
      ∧ mayHaveExecuted .unrecognized = true := by
  constructor <;> rfl

/-- 未知确定性绝不放大为“未派发”。 -/
theorem unrecognized_never_not_dispatched (delivered : Bool) :
    disposition .unrecognized delivered ≠ .notDispatched := by
  cases delivered <;> decide

/-- Unknown 永不渲染成功。 -/
theorem unknown_never_completed (delivered : Bool) :
    disposition .outcomeUnknown delivered ≠ .completed := by
  cases delivered <;> decide

/-- 业务完成保留业务事实，只把交付轴单独标记（不反写成未执行）。 -/
theorem completed_keeps_delivery_axis (delivered : Bool) :
    disposition .completed delivered = (if delivered then .completed else .completedDeliveryFailed) := rfl

/-- 非显式未派发的类别都视为可能已执行。 -/
theorem only_explicit_may_not_have_executed :
    mayHaveExecuted .definitelyNotDispatched = false
      ∧ mayHaveExecuted .outcomeUnknown = true
      ∧ mayHaveExecuted .completed = true
      ∧ mayHaveExecuted .unrecognized = true := ⟨rfl, rfl, rfl, rfl⟩

/- 消费面不生成自动重试动作（只作正文事实说明；本模块不定义恒 false 的动作函数，
也不声称运行时执行面的重试策略保证）。 -/

/-- 修复前的消费规则：未知/未来 certainty 也落回未派发（危险确定性放大）。 -/
def oldDisposition (c : Certainty) (delivered : Bool) : Disposition :=
  match c with
  | .definitelyNotDispatched => .notDispatched
  | .outcomeUnknown => .outcomeUnknown
  | .completed => if delivered then .completed else .completedDeliveryFailed
  | .unrecognized => .notDispatched

/-- 历史缺陷反例：旧规则把未知枚举放大成“未派发”。 -/
theorem old_rule_amplifies_unknown (delivered : Bool) :
    oldDisposition .unrecognized delivered = .notDispatched := rfl

/-- 修复后同一输入不再放大：未知保持 unknownCertainty。 -/
theorem fixed_rule_keeps_unknown (delivered : Bool) :
    disposition .unrecognized delivered = .unknownCertainty := rfl

/-- 新旧规则在未知输入上确实不同（不是改名）。 -/
theorem fixation_changes_unknown (delivered : Bool) :
    oldDisposition .unrecognized delivered ≠ disposition .unrecognized delivered := by
  cases delivered <;> decide

/-! ## 证据关联：已知且相等才 current -/

/-- 单字段三态比较；任一未知即 unknown。 -/
inductive Cmp where
  | equal
  | differ
  | unknown
  deriving DecidableEq, Repr

def cmpOpt {α : Type} [DecidableEq α] (a b : Option α) : Cmp :=
  match a, b with
  | some x, some y => if x = y then .equal else .differ
  | _, _ => .unknown

/-- 边界身份投影（不含 contract version 等与关联无关的字段）。 -/
structure Identity where
  instanceId : String
  mountId : Option String
  activationGeneration : Option Nat
  connectionEpoch : Option String
  deriving DecidableEq, Repr

/-- mount、activation、epoch 三个字段的比较。 -/
def fieldComparisons (a b : Identity) : List Cmp :=
  [cmpOpt a.mountId b.mountId,
   cmpOpt a.activationGeneration b.activationGeneration,
   cmpOpt a.connectionEpoch b.connectionEpoch]

/-- 证据与当前边界的关联状态；没有“可复用”这种状态。 -/
inductive LinkStatus where
  | current
  | staleEpoch
  | unverified
  deriving DecidableEq, Repr

/-- 同一 instance 下的关联判定（对应 TS `evidenceBoundaryStatus` 的 exact 分支）。 -/
def linkSameInstance (a b : Identity) : LinkStatus :=
  let cs := fieldComparisons a b
  if cs.any (fun c => c == .differ) then .staleEpoch
  else if cs.all (fun c => c == .equal) then .current
  else .unverified

theorem link_current_all_equal (a b : Identity) (h : linkSameInstance a b = .current) :
    (fieldComparisons a b).all (fun c => c == .equal) = true := by
  unfold linkSameInstance at h
  by_cases hDiffer : (fieldComparisons a b).any (fun c => c == .differ) = true
  · rw [if_pos hDiffer] at h
    exact absurd h (by decide)
  · rw [if_neg hDiffer] at h
    by_cases hEqual : (fieldComparisons a b).all (fun c => c == .equal) = true
    · exact hEqual
    · rw [if_neg hEqual] at h
      exact absurd h (by decide)

private theorem link_current_components (a b : Identity) (h : linkSameInstance a b = .current) :
    cmpOpt a.mountId b.mountId = .equal
      ∧ cmpOpt a.activationGeneration b.activationGeneration = .equal
      ∧ cmpOpt a.connectionEpoch b.connectionEpoch = .equal := by
  have hAll := link_current_all_equal a b h
  simpa [fieldComparisons, List.all_cons, List.all_nil, Bool.and_eq_true_iff,
    Bool.and_true, beq_iff_eq] using hAll

private theorem cmpOpt_equal_some {α : Type} [DecidableEq α] {a b : Option α}
    (h : cmpOpt a b = .equal) : ∃ x, a = some x ∧ b = some x := by
  cases a with
  | none => simp [cmpOpt] at h
  | some x =>
    cases b with
    | none => simp [cmpOpt] at h
    | some y =>
      by_cases hxy : x = y
      · exact ⟨x, rfl, by simpa [hxy] using rfl⟩
      · simp [cmpOpt, hxy] at h

/-- current 要求三个字段都已知且相等。 -/
theorem current_implies_all_known_equal (a b : Identity) (h : linkSameInstance a b = .current) :
    (∃ m, a.mountId = some m ∧ b.mountId = some m)
      ∧ (∃ g, a.activationGeneration = some g ∧ b.activationGeneration = some g)
      ∧ (∃ e, a.connectionEpoch = some e ∧ b.connectionEpoch = some e) := by
  have hc := link_current_components a b h
  exact ⟨cmpOpt_equal_some hc.1, cmpOpt_equal_some hc.2.1, cmpOpt_equal_some hc.2.2⟩

/-- 任一字段未知（这里以 mount 缺失为例）不得判为 current。 -/
theorem none_field_not_current (a b : Identity) (h : a.mountId = none) :
    linkSameInstance a b ≠ .current := by
  intro hc
  obtain ⟨⟨m, hm, _⟩, _, _⟩ := current_implies_all_known_equal a b hc
  rw [h] at hm
  simp at hm

/-- 已知且不同的 epoch 不得判为 current（旧代次是 stale 而不是 current）。 -/
theorem differing_epoch_not_current (a b : Identity)
    (ha : a.connectionEpoch = some "old") (hb : b.connectionEpoch = some "new") :
    linkSameInstance a b ≠ .current := by
  intro hc
  obtain ⟨_, _, ⟨e, he1, he2⟩⟩ := current_implies_all_known_equal a b hc
  rw [ha] at he1
  rw [hb] at he2
  exact absurd (he1.trans he2.symm) (by decide)

def exampleCurrent : Identity where
  instanceId := "token-a"
  mountId := some "fiber-7"
  activationGeneration := some 42
  connectionEpoch := some "token-a"

def exampleReconnected : Identity where
  instanceId := "token-b"
  mountId := some "fiber-7"
  activationGeneration := some 42
  connectionEpoch := some "token-b"

def exampleMissingMount : Identity where
  instanceId := "token-a"
  mountId := none
  activationGeneration := some 42
  connectionEpoch := some "token-a"

/-- 同 mount、同 activation 但换 token：旧实例只能是 stale（沿稳定 mount 识别）。 -/
theorem changed_token_same_mount_is_stale :
    linkSameInstance exampleCurrent exampleReconnected = .staleEpoch := by decide

/-- 完全相同的已知字段才是 current。 -/
theorem same_known_fields_is_current :
    linkSameInstance exampleCurrent exampleCurrent = .current := by decide

/-- mount 未知时保守 unverified，不冒认 current。 -/
theorem missing_mount_is_unverified :
    linkSameInstance exampleMissingMount exampleCurrent = .unverified := by decide

/- 消费面不提供“复用”控件（只作正文事实说明；不定义恒 false 的动作函数，
也不代替宿主对引用有效性的运行时保证）。 -/

/-- 修复前的关联规则：直接取同 instance 的第一个候选（对应 TS 旧 `find`）。 -/
def linkFirstMatch (e : Identity) (cs : List Identity) : LinkStatus :=
  match cs.find? (fun b => b.instanceId == e.instanceId) with
  | some b => linkSameInstance e b
  | none => .unverified

/-! ## 多候选关联（Wasm 同 runtime 多包）：优先真实 mount，歧义不冒认 -/

/-- 三个字段全部已知且相等。 -/
def knownEqual (a b : Identity) : Prop :=
  a.mountId = b.mountId ∧ a.mountId ≠ none
    ∧ a.activationGeneration = b.activationGeneration ∧ a.activationGeneration ≠ none
    ∧ a.connectionEpoch = b.connectionEpoch ∧ a.connectionEpoch ≠ none

/-- 存在至少一个已知且不相等的字段。 -/
def knownDiffer (a b : Identity) : Prop :=
  (a.mountId ≠ none ∧ b.mountId ≠ none ∧ a.mountId ≠ b.mountId)
    ∨ (a.activationGeneration ≠ none ∧ b.activationGeneration ≠ none
      ∧ a.activationGeneration ≠ b.activationGeneration)
    ∨ (a.connectionEpoch ≠ none ∧ b.connectionEpoch ≠ none
      ∧ a.connectionEpoch ≠ b.connectionEpoch)

private theorem knownEqual_components {a b : Identity} (h : knownEqual a b) :
    a.mountId = b.mountId ∧ b.mountId ≠ none
      ∧ a.activationGeneration = b.activationGeneration ∧ b.activationGeneration ≠ none
      ∧ a.connectionEpoch = b.connectionEpoch ∧ b.connectionEpoch ≠ none := by
  obtain ⟨h1, h2, h3, h4, h5, h6⟩ := h
  exact ⟨h1, by rw [← h1]; exact h2, h3, by rw [← h3]; exact h4, h5, by rw [← h5]; exact h6⟩

private theorem knownDiffer_not_knownEqual {a b : Identity} (h : knownDiffer a b) :
    ¬ knownEqual a b := by
  intro he
  obtain ⟨he1, _, he3, _, he5, _⟩ := he
  rcases h with h | h | h
  · exact h.2.2 he1
  · exact h.2.2 he3
  · exact h.2.2 he5

/--
多候选关联（对应 TS `evidenceBoundaryStatus` 的候选逻辑）：
- 同 instance 候选为空时退化为按真实 mount 的旧代识别；
- 有候选时优先按证据 mount 过滤；过滤为空且所有候选 mount 都已知才算 stale；
- 恰好一个候选三字段全等才 current；多个全等是岐义 → unverified；
- 所有候选都成对 stale 才 stale；任一候选含未知字段则不冒认 stale/current。
在 `byMount` 候选内复用单候选对比 `linkSameInstance`，保持两处判定一致。
`List.filter` 天然不依赖候选数组顺序。
-/
def linkCandidates (e : Identity) (cs : List Identity) : LinkStatus :=
  let sameInstance := cs.filter (fun b => b.instanceId == e.instanceId)
  match sameInstance with
  | [] =>
      match e.mountId with
      | none => .unverified
      | some m => if cs.any (fun b => b.mountId == some m) then .staleEpoch else .unverified
  | _ =>
      let byMount : List Identity :=
        match e.mountId with
        | none => sameInstance
        | some m => sameInstance.filter (fun b => b.mountId == some m)
      if e.mountId.isSome && byMount.isEmpty then
        if sameInstance.all (fun b => b.mountId.isSome) then .staleEpoch else .unverified
      else
        let states := byMount.map (linkSameInstance e)
        let equalCount := (states.filter (fun s => s == .current)).length
        if equalCount = 1 then .current
        else if 1 < equalCount then .unverified
        else if states.all (fun s => s == .staleEpoch) then .staleEpoch
        else .unverified

/-- Wasm 同 runtime 的两个包：同一 instanceId、不同 mount/epoch。 -/
def wasmPackageA : Identity where
  instanceId := "runtime-1"
  mountId := some "pkg-a"
  activationGeneration := some 1
  connectionEpoch := some "epoch-a"

def wasmPackageB : Identity where
  instanceId := "runtime-1"
  mountId := some "pkg-b"
  activationGeneration := some 2
  connectionEpoch := some "epoch-b"

/-- 证据指向第二个包（同 runtime、不同 mount/epoch）。 -/
def evidenceForPackageB : Identity where
  instanceId := "runtime-1"
  mountId := some "pkg-b"
  activationGeneration := some 2
  connectionEpoch := some "epoch-b"

/-- 命中第二个包不得因第一个候选（不同 mount）被误判 stale。 -/
theorem second_wasm_package_is_current :
    linkCandidates evidenceForPackageB [wasmPackageA, wasmPackageB] = .current := by decide

/-- 交换候选顺序结果不变（不依赖数组顺序）。 -/
theorem second_wasm_package_order_irrelevant :
    linkCandidates evidenceForPackageB [wasmPackageB, wasmPackageA]
      = linkCandidates evidenceForPackageB [wasmPackageA, wasmPackageB] := by decide

/-- 证据 mount 未知时同 instance 候选岐义，不冒认确定性。 -/
theorem ambiguous_wasm_mount_is_unverified :
    linkCandidates { evidenceForPackageB with mountId := none } [wasmPackageA, wasmPackageB]
      = .unverified := by decide

/-- 同 instance 但所有候选 mount 都已知且不匹配：明确异挂载。 -/
theorem unmatched_wasm_mount_is_stale :
    linkCandidates { evidenceForPackageB with mountId := some "pkg-c" } [wasmPackageA, wasmPackageB]
      = .staleEpoch := by decide

/-- 历史缺陷反例（旧规则）：第二个包被同 instance 的第一个候选误判为 stale。 -/
theorem old_first_match_misjudges_second_wasm_package :
    linkFirstMatch evidenceForPackageB [wasmPackageA, wasmPackageB] = .staleEpoch := by decide

/-- 修复后同一输入命中第二个包（真实 mount 优先）→ current。 -/
theorem fixed_rule_judges_second_wasm_package :
    linkCandidates evidenceForPackageB [wasmPackageA, wasmPackageB] = .current := by decide

/-- 新旧规则在第二个包上确实不同（不是改名）。 -/
theorem fixation_changes_wasm_association :
    linkFirstMatch evidenceForPackageB [wasmPackageA, wasmPackageB]
      ≠ linkCandidates evidenceForPackageB [wasmPackageA, wasmPackageB] := by decide

/-! ## 证据来源可用性：不可用不主张“历史未保留” -/

inductive EvidenceAvailability where
  | absent
  | unsupportedVersion
  | available
  deriving DecidableEq, Repr

/-- 历史保留声明；noClaim = 不作声明（不可观察）。 -/
inductive HistoryNote where
  | noClaim
  | retained
  | notRetained
  deriving DecidableEq, Repr

/-- 只有可用来源才能给出保留/未保留结论。 -/
def historyNote (a : EvidenceAvailability) (retained : Bool) : HistoryNote :=
  match a with
  | .available => if retained then .retained else .notRetained
  | .absent => .noClaim
  | .unsupportedVersion => .noClaim

theorem absent_never_claims_not_retained (retained : Bool) :
    historyNote .absent retained ≠ .notRetained := by
  cases retained <;> decide

theorem unsupported_never_claims_not_retained (retained : Bool) :
    historyNote .unsupportedVersion retained ≠ .notRetained := by
  cases retained <;> decide

theorem available_reports_retention (retained : Bool) :
    historyNote .available retained = (if retained then .retained else .notRetained) := rfl

/-- 投影版本支持判定（对应 C# `ProjectionVersion == Version` 与 TS 升级提示的判定源）。 -/
def versionSupported (supported actual : Nat) : Bool := supported == actual

theorem unknown_version_is_unsupported (actual : Nat) (h : actual ≠ 1) :
    versionSupported 1 actual = false := by
  change (1 == actual) = false
  cases hb : (1 == actual) with
  | false => rfl
  | true => exact absurd (beq_iff_eq.mp hb).symm h

end LongeFormal.Cordis.ConsoleBoundaryProjection
