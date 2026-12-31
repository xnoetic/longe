/- R-22, R-3, D-115. A request cannot grant itself a larger write scope.
   Approval and matching a previous denial are separate facts. The desktop
   supplies them for exactly one invocation. OS enforcement is tested separately. -/
namespace Formal.Command

inductive Mode where
  | plan | ask | edit | full
  deriving DecidableEq, Repr

inductive Scope where
  | denied | review | workspace | once | full
  deriving DecidableEq, Repr

def decide (mode : Mode) (available request matched approved : Bool) : Scope :=
  match mode with
  | .plan => .denied
  | .full => if request then .denied else .full
  | .ask | .edit =>
    if !available || (request && !matched) then .denied
    else if !approved then .review
    else if request then .once else .workspace

theorem no_silent_fallback (mode : Mode) (r m a : Bool) (h : mode ≠ .full) :
    decide mode false r m a = .denied := by
  cases mode <;> simp_all [decide]

theorem once_requires_user_and_match (mode : Mode) (s r m a : Bool)
    (h : decide mode s r m a = .once) : s = true ∧ r = true ∧ m = true ∧ a = true := by
  cases mode <;> cases s <;> cases r <;> cases m <;> cases a <;> simp_all [decide]

/-- The next ordinary launch does not inherit one-time permission. -/
theorem once_does_not_persist (mode : Mode) (s r m a : Bool)
    (h : decide mode s r m a = .once) : decide mode s false false true = .workspace := by
  have hs := (once_requires_user_and_match mode s r m a h).1
  cases mode <;> cases r <;> simp_all [decide]

/-- R-3. The caller checks the resource's turn, grant and generation together.
    A foreground timeout needs an explicit choice even in full access. -/
def background (owned active writable room explicitStart continued : Bool) : Bool :=
  owned && active && writable && room && (explicitStart || continued)

theorem timeout_never_promotes_itself (o a w r : Bool) :
    background o a w r false false = false := by simp [background]

theorem ended_turn_cannot_continue (o w r e c : Bool) :
    background o false w r e c = false := by simp [background]

end Formal.Command
