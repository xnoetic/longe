/-
S-13, R-5, R-22 (#310). WebPermission.Decide covers both the catalog and the
last check before sending or returning data. A trusted host supplies the service
configuration, role, binding freshness, evidence of project access and approvals.
Origin checks, DNS pinning, parsing and evidence persistence need integration tests.
-/
namespace Formal.WebPermission

inductive Decision where
  | deny | askSession | askOnce | allow
  deriving DecidableEq

def decideWeb (configured eligible current readProject sessionGrant exactGrant : Bool) : Decision :=
  if !(configured && eligible && current) then .deny
  else if readProject then if exactGrant then .allow else .askOnce
  else if sessionGrant then .allow else .askSession

theorem stale_never_sends (c e p s g : Bool) : decideWeb c e false p s g = .deny := by
  simp [decideWeb]

theorem no_service_no_request (e f p s g : Bool) : decideWeb false e f p s g = .deny := by
  simp [decideWeb]

theorem read_requires_exact (c e f s g : Bool)
    (h : decideWeb c e f true s g = .allow) : g = true := by
  cases c <;> cases e <;> cases f <;> cases g <;> simp [decideWeb] at h ⊢

theorem allow_iff (c e f p s g : Bool) :
    decideWeb c e f p s g = .allow ↔
      c = true ∧ e = true ∧ f = true ∧ (if p then g else s) = true := by
  cases c <;> cases e <;> cases f <;> cases p <;> cases s <;> cases g <;> decide

end Formal.WebPermission
