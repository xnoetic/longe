/-
# LongeFormal.Sandbox.PolicyGate —— 进程准入与策略变更的并发门

## 对应 C# 源 + 成员锚点
- `src/Longe.Sandbox/SandboxProcessLaunch.cs`
  - `SessionSandboxProcesses`（97-159）：静态 `Gate` 锁内，
    `Enter`（118-131）：`state.Changing` → `SandboxException Unavailable`；
    否则 `Active++`，返回 once-only `Lease`（`Interlocked.Exchange` 保证 Dispose 单次生效，109 行）。
  - `PreparePolicyChange`（136-158）：`ArgumentNullException`（138）——`session=null` 不可达，
    即 `Unbound.Changing` 永为 false；`current == next → null`（139，**先于** active 检查）；
    `state.Active != 0 || state.Changing` → Unavailable（143-146）；
    否则 `Changing = true`（147-148），Lease 释放时 `Changing=false`。
  - `Enter(null)` 只看 `Unbound.Changing`：unbound spawn 解析的是 **world** 策略，
    不占任何会话的变更门（世界策略根本不经过本门）——修复前残留的
    `session is null && _transitions != 0` 全局计数已删除
    （finding `sandbox-unbound-enter-blocked`，e0d09938 只修了反方向）。
- `src/Longe.Sandbox/SandboxTypes.cs`
  - `SessionPolicyGate.For(session)`（157-168）：每会话 `SemaphoreSlim(1,1)`，
    `session == null → null`（unbound 写无门）。
  - `SessionSandboxPolicyState.SetPolicyAsync`（336-361）的正典顺序：
    policyGate.Wait → hostSafety.EnterPolicyChange → `PreparePolicyChange` →
    `AppendAsync(sandbox/mode)` → finally 逆序释放。
- `src/Longe.Sandbox.Local/SandboxedSubprocessRuntime.cs` `TrackedHandle.CompleteAsync`
  （433-465）：admission 租约持有到 `inner.Done`（整棵进程树退出）。
- `src/Longe.Sandbox.Local/SandboxedFileSystem.cs` `WriteTextAsync`/`EditTextAsync`
  （97-129）：先 `gate.WaitAsync` 再 `WritableAsync` 判定——写决策在门内原子读。

## 建模假设
- `per : Sid → SessSt` 建模 `ConditionalWeakTable<ISession,State>`（缺省 `{active=0}`）。
- 修复前 `_transitions` 是「任意会话 transition 打开」的全局计数，等价于 `changing`
  列表长度——修复已把该计数器与检查一并删除，`changing` 仍建模每会话 `Changing` 标志。
- `mode fact` = 每会话最后一条 `sandbox/mode` durable 事实（`Sid → Option Policy`）。
- 事件原子化：每个 `step` 对应 C# `lock(Gate)` 内的一段判定/更新；
  门外的等待（`gate.WaitAsync`、async append）不建模。
- `rawAppend` 建模机械事实：`session.AppendAsync` **本身**不检查任何门——
  测试 `SessionSandboxTests.cs` 就有不经 `SetPolicyAsync` 的裸写。sanctioned `append`
  则要求 `pgate[s] ∧ changing[s]`（SetPolicyAsync 的正典顺序）。

## 抽象掉的东西
- `SandboxHostSafety.EnterPolicyChangeAsync`（宿主污点门——在 `PolicyResolution` 的
  `ensureAvailable` 维度里）；
- 真实 `CancellationToken`、await 调度；Lease 的幂等 Dispose 由 `step` 上的
  `staleRelease` 错误近似（重复释放被视为建模外行为）。
-/

import LongeFormal.Sandbox.PolicyResolution

namespace LongeFormal.Sandbox

/-- 每会话准入计数（`State.Active`；`Changing` 提升为门级别的 `changing` 集合，
    语义等价：一次 transition 至多一个）。 -/
structure SessSt where
  active : Nat := 0
  deriving DecidableEq, Repr

