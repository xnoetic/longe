/- Memory R-4, R-7, #284 and #286. In one eligible partition, the phase-one
identity is MemoryConsolidator.DedupKey (category and normalized text).
MemoryPromptProjector.ShouldAppendPin uses the surviving post-budget replay,
including recall blocks. The store, live eviction and byte accounting are
checked separately in the desktop and Worker integration tests. -/
namespace Formal.MemorySelection

inductive Category where
  | preference | context | lesson | status
  deriving DecidableEq

def dedupKey (category : Category) (normalized : String) := (category, normalized)

theorem no_cross_category_dedup (a b : Category) (x y : String) (h : a ≠ b) :
    dedupKey a x ≠ dedupKey b y := by
  simp [dedupKey, h]

def appendPin (seen : List String) (id : String) : Bool := !(seen.contains id)

theorem replayed_recall_not_repeated (before after : List String) (id : String) :
    appendPin (before ++ id :: after) id = false := by
  simp [appendPin]

def postSummary (seq : Nat) (boundary : Option Nat) : Bool :=
  match boundary with
  | none => true
  | some n => decide (n < seq)

theorem automatic_summary_drops_prior (head seq : Nat) (h : seq ≤ head) :
    postSummary seq (some (head + 1)) = false := by
  simp [postSummary]
  omega

end Formal.MemorySelection
