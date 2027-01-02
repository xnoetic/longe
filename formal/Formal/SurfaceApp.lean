import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.SurfaceApp

-- R-105. Prompting is purely a function of whether the kept surface has editable controls,
-- how many times it has been opened from the desk, whether the owner dismissed the prompt,
-- and whether an application packaged from it is already installed.
def shouldPrompt (interactive : Bool) (opens : Nat) (dismissed installed : Bool) : Bool :=
  interactive && decide (opens >= 3) && !dismissed && !installed

-- R-105. Packaging only prepares and signs a local bundle; it never installs directly.
def canPack (trustedUi validSurface interactive writable packAvailable : Bool) : Bool :=
  trustedUi && validSurface && interactive && writable && packAvailable

-- R-105. Installing requires both a valid pack decision and explicit owner confirmation.
def canInstall (trustedUi validSurface interactive writable packAvailable confirmed : Bool) : Bool :=
  canPack trustedUi validSurface interactive writable packAvailable && confirmed

theorem readonly_never_prompts (o : Nat) (d i : Bool) :
    shouldPrompt false o d i = false := by
  simp [shouldPrompt]

theorem below_three_never_prompts (inter d i : Bool) (o : Nat) (h : o < 3) :
    shouldPrompt inter o d i = false := by
  have hge : ¬ (o >= 3) := Nat.not_le.mpr h
  simp [shouldPrompt, hge]

theorem dismissed_never_prompts (inter i : Bool) (o : Nat) :
    shouldPrompt inter o true i = false := by
  simp [shouldPrompt]

theorem installed_never_prompts (inter d : Bool) (o : Nat) :
    shouldPrompt inter o d true = false := by
  simp [shouldPrompt]

theorem third_open_prompts :
    shouldPrompt true 3 false false = true := by
  simp [shouldPrompt]

theorem untrusted_never_packs (v i w p : Bool) :
    canPack false v i w p = false := by
  simp [canPack]

theorem invalid_never_packs (t i w p : Bool) :
    canPack t false i w p = false := by
  simp [canPack]

theorem readonly_never_packs (t v w p : Bool) :
    canPack t v false w p = false := by
  simp [canPack]

theorem paused_never_packs (t v i p : Bool) :
    canPack t v i false p = false := by
  simp [canPack]

theorem unavailable_never_packs (t v i w : Bool) :
    canPack t v i w false = false := by
  simp [canPack]

theorem unconfirmed_never_installs (t v i w p : Bool) :
    canInstall t v i w p false = false := by
  simp [canInstall]

private def promptVectors : List String :=
  [false, true].flatMap fun inter =>
  [0, 1, 2, 3, 4].flatMap fun opens =>
  [false, true].flatMap fun dismissed =>
  [false, true].map fun installed =>
    vec "prompt"
      (String.intercalate "-" [boolJson inter, natJson opens, boolJson dismissed, boolJson installed])
      [("interactive", boolJson inter), ("opens", natJson opens),
       ("dismissed", boolJson dismissed), ("installed", boolJson installed)]
      (boolJson (shouldPrompt inter opens dismissed installed))

private def packVectors : List String :=
  exhaustiveVectors (α := Bool × Bool × Bool × Bool × Bool × Bool) fun (t, v, i, w, p, c) =>
    vec "pack"
      (String.intercalate "-" ([t, v, i, w, p, c].map boolJson))
      [("trustedUi", boolJson t), ("validSurface", boolJson v), ("interactive", boolJson i),
       ("writable", boolJson w), ("packAvailable", boolJson p), ("confirmed", boolJson c)]
      ("{\"canPack\":" ++ boolJson (canPack t v i w p) ++
       ",\"canInstall\":" ++ boolJson (canInstall t v i w p c) ++ "}")

def vectorFile : VectorFile :=
  { fileName := "surface-app-vectors.json"
    vectors := promptVectors ++ packVectors }

end Formal.SurfaceApp