/-- `SessionSandboxProcesses` 全机状态 + `SessionPolicyGate` 持有集 + durable facts。 -/
structure Gate where
  per : Sid → SessSt := fun _ => {}
  changing : List Sid := []            -- 打开的 transition 集合（nodup）
  unbound : Nat := 0                   -- Unbound.Active
  pgate : List Sid := []               -- SessionPolicyGate 当前持有集合（nodup）
  fact : Sid → Option Policy := fun _ => none
  world : Policy := .ro
  default : Policy := .ro

/-- `EffectivePolicy`：最后 durable 事实或默认。 -/
def effectiveAt (g : Gate) (s : Sid) : Policy := (g.fact s).getD g.default

/-- 会话 s 的快照策略：`session is null ? state.Policy : EffectivePolicy`。 -/
def snapshotPolicy (g : Gate) (ambient? : Option Sid) : Policy :=
  match ambient? with
  | none => g.world
  | some s => effectiveAt g s

namespace Gate

def getPer (g : Gate) (s : Sid) : SessSt := g.per s

def updPer (f : Sid → SessSt) (s : Sid) (st : SessSt) : Sid → SessSt :=
  fun x => if x = s then st else f x

def updFact (f : Sid → Option Policy) (s : Sid) (p : Policy) : Sid → Option Policy :=
  fun x => if x = s then some p else f x

/-- 事件：每条 = `lock(Gate)` 内的一段原子动作。 -/
inductive Ev where
  | enter (s : Option Sid)                    -- `Enter(ISession?)`
  | exit (s : Option Sid)                     -- `Lease.Dispose`（进程树退出）
  | openChange (s : Sid) (cur next : Policy)  -- `PreparePolicyChange`
  | closeChange (s : Sid)                     -- 变更 lease Dispose
  | append (s : Sid) (m : Policy)             -- sanctioned：门内 durable 写
  | rawAppend (s : Sid) (m : Policy)          -- 裸 `AppendAsync`（不经任何门）
  | gateTake (s : Sid)                        -- `SessionPolicyGate.For(s).WaitAsync`
  | gateDrop (s : Sid)                        -- `.Release()`
  | fsWriteCheck (s : Option Sid)             -- `WritableAsync` 判定（bound 须持门）
  | escalateWorld (p : Policy)                -- `SandboxState.EscalateAsync`
  deriving Repr

def step (g : Gate) (e : Ev) : Except Err Gate :=
  match e with
  -- `Enter(null)`：`Unbound.Changing` 恒 false（`PreparePolicyChange` 拒 `session=null`），
  -- 故无条件放行——与其他会话的 transition 无因果（修复后的判定）。
  | .enter none => .ok { g with unbound := g.unbound + 1 }
  -- bound spawn 只看**自己**会话的 changing（`state.Changing`）。
  | .enter (some s) =>
      if s ∈ g.changing then .error .unavailable
      else .ok { g with per := updPer g.per s ⟨(g.per s).active + 1⟩ }
  | .exit none =>
      if g.unbound = 0 then .error .staleRelease
      else .ok { g with unbound := g.unbound - 1 }
  | .exit (some s) =>
      if (g.per s).active = 0 then .error .staleRelease
      else .ok { g with per := updPer g.per s ⟨(g.per s).active - 1⟩ }
  -- `current == next → null`：先于 active 检查返回，即「伪变更」永不失败。
  | .openChange s cur next =>
      if cur = next then .ok g
      else if (g.per s).active ≠ 0 ∨ s ∈ g.changing then .error .unavailable
      else .ok { g with changing := s :: g.changing }
  | .closeChange s =>
      if s ∈ g.changing then .ok { g with changing := g.changing.erase s }
      else .error .staleRelease
  -- sanctioned durable 写：必须持有 pgate 且 transition 开着（SetPolicyAsync 正典序）。
  | .append s m =>
      if s ∈ g.pgate ∧ s ∈ g.changing then .ok { g with fact := updFact g.fact s m }
      else .error .unavailable
  -- 裸 `AppendAsync`：不经任何门，直接改写 durable 事实。
  | .rawAppend s m => .ok { g with fact := updFact g.fact s m }
  | .gateTake s =>
      if s ∈ g.pgate then .error .unavailable else .ok { g with pgate := s :: g.pgate }
  | .gateDrop s =>
      if s ∈ g.pgate then .ok { g with pgate := g.pgate.erase s }
      else .error .staleRelease
  -- `WritableAsync`：bound 写须先持 `SessionPolicyGate`；unbound 写无门（`For(null)=null`）。
  | .fsWriteCheck none => .ok g
  | .fsWriteCheck (some s) =>
      if s ∈ g.pgate then .ok g else .error .unavailable
  -- `EscalateAsync`：纯 world 层，不查询进程门——unbound 的策略源与 transitions 无关。
  | .escalateWorld p =>
      match escalate g.world p with
      | .ok (p', _) => .ok { g with world := p' }
      | .error e => .error e

