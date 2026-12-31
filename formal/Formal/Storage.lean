/-
Host R-26..R-28 · D-82. Storage health, the write-full latch, admission and recheck.

实现到模型的映射表

| 实现（`host/Longe.Core/StorageHealth.cs`） | 模型 |
| --- | --- |
| `StorageDecisions.Classify` | `classify` |
| `StorageDecisions.Status` | `status` |
| `StorageDecisions.Step`（协调器在锁内的唯一状态更新） | `step` |
| `StorageDecisions.Admits` | `admits` |
| `StorageDecisions.Newer`、`web/storage.js` 的 `newer` | `newer` |

方向前提

* 协调器在一把锁内依次处理事件。探测和试写在锁外进行，`recheck` 带上开始时看到的写满与耗尽次数。同一写满异常沿调用链传播只产生一次 `full`。
* `full` 是任一受控写入报告 `ENOSPC` 或超出配额。系统调用怎样映射成这个事件由集成测试核对。
* `restart kept` 是 Host 重启：`kept` 表示档案里的暂停标记还在。标记用改名发布，文件系统的改名语义不在模型里。
* 模型不含操作自身的结算，那部分见 `Workbench.step` 和 `Host`。这里只证明暂停时不接纳新工作、始终允许结算。
-/
namespace Formal.Storage

inductive Reading where
  | unread | normal | notice | severe | exhausted
  deriving DecidableEq

inductive Status where
  | unknown | normal | notice | severe | paused
  deriving DecidableEq

/-- D-82. Decimal megabytes and gigabytes. -/
def pauseLine : Nat := 64000000
def severeLine (total : Nat) : Nat := min (total / 100) 2000000000
def noticeLine (total : Nat) : Nat := min (total / 20) 10000000000

def classify (free total : Nat) : Reading :=
  if total = 0 ∨ total < free then .unread
  else if free < pauseLine then .exhausted
  else if free < severeLine total then .severe
  else if free < noticeLine total then .notice
  else .normal

structure State where
  latched : Bool
  seen : Reading
  faults : Nat
  deriving DecidableEq

/-- The latch wins over every reading. -/
def status (s : State) : Status :=
  if s.latched then .paused else
  match s.seen with
  | .unread => .unknown
  | .normal => .normal
  | .notice => .notice
  | .severe => .severe
  | .exhausted => .paused

inductive Check where
  | ok | full | failed
  deriving DecidableEq

inductive Event where
  | probe (r : Reading)
  | full
  | recheck (since : Nat) (r : Reading) (c : Check)
  | restart (kept : Bool)
  deriving DecidableEq

def usable : Reading → Bool
  | .normal | .notice | .severe => true
  | .unread | .exhausted => false

/-- R-28. A recheck clears the latch only when space was read, the trial write worked,
and nothing reported a full disk after the check began. -/
def clears (s : State) (since : Nat) (r : Reading) (c : Check) : Bool :=
  usable r && c == .ok && since == s.faults

def step (s : State) : Event → State
  | .probe r => { seen := r, latched := s.latched || r == .exhausted
                  faults := if r == .exhausted then s.faults + 1 else s.faults }
  | .full => { s with latched := true, faults := s.faults + 1 }
  | .recheck since r c =>
    { seen := if c == .failed then .unread else r
      faults := s.faults
      latched := !clears s since r c && (s.latched || r == .exhausted || c == .full) }
  | .restart kept => { latched := kept, seen := .unread, faults := 0 }

def run (s : State) (es : List Event) : State := es.foldl step s

inductive Work where
  | read | settle | cleanup | request | change | automatic
  deriving DecidableEq

/-- R-27, D-82, D-86. Severe stops only automatic work. Unknown space stops nothing by itself.
Zero-new-block cleanup of artifacts and temporary files stays open even while paused. -/
def admits : Status → Work → Bool
  | _, .read | _, .settle | _, .cleanup => true
  | .paused, _ => false
  | .severe, .automatic => false
  | _, _ => true

/-- R-26. A window replaces its snapshot only with a later one. -/
def newer (generation revision generation' revision' : Nat) : Bool :=
  generation < generation' || (generation == generation' && revision < revision')

theorem latch_wins (s : State) (h : s.latched = true) : status s = .paused := by
  simp [status, h]

theorem full_pauses (s : State) : status (step s .full) = .paused := by
  simp [status, step]

theorem unread_is_never_normal (s : State) (h : s.seen = .unread) : status s ≠ .normal := by
  cases hl : s.latched <;> simp [status, h, hl]

theorem unreadable_space_is_unread (free total : Nat) (h : total = 0 ∨ total < free) :
    classify free total = .unread := by
  simp [classify, h]

theorem below_pause_line_is_exhausted (free total : Nat) (ht : total ≠ 0) (hf : free ≤ total)
    (h : free < pauseLine) : classify free total = .exhausted := by
  have : ¬ (total = 0 ∨ total < free) := by omega
  simp [classify, this, h]

