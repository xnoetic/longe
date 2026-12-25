/-
工作台 · 本机 Agent：R-50 至 R-53（D-101）的交给谁、谁来做和只看不写。先于实现写成，照语义包写。

实现到模型的映射表（实现名在 `runtime/workbench/Longe.Agent/LocalAgents.cs`）：
  Kind              → LocalAgents.All（Codex、Claude Code、pi）
  Named             → 新会话或消息里点名的执行者（没有点名、Longe 自己的两位、某一位本机 Agent）
  Extras            → 消息要求的写文件、语义技能、六辔规则和已确认的计划
  seatFor           → LocalAgentRules.Open（新会话由谁来做）
  judge             → LocalAgentRules.Judge（这条消息由谁来做，或为什么不做）
  hand、back、lapse → AgentDesk 的 Route、Organize 的 agent、以及重启、换代次、分叉和撤权
  choose            → 宿主设置里选谁来管案头；点名见 nodTo（AgentDesk 的 nod）

方向前提：
  * 只有受信界面里本机用户的操作被认作 `owner`。工作台页面、别的应用和模型的请求在宿主的鉴权里分开，
    这里写成别的 `Who`。
  * `away`、`missing` 是发送那一刻看到的：外壳没有在运行、这台电脑上找不到程序。
  * 只看不写还靠启动参数（R-52）：给了哪些参数、程序认不认识，不在模型里，由替身程序和真程序的测试核对。
  * 模型只跟一段会话，`start` 开始新的一段。别的会话各有自己的一份。
-/
namespace Formal.LocalAgent

inductive Kind where
  | codex | claude | pi
  deriving DecidableEq, Repr

inductive Who where
  | owner | page | model
  deriving DecidableEq, Repr

inductive Named where
  | nobody | longe | liupei
  | local (k : Kind)
  deriving DecidableEq, Repr

inductive Seat where
  | own
  | outer (k : Kind)
  deriving DecidableEq, Repr

structure Extras where
  write : Bool
  skill : Bool
  rules : Bool
  plan : Bool
  deriving DecidableEq, Repr

def Extras.any (x : Extras) : Bool := x.write || x.skill || x.rules || x.plan

def Extras.none : Extras := ⟨false, false, false, false⟩

inductive Code where
  | badInput | noRoute | away | missing
  deriving DecidableEq, Repr

inductive Verdict where
  | toOwn
  | toLocal (k : Kind)
  | refuse (c : Code)
  deriving DecidableEq, Repr

/-- R-50. 这条消息由谁来做。按次序答复第一项不过的原因。 -/
def judge (seat : Seat) (consent : Option Kind) (named : Named) (x : Extras)
    (away missing : Bool) : Verdict :=
  match seat with
  | .own => match named with
    | .local _ => .refuse .badInput
    | _ => .toOwn
  | .outer k =>
    if named ≠ .nobody ∧ named ≠ .local k then .refuse .badInput
    else if x.any then .refuse .badInput
    else if consent ≠ some k then .refuse .noRoute
    else if away then .refuse .away
    else if missing then .refuse .missing
    else .toLocal k

inductive Start where
  | seated (s : Seat)
  | refuse (c : Code)
  deriving DecidableEq, Repr

/-- R-51、R-53. 新会话由谁来做。点名某一位，要受信界面里刚点过它的名，或它就是管案头的那一位；
没有点名就由管案头的来做，它的外壳没在运行时由 Longe Agent 做。 -/
def seatFor (steward nod : Option Kind) (named : Named) (away : List Kind) : Start :=
  match named with
  | .longe | .liupei => .seated .own
  | .local k =>
    if nod ≠ some k ∧ steward ≠ some k then .refuse .noRoute
    else if away.contains k then .refuse .away
    else .seated (.outer k)
  | .nobody => match steward with
    | some k => if away.contains k then .seated .own else .seated (.outer k)
    | none => .seated .own

structure Desk where
  steward : Option Kind := none
  nod : Option Kind := none
  seat : Seat := .own
  consent : Option Kind := none
  deriving DecidableEq, Repr

inductive Event where
  | choose (w : Who) (confirmed : Bool) (k : Option Kind)
  | nodTo (w : Who) (k : Kind)
  | start (named : Named) (away : List Kind)
  | hand (w : Who) (confirmed : Bool) (k : Kind)
  | back
  | lapse
  | send (named : Named) (x : Extras) (away missing : List Kind)
  deriving DecidableEq, Repr

inductive Out where
  | done
  | refused
  | turn (v : Verdict)
  | started (s : Start)
  deriving DecidableEq, Repr

