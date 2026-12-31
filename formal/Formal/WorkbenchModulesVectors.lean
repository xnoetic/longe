import Formal.WorkbenchModules
import Formal.ExhaustiveDomain
import Formal.VectorKit

namespace Formal.WorkbenchModules

instance : FiniteDomain ModuleKind where
  all := [.models, .usage, .terminal]
  complete := by intro m; cases m <;> simp

instance : FiniteDomain RunState where
  all := [.active, .disabled, .repair, .removed]
  complete := by intro s; cases s <;> simp

def moduleName : ModuleKind → String
  | .models => "models"
  | .usage => "usage"
  | .terminal => "terminal"

def runStateName : RunState → String
  | .active => "active"
  | .disabled => "disabled"
  | .repair => "repair"
  | .removed => "removed"

def admitOutName : AdmitOut → String
  | .ok => "OK"
  | .terminalForbidden => "TERMINAL_TAKEOVER_FORBIDDEN"

def stepOutName : StepOut → String
  | .ok => "OK"
  | .terminalForbidden => "TERMINAL_TAKEOVER_FORBIDDEN"
  | .takeoverChanged => "TAKEOVER_CHANGED"
  | .notDeclared => "INTERFACE_NOT_DECLARED"

def optNatJson : Option ProviderId → String
  | none => "null"
  | some n => natJson n

def admitVectors : List String :=
  exhaustiveVectors (α := ((ModuleKind × Bool) × Bool) × Bool) fun (((m, sup), dev), bun) =>
    vec "admit"
      (String.intercalate "-" [moduleName m, boolJson sup, boolJson dev, boolJson bun])
      [("module", strJson (moduleName m)), ("supersedes", boolJson sup),
       ("devMode", boolJson dev), ("bundled", boolJson bun)]
      (strJson (admitOutName (admitTakeover m sup dev bun)))

def optProviderDomain : List (Option ProviderId) := [none, some 0, some 1, some 2]

def slotJson (s : Slot) : String :=
  "{" ++ String.intercalate ","
    [("\"consent\":" ++ optNatJson s.consent),
     ("\"providerState\":" ++ strJson (runStateName s.providerState)),
     ("\"owner\":" ++ natJson (effectiveOwner s)),
     ("\"inFlightVoided\":" ++ boolJson s.inFlightVoided),
     ("\"reselectRequired\":" ++ boolJson s.reselectRequired),
     ("\"secretsExposed\":" ++ boolJson s.secretsExposed)] ++ "}"

def slotWith (c : Option ProviderId) (st : RunState) : Slot :=
  { Slot.initial with consent := c, providerState := st }

def actJson : Act → String
  | .install p sup seen =>
    "{" ++ String.intercalate ","
      [("\"act\":\"install\""), ("\"incoming\":" ++ natJson p),
       ("\"supersedes\":" ++ boolJson sup), ("\"seen\":" ++ optNatJson seen)] ++ "}"
  | .manualSwitch t =>
    "{\"act\":\"manualSwitch\",\"target\":" ++ optNatJson t ++ "}"
  | .providerStatus st =>
    "{\"act\":\"providerStatus\",\"state\":" ++ strJson (runStateName st) ++ "}"
  | .reselectModel => "{\"act\":\"reselectModel\"}"

def sampleActs : List (String × Act) :=
  [ ("install-1-unmarked", .install 1 false none),
    ("install-1-take-none", .install 1 true none),
    ("install-1-take-0", .install 1 true (some 0)),
    ("install-2-take-1", .install 2 true (some 1)),
    ("install-2-take-0", .install 2 true (some 0)),
    ("switch-builtin", .manualSwitch none),
    ("switch-1", .manualSwitch (some 1)),
    ("switch-2", .manualSwitch (some 2)),
    ("disable", .providerStatus .disabled),
    ("repair", .providerStatus .repair),
    ("remove", .providerStatus .removed),
    ("enable", .providerStatus .active),
    ("reselect", .reselectModel) ]

def stepVectors : List String :=
  (FiniteDomain.all (α := ModuleKind)).flatMap fun m =>
    [(none, RunState.active), (some 1, RunState.active), (some 1, RunState.disabled), (some 1, RunState.repair)].flatMap fun (c, st) =>
      let s := slotWith c st
      sampleActs.map fun (aname, act) =>
        let (out, next) := step m s act
        vec "step"
          (String.intercalate "-" [moduleName m, optNatJson c, runStateName st, aname])
          [("module", strJson (moduleName m)),
           ("consent", optNatJson c),
           ("providerState", strJson (runStateName st)),
           ("action", actJson act)]
          ("{\"out\":" ++ strJson (stepOutName out) ++ ",\"next\":" ++ slotJson next ++ "}")

def viewAliveVectors : List String :=
  exhaustiveVectors (α := (((Bool × Bool) × Bool) × Bool) × Bool) fun ((((pa, pg), ha), hg), u) =>
    vec "viewAlive"
      (String.intercalate "-" [boolJson pa, boolJson pg, boolJson ha, boolJson hg, boolJson u])
      [("providerActive", boolJson pa), ("providerGenMatch", boolJson pg),
       ("hostActive", boolJson ha), ("hostGenMatch", boolJson hg), ("consentUsable", boolJson u)]
      (boolJson (moduleViewAlive pa pg ha hg u))

def quotaVectors : List String :=
  [(0, 0), (7, 7), (7, 63), (7, 64), (8, 8), (8, 63), (9, 9), (0, 64)].map fun (appLive, totalLive) =>
    vec "viewQuota"
      (natJson appLive ++ "-" ++ natJson totalLive)
      [("appLive", natJson appLive), ("totalLive", natJson totalLive),
       ("maxPerApp", natJson 8), ("maxGlobal", natJson 64)]
      (boolJson (canOpenView appLive totalLive 8 64))

def vectorFile : VectorFile :=
  { fileName := "workbench-modules-vectors.json"
    vectors := admitVectors ++ stepVectors ++ viewAliveVectors ++ quotaVectors }

end Formal.WorkbenchModules
