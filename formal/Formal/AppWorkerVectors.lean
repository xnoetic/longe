import Formal.AppWorker
import Formal.VectorKit

/-!
看管工作进程的向量。期望值都由 `Formal.AppWorker` 算出，不手写。

* `step`：一批互不相同的状态上，每一种事件走一步（R-38 至 R-40、R-43），含过时的编号；
* `trace`：从头走一遍的几条路，对应 S-40 至 S-44 和 A-80 至 A-85，逐步核对给出的事，最后核对状态；
* `answers`：带不带工作进程、页面开没开时算不算在运行（R-39）。
-/
namespace Formal.AppWorker

def phaseName : Phase → String
  | .starting => "starting" | .ready => "ready" | .stopping => "stopping"

def numbers (xs : List Nat) : String := String.intercalate "," (xs.map toString)

/-- 一个工作进程写成一段文字：编号、第几代、阶段、答复过没有、交过几次、手上的调用。 -/
def procText (p : Proc) : String :=
  s!"{p.run}:{p.gen}:{phaseName p.phase}:{boolJson p.answered}:{p.taken}:{numbers p.calls}"

/-- 一个状态写成一段文字，次序同 `State` 的各项。 -/
def stateText (s : State) : String :=
  String.intercalate "/" [boolJson s.live, toString s.gen, boolJson s.exporting, toString s.fails,
    match s.proc with | some p => procText p | none => "none", numbers s.waiting, toString s.runs, toString s.calls]

def eventText : Event → String
  | .on g => s!"on {g}" | .off => "off" | .call => "call"
  | .ready r => s!"ready {r}" | .answer r c => s!"answer {r} {c}" | .exit r => s!"exit {r}"
  | .late r => s!"late {r}" | .idle r n => s!"idle {r} {n}" | .patience r => s!"patience {r}"
  | .expire c => s!"expire {c}" | .retry => "retry" | .hold => "hold" | .release => "release"

def effectText : Effect → String
  | .start r => s!"start {r}" | .send r c => s!"send {r} {c}"
  | .stop r => s!"stop {r}" | .kill r => s!"kill {r}"
  | .deliver c => s!"deliver {c}" | .lost c => s!"lost {c}"
  | .refused c => s!"refused {c}" | .dropped c => s!"dropped {c}"

def effectsText (fx : List Effect) : String := String.intercalate ", " (fx.map effectText)

/-! ## 一步 -/

/-- `Settled` 的可计算写法：只在这样的状态上取向量，别的状态走不到。 -/
def reachable (s : State) : Bool :=
  let park := match s.proc with | some p => p.phase == .stopping | none => true
  decide (s.fails ≤ limit) &&
  (match s.proc with
    | some p =>
      decide (p.run < s.runs) && (p.phase != .stopping || p.calls.isEmpty) &&
        (p.phase != .starting || (p.calls.isEmpty && !p.answered)) &&
        (p.phase == .stopping || p.gen == s.gen) &&
        (!s.exporting || p.phase == .stopping || !p.calls.isEmpty)
    | none => true) &&
  (s.live || (s.waiting.isEmpty && park)) && (!held s || (s.waiting.isEmpty && park)) &&
  (s.waiting.isEmpty || s.exporting || (match s.proc with | some p => p.phase != .ready | none => false))

theorem reachable_settled (s : State) (h : reachable s = true) : Settled s := by
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  rcases proc with _ | ⟨r, q, ph, a, n, cs⟩ <;> cases waiting <;> cases live <;> cases exporting <;>
    (try cases ph) <;> (try cases cs) <;>
    simp [reachable, held, limit] at h <;> constructor <;> (try constructor) <;> simp_all [held, limit] <;> omega

/-- 样本里工作进程是 4 号、属于第 7 代，手上的调用是 20、21 号，在等的是 22、23 号。最后一个是上一代的，
还没有退出。 -/
def procs : List (Option Proc) :=
  [none, some ⟨4, 7, .starting, false, 0, []⟩, some ⟨4, 7, .ready, false, 2, []⟩, some ⟨4, 7, .ready, true, 2, []⟩,
   some ⟨4, 7, .ready, false, 2, [20, 21]⟩, some ⟨4, 7, .ready, true, 2, [20, 21]⟩,
   some ⟨4, 7, .stopping, false, 2, []⟩, some ⟨4, 6, .stopping, true, 2, []⟩]

def states : List State :=
  ([false, true].flatMap fun live => [false, true].flatMap fun x => [0, 2, 3].flatMap fun f =>
    procs.flatMap fun p => [[], [22, 23]].map fun w => (⟨live, 7, x, f, p, w, 5, 24⟩ : State)).filter reachable

/-- 每一种事件，编号都对得上。 -/
def events : List Event :=
  [.on 8, .on 7, .off, .call, .ready 4, .answer 4 20, .answer 4 22, .exit 4, .late 4, .idle 4 2, .idle 4 1, .patience 4,
   .expire 20, .expire 22, .retry, .hold, .release]

/-- 过时的编号，每种阶段各取一个状态。 -/
def staleEvents : List Event :=
  [.ready 3, .answer 3 20, .exit 3, .late 3, .idle 3 2, .patience 3, .expire 19]

def staleStates : List State :=
  procs.map fun p => ⟨true, 7, false, 0, p, [], 5, 24⟩

def outcomeText (t : State × List Effect) : String := stateText t.1 ++ " | " ++ effectsText t.2

def stepVectors : List String :=
  let cases := (states.zipIdx.flatMap fun (s, i) => events.map fun e => (s!"{i}", s, e)) ++
    staleStates.zipIdx.flatMap fun (s, i) => staleEvents.map fun e => (s!"stale-{i}", s, e)
  cases.map fun (name, s, e) =>
    vec "step" s!"{name} {eventText e}" [("state", strJson (stateText s)), ("event", strJson (eventText e))]
      (strJson (outcomeText (step s e)))

