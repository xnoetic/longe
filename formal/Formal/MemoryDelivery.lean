import Formal.WorkerTaint

/- Memory R-4, D-107, #283. A projection belongs to one concrete provider attempt.
   The transport distinguishes explicit refusal from a lost response. Only an
   observed response can introduce a replayable block into the conversation.
   The journal holds the possible level from dispatch to resolution, including
   across restart. The real adapter and journal are exercised by desktop tests.
   MemoryDeliveryPolicy.Resolve corresponds to resolveLevel.
-/
namespace Formal.MemoryDelivery

open Formal.WorkerTaint

inductive Outcome where
  | notSent
  | refused
  | uncertain
  | received
  deriving DecidableEq

def resolveLevel (before projected : SensLevel) : Outcome → SensLevel
  | .notSent | .refused => before
  | .uncertain | .received => maxLevel before projected

theorem monotone (before projected : SensLevel) (result : Outcome) :
    before.rank ≤ (resolveLevel before projected result).rank := by
  cases result <;> simp [resolveLevel, maxLevel_rank] <;> omega

theorem refused_then_received (before primary backup : SensLevel) :
    resolveLevel (resolveLevel before primary .refused) backup .received =
      maxLevel before backup := by rfl

theorem observed_or_uncertain_blocks_lower_trust
    (before projected next : SensLevel) (outcome : Outcome)
    (h : outcome = .received ∨ outcome = .uncertain)
    (low : next.rank < projected.rank) :
    canEgress (resolveLevel before projected outcome) next false = false := by
  rcases h with rfl | rfl <;> simp [resolveLevel, canEgress, maxLevel_rank] <;> omega

end Formal.MemoryDelivery
