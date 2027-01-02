/-!
技能库 R-5。固定一份选择，代次和接线序号不复用。目录变化即使改回旧版也取新修订。
Host 在一个接线临界区内检查并受理，后台程序只接受自身页面的写操作。
refresh 只是一次读，无权把已经使用或失效的选择恢复。
-/
namespace Formal.LibrarySkill

def acceptSelection (sameWire sameRevision currentDigest issued unused : Bool) : Bool :=
  sameWire && sameRevision && currentDigest && issued && unused

def publish (sameWire sameRevision latest : Bool) : Bool :=
  sameWire && sameRevision && latest

inductive Event
  | disable | disconnect | change | refresh | submit

structure Selection where
  connected : Bool
  current : Bool
  unused : Bool

def allows (s : Selection) : Bool := acceptSelection s.connected s.current true true s.unused

def step (s : Selection) : Event → Selection
  | .disable | .disconnect => { s with connected := false }
  | .change => { s with current := false }
  | .refresh => s
  | .submit => { s with unused := s.unused && !(allows s) }

theorem step_keeps_block (s : Selection) (h : allows s = false) (e : Event) :
    allows (step s e) = false := by
  cases e with
  | disable | disconnect | change => simp [step, allows, acceptSelection]
  | refresh => exact h
  | submit =>
    simp only [step, h, Bool.not_false, Bool.and_true]

theorem never_restored (s : Selection) (h : allows s = false) (events : List Event) :
    allows (events.foldl step s) = false := by
  induction events generalizing s with
  | nil => exact h
  | cons e es ih => exact ih _ (step_keeps_block s h e)

theorem stale_never_admitted (s : Selection) (e : Event)
    (invalid : e = .disable ∨ e = .disconnect ∨ e = .change) (events : List Event) :
    allows (events.foldl step (step s e)) = false := by
  apply never_restored
  rcases invalid with rfl | rfl | rfl <;> simp [step, allows, acceptSelection]

theorem selection_used_once (s : Selection) (h : allows s = true) (events : List Event) :
    allows (events.foldl step (step s .submit)) = false := by
  apply never_restored
  simp only [step, h]
  simp [allows, acceptSelection]

theorem late_refresh_never_visible (wire rev : Bool) : publish wire rev false = false := by
  simp [publish]

theorem disconnected_never_visible (rev latest : Bool) : publish false rev latest = false := rfl

-- R-11. A document is reference material only. Reading it never issues a selection.
def deliverReference (sameWire sameDigest permitted : Bool) : Bool :=
  permitted && sameWire && sameDigest

theorem reference_requires_all (wire digest permitted : Bool)
    (h : deliverReference wire digest permitted = true) :
    wire = true ∧ digest = true ∧ permitted = true := by
  simp only [deliverReference, Bool.and_eq_true] at h
  exact ⟨h.1.2, h.2, h.1.1⟩

end Formal.LibrarySkill
