/-
Host R-51..R-55 · #225. Rearview closed-vocabulary trail ledger, honest receipt
monotonicity, STORAGE_PAUSED / disk-full fail-safe guard, and strict 4-column
projection shared by `freeze` and `longe://rearview/<id>`.

实现到模型的映射表

| 实现（`host/Longe.Core/Rearview.cs`） | 模型 |
| --- | --- |
| `RearviewWaypoint` | `Waypoint` |
| `RearviewRules.NormalizeInput` / `NormalizeWaypoint` | `normalizeWaypoint` |
| `RearviewReceipt` | `Receipt` |
| `RearviewSlot` | `Slot` |
| `RearviewSlotEvent` | `SlotEvent` |
| `RearviewRules.StepSlot` | `stepSlot` |
| `RearviewRules.CombineReceipt` | `combineReceipt` |
| `RearviewRules.ShouldPersist` | `shouldPersist` |
| `RearviewEntry.ToPublic` / `RearviewExporter.Freeze` / `ResolvePublic` | `freezeRow` / `resolveReferenceRow` |

方向前提

* 字符串枚举、控制字符与非法 ID 拦截由 `RearviewRules.NormalizeWaypoint` 与 `SanitizeId` 的单元测试核对。
* 双文件 `2 × 2 MiB` 环形滚动、`ENOSPC` 容错、默认回合上下文零注入和零自动上传路径由集成测试与静态扫描核对。
-/
namespace Formal.Rearview

inductive Waypoint where
  | hostBoot | appWire | turn | reference
  | toolRead | toolWrite | provider | localAgent
  | app | mcp | skill | agent
  deriving DecidableEq

inductive InputKind where
  | exact (w : Waypoint)
  | appId | mcpName | skillName | agentName
  | unknown
  deriving DecidableEq

/-- R-51. Closed vocabulary: third-party names collapse to family names; unknown drops fail-closed. -/
def normalizeWaypoint : InputKind → Option Waypoint
  | .exact w => some w
  | .appId => some .app
  | .mcpName => some .mcp
  | .skillName => some .skill
  | .agentName => some .agent
  | .unknown => none

inductive Receipt where
  | ok       -- ✓
  | unknown  -- ?
  | failed   -- !
  deriving DecidableEq

def rank : Receipt → Nat
  | .ok => 0
  | .unknown => 1
  | .failed => 2

/-- Worse mark dominates: ! > ? > ✓. -/
def combineReceipt (a b : Receipt) : Receipt :=
  if rank a ≥ rank b then a else b

structure Slot where
  mark : Receipt
  settled : Bool
  deriving DecidableEq

def initialSlot : Slot := ⟨.unknown, false⟩

inductive SlotEvent where
  | observeOk
  | observeUnknown
  | observeFail
  | expire
  deriving DecidableEq

/-- R-52. Unsettled `?` upgrades to `✓` only on an actual completion receipt.
Once settled, a slot only degrades (`✓ → ? → !`); retries never erase `?` or `!`,
and open-chain timeout (60 minutes) honestly settles at `?`. -/
def stepSlot (s : Slot) : SlotEvent → Slot
  | .observeOk =>
    if !s.settled && s.mark == .unknown then ⟨.ok, true⟩ else s
  | .observeUnknown =>
    if s.mark == .failed then s else ⟨.unknown, true⟩
  | .observeFail => ⟨.failed, true⟩
  | .expire =>
    if s.settled || s.mark == .failed then s else ⟨.unknown, true⟩

def runSlot (s : Slot) (evs : List SlotEvent) : Slot := evs.foldl stepSlot s

/-- R-53. Best-effort fail-safe: paused storage or disk-full stops Rearview writes silently. -/
def shouldPersist (storagePaused diskFull : Bool) : Bool :=
  !(storagePaused || diskFull)

structure PublicRow where
  minute : Nat
  trailId : Nat
  chain : List Waypoint
  mark : Receipt
  deriving DecidableEq