/-- The lines never cross, so a disk passes notice before severe at every size. -/
theorem lines_are_ordered (total : Nat) : severeLine total ≤ noticeLine total := by
  unfold severeLine noticeLine
  omega

/-- Events that are neither a user recheck nor a Host restart that lost its mark. -/
def keeps : Event → Bool
  | .recheck _ _ _ => false
  | .restart kept => kept
  | _ => true

theorem only_recheck_clears (s : State) (e : Event) (h : s.latched = true) (k : keeps e = true) :
    (step s e).latched = true := by
  cases e <;> simp_all [step, keeps]

theorem paused_until_rechecked (es : List Event) (s : State) (h : s.latched = true)
    (k : es.all keeps = true) : status (run s es) = .paused := by
  induction es generalizing s with
  | nil => exact latch_wins s h
  | cons e rest ih =>
    simp only [List.all_cons, Bool.and_eq_true] at k
    exact ih (step s e) (only_recheck_clears s e h k.1) k.2

/-- R-27, D-86. After a full disk nothing new (request, change, automatic) is admitted,
however the space readings change; read, settle and zero-new-block cleanup stay open. -/
theorem nothing_new_after_full (es : List Event) (s : State) (w : Work)
    (k : es.all keeps = true) (hr : w ≠ .read) (hs : w ≠ .settle) (hc : w ≠ .cleanup) :
    admits (status (run (step s .full) es)) w = false := by
  rw [paused_until_rechecked es (step s .full) (by simp [step]) k]
  cases w <;> simp_all [admits]

theorem settlement_is_always_admitted (st : Status) : admits st .settle = true := by
  cases st <;> rfl

theorem reading_is_always_admitted (st : Status) : admits st .read = true := by
  cases st <;> rfl

/-- R-27 (D-86). Zero-new-block cleanup of artifacts and temporary files stays open while paused. -/
theorem cleanup_is_always_admitted (st : Status) : admits st .cleanup = true := by
  cases st <;> rfl

/-- R-28 (D-86). Even after cleanup frees enough space for a probe to read normal,
the pause latch stays active until the user runs recheck. -/
theorem cleanup_probe_still_paused (s : State) :
    status (run (step s .full) [.probe .normal]) = .paused := by
  exact paused_until_rechecked [.probe .normal] (step s .full) (by simp [step]) (by decide)

theorem severe_stops_only_automatic (w : Work) : admits .severe w = false ↔ w = .automatic := by
  cases w <;> simp [admits]

/-- R-28. A check that began before a later write failure cannot clear it. -/
theorem overtaken_recheck_keeps_latch (s : State) (since : Nat) (r : Reading) (c : Check)
    (h : s.latched = true) (late : since ≠ s.faults) :
    (step s (.recheck since r c)).latched = true := by
  simp [step, clears, h, late]

theorem exhausted_then_room_keeps_pause (s : State) :
    (run s [.probe .exhausted, .probe .normal, .recheck s.faults .normal .ok]).latched = true := by
  simp [run, step, clears, usable, beq_iff_eq]

theorem recheck_needs_space_and_write (s : State) (since : Nat) (r : Reading) (c : Check)
    (h : s.latched = true) (cleared : (step s (.recheck since r c)).latched = false) :
    usable r = true ∧ c = .ok ∧ since = s.faults := by
  simp [step, clears, h] at cleared
  simp [cleared]

/-- R-26. A profile that has room but cannot be written is not shown as normal. -/
theorem failed_check_is_never_normal (s : State) (since : Nat) (r : Reading) :
    status (step s (.recheck since r .failed)) ≠ .normal := by
  apply unread_is_never_normal
  simp [step]

theorem newer_is_irreflexive (g r : Nat) : newer g r g r = false := by simp [newer]

theorem stale_snapshot_rejected (g r g' r' : Nat) (h : newer g r g' r' = true) :
    newer g' r' g r = false := by
  simp [newer] at h ⊢
  omega

/-- The order a window applies, so a late snapshot never returns after a newer one. -/
theorem newer_is_transitive (g r g' r' g'' r'' : Nat) (h : newer g r g' r' = true)
    (h' : newer g' r' g'' r'' = true) : newer g r g'' r'' = true := by
  simp [newer] at h h' ⊢
  omega

/-- The rejected design: trust the latest reading alone. One reading taken before the
write failure reopens admission. -/
def legacyStatus (s : State) : Status := status { s with latched := false }

theorem legacy_reading_reopens_admission :
    admits (legacyStatus (run ⟨false, .normal, 0⟩ [.full, .probe .normal])) .request = true ∧
    admits (status (run ⟨false, .normal, 0⟩ [.full, .probe .normal])) .request = false := by
  decide

end Formal.Storage