def sit (d : Desk) : Seat → Desk
  | .own => { d with nod := none, seat := .own, consent := none }
  | .outer k => { d with nod := none, seat := .outer k, consent := some k }

def Seat.is (k : Kind) : Seat → Bool
  | .outer j => j == k
  | .own => false

def step (d : Desk) : Event → Desk × Out
  | .choose w c k => if w = .owner ∧ c then ({ d with steward := k }, .done) else (d, .refused)
  | .nodTo w k => if w = .owner then ({ d with nod := some k }, .done) else (d, .refused)
  | .start named away => match seatFor d.steward d.nod named away with
    | .seated s => (sit d s, .started (.seated s))
    | .refuse c => (d, .started (.refuse c))
  | .hand w c k =>
    if w = .owner ∧ c then ({ d with seat := .outer k, consent := some k }, .done) else (d, .refused)
  | .back => ({ d with seat := .own, consent := none }, .done)
  | .lapse => ({ d with nod := none, consent := none }, .done)
  | .send named x away missing =>
    let gone (ks : List Kind) := ks.any fun k => d.seat.is k
    (d, .turn (judge d.seat d.consent named x (gone away) (gone missing)))

def run (es : List Event) : Desk := es.foldl (fun d e => (step d e).1) {}

theorem run_snoc (es : List Event) (e : Event) : run (es ++ [e]) = (step (run es) e).1 := by
  simp [run, List.foldl_append]

/-! ## R-50 只看不写 -/

-- R-50. 本机 Agent 做的回合，当且仅当：会话正由它来做、点头还在、没有点名别人、
-- 不带写入、技能、六辔规则和计划，外壳在运行，程序找得到。
theorem local_turn_iff (seat : Seat) (consent : Option Kind) (named : Named) (x : Extras)
    (away missing : Bool) (k : Kind) :
    judge seat consent named x away missing = .toLocal k ↔
      seat = .outer k ∧ consent = some k ∧ (named = .nobody ∨ named = .local k) ∧
      x = Extras.none ∧ away = false ∧ missing = false := by
  constructor
  · intro h
    cases seat with
    | own => cases named <;> simp [judge] at h
    | outer j =>
      simp only [judge] at h
      split at h
      · simp at h
      · rename_i hn
        split at h
        · simp at h
        · rename_i hx
          split at h
          · simp at h
          · rename_i hc
            split at h
            · simp at h
            · rename_i ha
              split at h
              · simp at h
              · rename_i hm
                have hk : j = k := by simpa using h
                subst hk
                refine ⟨rfl, by simpa using hc, ?_, ?_, by simpa using ha, by simpa using hm⟩
                · by_cases a : named = .nobody
                  · exact .inl a
                  · right
                    by_cases b : named = .local j
                    · exact b
                    · exact absurd ⟨a, b⟩ hn
                · obtain ⟨w, s, r, p⟩ := x
                  simp only [Extras.any, Bool.or_eq_true, not_or, Bool.not_eq_true] at hx
                  obtain ⟨⟨⟨rfl, rfl⟩, rfl⟩, rfl⟩ := hx
                  rfl
  · rintro ⟨rfl, rfl, hn, rfl, rfl, rfl⟩
    rcases hn with rfl | rfl <;> simp [judge, Extras.any, Extras.none]

-- R-50. 带着写入的消息，任何情形下都不会由本机 Agent 来做。
theorem local_turn_never_writes (seat : Seat) (consent : Option Kind) (named : Named) (x : Extras)
    (away missing : Bool) (k : Kind) (h : x.write = true) :
    judge seat consent named x away missing ≠ .toLocal k := by
  intro e
  have := ((local_turn_iff ..).mp e).2.2.2.1
  subst this
  simp [Extras.none] at h

-- R-50. 会话由 Longe 自己的 Agent 来做时，点名本机 Agent 不会把内容带过去。
theorem naming_alone_hands_nothing (consent : Option Kind) (named : Named) (x : Extras)
    (away missing : Bool) (k : Kind) : judge .own consent named x away missing ≠ .toLocal k := by
  intro e
  simpa using ((local_turn_iff ..).mp e).1

/-! ## R-51 内容交给谁 -/

/-- 用户在受信界面里对这一位点的头。 -/
def approves (k : Kind) : Event → Prop
  | .choose .owner true (some j) => j = k
  | .nodTo .owner j => j = k
  | .hand .owner true j => j = k
  | _ => False

