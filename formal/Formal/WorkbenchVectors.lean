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

def vectorFile : VectorFile :=
  { fileName := "workbench-vectors.json"
    vectors := requests ++ jobs ++ operations }

end Formal.Workbench
