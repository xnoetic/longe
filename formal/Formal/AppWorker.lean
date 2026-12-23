/-
Longe Host · M8 带工作进程的应用：R-38 至 R-40、R-43 对工作进程的判定。先于实现写成，照语义包写。

实现到模型的映射表（实现在 `host/Longe.Core/AppWorkerMachine.cs`）：
  State、Proc          → WorkerState、WorkerRun
  Event、step          → WorkerEvent、WorkerMachine.Step（看管者在锁内的唯一状态更新）
  apply、settle        → WorkerMachine.Apply、WorkerMachine.Settle（一件事本身，和每件事之后的收尾）
  Effect               → WorkerEffect（看管者照着做的事：拉起、交出、请停、强行结束、结束一次调用）
  serving              → WorkerState.Serving（R-39：带工作进程的应用算不算在运行）
  answers              → ApplicationCenter.Side 里 `Serving` 的取值，即 `Formal.Wiring.App.serving`

方向前提：
  * 一款应用一份状态。看管者在一把锁内依次处理事件，给出的事排进一条队列，照次序做。
  * 计时在模型外：`late` 是拉起满 10 秒还没有就绪，`idle` 是没有在途的调用满 5 分钟，`patience` 是请它
    停下满 3 秒，`expire` 是一次调用从受理起满 30 秒。过时的计时由编号认出来，不起作用。
  * `exit` 只在操作系统报告这个进程已经退出之后发生。连同子进程一起强行结束、Longe 被强行结束后它
    自己退出、私有目录上的锁，都在集成测试里核对。
  * 应用在不在运行、是第几代，来自安装记录（R-3、R-31），`on`、`off` 是它的变化。有结果待核对的操作时
    算没在运行，所以升级没有成功会先 `off`，再对同一代 `on`。
  * 试启动（R-2）用另一个进程和一个空目录，不经过这台状态机。
  * 谁能带（R-37）在 `Admission.lean`。环境变量、私有目录和压缩包的内容（R-41 至 R-43）按集成测试。
-/
namespace Formal.AppWorker

/-- R-40. 连续启动失败几次以后不再自动拉起。 -/
def limit : Nat := 3

inductive Phase where
  | starting | ready | stopping
  deriving DecidableEq, Repr

/-- 一个工作进程。`run` 是它的编号，不重用；`gen` 是它属于应用的哪一代；`answered` 是它答复过没有；
`taken` 是交给过它几次调用，闲置计时靠它认出过时；`calls` 是交给它、还没有结束的调用。 -/
structure Proc where
  run : Nat
  gen : Nat
  phase : Phase
  answered : Bool
  taken : Nat
  calls : List Nat
  deriving DecidableEq, Repr

/-- `live` 是应用在运行（已启用、没有结果待核对、Longe 没有在退出）。`waiting` 是已受理、还没有交出去的
调用。`runs`、`calls` 是下一个工作进程和下一次调用的编号。 -/
structure State where
  live : Bool
  gen : Nat
  exporting : Bool
  fails : Nat
  proc : Option Proc
  waiting : List Nat
  runs : Nat
  calls : Nat
  deriving DecidableEq, Repr

def init : State := ⟨false, 0, false, 0, none, [], 0, 0⟩

inductive Event where
  /-- 应用的这一代开始、结束。 -/
  | on (gen : Nat) | off
  /-- 受理一次调用，来自接口或自己的页面。 -/
  | call
  | ready (r : Nat)
  | answer (r c : Nat)
  | exit (r : Nat)
  | late (r : Nat)
  | idle (r taken : Nat)
  | patience (r : Nat)
  | expire (c : Nat)
  /-- 用户点「重试」。 -/
  | retry
  /-- 导出开始、结束。 -/
  | hold | release
  deriving DecidableEq, Repr

inductive Effect where
  | start (r : Nat)
  | send (r c : Nat)
  /-- 请它停下、强行结束。 -/
  | stop (r : Nat) | kill (r : Nat)
  /-- 结束一次调用：交付、`PROVIDER_FAILED`、`PROVIDER_STOPPED`、`WIRING_ENDED`。 -/
  | deliver (c : Nat) | lost (c : Nat) | refused (c : Nat) | dropped (c : Nat)
  deriving DecidableEq, Repr

/-- T-54. 停在「起不来」。 -/
def held (s : State) : Bool := decide (limit ≤ s.fails)

/-- R-39. 带工作进程的应用算不算在运行，不看页面。 -/
def serving (s : State) : Bool := s.live && !held s

/-- R-31、R-39. 一款应用现在有没有人承接：带工作进程的看工作进程，不带的看页面。 -/
def answers (worker : Option State) (paged : Bool) : Bool :=
  match worker with
  | some s => serving s
  | none => paged

def begun (s : State) : State × List Effect :=
  ({ s with proc := some ⟨s.runs, s.gen, .starting, false, 0, []⟩, runs := s.runs + 1 }, [.start s.runs])