/-- 这段会话此刻可以交给 `k`：最近一次入座是给 `k` 的，那次入座有用户的点头，之后没有收回，也没有换人：
从入座到此刻的每一步上，许可都还是给 `k` 的。 -/
def Standing (k : Kind) (es : List Event) : Prop :=
  ∃ pre g mid, es = pre ++ g :: mid ∧ (run (pre ++ [g])).seat = .outer k ∧
    (g = .hand .owner true k ∨ (∃ named away, g = .start named away) ∧ ∃ a ∈ pre, approves k a) ∧
    ∀ m₁ m₂, mid = m₁ ++ m₂ → (run (pre ++ g :: m₁)).consent = some k

structure Inv (es : List Event) : Prop where
  steward : ∀ k, (run es).steward = some k → ∃ a ∈ es, approves k a
  nod : ∀ k, (run es).nod = some k → ∃ a ∈ es, approves k a
  seat : ∀ k, (run es).consent = some k → (run es).seat = .outer k
  standing : ∀ k, (run es).consent = some k → Standing k es

theorem Standing.extend {k : Kind} {es : List Event} (h : Standing k es) (e : Event)
    (hc : (run (es ++ [e])).consent = some k) : Standing k (es ++ [e]) := by
  obtain ⟨pre, g, mid, rfl, hs, hg, hm⟩ := h
  refine ⟨pre, g, mid ++ [e], by simp, hs, hg, ?_⟩
  intro m₁ m₂ q
  rcases List.eq_nil_or_concat m₂ with rfl | ⟨m₂', x, rfl⟩
  · simp only [List.append_nil] at q
    subst q
    simpa using hc
  · have q' : mid ++ [e] = (m₁ ++ m₂') ++ [x] := by simpa using q
    exact hm m₁ m₂' (List.append_inj_left' q' rfl)

theorem grows {es : List Event} {k : Kind} (e : Event) (h : ∃ a ∈ es, approves k a) :
    ∃ a ∈ es ++ [e], approves k a := by
  obtain ⟨a, ha, hk⟩ := h
  exact ⟨a, List.mem_append_left _ ha, hk⟩

/-- 新会话坐进某一位，说明刚点过它的名，或它在管案头。 -/
theorem seatFor_outer (steward nod : Option Kind) (named : Named) (away : List Kind) (k : Kind)
    (h : seatFor steward nod named away = .seated (.outer k)) : nod = some k ∨ steward = some k := by
  cases named with
  | longe => simp [seatFor] at h
  | liupei => simp [seatFor] at h
  | nobody =>
    simp only [seatFor] at h
    cases steward with
    | none => simp at h
    | some j =>
      simp only at h
      split at h
      · simp at h
      · right; simpa using h
  | «local» j =>
    simp only [seatFor] at h
    split at h
    · simp at h
    · rename_i hn
      split at h
      · simp at h
      · have hk : j = k := by simpa using h
        subst hk
        by_cases a : nod = some j
        · exact .inl a
        · by_cases b : steward = some j
          · exact .inr b
          · exact absurd ⟨a, b⟩ hn

