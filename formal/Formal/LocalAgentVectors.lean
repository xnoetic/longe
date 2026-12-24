import Formal.LocalAgent
import Formal.VectorKit
import Formal.ExhaustiveDomain

/-!
本机 Agent 模型的向量。期望值都由 `Formal.LocalAgent` 算出，不手写。

* `judge`：一条消息由谁来做，或为什么不做。去向、许可、点名走遍全部组合；要求的能力、外壳和程序另走一遍全部组合；
* `start`：新会话由谁来做，走遍全部组合；
* `flow`：一段会话从开始到发送的几条完整经过，逐步写出结果，在真实的 `AgentDesk` 上走一遍。
-/
namespace Formal.LocalAgent

def kindName : Kind → String
  | .codex => "codex" | .claude => "claude" | .pi => "pi"

def seatName : Seat → String
  | .own => "own" | .outer k => kindName k

def namedJson : Named → String
  | .nobody => "null" | .longe => strJson "longe" | .liupei => strJson "liupei" | .local k => strJson (kindName k)

def namedName : Named → String
  | .nobody => "nobody" | .longe => "longe" | .liupei => "liupei" | .local k => kindName k

def kindJson : Option Kind → String := optJson fun k => strJson (kindName k)

def optName : Option Kind → String
  | none => "none" | some k => kindName k

def codeName : Code → String
  | .badInput => "BAD_INPUT" | .noRoute => "NO_ROUTE" | .away => "AGENT_AWAY" | .missing => "AGENT_MISSING"

def verdictName : Verdict → String
  | .toOwn => "own" | .toLocal k => kindName k | .refuse c => codeName c

def startName : Start → String
  | .seated s => seatName s | .refuse c => codeName c

instance : FiniteDomain Kind where
  all := [.codex, .claude, .pi]
  complete := by intro k; cases k <;> simp

instance : FiniteDomain Seat where
  all := [.own, .outer .codex, .outer .claude, .outer .pi]
  complete := by
    intro s
    rcases s with _ | k
    · simp
    · cases k <;> simp

instance : FiniteDomain Named where
  all := [.nobody, .longe, .liupei, .local .codex, .local .claude, .local .pi]
  complete := by
    intro n
    rcases n with _ | _ | _ | k
    · simp
    · simp
    · simp
    · cases k <;> simp

instance : FiniteDomain Extras where
  all := [false, true].flatMap fun w => [false, true].flatMap fun s =>
    [false, true].flatMap fun r => [false, true].map fun p => ⟨w, s, r, p⟩
  complete := by intro ⟨w, s, r, p⟩; cases w <;> cases s <;> cases r <;> cases p <;> decide

def extrasFields (x : Extras) : List (String × String) :=
  [("write", boolJson x.write), ("skill", boolJson x.skill), ("rules", boolJson x.rules), ("plan", boolJson x.plan)]

def extrasName (x : Extras) : String :=
  let on := [(x.write, "write"), (x.skill, "skill"), (x.rules, "rules"), (x.plan, "plan")].filterMap
    fun (b, n) => if b then some n else none
  if on.isEmpty then "plain" else String.intercalate "+" on

def judgeVec (seat : Seat) (consent : Option Kind) (named : Named) (x : Extras) (away missing : Bool) : String :=
  vec "judge" s!"{seatName seat}-{optName consent}-{namedName named}-{extrasName x}-{if away then "away" else "here"}-{if missing then "missing" else "found"}"
    ([("seat", strJson (seatName seat)), ("consent", kindJson consent), ("named", namedJson named)] ++ extrasFields x ++
      [("away", boolJson away), ("missing", boolJson missing)])
    (strJson (verdictName (judge seat consent named x away missing)))

def whoseVectors : List String :=
  exhaustiveVectors (α := Seat × Option Kind × Named) fun (s, c, n) => judgeVec s c n Extras.none false false

example : whoseVectors.length = exhaustiveCard (Seat × Option Kind × Named) := exhaustiveVectors_length _

/-- 和上一组重复的一格（什么都不带、都在）去掉，名称不重复。 -/
def whatVectors : List String :=
  (exhaustiveVectors (α := Extras × Bool × Bool) fun (x, a, m) =>
    judgeVec (.outer .codex) (some .codex) .nobody x a m).drop 1

def startVectors : List String :=
  exhaustiveVectors (α := Option Kind × Option Kind × Named × Bool) fun (s, n, d, away) =>
    vec "start" s!"{optName s}-{optName n}-{namedName d}-{if away then "away" else "here"}"
      [("steward", kindJson s), ("nod", kindJson n), ("named", namedJson d), ("away", boolJson away)]
      (strJson (startName (seatFor s n d (if away then [.codex, .claude, .pi] else []))))

example : startVectors.length = exhaustiveCard (Option Kind × Option Kind × Named × Bool) := exhaustiveVectors_length _

def whoName : Who → String
  | .owner => "owner" | .page => "page" | .model => "model"