/-- 每件事之后的收尾。停在「起不来」时，在等的都拒掉。没有工作进程时，有调用在等、又没有在导出，就拉起
一个。在导出时，手上没有调用的请它停下。不在导出时，在等的都交给就绪的那一个。 -/
def settle (s : State) : State × List Effect :=
  if held s then ({ s with waiting := [] }, s.waiting.map .refused)
  else match s.proc with
    | none => if s.live && !s.exporting && !s.waiting.isEmpty then begun s else (s, [])
    | some p =>
      if s.exporting then
        if p.phase ≠ .stopping ∧ p.calls = [] then
          ({ s with proc := some { p with phase := .stopping } }, [.stop p.run])
        else (s, [])
      else if p.phase = .ready then
        ({ s with
            proc := some { p with calls := p.calls ++ s.waiting, taken := p.taken + s.waiting.length }
            waiting := [] },
         s.waiting.map (.send p.run))
      else (s, [])

/-- 一件事本身。认不出编号的都不起作用。 -/
def apply (s : State) : Event → State × List Effect
  | .on g =>
    if s.live then (s, [])
    else ({ s with live := true, gen := g, fails := if g = s.gen then s.fails else 0 }, [])
  | .off =>
    match s.proc with
    | none => ({ s with live := false, waiting := [] }, s.waiting.map .dropped)
    | some p =>
      ({ s with live := false, waiting := [], proc := some { p with phase := .stopping, calls := [] } },
       (s.waiting ++ p.calls).map .dropped ++ if p.phase = .stopping then [] else [.stop p.run])
  | .call =>
    if serving s then ({ s with calls := s.calls + 1, waiting := s.waiting ++ [s.calls] }, [])
    else ({ s with calls := s.calls + 1 }, [.refused s.calls])
  | .ready r =>
    match s.proc with
    | some p =>
      if p.run = r ∧ p.phase = .starting then ({ s with proc := some { p with phase := .ready } }, [])
      else (s, [])
    | none => (s, [])
  | .answer r c =>
    match s.proc with
    | some p =>
      if p.run = r ∧ c ∈ p.calls then
        ({ s with fails := 0, proc := some { p with calls := p.calls.erase c, answered := true } }, [.deliver c])
      else (s, [])
    | none => (s, [])
  | .exit r =>
    match s.proc with
    | some p =>
      if p.run = r then
        ({ s with
            proc := none
            fails := if p.phase = .stopping ∨ p.answered = true then s.fails else s.fails + 1 },
         p.calls.map .lost)
      else (s, [])
    | none => (s, [])
  | .late r =>
    match s.proc with
    | some p =>
      if p.run = r ∧ p.phase = .starting then
        ({ s with fails := s.fails + 1, proc := some { p with phase := .stopping } }, [.kill r])
      else (s, [])
    | none => (s, [])
  | .idle r n =>
    match s.proc with
    | some p =>
      if p.run = r ∧ p.taken = n ∧ p.phase = .ready ∧ p.calls = [] then
        ({ s with proc := some { p with phase := .stopping } }, [.stop r])
      else (s, [])
    | none => (s, [])
  | .patience r =>
    match s.proc with
    | some p => (s, if p.run = r ∧ p.phase = .stopping then [.kill r] else [])
    | none => (s, [])
  | .expire c =>
    if c ∈ s.waiting then ({ s with waiting := s.waiting.erase c }, [.lost c])
    else match s.proc with
      | some p =>
        if c ∈ p.calls then ({ s with proc := some { p with calls := p.calls.erase c } }, [.lost c])
        else (s, [])
      | none => (s, [])
  | .retry =>
    if s.live && held s && !s.exporting && s.proc.isNone then begun { s with fails := limit - 1 } else (s, [])
  | .hold => ({ s with exporting := true }, [])
  | .release => ({ s with exporting := false }, [])

def step (s : State) (e : Event) : State × List Effect :=
  ((settle (apply s e).1).1, (apply s e).2 ++ (settle (apply s e).1).2)

/-- 依次处理一串事件，连同一路上给出的事。 -/
def run (s : State) : List Event → State × List Effect
  | [] => (s, [])
  | e :: es => ((run (step s e).1 es).1, (step s e).2 ++ (run (step s e).1 es).2)

/-! ## 不变式 -/

/-- 收尾之前就该成立的几条。 -/
structure Sound (s : State) : Prop where
  fails : s.fails ≤ limit
  number : ∀ p, s.proc = some p → p.run < s.runs
  stopping : ∀ p, s.proc = some p → p.phase = .stopping → p.calls = []
  starting : ∀ p, s.proc = some p → p.phase = .starting → p.calls = [] ∧ p.answered = false
  off : s.live = false → s.waiting = [] ∧ ∀ p, s.proc = some p → p.phase = .stopping
  current : ∀ p, s.proc = some p → p.phase ≠ .stopping → p.gen = s.gen
  parked : held s = true → ∀ p, s.proc = some p → p.phase = .stopping