theorem inv_step (es : List Event) (h : Inv es) (e : Event) : Inv (es ++ [e]) := by
  have same : (step (run es) e).1 = run es → Inv (es ++ [e]) := by
    intro hs
    have hr : run (es ++ [e]) = run es := by rw [run_snoc, hs]
    refine ⟨?_, ?_, ?_, ?_⟩ <;> intro k q <;> rw [hr] at q
    · exact grows e (h.steward k q)
    · exact grows e (h.nod k q)
    · rw [hr]; exact h.seat k q
    · exact (h.standing k q).extend e (by rw [hr]; exact q)
  cases e with
  | choose w c k =>
    by_cases g : w = .owner ∧ c = true
    · obtain ⟨rfl, rfl⟩ := g
      have hr : run (es ++ [.choose .owner true k]) = { run es with steward := k } := by simp [run_snoc, step]
      refine ⟨?_, ?_, ?_, ?_⟩ <;> intro j q <;> rw [hr] at q
      · simp only at q
        subst q
        exact ⟨.choose .owner true (some j), by simp, rfl⟩
      · exact grows _ (h.nod j q)
      · rw [hr]; exact h.seat j q
      · exact (h.standing j q).extend _ (by rw [hr]; exact q)
    · exact same (by simp [step, g])
  | nodTo w k =>
    by_cases g : w = .owner
    · subst g
      have hr : run (es ++ [.nodTo .owner k]) = { run es with nod := some k } := by simp [run_snoc, step]
      refine ⟨?_, ?_, ?_, ?_⟩ <;> intro j q <;> rw [hr] at q
      · exact grows _ (h.steward j q)
      · exact ⟨.nodTo .owner k, by simp, by simpa [approves] using q⟩
      · rw [hr]; exact h.seat j q
      · exact (h.standing j q).extend _ (by rw [hr]; exact q)
    · exact same (by simp [step, g])
  | start named away =>
    cases q : seatFor (run es).steward (run es).nod named away with
    | refuse c => exact same (by simp [step, q])
    | seated s =>
      have hr : run (es ++ [.start named away]) = sit (run es) s := by simp [run_snoc, step, q]
      cases s with
      | own =>
        refine ⟨?_, ?_, ?_, ?_⟩ <;> intro j <;> rw [hr] <;> simp only [sit]
        · exact fun p => grows _ (h.steward j p)
        all_goals simp
      | outer i =>
        refine ⟨?_, ?_, ?_, ?_⟩ <;> intro j
        · rw [hr]; exact fun p => grows _ (h.steward j p)
        · rw [hr]; simp [sit]
        · rw [hr]; simp [sit]
        · intro p
          have hij : i = j := by rw [hr] at p; simpa [sit] using p
          subst hij
          refine ⟨es, .start named away, [], rfl, by rw [hr]; rfl, .inr ⟨⟨named, away, rfl⟩, ?_⟩, ?_⟩
          case refine_2 =>
            intro m₁ m₂ e
            obtain ⟨rfl, rfl⟩ := List.nil_eq_append_iff.mp e
            exact p
          rcases seatFor_outer _ _ _ _ _ q with p | p
          · exact h.nod i p
          · exact h.steward i p
  | hand w c k =>
    by_cases g : w = .owner ∧ c = true
    · obtain ⟨rfl, rfl⟩ := g
      have hr : run (es ++ [.hand .owner true k]) = { run es with seat := .outer k, consent := some k } := by
        simp [run_snoc, step]
      refine ⟨?_, ?_, ?_, ?_⟩ <;> intro j
      · rw [hr]; exact fun p => grows _ (h.steward j p)
      · rw [hr]; exact fun p => grows _ (h.nod j p)
      · rw [hr]; simp
      · intro p
        have hij : k = j := by rw [hr] at p; simpa using p
        subst hij
        refine ⟨es, .hand .owner true k, [], rfl, by rw [hr], .inl rfl, ?_⟩
        intro m₁ m₂ e
        obtain ⟨rfl, rfl⟩ := List.nil_eq_append_iff.mp e
        exact p
    · exact same (by simp [step, g])
  | back =>
    refine ⟨?_, ?_, ?_, ?_⟩ <;> intro j <;> rw [run_snoc] <;> simp only [step]
    · exact fun p => grows _ (h.steward j p)
    · exact fun p => grows _ (h.nod j p)
    all_goals simp
  | lapse =>
    refine ⟨?_, ?_, ?_, ?_⟩ <;> intro j <;> rw [run_snoc] <;> simp only [step]
    · exact fun p => grows _ (h.steward j p)
    all_goals simp
  | send named x away missing => exact same rfl

theorem inv_run (es : List Event) : Inv es := by
  suffices ∀ rs : List Event, Inv rs.reverse by simpa using this es.reverse
  intro rs
  induction rs with
  | nil => exact ⟨by simp [run], by simp [run], by simp [run], by simp [run]⟩
  | cons e rest ih => rw [List.reverse_cons]; exact inv_step _ ih e

-- R-51. 每一次由本机 Agent 做的回合，在它之前都有用户在受信界面里对同一位的点头，
-- 从那次入座到这一次发送，中间没有收回，也没有换过人。
theorem every_local_turn_was_approved (es : List Event) (named : Named) (x : Extras)
    (away missing : List Kind) (k : Kind)
    (h : (step (run es) (.send named x away missing)).2 = .turn (.toLocal k)) : Standing k es := by
  simp only [step, Out.turn.injEq] at h
  exact (inv_run es).standing k ((local_turn_iff ..).mp h).2.1

-- R-51. 用户没有对这一位点过头，它就一个回合也做不了，不管页面和模型发来什么。
theorem without_a_nod_nothing_goes_out (es : List Event) (named : Named) (x : Extras)
    (away missing : List Kind) (k : Kind) (h : ∀ e ∈ es, ¬ approves k e) :
    (step (run es) (.send named x away missing)).2 ≠ .turn (.toLocal k) := by
  intro q
  obtain ⟨pre, g, mid, rfl, _, hg, _⟩ := every_local_turn_was_approved es named x away missing k q
  rcases hg with rfl | ⟨_, a, ha, hk⟩
  · exact h (.hand .owner true k) (by simp) rfl
  · exact h a (List.mem_append_left _ ha) hk