/-! ## 从头走一遍 -/

def paths : List (String × List Event) :=
  [ ("S-40 用到才拉起，闲了就停，再用再拉起",
      [.on 1, .call, .ready 0, .answer 0 0, .idle 0 1, .patience 0, .exit 0, .call, .ready 1, .answer 1 1]),
    ("S-40 同时来几次调用，只拉起一个",
      [.on 1, .call, .call, .ready 0, .call, .answer 0 2, .answer 0 0, .answer 0 1]),
    ("S-40 闲置计时开始以后又用到，这次计时不作数",
      [.on 1, .call, .ready 0, .answer 0 0, .call, .idle 0 1, .answer 0 1, .idle 0 1, .idle 0 2, .exit 0]),
    ("S-41 中途退出，交出去的不重发，在等的给下一个",
      [.on 1, .call, .ready 0, .exit 0, .call, .answer 0 0, .ready 1, .answer 1 1]),
    ("S-41 答复过以后退出，不算启动失败",
      [.on 1, .call, .ready 0, .answer 0 0, .call, .exit 0, .call, .ready 1, .answer 1 2]),
    ("S-41 超时的调用结束，迟到的答复不交付",
      [.on 1, .call, .ready 0, .call, .expire 0, .answer 0 0, .answer 0 1]),
    ("S-41 还没有就绪，调用先超时了",
      [.on 1, .call, .expire 0, .ready 0, .idle 0 0, .exit 0]),
    ("S-42 一拉起就退出，三次以后停下，重试只多一次",
      [.on 1, .call, .exit 0, .exit 1, .exit 2, .call, .call, .retry, .exit 3, .call]),
    ("S-42 一直不就绪，三次以后停下",
      [.on 1, .call, .late 0, .exit 0, .late 1, .exit 1, .late 2, .exit 2, .call]),
    ("S-42 答复时退出，每次调用只拉起一次",
      [.on 1, .call, .ready 0, .exit 0, .call, .ready 1, .exit 1, .call, .ready 2, .exit 2, .call]),
    ("S-42 答复过一次，次数从零算起",
      [.on 1, .call, .exit 0, .exit 1, .ready 2, .answer 2 0, .call, .exit 2, .call, .exit 3, .exit 4]),
    ("S-42 起不来以后升级，新的一代能拉起",
      [.on 1, .call, .exit 0, .exit 1, .exit 2, .off, .on 2, .call, .ready 3, .answer 3 1]),
    ("S-42 升级没有成功，还是原来那一代，仍停着",
      [.on 1, .call, .exit 0, .exit 1, .exit 2, .off, .on 1, .call, .retry]),
    ("S-42 重试成功",
      [.on 1, .call, .exit 0, .exit 1, .exit 2, .retry, .ready 3, .call, .answer 3 1]),
    ("S-43 停用，在途和在等的都结束，不理会就强行结束",
      [.on 1, .call, .ready 0, .call, .off, .answer 0 0, .patience 0, .exit 0, .call]),
    ("S-43 还没有就绪就停用",
      [.on 1, .call, .off, .ready 0, .late 0, .exit 0]),
    ("S-43 升级，旧的退出以后才拉起新的",
      [.on 1, .call, .ready 0, .off, .on 2, .call, .answer 0 0, .exit 0, .ready 1, .answer 1 1]),
    ("S-43 应用没在运行",
      [.call, .retry, .hold, .release, .on 1, .off]),
    ("S-44 先等在途的办完再打包，期间来的等到打包完",
      [.on 1, .call, .ready 0, .hold, .call, .answer 0 0, .exit 0, .call, .retry, .release, .ready 1]),
    ("S-44 在途的超时以后也停下",
      [.on 1, .call, .ready 0, .hold, .expire 0, .patience 0, .exit 0, .release]),
    ("S-44 打包没有开始就放弃，在等的交给原来那一个",
      [.on 1, .call, .ready 0, .hold, .call, .release, .answer 0 0, .answer 0 1]),
    ("S-44 还没有就绪时导出",
      [.on 1, .call, .hold, .exit 0, .release, .ready 1, .answer 1 0]),
    ("S-44 应用停用时导出，不拉起",
      [.hold, .call, .release]) ]

/-- 每一步给出的事，和走完以后的状态。向量里状态排在最后。 -/
def walk (s : State) : List Event → List (List Effect) × State
  | [] => ([], s)
  | e :: es => let t := step s e; let u := walk t.1 es; (t.2 :: u.1, u.2)

def traceVectors : List String :=
  paths.map fun (name, es) =>
    let w := walk init es
    vec "trace" name [("events", listJson (strJson ∘ eventText) es)]
      (listJson strJson (w.1.map effectsText ++ [stateText w.2]))

/-! ## 算不算在运行 -/

def answersVectors : List String :=
  let workers : List (String × Option State) :=
    [ ("none", none), ("off", some { init with live := false }), ("idle", some { init with live := true, gen := 1 }),
      ("held", some { init with live := true, gen := 1, fails := limit }) ]
  workers.flatMap fun (name, w) => [false, true].map fun paged =>
    vec "answers" s!"{name}-{if paged then "page" else "closed"}"
      [("worker", optJson (strJson ∘ stateText) w), ("paged", boolJson paged)] (boolJson (answers w paged))

def vectorFile : VectorFile :=
  { fileName := "app-worker-vectors.json"
    vectors := stepVectors ++ traceVectors ++ answersVectors }

end Formal.AppWorker
