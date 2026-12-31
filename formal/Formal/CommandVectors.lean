import Formal.Command
import Formal.VectorKit

namespace Formal.Command

def scopeName : Scope → String
  | .denied => "denied" | .review => "review" | .workspace => "workspace"
  | .once => "once" | .full => "full"

private def bits := [false, true]

private def scopeCases : List String :=
  [ (Mode.plan, "plan"), (.ask, "ask"), (.edit, "acceptEdits"), (.full, "full") ].flatMap fun (mode, label) =>
  bits.flatMap fun s =>
  bits.flatMap fun r =>
  bits.flatMap fun m =>
  bits.flatMap fun a =>
  [vec "scope" s!"{label}-{s}-{r}-{m}-{a}"
    [("mode", strJson label), ("available", boolJson s), ("request", boolJson r),
      ("matched", boolJson m), ("approved", boolJson a)]
    (strJson (scopeName (decide mode s r m a)))]

private def taskCases : List String :=
  bits.flatMap fun o =>
  bits.flatMap fun a =>
  bits.flatMap fun w =>
  bits.flatMap fun r =>
  bits.flatMap fun e =>
  bits.flatMap fun c =>
  [vec "background" s!"{o}-{a}-{w}-{r}-{e}-{c}"
    [("owned", boolJson o), ("active", boolJson a), ("writable", boolJson w),
      ("room", boolJson r), ("explicit", boolJson e), ("continued", boolJson c)]
    (boolJson (background o a w r e c))]

def vectorFile : VectorFile := ⟨"command-vectors.json", scopeCases ++ taskCases⟩

end Formal.Command