/-- 会让一段会话重新入座的事。 -/
def seats : Event → Bool
  | .start _ _ => true
  | .hand .owner true _ => true
  | _ => false

theorem consent_stays_gone (d : Desk) (hd : d.consent = none) (es : List Event)
    (h : ∀ e ∈ es, seats e = false) : (es.foldl (fun d e => (step d e).1) d).consent = none := by
  induction es generalizing d with
  | nil => exact hd
  | cons e rest ih =>
    refine ih _ ?_ (fun x hx => h x (List.mem_cons_of_mem _ hx))
    have he := h e List.mem_cons_self
    cases e with
    | choose w c k => simp only [step]; split <;> exact hd
    | nodTo w k => simp only [step]; split <;> exact hd
    | start named away => simp [seats] at he
    | hand w c k =>
      simp only [step]
      split
      · rename_i g; obtain ⟨rfl, rfl⟩ := g; simp [seats] at he
      · exact hd
    | back => rfl
    | lapse => rfl
    | send named x away missing => exact hd

-- R-51. 换回之后，除非重新点头，这段会话再也交不到任何一位本机 Agent 手里。重启和分叉也一样。
theorem taken_back_stays_back (es rest : List Event) (e : Event) (he : e = .back ∨ e = .lapse)
    (hr : ∀ x ∈ rest, seats x = false) (named : Named) (x : Extras) (away missing : List Kind) (k : Kind) :
    (step (run (es ++ e :: rest)) (.send named x away missing)).2 ≠ .turn (.toLocal k) := by
  intro h
  simp only [step, Out.turn.injEq] at h
  have hc := ((local_turn_iff ..).mp h).2.1
  have : (run (es ++ e :: rest)).consent = none := by
    simp only [run, List.foldl_append, List.foldl_cons]
    refine consent_stays_gone _ ?_ rest hr
    rcases he with rfl | rfl <;> rfl
  rw [this] at hc
  simp at hc

/-! ## R-53 谁来管案头 -/

-- R-53. 只有用户在受信界面里确认，才换得了管案头的那一位。
theorem only_the_owner_chooses (d : Desk) (e : Event) (h : (step d e).1.steward ≠ d.steward) :
    ∃ k, e = .choose .owner true k := by
  cases e with
  | choose w c k =>
    by_cases g : w = .owner ∧ c = true
    · obtain ⟨rfl, rfl⟩ := g; exact ⟨k, rfl⟩
    · simp [step, g] at h
  | nodTo w k => simp only [step] at h; split at h <;> simp at h
  | start named away =>
    simp only [step] at h
    split at h
    · rename_i s _; cases s <;> simp [sit] at h
    · simp at h
  | hand w c k => simp only [step] at h; split at h <;> simp at h
  | back => simp [step] at h
  | lapse => simp [step] at h
  | send named x away missing => simp [step] at h

-- R-53. 换一位来管，不动已有的会话：由谁来做、许可在不在都不变。
theorem choosing_keeps_the_conversation (d : Desk) (w : Who) (c : Bool) (k : Option Kind) :
    (step d (.choose w c k)).1.seat = d.seat ∧ (step d (.choose w c k)).1.consent = d.consent := by
  simp only [step]
  split <;> simp

-- R-53. 管案头的那一位没在运行，新会话由 Longe Agent 做，用户的选择留着；它回来以后又由它做。
theorem stopped_steward_falls_back (d : Desk) (k : Kind) (away : List Kind) (hs : d.steward = some k) :
    (step d (.start .nobody away)).1.seat = (if away.contains k then .own else .outer k) ∧
    (step d (.start .nobody away)).1.steward = some k := by
  cases ha : away.contains k <;> simp [step, seatFor, hs, sit, -List.contains_eq_mem, ha]

-- R-51. 点名只管紧接着的那一段新会话，用过就没有了。
theorem a_nod_is_used_once (d : Desk) (named : Named) (away : List Kind) (s : Seat)
    (h : (step d (.start named away)).2 = .started (.seated s)) :
    (step d (.start named away)).1.nod = none := by
  simp only [step] at h ⊢
  cases q : seatFor d.steward d.nod named away with
  | refuse c => simp [q] at h
  | seated t => cases t <;> simp [sit]

end Formal.LocalAgent