def run (g : Gate) : List Ev → Except Err Gate
  | [] => .ok g
  | e :: es => match step g e with
    | .error err => .error err
    | .ok g' => run g' es

/-- 是否为绕门裸写事件 `rawAppend`。 -/
def Ev.isRaw : Ev → Bool
  | .rawAppend _ _ => true
  | _ => false

end Gate

export Gate (Ev)

/-- 可达不变量。 -/
def Inv (g : Gate) : Prop :=
  g.changing.Nodup ∧
  (∀ s, s ∈ g.changing → (g.per s).active = 0) ∧
  g.pgate.Nodup

theorem Gate.inv_empty : Inv {} := by
  refine ⟨List.nodup_nil, ?_, List.nodup_nil⟩
  intro s h; simp at h

/-! ### 门保存性 -/

theorem updPer_same (f : Sid → SessSt) (s : Sid) (st : SessSt) :
    Gate.updPer f s st s = st := by
  simp [Gate.updPer]

theorem updPer_other {f : Sid → SessSt} {s t : Sid} (h : t ≠ s) (st : SessSt) :
    Gate.updPer f s st t = f t := by
  simp [Gate.updPer, h]

theorem step_preserves_inv (g : Gate) (e : Gate.Ev) (g' : Gate)
    (hinv : Inv g) (h : Gate.step g e = .ok g') : Inv g' := by
  obtain ⟨hnchg, hzero, hgate⟩ := hinv
  cases e with
  | enter s =>
      cases s with
      | none =>
          simp [Gate.step] at h
          subst h
          exact ⟨hnchg, hzero, hgate⟩
      | some s =>
          by_cases hs : s ∈ g.changing
          · simp [Gate.step, hs] at h
          · simp [Gate.step, hs] at h
            cases h
            refine ⟨hnchg, ?_, hgate⟩
            intro t ht
            have hts : t ≠ s := fun hc => hs (hc ▸ ht)
            have hz := hzero t ht
            simp [Gate.updPer, hts, hz]
  | exit s =>
      cases s with
      | none =>
          by_cases hu : g.unbound = 0
          · simp [Gate.step, hu] at h
          · simp [Gate.step, hu] at h
            subst h
            exact ⟨hnchg, hzero, hgate⟩
      | some s =>
          by_cases hact : (g.per s).active = 0
          · simp [Gate.step, hact] at h
          · simp [Gate.step, hact] at h
            subst h
            refine ⟨hnchg, ?_, hgate⟩
            intro t ht
            by_cases hts : t = s
            · have hz := hts ▸ hzero t ht
              simp [Gate.updPer, hts, hz]
            · have hz := hzero t ht
              simp [Gate.updPer, hts, hz]
  | openChange s cur next =>
      by_cases hcn : cur = next
      · simp [Gate.step, hcn] at h
        subst h
        exact ⟨hnchg, hzero, hgate⟩
      · by_cases hbad : (g.per s).active ≠ 0 ∨ s ∈ g.changing
        · simp [Gate.step, hcn, hbad] at h
        · simp [Gate.step, hcn, hbad] at h
          subst h
          obtain ⟨hact0, hsout⟩ := (not_or).mp hbad
          have hact : (g.per s).active = 0 := by omega
          refine ⟨List.nodup_cons.mpr ⟨hsout, hnchg⟩, ?_, hgate⟩
          intro t ht
          rcases List.mem_cons.mp ht with hts | ht
          · cases hts; exact hact
          · exact hzero t ht
  | closeChange s =>
      by_cases hs : s ∈ g.changing
      · simp [Gate.step, hs] at h
        subst h
        refine ⟨hnchg.sublist List.erase_sublist, ?_, hgate⟩
        intro t ht
        exact hzero t (List.mem_of_mem_erase ht)
      · simp [Gate.step, hs] at h
  | append s m =>
      by_cases hs : s ∈ g.pgate ∧ s ∈ g.changing <;>
        simp [Gate.step, hs] at h
      subst h
      exact ⟨hnchg, hzero, hgate⟩
  | rawAppend s m =>
      simp [Gate.step] at h
      subst h
      exact ⟨hnchg, hzero, hgate⟩
  | gateTake s =>
      by_cases hs : s ∈ g.pgate
      · simp [Gate.step, hs] at h
      · simp [Gate.step, hs] at h
        subst h
        exact ⟨hnchg, hzero, List.nodup_cons.mpr ⟨hs, hgate⟩⟩
  | gateDrop s =>
      by_cases hs : s ∈ g.pgate
      · simp [Gate.step, hs] at h
        subst h
        exact ⟨hnchg, hzero, hgate.sublist List.erase_sublist⟩
      · simp [Gate.step, hs] at h
  | fsWriteCheck s =>
      cases s with
      | none =>
          simp [Gate.step] at h
          subst h
          exact ⟨hnchg, hzero, hgate⟩
      | some s =>
          by_cases hs : s ∈ g.pgate
          · simp [Gate.step, hs] at h
            subst h
            exact ⟨hnchg, hzero, hgate⟩
          · simp [Gate.step, hs] at h
  | escalateWorld p =>
      simp [Gate.step] at h
      cases he : escalate g.world p with
      | error e' => rw [he] at h; cases h
      | ok res =>
          cases res with
          | mk p' snd =>
            rw [he] at h
            cases h
            exact ⟨hnchg, hzero, hgate⟩

/-- 多步轨迹保持 `Inv`。 -/
theorem run_preserves_inv (g : Gate) (es : List Ev) (g' : Gate)
    (h : Inv g) (hr : Gate.run g es = .ok g') : Inv g' := by
  induction es generalizing g with
  | nil =>
      simp [Gate.run] at hr
      subst hr
      exact h
  | cons e es ih =>
      simp only [Gate.run] at hr
      cases hs : Gate.step g e with
      | error err =>
          rw [hs] at hr
          cases hr
      | ok g1 =>
          rw [hs] at hr
          exact ih g1 (step_preserves_inv g e g1 h hs) hr

/-! ### 语义引理与反例 -/

/-- bound spawn 的 Enter 恰好判「自己会话的 Changing」——foreign transition 不阻塞。 -/
theorem bound_enter_ok_during_foreign_change (g : Gate) (s : Sid)
    (hs : s ∉ g.changing) :
    ∃ g', Gate.step g (.enter (some s)) = .ok g' ∧ (g'.per s).active = (g.per s).active + 1 := by
  simp only [Gate.step]
  rw [ite_eq_right hs]
  exact ⟨_, rfl, by simp [Gate.updPer]⟩

/-- 修复后语义（F1）：unbound spawn 永不因任意会话 transition 打开而被拒——
    它只读 world 策略，与 `changing` 完全正交。 -/
theorem unbound_enter_ok_during_foreign_change (g : Gate) :
    ∃ g', Gate.step g (.enter none) = .ok g' ∧ g'.unbound = g.unbound + 1 :=
  ⟨_, rfl, rfl⟩

/-- 而 world 策略的变更（`EscalateAsync`）根本不查进程门——
    unbound 的策略源 `g.world` 与 `changing` 正交：准入检查本就不该耦合它。 -/
theorem world_escalate_ignores_gate (g : Gate) (p : Policy)
    (h : escalate g.world p = .ok (p', rec)) :
    ∃ g', Gate.step g (.escalateWorld p) = .ok g' ∧ g'.world = p' := by
  simp only [Gate.step]
  rw [h]
  exact ⟨_, rfl, rfl⟩

/-- 修复后语义（#eval）：A 会话 transition 打开期间 unbound spawn 正常进入——
    修复前此处是 `.error .unavailable`（残留 `_transitions` 耦合）。 -/
example :
    (Gate.run {} [.openChange 0 .ro .ww, .enter none]).toOption
      = some { changing := [0], unbound := 1 } := rfl

example :
    (Gate.run {} [.openChange 0 .ro .ww, .enter (some 1)]).toOption.isSome = true := rfl

/-- 活动 spawn 钉住 durable 策略：sanctioned `append` 要求 changing，而
    `changing → active = 0`——活动进程存在时任何经门的策略写都不可能发生。 -/
theorem sanctioned_append_impossible_during_active (g : Gate) (s : Sid) (m : Policy)
    (hinv : Inv g) (hact : 0 < (g.per s).active) :
    ∃ e, Gate.step g (.append s m) = .error e := by
  obtain ⟨_, hzero, _⟩ := hinv
  simp only [Gate.step]
  have hnchg : s ∉ g.changing := fun hc => by
    have := hzero s hc; omega
  simp [hnchg]

/-- 同因：活动 spawn 期间本会话 `PreparePolicyChange` 抛 Unavailable。 -/
theorem openChange_blocked_by_active (g : Gate) (s : Sid) (cur next : Policy)
    (hn : cur ≠ next) (hact : 0 < (g.per s).active) :
    ∃ e, Gate.step g (.openChange s cur next) = .error e := by
  simp only [Gate.step]
  rw [ite_eq_right hn]
  rw [ite_eq_left (Or.inl (Nat.ne_zero_of_lt hact))]
  exact ⟨.unavailable, rfl⟩

/-- **缺陷机制（rawAppend 绕门）**：`session.AppendAsync` 不写经任何门——
    durable `sandbox/mode` 事实可在活跃 spawn 下被直接改写，
    绕开 `PreparePolicyChange` 的 `Active != 0` 竞态保护与 `SessionPolicyGate`。
    后果：快照读到的 effective 策略与运行中进程已烧入的 seatbelt profile 分叉。 -/
theorem rawAppend_bypasses_all_gates (g : Gate) (s : Sid) (m : Policy) :
    ∃ g', Gate.step g (.rawAppend s m) = .ok g' ∧ g'.fact s = some m := by
  simp only [Gate.step]
  exact ⟨_, rfl, by simp [Gate.updFact]⟩

/-- 反例 trace：spawn 在 durable=ro 时进入，rawAppend 直接把 fact 翻成 dfa——
    运行中的子进程仍受 ro profile 约束，而此后的所有快照都读 dfa。 -/
example :
    (Gate.run { fact := fun _ => some .ro } [.enter (some 0), .rawAppend 0 .dfa]
      ).toOption.map (·.fact 0) = some (some .dfa) := rfl

/-- 正典 SetPolicyAsync 顺序在模型中成立：gate→openChange→append→gateDrop→closeChange。 -/
example :
    (Gate.run {} [.gateTake 0, .openChange 0 .ro .ww, .append 0 .ww,
                  .gateDrop 0, .closeChange 0]).toOption.isSome = true := rfl

/-- bound 写的检查必须持 `SessionPolicyGate`（`WriteTextAsync` 先 WaitAsync）。 -/
theorem fsWrite_requires_gate (g : Gate) (s : Sid) :
    Gate.step g (.fsWriteCheck (some s)) = .ok g ↔ s ∈ g.pgate := by
  simp only [Gate.step]
  by_cases hs : s ∈ g.pgate
  · simp [hs]
  · simp [hs]

/-- `SessionPolicyGate` 互斥：持有时再取失败——append 与 fsWrite 因此被线性化。 -/
theorem gate_mutex (g : Gate) (s : Sid) (hs : s ∈ g.pgate) :
    ∃ e, Gate.step g (.gateTake s) = .error e := by
  simp only [Gate.step]
  rw [ite_eq_left hs]
  exact ⟨.unavailable, rfl⟩

/-- `current == next → null`（139 行）：伪变更先于 active 检查返回——不失败。 -/
theorem openChange_noop_ok (g : Gate) (s : Sid) (p : Policy) :
    Gate.step g (.openChange s p p) = .ok g := by
  simp [Gate.step]

private theorem step_fact_pinned (g : Gate) (s : Sid) (e : Ev) (g' : Gate)
    (hinv : Inv g) (hact : 0 < (g.per s).active)
    (hnoraw : e.isRaw = false) (hclosed : e ≠ .exit (some s))
    (hs : Gate.step g e = .ok g') :
    g'.fact s = g.fact s ∧ 0 < (g'.per s).active := by
  cases e with
  | enter s? =>
      cases s? with
      | none =>
          simp [Gate.step] at hs
          subst hs
          exact ⟨rfl, hact⟩
      | some t =>
          by_cases ht : t ∈ g.changing
          · simp [Gate.step, ht] at hs
          · simp [Gate.step, ht] at hs
            subst hs
            refine ⟨rfl, ?_⟩
            by_cases hst : s = t
            · subst hst; simp [Gate.updPer]
            · simp [Gate.updPer, hst, hact]
  | exit s? =>
      cases s? with
      | none =>
          by_cases hu : g.unbound = 0
          · simp [Gate.step, hu] at hs
          · simp [Gate.step, hu] at hs
            subst hs
            exact ⟨rfl, hact⟩
      | some t =>
          have hst : s ≠ t := fun h => hclosed (h ▸ rfl)
          by_cases ht : (g.per t).active = 0
          · simp [Gate.step, ht] at hs
          · simp [Gate.step, ht] at hs
            subst hs
            exact ⟨rfl, by simp [Gate.updPer, hst, hact]⟩
  | openChange t cur next =>
      by_cases hcn : cur = next
      · simp [Gate.step, hcn] at hs
        subst hs
        exact ⟨rfl, hact⟩
      · by_cases hbad : (g.per t).active ≠ 0 ∨ t ∈ g.changing
        · simp [Gate.step, hcn, hbad] at hs
        · simp [Gate.step, hcn, hbad] at hs
          subst hs
          exact ⟨rfl, hact⟩
  | closeChange t =>
      by_cases ht : t ∈ g.changing
      · simp [Gate.step, ht] at hs
        subst hs
        exact ⟨rfl, hact⟩
      · simp [Gate.step, ht] at hs
  | append t m =>
      by_cases hst : s = t
      · subst hst
        obtain ⟨err, herr⟩ := sanctioned_append_impossible_during_active g s m hinv hact
        rw [herr] at hs
        cases hs
      · by_cases ht : t ∈ g.pgate ∧ t ∈ g.changing
        · simp [Gate.step, ht] at hs
          subst hs
          exact ⟨by simp [Gate.updFact, hst], hact⟩
        · simp [Gate.step, ht] at hs
  | rawAppend t m =>
      simp [Gate.Ev.isRaw] at hnoraw
  | gateTake t =>
      by_cases ht : t ∈ g.pgate
      · simp [Gate.step, ht] at hs
      · simp [Gate.step, ht] at hs
        subst hs
        exact ⟨rfl, hact⟩
  | gateDrop t =>
      by_cases ht : t ∈ g.pgate
      · simp [Gate.step, ht] at hs
        subst hs
        exact ⟨rfl, hact⟩
      · simp [Gate.step, ht] at hs
  | fsWriteCheck s? =>
      cases s? with
      | none =>
          simp [Gate.step] at hs
          subst hs
          exact ⟨rfl, hact⟩
      | some t =>
          by_cases ht : t ∈ g.pgate
          · simp [Gate.step, ht] at hs
            subst hs
            exact ⟨rfl, hact⟩
          · simp [Gate.step, ht] at hs
  | escalateWorld p =>
      simp [Gate.step] at hs
      cases he : escalate g.world p with
      | error err => rw [he] at hs; cases hs
      | ok res =>
          rcases res with ⟨p', snd⟩
          rw [he] at hs
          cases hs
          exact ⟨rfl, hact⟩

/-- **活跃进程期间 durable 策略事实钉死全称定理**：
    只要会话 `s` 有活跃进程（`0 < (g.per s).active`），且事件序列不含绕门 `rawAppend`
    与本会话的 `.exit (some s)`，任意长度的合法轨迹都无法改变 `fact s`。 -/
theorem run_fact_pinned (g : Gate) (s : Sid) (es : List Ev) (g' : Gate)
    (hinv : Inv g) (hact : 0 < (g.per s).active)
    (hnoraw : ∀ e ∈ es, e.isRaw = false)
    (hclosed : ∀ e ∈ es, e ≠ .exit (some s))
    (hr : Gate.run g es = .ok g') :
    g'.fact s = g.fact s := by
  induction es generalizing g with
  | nil =>
      simp [Gate.run] at hr
      subst hr
      rfl
  | cons e es ih =>
      simp only [Gate.run] at hr
      have heraw : e.isRaw = false := hnoraw e List.mem_cons_self
      have heclosed : e ≠ .exit (some s) := hclosed e List.mem_cons_self
      have hrest_raw : ∀ x ∈ es, x.isRaw = false :=
        fun x hx => hnoraw x (List.mem_cons_of_mem e hx)
      have hrest_closed : ∀ x ∈ es, x ≠ .exit (some s) :=
        fun x hx => hclosed x (List.mem_cons_of_mem e hx)
      cases hs : Gate.step g e with
      | error err =>
          rw [hs] at hr
          cases hr
      | ok g1 =>
          rw [hs] at hr
          have hinv1 := step_preserves_inv g e g1 hinv hs
          obtain ⟨hfact1, hact1⟩ := step_fact_pinned g s e g1 hinv hact heraw heclosed hs
          rw [ih g1 hinv1 hact1 hrest_raw hrest_closed hr, hfact1]

/-- **`hnoraw` 必要性反例定理**：若轨迹包含绕门的 `rawAppend`，
    即便满足 `Inv g`、`0 < (g.per 0).active` 且无 `.exit (some 0)`，`fact 0` 仍会被篡改。 -/
theorem run_fact_not_pinned_without_noraw :
    ∃ (g g' : Gate) (es : List Ev),
      Inv g ∧
      0 < (g.per 0).active ∧
      (∀ e ∈ es, e ≠ .exit (some 0)) ∧
      Gate.run g es = .ok g' ∧
      g'.fact 0 ≠ g.fact 0 := by
  refine ⟨{ per := Gate.updPer (fun _ => {}) 0 ⟨1⟩, fact := fun _ => some .ro },
          { per := Gate.updPer (fun _ => {}) 0 ⟨1⟩,
            fact := Gate.updFact (fun _ => some .ro) 0 .dfa },
          [.rawAppend 0 .dfa], ?_, ?_, ?_, rfl, ?_⟩
  · refine ⟨List.nodup_nil, ?_, List.nodup_nil⟩
    intro s hs; cases hs
  · simp [Gate.updPer]
  · intro e he
    simp at he
    subst he
    intro h; cases h
  · simp [Gate.updFact]

end LongeFormal.Sandbox
