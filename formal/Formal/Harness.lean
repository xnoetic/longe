import Formal.Workbench
import Formal.ExhaustiveDomain

/-
Workbench R-3, R-12 · W08. How the Longe Agent driver records model attempts and the task phase
while the model, the user and the host act in any order.

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent`） | 模型 |
| --- | --- |
| `Decisions.Abandon` | `abandon` |
| `Decisions.KeepsText` | `keepsText` |
| `AttemptClose` | `Close` |
| `Decisions.Follow`（日志检查，回放和集成测试共用） | `follow`、`scanFrom` |
| `TaskDriver.GenerateAsync` 的收尾与 `DriveAsync` 的终态 | `react fixed` |
| 修复前 `DriveAsync` 的 catch：只在已见文本、已请求停止且未撤权时补记 | `react legacy` |
| `modelIntent`（及随后的 `dispatch`） | `Rec.intent` |
| `settled`、`attemptFailed`（`CANCELLED` 为已停止）、`modelInterrupted` | `Rec.close` |
| 带 `Phase` 的任务记录 | `Rec.phase` |

方向前提

* 一个会话同时只有一个任务，一个任务同时只有一个进行中的尝试。实现给每次尝试一个新的步骤号，结束记录
  带同一个步骤号。模型不写步骤号：第 k 条结束记录属于第 k 条登记。
* `begin false` 是适配器在接受请求之前抛出的非 `ModelError` 异常（凭据、额度账本、取消）。同步抛出的
  `ModelError` 按模型报错处理（`error`）。
* 驱动的每次反应和用户的每条命令都在会话锁内执行，模型只在这些边界上交错。驱动等待决定或退避时被停止，
  是 `halt`。
* 不在模型里的部分：工具读取的配对见 `Workbench.balanced`，文档操作见 `Workbench.step`，计划与审批的等待
  只经由 `legal` 允许的阶段转换出现。日志写入失败会让会话只读，由下次启动的 `Journal.Recover` 补记，
  那条路径不在这里。模型证明的是写入顺序，不证明实际写盘、跨进程互斥或提供方是否计费。
-/
namespace Formal.Harness
open Formal.Workbench

/-- R-12. How one model attempt ended, as the trajectory shows it. -/
inductive Close where
  | settled | failed | stopped | notStarted | unknown
  deriving DecidableEq

/-- R-3, R-12. The end of an attempt that did not settle normally.
`sent`: the adapter accepted the request, so it may have left the process.
`definite`: the adapter reported a complete reply or a model error.
`cancelled`: the task's cancellation was requested. -/
def abandon (sent definite cancelled : Bool) : Close :=
  if !sent then .notStarted else if cancelled then .stopped else if definite then .failed else .unknown

/-- R-5, S-6. Partial text is kept only while the task still holds its grant and the
application is not being disabled. -/
def keepsText (c : Close) (guarded : Bool) : Bool :=
  !guarded && (c == .failed || c == .stopped || c == .unknown)

theorem abandon_never_settles (sent definite cancelled : Bool) :
    abandon sent definite cancelled ≠ .settled := by
  cases sent <;> cases definite <;> cases cancelled <;> simp [abandon]

theorem not_started_iff_unsent (sent definite cancelled : Bool) :
    abandon sent definite cancelled = .notStarted ↔ sent = false := by
  cases sent <;> cases definite <;> cases cancelled <;> simp [abandon]

theorem stopped_iff_cancelled_after_send (sent definite cancelled : Bool) :
    abandon sent definite cancelled = .stopped ↔ sent = true ∧ cancelled = true := by
  cases sent <;> cases definite <;> cases cancelled <;> simp [abandon]

theorem unknown_iff_no_outcome (sent definite cancelled : Bool) :
    abandon sent definite cancelled = .unknown ↔
      sent = true ∧ cancelled = false ∧ definite = false := by
  cases sent <;> cases definite <;> cases cancelled <;> simp [abandon]

theorem guarded_keeps_no_text (c : Close) : keepsText c true = false := by
  cases c <;> rfl

/-- A journal record of one task, as far as attempts and phases are concerned. -/
inductive Rec where
  | intent
  | close (c : Close)
  | phase (j : Job)
  deriving DecidableEq

/-- What a reader of the journal knows after a prefix: an attempt is open, and the task phase. -/
structure Track where
  live : Bool
  phase : Job
  deriving DecidableEq

def signals : List Signal :=
  [.start, .prompt, .resume, .finish, .decline, .fail, .stop, .halted, .interrupt]

/-- R-3. A phase record is legal only as a transition of the task table. -/
def legal (a b : Job) : Bool := signals.any fun g => advance a g == some b

/-- R-12 by phase. A reply settles only while running. "Stopped" needs a stop request.
A model error is reported only while running. "Not started" and "unknown" fit either. -/
def closesIn : Job → Close → Bool
  | .running, .stopped => false
  | .running, _ => true
  | .stopping, .stopped | .stopping, .notStarted | .stopping, .unknown => true
  | _, _ => false

/-- The attempt checker. Every attempt is registered before its end, attempts alternate,
nothing starts unless the task is running, and only a stop request may arrive while an
attempt is open: the task never waits, ends or is interrupted with an attempt open. -/
def follow (t : Track) : Rec → Option Track
  | .intent => if !t.live && t.phase == .running then some { t with live := true } else none
  | .close c => if t.live && closesIn t.phase c then some { t with live := false } else none
  | .phase j => if legal t.phase j && (!t.live || j == .stopping) then some { t with phase := j } else none

def scanFrom : Track → List Rec → Option Track
  | t, [] => some t
  | t, r :: rs => (follow t r).bind fun t' => scanFrom t' rs

theorem scanFrom_append (t : Track) (a b : List Rec) :
    scanFrom t (a ++ b) = (scanFrom t a).bind fun t' => scanFrom t' b := by
  induction a generalizing t with
  | nil => simp [scanFrom]
  | cons r rest ih =>
    simp only [List.cons_append, scanFrom]
    cases follow t r <;> simp [ih]

/-- Nothing is accepted after the terminal record. -/
theorem nothing_after_end (t : Track) (h : finished t.phase = true) (r : Rec) :
    follow t r = none := by
  obtain ⟨live, phase⟩ := t
  cases phase <;> simp [finished] at h <;> cases r <;> cases live <;>
    simp [follow, closesIn, legal, signals, advance]

/-- S-9. Once stopping, no new attempt starts and no reply is recorded as received. -/
theorem stopping_starts_nothing (live : Bool) :
    follow ⟨live, .stopping⟩ .intent = none ∧ follow ⟨live, .stopping⟩ (.close .settled) = none := by
  cases live <;> simp [follow, closesIn]

/-! ## The driver -/

inductive Drive where
  | running | stopping | completed | failed | stopped
  deriving DecidableEq

def Drive.job : Drive → Job
  | .running => .running
  | .stopping => .stopping
  | .completed => .completed
  | .failed => .failed
  | .stopped => .stopped

/-- What the adapter did with the live attempt, before the driver has reacted. -/
inductive Outcome where
  | answer | calls | error (retry : Bool) | fault | threw | cancelled
  deriving DecidableEq

def Outcome.definite : Outcome → Bool
  | .answer | .calls | .error _ => true
  | _ => false

structure Attempt where
  sent : Bool
  shown : Bool
  deriving DecidableEq

structure St where
  drive : Drive
  live : Option Attempt
  outcome : Option Outcome
  guarded : Bool
  deriving DecidableEq

/-- Everything that can happen next. `begin`, `wake` and `halt` are the driver; the rest are the
adapter, the user and the host. -/
inductive Stim where
  | begin (accepted : Bool)
  | text
  | answer
  | calls
  | error (retry : Bool)
  | fault
  | cancelHits
  | wake
  | stop (guarded : Bool)
  | halt
  deriving DecidableEq

/-- The records the driver writes for a live attempt that did not settle normally. -/
abbrev Policy := Attempt → Bool → Bool → Bool → List Rec

/-- After the fix: every abandoned attempt gets exactly one end record. -/
def fixed : Policy := fun a definite cancelled _ => [.close (abandon a.sent definite cancelled)]

/-- Before the fix: only an attempt with visible text, stopped by the user and not revoked. -/
def legacy : Policy := fun a _ cancelled guarded =>
  if a.shown && cancelled && !guarded then [.close .stopped] else []

/-- The adapter finishes the live attempt; the driver has not reacted yet. -/
def finish (st : St) (o : Outcome) : St :=
  match st.drive, st.live, st.outcome with
  | .running, some a, none | .stopping, some a, none =>
    if a.sent then { st with outcome := some o } else st
  | _, _, _ => st

/-- The driver reacts to the outcome while the task is still running. -/
def settle (p : Policy) (st : St) (a : Attempt) : Outcome → St × List Rec
  | .answer => ({ st with drive := .completed, live := none, outcome := none },
      [.close .settled, .phase .completed])
  | .calls => ({ st with live := none, outcome := none }, [.close .settled])
  | .error retry => ({ st with drive := if retry then .running else .failed, live := none, outcome := none },
      .close .failed :: if retry then [] else [.phase .failed])
  | .fault => ({ st with drive := .failed, live := none, outcome := none },
      p a false false st.guarded ++ [.phase .failed])
  | .threw => ({ st with drive := .failed, live := none, outcome := none },
      p a false false st.guarded ++ [.phase .failed])
  | .cancelled => (st, [])

def react (p : Policy) (st : St) : Stim → St × List Rec
  | .begin ok =>
    match st.drive, st.live with
    | .running, none =>
      ({ st with live := some ⟨ok, false⟩, outcome := if ok then none else some .threw }, [.intent])
    | _, _ => (st, [])
  | .text =>
    match st.drive, st.live, st.outcome with
    | .running, some a, none => if a.sent then ({ st with live := some { a with shown := true } }, []) else (st, [])
    | _, _, _ => (st, [])
  | .answer => (finish st .answer, [])
  | .calls => (finish st .calls, [])
  | .error retry => (finish st (.error retry), [])
  | .fault => (finish st .fault, [])
  | .cancelHits => if st.drive = .stopping then (finish st .cancelled, []) else (st, [])
  | .wake =>
    match st.drive, st.live, st.outcome with
    | .running, some a, some o => settle p st a o
    | .stopping, some a, some o => ({ st with drive := .stopped, live := none, outcome := none },
        p a o.definite true st.guarded ++ [.phase .stopped])
    | _, _, _ => (st, [])
  | .stop g =>
    match st.drive with
    | .running => ({ st with drive := .stopping, guarded := st.guarded || g }, [.phase .stopping])
    | .stopping => ({ st with guarded := st.guarded || g }, [])
    | _ => (st, [])
  | .halt =>
    match st.drive, st.live with
    | .stopping, none => ({ st with drive := .stopped }, [.phase .stopped])
    | _, _ => (st, [])

/-- The task has just been accepted: the driver writes "running" and goes. -/
def start : St := ⟨.running, none, none, false⟩
def opening : Track := ⟨false, .accepted⟩

def run (p : Policy) : St → List Rec → List Stim → St × List Rec
  | st, log, [] => (st, log)
  | st, log, s :: ss => run p (react p st s).1 (log ++ (react p st s).2) ss

def journal (p : Policy) (ss : List Stim) : St × List Rec := run p start [.phase .running] ss

def view (st : St) : Track := ⟨st.live.isSome, st.drive.job⟩

/-- Facts the driver keeps between reactions. -/
def coherent (st : St) : Bool :=
  match st.drive, st.live, st.outcome with
  | .completed, none, none | .failed, none, none | .stopped, none, none => true
  | .completed, _, _ | .failed, _, _ | .stopped, _, _ => false
  | _, none, o => o == none
  | d, some a, o =>
    -- Text is shown only after sending; an unsent attempt is exactly a refusal;
    -- cancellation reaches the adapter only after a stop request.
    (!a.shown || a.sent) && (a.sent != (o == some .threw)) && (o != some .cancelled || d == .stopping)

/-! ### Finite domains, so the per-step obligation is checked on every state and stimulus. -/

instance : FiniteDomain Drive where
  all := [.running, .stopping, .completed, .failed, .stopped]
  complete := by intro d; cases d <;> simp

instance : FiniteDomain Outcome where
  all := [.answer, .calls, .error false, .error true, .fault, .threw, .cancelled]
  complete := by intro o; cases o with
    | error r => cases r <;> simp
    | _ => simp

instance : FiniteDomain Attempt where
  all := [⟨false, false⟩, ⟨false, true⟩, ⟨true, false⟩, ⟨true, true⟩]
  complete := by intro a; obtain ⟨s, t⟩ := a; cases s <;> cases t <;> simp

instance : FiniteDomain St where
  all := (FiniteDomain.all (α := Drive × Option Attempt × Option Outcome × Bool)).map
    fun (d, l, o, g) => ⟨d, l, o, g⟩
  complete := by
    intro st
    obtain ⟨d, l, o, g⟩ := st
    exact List.mem_map.mpr ⟨(d, l, o, g), FiniteDomain.complete _, rfl⟩

instance : FiniteDomain Stim where
  all := [.begin false, .begin true, .text, .answer, .calls, .error false, .error true, .fault,
    .cancelHits, .wake, .stop false, .stop true, .halt]
  complete := by intro s; cases s with
    | begin b => cases b <;> simp
    | error b => cases b <;> simp
    | stop b => cases b <;> simp
    | _ => simp

/-- One reaction of the fixed driver keeps its facts, and the records it writes take the
checker from the view before to the view after. -/
def stepOk (st : St) (s : Stim) : Bool :=
  !coherent st ||
    (coherent (react fixed st s).1 &&
      scanFrom (view st) (react fixed st s).2 == some (view (react fixed st s).1))

theorem stepOk_all : (FiniteDomain.all (α := St × Stim)).all (fun (st, s) => stepOk st s) = true := by
  decide +kernel

theorem step_ok (st : St) (s : Stim) (h : coherent st = true) :
    coherent (react fixed st s).1 = true ∧
      scanFrom (view st) (react fixed st s).2 = some (view (react fixed st s).1) := by
  have all := List.all_eq_true.mp stepOk_all (st, s) (FiniteDomain.complete _)
  simp only [stepOk, h, Bool.not_true, Bool.false_or, Bool.and_eq_true, beq_iff_eq] at all
  exact all

theorem run_ok (ss : List Stim) (st : St) (log : List Rec) (t : Track)
    (hc : coherent st = true) (hs : scanFrom t log = some (view st)) :
    coherent (run fixed st log ss).1 = true ∧ scanFrom t (run fixed st log ss).2 = some (view (run fixed st log ss).1) := by
  induction ss generalizing st log with
  | nil => exact ⟨hc, hs⟩
  | cons s rest ih =>
    obtain ⟨hc', hs'⟩ := step_ok st s hc
    apply ih
    · exact hc'
    · rw [scanFrom_append, hs]; exact hs'

/-- R-3, R-12. For every interleaving of replies, model errors, faults, refusals before sending,
stops, revocations and cancellation, the checker accepts the journal of the fixed driver. -/
theorem journal_accepted (ss : List Stim) :
    scanFrom opening (journal fixed ss).2 = some (view (journal fixed ss).1) :=
  (run_ok ss start [.phase .running] opening rfl rfl).2

/-- Once the task has ended, no attempt is open: every registered attempt has its end record. -/
theorem ended_task_closes_every_attempt (ss : List Stim)
    (h : finished (journal fixed ss).1.drive.job = true) :
    scanFrom opening (journal fixed ss).2 = some ⟨false, (journal fixed ss).1.drive.job⟩ := by
  have hc : coherent (journal fixed ss).1 = true := (run_ok ss start [.phase .running] opening rfl rfl).1
  rw [journal_accepted]
  generalize (journal fixed ss).1 = st at h hc ⊢
  obtain ⟨d, l, o, g⟩ := st
  cases d <;> simp [finished, Drive.job] at h <;> cases l <;> cases o <;>
    simp_all [coherent, view, Drive.job]

/-- The old driver leaves an attempt open when the user stops before any text arrives. -/
theorem legacy_stop_leaves_attempt_open :
    scanFrom opening (journal legacy [.begin true, .stop false, .cancelHits, .wake]).2 = none ∧
    scanFrom opening (journal fixed [.begin true, .stop false, .cancelHits, .wake]).2 =
      some ⟨false, .stopped⟩ := by
  decide

/-- The old driver leaves an attempt open when the adapter refuses before sending. -/
theorem legacy_refusal_leaves_attempt_open :
    scanFrom opening (journal legacy [.begin false, .wake]).2 = none ∧
    scanFrom opening (journal fixed [.begin false, .wake]).2 = some ⟨false, .failed⟩ := by
  decide

/-- The old driver leaves an attempt open when the user revokes while text is streaming. -/
theorem legacy_revoke_leaves_attempt_open :
    scanFrom opening (journal legacy [.begin true, .text, .stop true, .cancelHits, .wake]).2 = none ∧
    scanFrom opening (journal fixed [.begin true, .text, .stop true, .cancelHits, .wake]).2 =
      some ⟨false, .stopped⟩ := by
  decide

end Formal.Harness