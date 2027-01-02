import Formal.Workbench
import Formal.VectorKit

namespace Formal.Workbench

def seenCases : List (String × Seen) :=
  [("missing", .missing),
   ("accepted", .accepted),
   ("voided", .voided)]

def answerName : Answer → String
  | .accept => "accept"
  | .seal => "seal"
  | .replay => "replay"
  | .retired => "retired"
  | .conflict => "conflict"
  | .stale => "stale"
  | .busy => "busy"

def jobCases : List (String × Job) :=
  [("accepted", .accepted),
   ("running", .running),
   ("waiting", .waiting),
   ("stopping", .stopping),
   ("completed", .completed),
   ("declined", .declined),
   ("failed", .failed),
   ("stopped", .stopped),
   ("interrupted", .interrupted)]

def jobName : Job → String
  | .accepted => "accepted"
  | .running => "running"
  | .waiting => "waiting"
  | .stopping => "stopping"
  | .completed => "completed"
  | .declined => "declined"
  | .failed => "failed"
  | .stopped => "stopped"
  | .interrupted => "interrupted"

def signalCases : List (String × Signal) :=
  [("start", .start),
   ("prompt", .prompt),
   ("resume", .resume),
   ("finish", .finish),
   ("decline", .decline),
   ("fail", .fail),
   ("stop", .stop),
   ("halted", .halted),
   ("interrupt", .interrupt)]

def phaseCases : List (String × Phase) :=
  [("review", .review),
   ("approved", .approved),
   ("prepared", .prepared),
   ("issuing", .issuing),
   ("rejected", .rejected),
   ("expired", .expired),
   ("unknown", .unknown),
   ("published", .published),
   ("notExecuted", .notExecuted)]

def phaseName : Phase → String
  | .review => "review"
  | .approved => "approved"
  | .prepared => "prepared"
  | .issuing => "issuing"
  | .rejected => "rejected"
  | .expired => "expired"
  | .unknown => "unknown"
  | .published => "published"
  | .notExecuted => "notExecuted"

def commandCases : List (String × Command) :=
  [("approve", .approve),
   ("reject", .reject),
   ("prepare", .prepare),
   ("dispatch", .dispatch),
   ("revoke", .revoke),
   ("recover", .recover),
   ("lost", .lost),
   ("provePublished", .provePublished),
   ("proveAbsent", .proveAbsent)]

def bits : List Bool := [false, true]

def requests : List String :=
  seenCases.flatMap fun (name, seen) =>
    bits.flatMap fun same =>
      bits.flatMap fun valid =>
        bits.flatMap fun busy =>
          bits.map fun retire =>
            let suffix := String.intercalate "-" ([same,valid,busy,retire].map boolJson)
            vec "request" (name ++ "-" ++ suffix)
              [("seen", strJson name), ("same", boolJson same), ("valid", boolJson valid),
               ("busy", boolJson busy), ("retire", boolJson retire)]
              (strJson (answerName (request seen same valid busy retire)))

def jobs : List String :=
  jobCases.flatMap fun (name, job) =>
    signalCases.map fun (sig, event) =>
      vec "job" (name ++ "-" ++ sig) [("job", strJson name), ("signal", strJson sig)]
        (strJson (((advance job event).map jobName).getD "denied"))

def operations : List String :=
  phaseCases.flatMap fun (name, phase) =>
    commandCases.flatMap fun (cmd, command) =>
      bits.map fun valid =>
        vec "operation" (name ++ "-" ++ cmd ++ "-" ++ boolJson valid)
          [("phase", strJson name), ("command", strJson cmd), ("valid", boolJson valid)]
          (strJson (((step phase command valid).map phaseName).getD "denied"))

-- Exhaust every interleaving over two invocation keys and up to four edges,
-- including duplicates, close-before-open, missing outcomes and opposite order.
def alphabet : List (String × Edge) :=
  [("A", (0,true)), ("a", (0,false)), ("B", (1,true)), ("b", (1,false))]

