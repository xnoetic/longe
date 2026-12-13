/-
# Boundary State Registry Ownership Invariants (R02 #1028)

## 1. Corresponding C# Files & Member Anchors
- `src/Cordis.Supervision/BoundaryState.cs`
  - `BoundaryStateRegistry.Register`（同 owner 换代替换 + exact 来源登记）
  - `BoundaryStateRegistry.Revoke(Source)`（exact-entry 撤销：旧订阅晚 Dispose
    不删同 owner 后继注册）
  - `BoundaryStateRegistry.Snapshot`（失败来源以显式失败行可见，不静默删）
  - 身份合同（R02/R03 冻结）：宿主激活代次的 exact authority 是
    `Context.ActivationGeneration`（src/Cordis/Context.cs）——从 context 自身
    activation 的 `DesiredState >> 1` 只读投影，冻结于本 activation：fiber 重激活
    后旧 context 仍报旧代、新 context 报新代；不得按 FiberId 查最新 Registry 快照
    （FiberId 跨 restart 稳定，会把旧 transport 归到新 activation），也不与连接
    代次轴互替。本模块锚定该成员，见 `supersededContextKeepsItsGeneration`。

## 2. Modeling Assumptions
- 来源以 `(owner, generation, views)` 建模：`generation` 区分同一 owner 的先后两次
  注册（换代替换）。订阅持有 exact 来源（owner + generation）。
- 修复前撤销按 owner（`legacyRevokeByOwner`）；修复后按 exact 来源
  （`revokeExact`）。
- 快照对每个来源求值；失败来源映射为显式失败行（`snapshotRow`），不省略。

## 3. What Is Abstracted Away
- 视图内容的字段结构（以字符串列表占位）；惰性求值的线程调度；Console 消费面。
-/

namespace LongeFormal.Cordis

/-- 一个投影来源：owner、注册代（同 owner 换代区分）、视图。 -/
structure RegSource where
  owner : String
  generation : Nat
  views : List String
  deriving DecidableEq, Repr

/-- 注册表状态：按注册顺序排列的来源。 -/
structure RegState where
  sources : List RegSource
  deriving DecidableEq, Repr

/-- 注册：同 owner 的旧来源先被移除（换代替换），新来源追加。 -/
def register (st : RegState) (src : RegSource) : RegState :=
  { sources := st.sources.filter (fun s => s.owner != src.owner) ++ [src] }

/-- 修复前撤销：按 owner 移除（会命中同 owner 的后继注册）。 -/
def legacyRevokeByOwner (st : RegState) (owner : String) : RegState :=
  { sources := st.sources.filter (fun s => s.owner != owner) }

/-- 修复后撤销：仅移除 exact 来源（owner + generation 都匹配）。 -/
def revokeExact (st : RegState) (owner : String) (generation : Nat) : RegState :=
  { sources :=
      st.sources.filter (fun s => !(s.owner == owner && s.generation == generation)) }

/-- 反例状态：同 owner 的后继注册（generation 2）已在册。 -/
def registryWitness : RegState where
  sources := [⟨"mcp:s:1", 2, ["successor"]⟩]

/- 反例（订阅按 owner 撤销，#eval true）：旧订阅的晚到 Dispose 删掉了后继注册。 -/
#eval
  let afterLateDispose := legacyRevokeByOwner registryWitness "mcp:s:1"
  afterLateDispose.sources.isEmpty && !registryWitness.sources.isEmpty

theorem legacyRevokeByOwnerRemovesSuccessor_counterexample :
    ∃ st owner,
      !st.sources.isEmpty ∧ (legacyRevokeByOwner st owner).sources.isEmpty := by
  refine ⟨registryWitness, "mcp:s:1", by decide, by decide⟩

/-- 回归定理：同 owner 换代替换后，旧订阅（旧 generation）的晚到 Dispose 不改变
    注册表——exact 来源已不在其中，后继注册保持为唯一 owner 视图。 -/