structure LocalLink where
  sessionId : Nat
  operationId : Nat
  deriving DecidableEq

structure LedgerRow where
  publicPart : PublicRow
  localPart : LocalLink
  deriving DecidableEq

/-- R-54, R-55. Both `freeze` and explicit `longe://rearview/<id>` strip local correlation columns. -/
def freezeRow (p : PublicRow) (_l : LocalLink) : PublicRow := p
def resolveReferenceRow (p : PublicRow) (_l : LocalLink) : PublicRow := p

theorem unknown_waypoint_dropped : normalizeWaypoint .unknown = none := rfl

theorem third_party_collapses_to_family :
    normalizeWaypoint .appId = some .app ∧
    normalizeWaypoint .mcpName = some .mcp ∧
    normalizeWaypoint .skillName = some .skill ∧
    normalizeWaypoint .agentName = some .agent := by
  exact ⟨rfl, rfl, rfl, rfl⟩

theorem default_is_unknown :
    initialSlot.mark = .unknown ∧ initialSlot.settled = false := by
  exact ⟨rfl, rfl⟩

theorem settled_stays_settled (s : Slot) (ev : SlotEvent) (h : s.settled = true) :
    (stepSlot s ev).settled = true := by
  cases ev <;> cases hm : s.mark <;> simp [stepSlot, h, hm]

theorem settled_is_monotone (s : Slot) (ev : SlotEvent) (h : s.settled = true) :
    rank s.mark ≤ rank (stepSlot s ev).mark := by
  cases ev <;> cases hm : s.mark <;> simp [stepSlot, rank, h, hm]

theorem failed_is_absorbing (s : Slot) (ev : SlotEvent) (h : s.mark = .failed) :
    (stepSlot s ev).mark = .failed := by
  cases ev <;> simp [stepSlot, h]

theorem failed_survives_run (evs : List SlotEvent) (s : Slot) (h : s.mark = .failed) :
    (runSlot s evs).mark = .failed := by
  induction evs generalizing s with
  | nil => exact h
  | cons ev rest ih =>
    exact ih (stepSlot s ev) (failed_is_absorbing s ev h)

theorem retry_ok_cannot_erase_unknown (s : Slot) (h : s = ⟨.unknown, true⟩) :
    (stepSlot s .observeOk).mark = .unknown := by
  subst h
  rfl

theorem expire_open_settles_unknown (s : Slot) (h : s.settled = false) (hm : s.mark ≠ .failed) :
    (stepSlot s .expire).mark = .unknown ∧ (stepSlot s .expire).settled = true := by
  cases hmark : s.mark <;> simp_all [stepSlot]

theorem ok_cannot_reappear_after_non_ok (s : Slot) (ev : SlotEvent)
    (hs : s.settled = true) (h : s.mark ≠ .ok) :
    (stepSlot s ev).mark ≠ .ok := by
  cases ev <;> cases hm : s.mark <;> simp_all [stepSlot]

theorem combine_receipt_monotone (a b : Receipt) :
    rank a ≤ rank (combineReceipt a b) ∧ rank b ≤ rank (combineReceipt a b) := by
  cases a <;> cases b <;> decide

theorem paused_never_writes (storagePaused diskFull : Bool) (h : storagePaused = true) :
    shouldPersist storagePaused diskFull = false := by
  simp [shouldPersist, h]

theorem full_never_writes (storagePaused diskFull : Bool) (h : diskFull = true) :
    shouldPersist storagePaused diskFull = false := by
  simp [shouldPersist, h]

theorem freeze_ignores_local (p : PublicRow) (l1 l2 : LocalLink) :
    freezeRow p l1 = freezeRow p l2 := rfl

theorem reference_matches_freeze (p : PublicRow) (l : LocalLink) :
    resolveReferenceRow p l = freezeRow p l := rfl

end Formal.Rearview