def words : Nat → List (String × List Edge)
  | 0 => [("", [])]
  | n+1 => (words n).flatMap fun (name, es) =>
    alphabet.map fun (symbol,e) => (name ++ symbol, es ++ [e])

def toolWindows : List String :=
  (List.range 5).flatMap fun n =>
    (words n).map fun (name, es) =>
      vec "compact" ("edges-" ++ name) [("edges", strJson name)]
        (strJson (if balanced es then "paired" else "denied"))

def coldViews : List String :=
  bits.flatMap fun external =>
    bits.map fun bound =>
      vec "restore" (boolJson external ++ "-" ++ boolJson bound)
        [("external", boolJson external), ("bound", boolJson bound)]
        (strJson (toString (recoverFrom 13 6 external bound)))

def resumeCases : List String :=
  let choices := [none, some "first", some "second"]
  bits.flatMap fun current =>
    choices.flatMap fun saved =>
      choices.map fun live =>
        let name := String.intercalate "-" [boolJson current,saved.getD "missing",live.getD "missing"]
        vec "resumeChat" name [("current", boolJson current), ("saved", strJson (saved.getD "")),
          ("live", strJson (live.getD ""))] (strJson (if resumeChat current saved live then "allow" else "deny"))

def scopeCases : List String :=
  bits.flatMap fun savedBundled =>
    bits.flatMap fun liveBundled =>
      bits.map fun sameApp =>
        let name := String.intercalate "-" ([savedBundled, liveBundled, sameApp].map boolJson)
        vec "chatScope" name
          [("savedBundled", boolJson savedBundled), ("liveBundled", boolJson liveBundled),
           ("sameApp", boolJson sameApp)]
          (strJson (if chatScopeMatches savedBundled liveBundled sameApp then "allow" else "deny"))

def destinationCases : List String :=
  let choices : List (List String) := [[], ["a"], ["b"], ["a","b"]]
  choices.flatMap fun saved =>
    choices.map fun live =>
      let before := String.intercalate "," saved
      let after := String.intercalate "," live
      vec "resumeSources" ("sources-" ++ before ++ "-" ++ after)
        [("saved", strJson before), ("live", strJson after)]
        (strJson (if coveredSources saved live then "allow" else "deny"))

def sourceCases : List String :=
  [6,7,13,14].flatMap fun seq =>
    bits.flatMap fun selected =>
      bits.flatMap fun matchesSource =>
        bits.flatMap fun erased =>
          bits.map fun excluded =>
            let suffix := String.intercalate "-" ([selected,matchesSource,erased,excluded].map boolJson)
            vec "activeSource" (toString seq ++ "-" ++ suffix)
              [("seq", strJson (toString seq)), ("selected", boolJson selected),
               ("matchesSource", boolJson matchesSource), ("erased", boolJson erased), ("excluded", boolJson excluded)]
              (strJson (if mayCarry seq 6 13 selected matchesSource erased excluded then "allow" else "deny"))

def failureCases : List String :=
  bits.flatMap fun accepted =>
    bits.map fun uncertain =>
      vec "pendingFailure" (boolJson accepted ++ "-" ++ boolJson uncertain)
        [("accepted", boolJson accepted), ("uncertain", boolJson uncertain)]
        (strJson (pendingFailure accepted uncertain))

def cursorCases : List String :=
  [1,2,3].flatMap fun incomingEpoch =>
    [6,7,8].map fun incomingHead =>
      vec "cursor" (toString incomingEpoch ++ "-" ++ toString incomingHead)
        [("epoch", natJson incomingEpoch), ("head", natJson incomingHead)]
        (boolJson (currentCursor 2 7 incomingEpoch incomingHead))

def ledgerVectorFile : VectorFile :=
  { fileName := "thread-ledger-vectors.json"
    vectors := failureCases ++ cursorCases }

def vectorFile : VectorFile :=
  { fileName := "workbench-vectors.json"
    vectors := requests ++ jobs ++ operations ++ toolWindows ++ coldViews ++ resumeCases ++ scopeCases ++ destinationCases ++ sourceCases }

end Formal.Workbench