theorem lateDisposeKeepsSuccessor (st : RegState) (owner : String)
    (gen1 gen2 : Nat) (views1 views2 : List String) (hNe : gen1 ≠ gen2) :
    revokeExact (register (register st ⟨owner, gen1, views1⟩) ⟨owner, gen2, views2⟩)
        owner gen1
      = register st ⟨owner, gen2, views2⟩ := by
  have hNe' : ¬(gen2 = gen1) := fun h => hNe h.symm
  have hDrop : List.filter (fun s => s.owner != owner)
      [(⟨owner, gen1, views1⟩ : RegSource)] = [] := by
    simp
  have hOwner : ((⟨owner, gen2, views2⟩ : RegSource).owner == owner) = true := by
    simp
  have hGenF : ((⟨owner, gen2, views2⟩ : RegSource).generation == gen1) = false := by
    have hNot : ¬(gen2 = gen1) := fun h => hNe h.symm
    by_cases h : (gen2 = gen1)
    · exact absurd h hNot
    · simpa using h
  have hNotGen : ¬(gen2 = gen1) := fun h => hNe h.symm
  have hPred : (!((⟨owner, gen2, views2⟩ : RegSource).owner == owner
      && (⟨owner, gen2, views2⟩ : RegSource).generation == gen1)) = true := by
    rw [hOwner, hGenF]
    rfl
  have hCollapse : (List.filter (fun s => s.owner != owner) st.sources).filter
      (fun s => s.owner != owner)
      = List.filter (fun s => s.owner != owner) st.sources := by
    rw [List.filter_filter]
    exact List.filter_congr fun s _ => Bool.and_self _
  have hStrip : (List.filter (fun s => s.owner != owner) st.sources).filter
      (fun s => !(s.owner == owner && s.generation == gen1))
      = List.filter (fun s => s.owner != owner) st.sources := by
    rw [List.filter_filter]
    refine List.filter_congr fun s _ => ?_
    by_cases hp : (s.owner != owner) = true
    · have hNeOwner : (s.owner == owner) = false := by
        cases h : (s.owner == owner) with
        | true =>
            have hEq : s.owner = owner := by
              simpa using (beq_iff_eq.mp h)
            rw [hEq] at hp
            simp at hp
        | false => rfl
      have hq : (!(s.owner == owner && s.generation == gen1)) = true := by
        simp [hNeOwner]
      simp [hq]
    · simp [hp]
  simp only [register, revokeExact, List.filter_append, List.filter_nil]
  rw [hCollapse, hStrip]
  simp [hPred, hNotGen]

/-- 幂等：同一 exact 订阅重复 Dispose 是 no-op（第二次撤销面对已移除的来源）。 -/
theorem revokeExactIdempotent (st : RegState) (owner : String) (generation : Nat) :
    revokeExact (revokeExact st owner generation) owner generation
      = revokeExact st owner generation := by
  have hIdem : (List.filter (fun s => !(s.owner == owner && s.generation == generation))
      st.sources).filter (fun s => !(s.owner == owner && s.generation == generation))
      = List.filter (fun s => !(s.owner == owner && s.generation == generation)) st.sources := by
    rw [List.filter_filter]
    exact List.filter_congr fun s _ => Bool.and_self _
  simp only [revokeExact, RegState.mk.injEq]
  exact hIdem

/-! ## 快照失败可见性 -/

/-- 快照行：正常来源给出视图；失败来源给出显式失败行（不省略、不静默变绿）。 -/
def snapshotRow (s : RegSource) (ok : Bool) : String :=
  if ok then String.intercalate "," s.views else "projection-failed:Unavailable"

theorem failedSourceIsExplicitlyVisible (s : RegSource) (h : ok = false) :
    snapshotRow s ok = "projection-failed:Unavailable" := by
  simp [snapshotRow, h]

theorem healthySourceKeepsItsViews (s : RegSource) (h : ok = true) :
    snapshotRow s ok = String.intercalate "," s.views := by
  simp [snapshotRow, h]

/-! ## 激活代次：exact authority 冻结于 context 自身 activation -/

/-- 一个 activation 的身份事实：fiber id（跨 restart 稳定）与代次。 -/
structure ActivationFact where
  fiberId : String
  generation : Nat
  deriving DecidableEq, Repr

/-- restart：同一 fiber 的新 activation 代次严格更大；旧 fact（旧 context 持有，
    对应 `Context.ActivationGeneration` 的冻结读数）在 fiber 重激活后仍投影旧代
    A，新 context 投影新代 B——旧投影永不把旧 transport 归到新 activation。 -/
def restartFact (old : ActivationFact) (newGeneration : Nat) :
    ActivationFact × ActivationFact :=
  (old, { old with generation := newGeneration })

theorem supersededContextKeepsItsGeneration (old : ActivationFact) (newGeneration : Nat)
    (hNew : old.generation < newGeneration) :
    (restartFact old newGeneration).1.generation = old.generation
      ∧ (restartFact old newGeneration).2.generation = newGeneration
      ∧ (restartFact old newGeneration).1.fiberId = (restartFact old newGeneration).2.fiberId
      ∧ (restartFact old newGeneration).2.generation
          ≠ (restartFact old newGeneration).1.generation := by
  exact ⟨rfl, rfl, rfl, fun h => absurd (h ▸ hNew) (Nat.lt_irrefl old.generation)⟩

end LongeFormal.Cordis