def objJson (fields : List (String × String)) : String :=
  "{" ++ String.intercalate "," (fields.map fun (k, v) => strJson k ++ ":" ++ v) ++ "}"

def kindsJson : List Kind → String := listJson fun k => strJson (kindName k)

def eventJson : Event → String
  | .choose w c k => objJson [("do", strJson "choose"), ("who", strJson (whoName w)), ("confirmed", boolJson c), ("agent", kindJson k)]
  | .nodTo w k => objJson [("do", strJson "nod"), ("who", strJson (whoName w)), ("agent", strJson (kindName k))]
  | .start n away => objJson [("do", strJson "start"), ("named", namedJson n), ("away", kindsJson away)]
  | .hand w c k => objJson [("do", strJson "hand"), ("who", strJson (whoName w)), ("confirmed", boolJson c), ("agent", strJson (kindName k))]
  | .back => objJson [("do", strJson "back")]
  | .lapse => objJson [("do", strJson "lapse")]
  | .send n x away missing => objJson ([("do", strJson "send"), ("named", namedJson n)] ++ extrasFields x ++
      [("away", kindsJson away), ("missing", kindsJson missing)])

def outName : Out → String
  | .done => "done" | .refused => "refused" | .turn v => "turn:" ++ verdictName v | .started s => "start:" ++ startName s

def trace (d : Desk) : List Event → List String
  | [] => [s!"end:{seatName d.seat}|{optName d.consent}|{optName d.steward}"]
  | e :: rest => outName (step d e).2 :: trace (step d e).1 rest

def ask : Event := .send .nobody Extras.none [] []

def flows : List (String × List Event) :=
  [ ("hand-then-ask", [.start .nobody [], .hand .owner true .codex, ask]),
    ("ask-before-hand", [.start .nobody [], .send (.local .codex) Extras.none [] [], ask]),
    ("cancelled-hand", [.start .nobody [], .hand .owner false .codex, ask]),
    ("page-hands-itself", [.start .nobody [], .hand .page true .codex, .send (.local .codex) Extras.none [] []]),
    ("page-names-new", [.start (.local .codex) [], .start .nobody [], ask]),
    ("page-nods-itself", [.nodTo .page .codex, .start (.local .codex) []]),
    ("desk-names-new", [.nodTo .owner .codex, .start (.local .codex) [], ask]),
    ("nod-is-for-that-one", [.nodTo .owner .codex, .start (.local .claude) []]),
    ("nod-used-once", [.nodTo .owner .codex, .start (.local .codex) [], .start (.local .codex) []]),
    ("nod-not-kept-for-later", [.nodTo .owner .codex, .start .nobody [], .start (.local .codex) []]),
    ("back-and-again", [.start .nobody [], .hand .owner true .codex, ask, .back, ask, .send (.local .codex) Extras.none [] [],
      .hand .owner true .codex, ask]),
    ("switch-between", [.start .nobody [], .hand .owner true .codex, .hand .owner true .claude, .send (.local .codex) Extras.none [] [], ask]),
    ("restart-asks-again", [.start .nobody [], .hand .owner true .codex, .lapse, ask, .hand .owner true .codex, ask]),
    ("steward-new", [.choose .owner true (some .claude), .start .nobody [], ask]),
    ("steward-unconfirmed", [.choose .owner false (some .claude), .start .nobody [], ask]),
    ("page-chooses-steward", [.choose .page true (some .claude), .start .nobody [], ask]),
    ("steward-keeps-old", [.start .nobody [], .choose .owner true (some .claude), ask, .start .nobody [], ask]),
    ("steward-away-and-back", [.choose .owner true (some .claude), .start .nobody [.claude], ask, .start .nobody [], ask]),
    ("steward-but-longe", [.choose .owner true (some .claude), .start .longe [], ask]),
    ("steward-after-restart", [.choose .owner true (some .claude), .lapse, .start .nobody [], ask]),
    ("steward-back-to-longe", [.choose .owner true (some .claude), .choose .owner true none, .start .nobody [], ask]),
    ("asks-to-write", [.start .nobody [], .hand .owner true .pi, .send .nobody ⟨true, false, false, false⟩ [] [],
      .send .nobody ⟨false, true, false, false⟩ [] [], .send .nobody ⟨false, false, true, false⟩ [] [],
      .send .nobody ⟨false, false, false, true⟩ [] [], ask]),
    ("shell-stopped", [.start .nobody [], .hand .owner true .codex, .send .nobody Extras.none [.codex] [], ask]),
    ("program-gone", [.start .nobody [], .hand .owner true .codex, .send .nobody Extras.none [] [.codex], ask]),
    ("names-liupei", [.start .nobody [], .hand .owner true .codex, .send .liupei Extras.none [] [], ask]) ]

def flowVectors : List String :=
  flows.map fun (n, es) => vec "flow" n [("events", listJson eventJson es)] (listJson strJson (trace {} es))

def vectorFile : VectorFile :=
  { fileName := "local-agent-vectors.json"
    vectors := whoseVectors ++ whatVectors ++ startVectors ++ flowVectors }

end Formal.LocalAgent