/-- 收尾之后还成立的几条：导出时没有闲着的工作进程，停在「起不来」时没有调用在等，其余在等的都有人管。 -/
structure Settled (s : State) : Prop extends Sound s where
  alone : s.exporting = true → ∀ p, s.proc = some p → p.phase = .stopping ∨ p.calls ≠ []
  refused : held s = true → s.waiting = []
  awake : s.waiting ≠ [] → s.exporting = true ∨ ∃ p, s.proc = some p ∧ p.phase ≠ .ready

theorem settled_init : Settled init := by
  constructor <;> (try constructor) <;> simp [init, held, limit]

theorem sound_apply (s : State) (e : Event) (g : Sound s) : Sound (apply s e).1 := by
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  obtain ⟨g1, g2, g3, g4, g5, g6, g7⟩ := g
  cases e <;> cases proc <;> simp only [apply, serving, begun, held, limit] at * <;> (repeat' split) <;>
    constructor <;> grind [held, limit]

theorem settled_settle (s : State) (g : Sound s) : Settled (settle s).1 := by
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  obtain ⟨g1, g2, g3, g4, g5, g6, g7⟩ := g
  cases proc <;> simp only [settle, begun, held, limit] at * <;> (repeat' split) <;>
    constructor <;> (try constructor) <;> grind [held, limit]

theorem settled_step (s : State) (e : Event) (g : Sound s) : Settled (step s e).1 :=
  settled_settle _ (sound_apply s e g)

theorem settled_run (es : List Event) : ∀ s, Settled s → Settled (run s es).1 := by
  induction es with
  | nil => intro s g; exact g
  | cons e es ih => intro s g; exact ih _ (settled_step s e g.toSound)

/-- 收尾只需要做一次：再收一次什么也不做。 -/
theorem settle_settled (s : State) (g : Settled s) : settle s = (s, []) := by
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  obtain ⟨⟨g1, g2, g3, g4, g5, g6, g7⟩, g8, g9, g10⟩ := g
  rcases proc with _ | ⟨r, q, ph, a, n, cs⟩ <;> cases waiting <;> simp [settle, begun, held, limit] at * <;> grind

/-- 收尾不改应用在不在运行、是第几代、在不在导出和失败次数，也不增减调用。 -/
theorem settle_keeps (s : State) :
    (settle s).1.live = s.live ∧ (settle s).1.gen = s.gen ∧ (settle s).1.exporting = s.exporting ∧
      (settle s).1.fails = s.fails ∧ (settle s).1.calls = s.calls := by
  simp only [settle, begun]
  (repeat' split) <;> simp

/-! ## R-38 起和停 -/

def starts (fx : List Effect) : List Nat := fx.filterMap fun | .start r => some r | _ => none

theorem starts_append (xs ys : List Effect) : starts (xs ++ ys) = starts xs ++ starts ys := by
  simp [starts, List.filterMap_append]

theorem starts_none (f : Nat → Effect) (h : ∀ c r, f c ≠ .start r) (cs : List Nat) : starts (cs.map f) = [] := by
  induction cs with
  | nil => rfl
  | cons c cs ih =>
    simp only [starts, List.map_cons, List.filterMap_cons] at *
    cases k : f c <;> simp_all

/-- 手上的那一个工作进程，没有就是空的。 -/
def known (s : State) : List Nat := s.proc.toList.map Proc.run

/-- 确认退出的那一个不再算。 -/
def gone (e : Event) (xs : List Nat) : List Nat :=
  match e with
  | .exit r => xs.filter (· != r)
  | _ => xs

/-- 收尾要么不拉起，要么在没有工作进程、有调用在等时拉起一个。 -/
theorem settle_starts (s : State) :
    (starts (settle s).2 = [] ∧ (settle s).1.runs = s.runs ∧ known (settle s).1 = known s) ∨
    (starts (settle s).2 = [s.runs] ∧ (settle s).1.runs = s.runs + 1 ∧ known (settle s).1 = [s.runs] ∧
      s.proc = none ∧ s.waiting ≠ [] ∧
      (settle s).1.live = true ∧ (settle s).1.exporting = false ∧ (settle s).1.fails < limit) := by
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  have a := starts_none .refused (by simp) waiting
  have b := fun r => starts_none (.send r) (by simp) waiting
  cases proc <;> simp only [settle, begun, held, known] at * <;> (repeat' split) <;> simp_all [starts] <;> omega

/-- 一件事本身只有「重试」会拉起。 -/
theorem apply_starts (s : State) (e : Event) :
    (starts (apply s e).2 = [] ∧ (apply s e).1.runs = s.runs ∧ known (apply s e).1 = gone e (known s)) ∨
    (e = .retry ∧ starts (apply s e).2 = [s.runs] ∧ (apply s e).1.runs = s.runs + 1 ∧
      known (apply s e).1 = [s.runs] ∧ s.proc = none ∧
      (apply s e).1.live = true ∧ (apply s e).1.exporting = false ∧ (apply s e).1.fails < limit) := by
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  have a := starts_none .dropped (by simp)
  have b := starts_none .lost (by simp)
  cases e <;> cases proc <;> simp only [apply, serving, begun, held, known, gone] at * <;> (repeat' split) <;>
    simp_all [starts, limit]

/-- 从外面看得到的：拉起过、还没有确认退出的工作进程。只从事件和给出的事算出来，不看状态。 -/
def alive (s : State) (xs : List Nat) : List Event → List Nat
  | [] => xs
  | e :: es => alive (step s e).1 (gone e xs ++ starts (step s e).2) es

theorem known_step (s : State) (e : Event) : gone e (known s) ++ starts (step s e).2 = known (step s e).1 := by
  have none_known : ∀ t : State, t.proc = none → known t = [] := by intro t h; simp [known, h]
  simp only [step, starts_append]
  rcases apply_starts s e with ⟨a1, a2, a3⟩ | ⟨rfl, a1, a2, a3, a4, -⟩ <;>
    rcases settle_starts (apply s _).1 with ⟨b1, b2, b3⟩ | ⟨b1, b2, b3, b4, -⟩
  · rw [a1, b1, b3, a3]; simp
  · rw [a1, b1, b3, ← a3, none_known _ b4]; simp
  · rw [a1, b1, b3, a3, none_known _ a4]; simp [gone]
  · rw [none_known _ b4] at a3; simp at a3

theorem alive_known (es : List Event) : ∀ s, alive s (known s) es = known (run s es).1 := by
  induction es with
  | nil => intro s; rfl
  | cons e es ih => intro s; simp only [alive, run, known_step]; exact ih _

/-- 任何时候至多一个工作进程：旧的确认退出以后才拉起新的。 -/
theorem one_at_a_time (es : List Event) : (alive init [] es).length ≤ 1 := by
  have h := alive_known es init
  have k : known init = [] := rfl
  rw [k] at h
  rw [h]
  simp only [known]
  cases (run init es).1.proc <;> simp

/-- 应用没在运行时一定不拉起，导出时和停在「起不来」时也不。编号总是新的，所以过时的计时和迟到的消息碰不到
后来的工作进程。 -/
theorem start_needs (s : State) (e : Event) (r : Nat) (h : r ∈ starts (step s e).2) :
    r = s.runs ∧ (step s e).1.runs = s.runs + 1 ∧
      (step s e).1.live = true ∧ (step s e).1.exporting = false ∧ (step s e).1.fails < limit := by
  simp only [step, starts_append, List.mem_append] at *
  rcases apply_starts s e with ⟨a1, a2, a3⟩ | ⟨rfl, a1, a2, a3, a4, a5, a6, a7⟩
  · rcases settle_starts (apply s e).1 with ⟨b1, b2, b3⟩ | ⟨b1, b2, b3, b4, b5, b6, b7, b8⟩
    · simp [a1, b1] at h
    · simp [a1, b1] at h; subst h; exact ⟨a2, by omega, b6, b7, b8⟩
  · rcases settle_starts (apply s .retry).1 with ⟨b1, b2, b3⟩ | ⟨b1, b2, b3, b4, b5, b6, b7, b8⟩
    · simp [a1, b1] at h; subst h
      obtain ⟨c1, -, c3, c4, -⟩ := settle_keeps (apply s .retry).1
      exact ⟨rfl, by omega, c1 ▸ a5, c3 ▸ a6, c4 ▸ a7⟩
    · simp [known, b4] at a3

/-- 能让工作进程拉起的两件事：一次调用，用户点「重试」。 -/
def asks : Event → Bool
  | .call | .retry => true
  | _ => false

/-- 没有调用、也没有点「重试」，就一定不拉起：安装、启用、启动 Longe、查看状态和导出都不会。 -/
theorem quiet (es : List Event) :
    ∀ s, s.waiting = [] → (∀ e ∈ es, asks e = false) → starts (run s es).2 = [] := by
  induction es with
  | nil => intro s _ _; rfl
  | cons e es ih =>
    intro s w q
    have qe := q e (by simp)
    have aw : (apply s e).1.waiting = [] := by
      obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
      cases e <;> cases proc <;> simp only [apply, begun, asks] at * <;> (repeat' split) <;> simp_all
    have sw : (settle (apply s e).1).1.waiting = [] := by
      simp only [settle, begun]; (repeat' split) <;> simp_all
    have as : starts (apply s e).2 = [] := by
      rcases apply_starts s e with ⟨a, -⟩ | ⟨rfl, -⟩
      · exact a
      · simp [asks] at qe
    have ss : starts (settle (apply s e).1).2 = [] := by
      rcases settle_starts (apply s e).1 with ⟨a, -⟩ | ⟨-, -, -, -, a, -⟩
      · exact a
      · exact absurd aw a
    simp only [run, step, starts_append, as, ss, List.nil_append]
    exact ih _ sw fun e' m => q e' (by simp [m])

/-- 还有在途的调用时，闲置不会让它停下。 -/
theorem idle_waits (s : State) (g : Settled s) (p : Proc) (h : s.proc = some p) (b : p.calls ≠ []) (r n : Nat) :
    step s (.idle r n) = (s, []) := by
  have a : apply s (.idle r n) = (s, []) := by simp [apply, h, b]
  simp [step, a, settle_settled s g]

/-- 计时开始以后又交给过它调用，这次闲置就不作数。 -/
theorem idle_stale (s : State) (g : Settled s) (p : Proc) (h : s.proc = some p) (r n : Nat) (b : p.taken ≠ n) :
    step s (.idle r n) = (s, []) := by
  have a : apply s (.idle r n) = (s, []) := by simp [apply, h, b]
  simp [step, a, settle_settled s g]

/-- 过时的计时和认不出编号的消息都不起作用，所以旧工作进程迟到的答复不会交付。 -/
theorem stale (s : State) (g : Settled s) (r : Nat) (h : ∀ p, s.proc = some p → p.run ≠ r) (c n : Nat) :
    step s (.ready r) = (s, []) ∧ step s (.answer r c) = (s, []) ∧ step s (.exit r) = (s, []) ∧
      step s (.late r) = (s, []) ∧ step s (.idle r n) = (s, []) ∧ step s (.patience r) = (s, []) := by
  have q := settle_settled s g
  cases k : s.proc with
  | none => simp [step, apply, k, q]
  | some p => have d := h p k; simp [step, apply, k, d, q]

/-- 只交给当前这一代的工作进程，而且应用在运行。 -/
theorem sent_current (s : State) (e : Event) (g : Sound s) (r c : Nat) (h : .send r c ∈ (step s e).2) :
    (step s e).1.live = true ∧
      ∃ p, (step s e).1.proc = some p ∧ p.run = r ∧ p.gen = (step s e).1.gen ∧ c ∈ p.calls := by
  have ga := sound_apply s e g
  have na : .send r c ∉ (apply s e).2 := by
    cases e <;> cases k : s.proc <;> simp only [apply, begun, k] <;> (repeat' split) <;> simp
  simp only [step, List.mem_append, na, false_or] at h ⊢
  generalize (apply s e).1 = t at *
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := t
  obtain ⟨g1, g2, g3, g4, g5, g6, g7⟩ := ga
  cases proc <;> simp only [settle, begun] at * <;> (repeat' split at h) <;> simp_all <;>
    cases live <;> simp_all

/-- 只交付当前这一代的工作进程对它手上那次调用的答复。 -/
theorem delivered_current (s : State) (e : Event) (g : Sound s) (c : Nat) (h : .deliver c ∈ (step s e).2) :
    s.live = true ∧ ∃ p, s.proc = some p ∧ e = .answer p.run c ∧ p.gen = s.gen ∧ c ∈ p.calls := by
  have ns : .deliver c ∉ (settle (apply s e).1).2 := by
    simp only [settle, begun]; (repeat' split) <;> simp
  simp only [step, List.mem_append, ns, or_false] at h
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  obtain ⟨g1, g2, g3, g4, g5, g6, g7⟩ := g
  cases e <;> cases proc <;> simp only [apply, begun] at h <;> (repeat' split at h) <;> simp_all
  rename_i p k
  have np : p.phase ≠ .stopping := by intro x; simp [g3 x] at k
  exact ⟨by cases live <;> simp_all, g6 np⟩

/-- 停用、卸载、升级、进入修复或退出 Longe：马上请它停下，在等的和在途的调用都结束。 -/
theorem off_ends (s : State) :
    (step s .off).1.live = false ∧ (step s .off).1.waiting = [] ∧
      (∀ p, (step s .off).1.proc = some p → p.phase = .stopping ∧ p.calls = []) ∧
      (∀ p, s.proc = some p → p.phase ≠ .stopping → .stop p.run ∈ (step s .off).2) := by
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  cases proc <;> simp [step, apply, settle, held, limit] <;> (repeat' split) <;> simp_all

/-! ## R-39 由谁答复 -/

/-- 带工作进程的应用能不能用，和页面有没有打开无关。 -/
theorem page_irrelevant (s : State) (a b : Bool) : answers (some s) a = answers (some s) b := rfl

/-- 受理时当场答复 `PROVIDER_STOPPED`，当且仅当应用没在运行，或停在「起不来」。 -/
theorem call_refused (s : State) : .refused s.calls ∈ (step s .call).2 ↔ serving s = false := by
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  cases h : serving ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩
  · simp [step, apply, h]
  · have k : decide (limit ≤ fails) = false := by simp_all [serving, held]
    cases proc <;> simp [step, apply, h, settle, held, k, begun] <;> (repeat' split) <;> simp_all

/-! ## R-40 中途没了和起不来 -/

def ended : Effect → Option Nat
  | .deliver c | .lost c | .refused c | .dropped c => some c
  | _ => none

def handed : Effect → Option Nat
  | .send _ c => some c
  | _ => none

/-- 已受理、还没有结束的调用：在等的和在途的。 -/
def owed (s : State) : List Nat :=
  s.waiting ++ match s.proc with | some p => p.calls | none => []

theorem map_some (f : Nat → Effect) (g : Effect → Option Nat) (h : ∀ c, g (f c) = some c) (cs : List Nat) :
    (cs.map f).filterMap g = cs := by
  induction cs with
  | nil => rfl
  | cons c cs ih => simp [h, ih]

theorem map_none (f : Nat → Effect) (g : Effect → Option Nat) (h : ∀ c, g (f c) = none) (cs : List Nat) :
    (cs.map f).filterMap g = [] := by
  induction cs with
  | nil => rfl
  | cons c cs ih => simp [h, ih]

/-- 这件事受理的那一次调用。 -/
def fresh (s : State) (e : Event) (c : Nat) : Nat := if e = .call ∧ c = s.calls then 1 else 0

theorem settle_owed (s : State) (c : Nat) :
    ((settle s).2.filterMap ended).count c + (owed (settle s).1).count c = (owed s).count c := by
  have a := map_some .refused ended (fun _ => rfl) s.waiting
  have b := fun r => map_none (.send r) ended (fun _ => rfl) s.waiting
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  rcases proc with _ | ⟨r, q, ph, d, n, cs⟩ <;> simp only [settle, begun] <;> (repeat' split) <;>
    simp only [owed, a, b, List.count_append, List.count_nil, List.filterMap_nil, List.filterMap_cons, ended] <;>
    simp_all <;> omega

theorem apply_owed (s : State) (e : Event) (c : Nat) :
    ((apply s e).2.filterMap ended).count c + (owed (apply s e).1).count c =
      (owed s).count c + fresh s e c := by
  have a := map_some .dropped ended (fun _ => rfl)
  have b := map_some .lost ended (fun _ => rfl)
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  cases e <;> cases proc <;> simp only [apply, serving, begun, owed, fresh] at * <;> (repeat' split) <;>
    simp_all [ended, List.count_append, List.count_cons, List.count_erase, List.filterMap_append] <;>
    grind [List.count_pos_iff]

theorem step_owed (s : State) (e : Event) (c : Nat) :
    ((step s e).2.filterMap ended).count c + (owed (step s e).1).count c = (owed s).count c + fresh s e c := by
  have a := apply_owed s e c
  have b := settle_owed (apply s e).1 c
  simp only [step, List.filterMap_append, List.count_append]
  omega

/-- 只有受理一次调用会用掉一个调用编号。 -/
theorem step_calls (s : State) (e : Event) : (step s e).1.calls = s.calls + if e = .call then 1 else 0 := by
  have a := (settle_keeps (apply s e).1).2.2.2.2
  simp only [step, a]
  cases e <;> cases s.proc <;> simp only [apply, begun] <;> (repeat' split) <;> simp_all

theorem run_owed (c : Nat) (es : List Event) : ∀ s,
    ((run s es).2.filterMap ended).count c + (owed (run s es).1).count c + (if c < s.calls then 1 else 0) =
      (owed s).count c + (if c < (run s es).1.calls then 1 else 0) := by
  induction es with
  | nil => intro s; simp [run]
  | cons e es ih =>
    intro s
    have a := step_owed s e c
    have b := step_calls s e
    have h := ih (step s e).1
    simp only [run, List.filterMap_append, List.count_append]
    simp only [fresh] at a
    by_cases k : e = .call <;> simp only [k, true_and, false_and, if_true, if_false] at a b <;> grind

/-- 每次受理的调用恰好有一个去处：结束了一次，或者还在等、还在途。没受理过的编号什么都没有。 -/
theorem accounted (es : List Event) (c : Nat) :
    ((run init es).2.filterMap ended).count c + (owed (run init es).1).count c =
      if c < (run init es).1.calls then 1 else 0 := by
  have h := run_owed c es init
  have k : (owed init).count c = 0 := by simp [owed, init]
  have z : ¬ c < init.calls := by simp [init]
  simp only [k, z, if_false] at h
  omega

/-- 一次调用至多结束一次。 -/
theorem ended_once (es : List Event) (c : Nat) : ((run init es).2.filterMap ended).count c ≤ 1 := by
  have h := accounted es c
  split at h <;> omega

theorem step_handed (s : State) (e : Event) (c : Nat) :
    ((step s e).2.filterMap handed).count c + (step s e).1.waiting.count c ≤ s.waiting.count c + fresh s e c := by
  have a : (apply s e).2.filterMap handed = [] ∧ (apply s e).1.waiting.count c ≤ s.waiting.count c + fresh s e c := by
    have x := map_none .dropped handed (fun _ => rfl)
    have y := map_none .lost handed (fun _ => rfl)
    obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
    cases e <;> cases proc <;> simp only [apply, serving, begun, fresh] at * <;> (repeat' split) <;>
      simp_all [handed, List.count_append, List.count_cons, List.count_erase, List.filterMap_append] <;> grind
  have b : ((settle (apply s e).1).2.filterMap handed).count c + (settle (apply s e).1).1.waiting.count c ≤
      (apply s e).1.waiting.count c := by
    generalize (apply s e).1 = t
    have x := map_none .refused handed (fun _ => rfl) t.waiting
    have y := fun r => map_some (.send r) handed (fun _ => rfl) t.waiting
    simp only [settle, begun]
    (repeat' split) <;> simp only [x, y, List.filterMap_nil, List.filterMap_cons, handed, List.count_nil] <;> simp
  simp only [step, List.filterMap_append, a.1, List.nil_append]
  omega

theorem run_handed (c : Nat) (es : List Event) : ∀ s,
    ((run s es).2.filterMap handed).count c + (run s es).1.waiting.count c + (if c < s.calls then 1 else 0) ≤
      s.waiting.count c + (if c < (run s es).1.calls then 1 else 0) := by
  induction es with
  | nil => intro s; simp [run]
  | cons e es ih =>
    intro s
    have a := step_handed s e c
    have b := step_calls s e
    have h := ih (step s e).1
    simp only [run, List.filterMap_append, List.count_append]
    simp only [fresh] at a
    by_cases k : e = .call <;> simp only [k, true_and, false_and, if_true, if_false] at a b <;> grind

/-- 一次调用至多交给工作进程一次。工作进程中途没了也不重发，因为它可能已经做了一部分。 -/
theorem sent_once (es : List Event) (c : Nat) : ((run init es).2.filterMap handed).count c ≤ 1 := by
  have h := run_handed c es init
  have k : init.waiting.count c = 0 := by simp [init]
  have z : ¬ c < init.calls := by simp [init]
  simp only [k, z, if_false] at h
  split at h <;> omega

/-- T-53. 这件事是不是一次启动失败：答复过之前就自己退出了，或到时还没有就绪。 -/
def failed (s : State) (e : Event) : Bool :=
  match e, s.proc with
  | .exit r, some p => p.run == r && p.phase != .stopping && !p.answered
  | .late r, some p => p.run == r && p.phase == .starting
  | _, _ => false

/-- 次数从零算起，或多给一次机会：答复过一次、应用换了一代、用户点「重试」。停下又回到同一代的不算，
例如升级没有成功。`g` 是现在这一代。 -/
def clears (g : Nat) : Event → Bool
  | .answer _ _ | .retry => true
  | .on g' => g' != g
  | _ => false

theorem step_gen (s : State) (e : Event) (h : ∀ g, e = .on g → g = s.gen) : (step s e).1.gen = s.gen := by
  have a := (settle_keeps (apply s e).1).2.1
  simp only [step, a]
  cases e <;> cases s.proc <;> simp only [apply, begun] <;> (repeat' split) <;> simp_all

theorem step_fails (s : State) (e : Event) (h : clears s.gen e = false) :
    (step s e).1.fails = s.fails + if failed s e then 1 else 0 := by
  have a := (settle_keeps (apply s e).1).2.2.2.1
  simp only [step, a]
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  cases e <;> cases proc <;> simp only [apply, failed, clears] at * <;> (repeat' split) <;> simp_all

/-- 一路上启动失败了几次。 -/
def failures (s : State) : List Event → Nat
  | [] => 0
  | e :: es => (if failed s e then 1 else 0) + failures (step s e).1 es

/-- 没有答复、「重试」或新的一代时，启动失败至多连续三次。 -/
theorem failures_bounded (es : List Event) : ∀ s, Settled s → (∀ e ∈ es, clears s.gen e = false) →
    s.fails + failures s es ≤ limit := by
  induction es with
  | nil => intro s g _; simpa [failures] using g.fails
  | cons e es ih =>
    intro s g h
    have he := h e (by simp)
    have a := step_fails s e he
    have k := step_gen s e fun g' q => by subst q; simpa [clears] using he
    have b := ih _ (settled_step s e g.toSound) fun e' m => k ▸ h e' (by simp [m])
    simp only [failures]
    omega

theorem held_keeps (s : State) (e : Event) (g : Settled s) (h : held s = true) (n : e ≠ .retry)
    (o : ∀ g', e = .on g' → g' = s.gen) : (step s e).1.fails = s.fails := by
  have a := (settle_keeps (apply s e).1).2.2.2.1
  have park := g.parked h
  have idle := g.stopping
  simp only [step, a]
  clear a g h
  cases e with
  | retry => exact absurd rfl n
  | on g' =>
    have k := o g' rfl
    simp only [apply, k, if_true]
    split <;> rfl
  | _ =>
    clear n o
    cases k : s.proc <;> simp only [apply, begun, k] at * <;> (repeat' split) <;> simp_all

/-- 停在「起不来」以后，只有「重试」和新的一代能让它再拉起，在那之前来的调用都当场答复。停下又回到
同一代也不行。 -/
theorem held_stays (es : List Event) : ∀ s, Settled s → held s = true →
    (∀ e ∈ es, e ≠ .retry ∧ ∀ g, e = .on g → g = s.gen) →
    held (run s es).1 = true ∧ starts (run s es).2 = [] := by
  induction es with
  | nil => intro s _ h _; exact ⟨h, rfl⟩
  | cons e es ih =>
    intro s g h q
    have qe := q e (by simp)
    have h' : held (step s e).1 = true := by simpa [held, held_keeps s e g h qe.1 qe.2] using h
    have n : starts (step s e).2 = [] := by
      rw [List.eq_nil_iff_forall_not_mem]
      intro r m
      have := (start_needs s e r m).2.2.2.2
      simp [held] at h'
      omega
    have r := ih _ (settled_step s e g.toSound) h' fun e' m => (step_gen s e qe.2) ▸ q e' (by simp [m])
    exact ⟨r.1, by simp only [run, starts_append, n, r.2, List.nil_append]⟩

/-- 点「重试」马上拉起一个，再失败一次就仍停着。 -/
theorem retry_once (s : State) (l : s.live = true) (h : held s = true) (x : s.exporting = false)
    (n : s.proc = none) :
    (step s .retry).2 = [.start s.runs] ∧ (step s .retry).1.fails + 1 = limit := by
  obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
  simp_all [step, apply, begun, settle, held, limit]

/-- 在等的调用总有人管：在导出，或者有一个还没有就绪、还没有退出的工作进程，那两样都有时限。 -/
theorem watched (s : State) (g : Settled s) (h : s.waiting ≠ []) :
    s.exporting = true ∨ ∃ p, s.proc = some p ∧ (p.phase = .starting ∨ p.phase = .stopping) := by
  rcases g.awake h with x | ⟨p, k, n⟩
  · exact .inl x
  · refine .inr ⟨p, k, ?_⟩
    cases q : p.phase <;> simp_all

/-! ## R-43 导出 -/

/-- 工作进程退出以后开始打包，到打包完为止，都没有工作进程，也不会拉起。 -/
theorem sealed (es : List Event) : ∀ s, s.exporting = true → s.proc = none → (∀ e ∈ es, e ≠ .release) →
    (run s es).1.exporting = true ∧ (run s es).1.proc = none ∧ starts (run s es).2 = [] := by
  induction es with
  | nil => intro s x n _; exact ⟨x, n, rfl⟩
  | cons e es ih =>
    intro s x n q
    have qe := q e (by simp)
    have a : (apply s e).1.exporting = true ∧ (apply s e).1.proc = none := by
      obtain ⟨live, gen, exporting, fails, proc, waiting, runs, calls⟩ := s
      simp only at x n; subst x n
      cases e <;> simp only [apply, begun] <;> (repeat' split) <;> simp_all
    have b : (step s e).1.exporting = true ∧ (step s e).1.proc = none := by
      simp only [step, settle, a.1, a.2]
      (repeat' split) <;> simp_all
    have m : starts (step s e).2 = [] := by
      rw [List.eq_nil_iff_forall_not_mem]
      intro r m
      have := (start_needs s e r m).2.2.2.1
      simp [b.1] at this
    have r := ih _ b.1 b.2 fun e' m => q e' (by simp [m])
    exact ⟨r.1, r.2.1, by simp only [run, starts_append, m, r.2.2, List.nil_append]⟩

/-- 导出先等在途的调用办完：手上还有调用时不请它停下。 -/
theorem hold_waits (s : State) (g : Settled s) (p : Proc) (k : s.proc = some p) (b : p.calls ≠ []) :
    step s .hold = ({ s with exporting := true }, []) := by
  have h : ¬ limit ≤ s.fails := fun q => b (g.stopping p k (g.parked (by simpa [held] using q) p k))
  simp [step, apply, settle, held, h, k, b]

/-! ## 为什么不重发（反例）

中途没了以后把已经交出去的调用放回去再交一次，同一次调用就会办两次。 -/

def resend (s : State) (r : Nat) : State × List Effect :=
  match s.proc with
  | some p =>
    if p.run = r then
      settle { s with proc := none, waiting := p.calls ++ s.waiting, fails := if p.answered then s.fails else s.fails + 1 }
    else (s, [])
  | none => (s, [])

theorem resend_twice :
    let before := run init [.on 1, .call, .ready 0]
    let after := resend before.1 0
    let again := step after.1 (.ready 1)
    (before.2 ++ after.2 ++ again.2).filterMap handed = [0, 0] := by decide

end Formal.AppWorker
