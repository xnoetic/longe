import Formal.Admission
import Formal.Dependencies

/-
宿主 D-131，R-13、R-22、R-25。versionGate 对应 LocalPackage.VersionGate。
启动时用当前宿主登记复核。签名与实际存储另做集成验收。
-/
namespace Formal.LocalPackage

open Formal.Admission Formal.Dependencies

inductive VersionStep where
  | upgrade | replace | conflict
  deriving DecidableEq, Repr

/-- R-22。身份在准入时已核对，重装同版本要求不同的包摘要。 -/
def versionGate (current candidate : Ver) (sameDigest : Bool) : VersionStep :=
  if current.lt candidate then .upgrade
  else if candidate = current && !sameDigest then .replace
  else .conflict

theorem replace_iff (current candidate : Ver) (same : Bool) :
    versionGate current candidate same = .replace ↔ candidate = current ∧ same = false := by
  by_cases h : candidate = current
  · subst candidate
    cases same <;> simp [versionGate, Ver.lt]
  · cases hlt : current.lt candidate <;> simp [versionGate, hlt, h]

theorem upgrade_iff (current candidate : Ver) (same : Bool) :
    versionGate current candidate same = .upgrade ↔ current.lt candidate = true := by
  unfold versionGate
  split <;> simp_all
  split <;> simp

/-! ## 启动复核：R-13、R-25 -/

/-- 启动复核的判定：在用的包按当时的登记再过一次准入。 -/
def passes (h : HostFacts) (factsOf : App → Facts) (a : App) : Bool :=
  match inspect h (factsOf a) with
  | .accept _ => true
  | .reject _ => false

-- R-13. 启动复核之后，没有一款存旧写法清单的应用处于启用（待核对的照 R-5 另行核对）。
theorem recheck_drops_outdated (h : HostFacts) (factsOf : App → Facts) (w : World) (a : App)
    (ha : a ∈ recheck (passes h factsOf) w) (hst : a.st = .active) (idle : a.pending = false) :
    (factsOf a).outdated = false := by
  have hp := recheck_leaves_only_passing (passes h factsOf) w a ha hst idle
  unfold passes at hp
  cases e : inspect h (factsOf a) with
  | reject r => simp [e] at hp
  | accept c =>
    exact ((formalCheck_accept _ _ _ c).mp ((accepted_iff h _ c).mp e).2.2.1).2.1

-- R-25. 试验接口转正或取消后，启动复核之后没有一款列着未登记试验接口的应用处于启用。
theorem recheck_drops_unregistered (h : HostFacts) (factsOf : App → Facts) (w : World) (a : App)
    (ha : a ∈ recheck (passes h factsOf) w) (hst : a.st = .active) (idle : a.pending = false) (n : String)
    (hn : n ∈ (factsOf a).experimental) : n ∈ h.registered := by
  have hp := recheck_leaves_only_passing (passes h factsOf) w a ha hst idle
  unfold passes at hp
  cases e : inspect h (factsOf a) with
  | reject r => simp [e] at hp
  | accept c =>
    exact accepted_experimental_registered h _ c e n hn

end Formal.LocalPackage
