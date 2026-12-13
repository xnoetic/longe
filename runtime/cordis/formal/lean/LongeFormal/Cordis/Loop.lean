/-!
# Cordis Loop — 常驻循环（#579）的退避、同步前缀、终态唯一与 stop 诊断

## 1. 对应 C# 源文件与成员锚点
- `src/Cordis/Loop.cs`
  - `LoopOptionValidation.ValidateAndClamp`：拒绝负值；`MaxDelay` 收敛到
    `MaxBclDelayTicksValue`，`InitialDelay` 收敛到 `MaxDelay` 以内。
  - `ScopeLoop.RunAsync`：`while (true)` 中先查取消，`await body(token)`；正常返回
    或 stop 引起的取消即结束；其他失败 `ReportFailure` 后，`!RestartOnFailure` 或
    `retries >= MaxRetries` 时结束，否则 `retries++`、`await Task.Delay(delay, token)`、
    `delay = min(delay > cap/2 ? cap : delay*2, MaxDelay)`；`finally Settle()`。
  - `ScopeLoop.Settle`：`Interlocked.Exchange(ref _settled, 1)` 首入者释放
    `_body`/`_context` 并完成 `Completion`。
  - `ScopeLoop.StopAsync`：`Interlocked.Exchange(ref _stopStarted, 1)` 首入者启动
    `DrainAsync`，所有调用方返回同一 `_stopped` 任务。
  - `ScopeLoop.DrainAsync`：`CancelAsync` 的 fault 记为 cleanup failure，等待
    `Completion` 后以同一终态完成 `_stopped`，fault 时另发一条 `internal/error`。
  - `ContextLoopExtensions.Loop` / `ScopeLoop.Start`：先注册 scope effect，再
    `_ = RunAsync()`——`RunAsync` 的同步前缀在 `Loop()` 调用线程上执行。

## 2. 建模假设
- **同步前缀**：`syncRun` 计数在 `Loop()` 返回之前、于调用线程上同步执行的 body 次数，
  前提是 body 每次都同步失败（返回已 faulted 的 `ValueTask`，例如 async 方法在首个
  真实 await 之前抛出）。`await` 一个已完成任务且 `ConfigureAwait(false)` 时内联继续；
  `Task.Delay(TimeSpan.Zero, token)` 在未取消时返回已完成任务。于是旧规则
  （`legacy`）下只有 `delay > 0` 的重试才让出；修复后（`forceYield`，
  `ConfigureAwaitOptions.ForceYielding`）每次重试都让出。
- **退避**：时长取自然数 tick；`cap` 是 `MaxBclDelayTicksValue`，`ValidateAndClamp`
  之后 `maxDelay ≤ cap`、`initial ≤ maxDelay` 作为前提。
- **stop 诊断**：`DrainAsync` 进入时读取 `_context`（旧规则）。`Settle` 清空
  `_context`；body 先于 stop 正常结束时，取消回调（经 body 外泄的 token 注册）的
  fault 仍抛给调用方，但旧规则因 `context is null` 不发 `internal/error`。修复后改用
  构造期捕获的 root 共享 `_events`（不持有 fork context），诊断不再依赖 settle 顺序。
- 事件迹 `LEv`：`bodyDone`（RunAsync 的 finally → Settle）、`stopCall`（任意次
  StopAsync）、`drainEnd f`（DrainAsync 收尾，`f` 表示取消回调是否 fault）。
  `drainEnd` 只有在 stop 已开始且 loop 已 settle（Drain 等待 Completion）时生效。

## 3. 抽象掉了什么
- 线程交错、`Interlocked` 的内存序（抽象为原子转移）、`CancellationTokenSource`
  内部、`EmitContained` 的监听器派发、`Guid` correlation、`Task.Delay` 的实时等待。
- body 的真实工作与异步失败（只建模“同步失败”这一触发同步前缀的情形；异步失败
  天然让出，不影响 `Loop()` 返回）。
- `Start` 中 effect 注册失败的回滚分支（由 `ContextLoopStartupCancellationTests` 承担）。

## 4. 结果
- 缺陷 1（`findings/cordis-loop-zero-backoff-sync-spin.md`，已修）：
  `legacy_zero_backoff_never_returns` —— 零退避、不限重试、同步失败的 body 在旧规则下
  对任意燃料 `n` 同步执行 `n` 次，`Loop()` 永不返回；`forceYield_sync_prefix_le_one`
  —— 修复后同步前缀至多一次 body。`nextDelay_zero_fixpoint` 说明零退避是指数退避的
  不动点（因此不能指望退避增长来打破自旋）。
- 退避：`nextDelay_le_maxDelay`、`delays_bounded`、`nextDelay_monotone`。
- 重试上界：`calls_le_maxRetries_succ`、`no_restart_single_call`。
- 终态：`completions_le_one`、`drains_le_one`、`stop_outcome_sticky`。
- 缺陷 2（`findings/cordis-loop-stop-diagnostic-after-settle.md`，已修）：
  `legacy_settled_stop_fault_unreported`（反例）与
  `stop_fault_always_reported`（修复后：任意迹上 stop 终态为 fault 当且仅当恰有一条诊断）。
-/

namespace LongeFormal.Cordis.Loop

/-! ## 退避与同步前缀 -/

/-- `LoopOptions`（已经 `ValidateAndClamp`）。`maxRetries = none` 表示不限。 -/
structure Opts where
  restart : Bool
  initial : Nat
  maxDelay : Nat
  maxRetries : Option Nat
  deriving Repr, DecidableEq

/-- `LoopOptionValidation.MaxBclDelayTicksValue` 的抽象：任意正上界。 -/
def cap : Nat := 4294967294

/-- 修复前后两种让出规则。 -/
inductive Rule
  | legacy
  | forceYield
  deriving Repr, DecidableEq

/-- 一次重试等待是否把控制交还给 `Loop()` 调用方。 -/
def delayYields : Rule → Nat → Bool
  | .legacy, d => decide (d > 0)
  | .forceYield, _ => true

/-- `retries >= max` 判定。 -/
def exhausted (o : Opts) (retries : Nat) : Bool :=
  match o.maxRetries with
  | some m => decide (retries ≥ m)
  | none => false

/-- `RunAsync` 中的退避更新。 -/
def nextDelay (o : Opts) (d : Nat) : Nat :=
  min (if d > cap / 2 then cap else d * 2) o.maxDelay

/-- `Loop()` 返回前在调用线程上同步执行的 body 次数（body 每次同步失败）。
    `fuel` 只用于保证终止：若结果等于 `fuel`，说明燃料耗尽时仍未让出。 -/
def syncRun (r : Rule) (o : Opts) : Nat → Nat → Nat → Nat
  | 0, _, _ => 0
  | fuel + 1, retries, delay =>
    1 + (if !o.restart || exhausted o retries then 0
         else if delayYields r delay then 0
         else syncRun r o fuel (retries + 1) (nextDelay o delay))

/-- 零退避、不限重试（`ValidateAndClamp` 合法：`InitialDelay = MaxDelay = 0`）。 -/
def zeroOpts : Opts := { restart := true, initial := 0, maxDelay := 0, maxRetries := none }

theorem nextDelay_zero_fixpoint (o : Opts) : nextDelay o 0 = 0 := by
  simp [nextDelay, cap]

/-- 缺陷 1 反例（修复前规则）：任意燃料都被同步耗尽——`Loop()` 永不返回。 -/
theorem legacy_zero_step (k retries : Nat) :
    syncRun .legacy zeroOpts (k + 1) retries 0 = 1 + syncRun .legacy zeroOpts k (retries + 1) 0 := by
  simp [syncRun, exhausted, delayYields, zeroOpts, nextDelay]

/-- 缺陷 1 反例（修复前规则）：任意燃料都被同步耗尽——`Loop()` 永不返回。 -/
theorem legacy_zero_backoff_never_returns (n retries : Nat) :
    syncRun .legacy zeroOpts n retries 0 = n := by
  induction n generalizing retries with
  | zero => rfl
  | succ k ih => rw [legacy_zero_step, ih]; omega

example : syncRun .legacy zeroOpts 50 0 0 = 50 := by decide

/-- 修复后：同步前缀至多一次 body 调用，`Loop()` 必然返回。 -/
theorem forceYield_sync_prefix_le_one (o : Opts) (n retries delay : Nat) :
    syncRun .forceYield o n retries delay ≤ 1 := by
  cases n with
  | zero => simp [syncRun]
  | succ k =>
    simp only [syncRun, delayYields]
    split <;> simp

/-- 对照：旧规则下正退避同样只同步执行一次（缺陷仅在零退避触发）。 -/
theorem legacy_positive_delay_prefix_le_one (o : Opts) (n retries delay : Nat)
    (h : delay > 0) : syncRun .legacy o n retries delay ≤ 1 := by
  cases n with
  | zero => simp [syncRun]
  | succ k =>
    simp only [syncRun, delayYields, decide_eq_true h]
    split <;> simp

theorem nextDelay_le_maxDelay (o : Opts) (d : Nat) : nextDelay o d ≤ o.maxDelay := by
  simp [nextDelay, Nat.min_le_right]

/-- 第 `k` 次重试使用的退避。 -/
def delayAt (o : Opts) : Nat → Nat
  | 0 => o.initial
  | k + 1 => nextDelay o (delayAt o k)

/-- 经 `ValidateAndClamp` 后（`initial ≤ maxDelay`），所有实际等待都不超过 `MaxDelay`。 -/
theorem delays_bounded (o : Opts) (h : o.initial ≤ o.maxDelay) (k : Nat) :
    delayAt o k ≤ o.maxDelay := by
  cases k with
  | zero => exact h
  | succ k => exact nextDelay_le_maxDelay o _

/-- 退避单调不减（在合法域内）。 -/
theorem nextDelay_monotone (o : Opts) (hcap : o.maxDelay ≤ cap) (d : Nat)
    (hd : d ≤ o.maxDelay) : d ≤ nextDelay o d := by
  unfold nextDelay
  split <;> simp [Nat.le_min] <;> omega

/-- 全程（含异步让出）在 body 始终失败、无外部 stop 时的 body 调用总数。 -/
def calls (o : Opts) : Nat → Nat → Nat
  | 0, _ => 0
  | fuel + 1, retries =>
    1 + (if !o.restart || exhausted o retries then 0 else calls o fuel (retries + 1))

theorem calls_bound_aux (o : Opts) (m : Nat) (hm : o.maxRetries = some m) :
    ∀ fuel retries, retries ≤ m → calls o fuel retries ≤ m - retries + 1 := by
  intro fuel
  induction fuel with
  | zero => intro retries _; simp [calls]
  | succ k ih =>
    intro retries hr
    simp only [calls, exhausted, hm]
    by_cases hre : o.restart = true
    · by_cases hx : retries ≥ m
      · simp [hre, hx]
      · have hlt : retries + 1 ≤ m := by omega
        have := ih (retries + 1) hlt
        simp [hre, hx]
        omega
    · simp [hre]

/-- `MaxRetries = m`：body 至多执行 `m + 1` 次（首次 + m 次重试）。 -/
theorem calls_le_maxRetries_succ (o : Opts) (m : Nat) (hm : o.maxRetries = some m)
    (fuel : Nat) : calls o fuel 0 ≤ m + 1 := by
  have := calls_bound_aux o m hm fuel 0 (Nat.zero_le _)
  omega

/-- `RestartOnFailure = false`：恰好一次。 -/
theorem no_restart_single_call (o : Opts) (h : o.restart = false) (fuel : Nat) :
    calls o (fuel + 1) 0 = 1 := by
  simp [calls, h]

/-! ## Settle / StopAsync / DrainAsync 事件迹 -/

/-- 事件。 -/
inductive LEv
  | bodyDone
  | stopCall
  | drainEnd (fault : Bool)
  deriving Repr, DecidableEq

/-- 诊断发射规则：`legacy` 读 DrainAsync 入口处捕获的 `_context`；`events` 用构造期
    捕获的 root 事件总线。 -/
inductive DiagRule
  | legacy
  | events
  deriving Repr, DecidableEq

structure LS where
  settled : Bool := false
  completions : Nat := 0
  contextHeld : Bool := true
  stopStarted : Bool := false
  drains : Nat := 0
  capturedCtx : Bool := false
  stopOutcome : Option Bool := none
  diagnostics : Nat := 0
  deriving Repr, DecidableEq

def diagGate : DiagRule → LS → Bool
  | .legacy, s => s.capturedCtx
  | .events, _ => true

def lstep (r : DiagRule) (s : LS) : LEv → LS
  | .bodyDone =>
    if s.settled then s
    else { s with settled := true, completions := s.completions + 1, contextHeld := false }
  | .stopCall =>
    if s.stopStarted then s
    else { s with stopStarted := true, drains := s.drains + 1, capturedCtx := s.contextHeld }
  | .drainEnd f =>
    if s.stopStarted && s.settled && s.stopOutcome.isNone then
      { s with stopOutcome := some f,
               diagnostics := s.diagnostics + (if f && diagGate r s then 1 else 0) }
    else s

def lrun (r : DiagRule) (s : LS) (es : List LEv) : LS := es.foldl (lstep r) s

/-- 缺陷 2 反例：body 正常返回 → stop → 取消回调 fault：调用方拿到 fault，
    但旧规则没有任何诊断。 -/
theorem legacy_settled_stop_fault_unreported :
    let s := lrun .legacy {} [.bodyDone, .stopCall, .drainEnd true]
    s.stopOutcome = some true ∧ s.diagnostics = 0 := by decide

/-- 对照：stop 先于 body 结束时旧规则会发诊断（缺陷依赖 settle 顺序）。 -/
example :
    (lrun .legacy {} [.stopCall, .bodyDone, .drainEnd true]).diagnostics = 1 := by decide

/-- 单步不变量：completion/drain 至多一次；诊断数与 fault 终态一致（修复后）。 -/
def Inv (s : LS) : Prop :=
  s.completions ≤ 1 ∧ s.drains ≤ 1 ∧
  (s.settled = false → s.completions = 0) ∧
  (s.stopStarted = false → s.drains = 0) ∧
  (s.stopOutcome = none → s.diagnostics = 0) ∧
  (s.stopOutcome = some false → s.diagnostics = 0) ∧
  (s.stopOutcome = some true → s.diagnostics = 1)

theorem inv_init : Inv {} := by
  simp [Inv]

theorem inv_step (s : LS) (e : LEv) (h : Inv s) : Inv (lstep .events s e) := by
  obtain ⟨h1, h2, h3, h4, h5, h6, h7⟩ := h
  cases e with
  | bodyDone =>
    unfold lstep
    by_cases hs : s.settled = true
    · simp only [hs, ite_true]; exact ⟨h1, h2, h3, h4, h5, h6, h7⟩
    · have hs' : s.settled = false := by simpa using hs
      have := h3 hs'
      simp only [hs', Bool.false_eq_true, ite_false]
      refine ⟨by simp; omega, h2, by simp, h4, h5, h6, h7⟩
  | stopCall =>
    unfold lstep
    by_cases hs : s.stopStarted = true
    · simp only [hs, ite_true]; exact ⟨h1, h2, h3, h4, h5, h6, h7⟩
    · have hs' : s.stopStarted = false := by simpa using hs
      have := h4 hs'
      simp only [hs', Bool.false_eq_true, ite_false]
      refine ⟨h1, by simp; omega, h3, by simp, h5, h6, h7⟩
  | drainEnd f =>
    unfold lstep
    by_cases hg : (s.stopStarted && s.settled && s.stopOutcome.isNone) = true
    · simp only [hg, ite_true]
      have hnone : s.stopOutcome = none := by
        simp [Bool.and_eq_true, Option.isNone_iff_eq_none] at hg; exact hg.2
      have hd := h5 hnone
      refine ⟨h1, h2, h3, h4, by simp, ?_, ?_⟩ <;> cases f <;> simp [diagGate, hd]
    · simp only [hg, Bool.false_eq_true, ite_false]
      exact ⟨h1, h2, h3, h4, h5, h6, h7⟩

theorem inv_run (es : List LEv) : ∀ s, Inv s → Inv (lrun .events s es) := by
  induction es with
  | nil => intro s h; exact h
  | cons e es ih => intro s h; exact ih _ (inv_step s e h)

/-- `Completion` 至多完成一次（任意迹、任意规则下 Settle 幂等；此处在修复后规则陈述）。 -/
theorem completions_le_one (es : List LEv) : (lrun .events {} es).completions ≤ 1 :=
  (inv_run es {} inv_init).1

/-- 并发/重复 `StopAsync` 只启动一次 drain。 -/
theorem drains_le_one (es : List LEv) : (lrun .events {} es).drains ≤ 1 :=
  (inv_run es {} inv_init).2.1

/-- 修复后：任意迹上，stop 终态为 fault ⇔ 恰好一条 `internal/error` 诊断。 -/
theorem stop_fault_always_reported (es : List LEv) :
    let s := lrun .events {} es
    (s.stopOutcome = some true → s.diagnostics = 1) ∧
    (s.stopOutcome ≠ some true → s.diagnostics = 0) := by
  intro s
  obtain ⟨_, _, _, _, h5, h6, h7⟩ := inv_run es {} inv_init
  refine ⟨h7, fun hne => ?_⟩
  cases ho : (lrun .events {} es).stopOutcome with
  | none => exact h5 ho
  | some b =>
    cases b with
    | false => exact h6 ho
    | true => exact absurd ho hne

/-- 所有调用方共享同一终态：一旦确定，后续任何事件都不改变。 -/
theorem stop_outcome_sticky (r : DiagRule) (es : List LEv) :
    ∀ s b, s.stopOutcome = some b → (lrun r s es).stopOutcome = some b := by
  induction es with
  | nil => intro s b h; exact h
  | cons e es ih =>
    intro s b h
    apply ih
    cases e with
    | bodyDone => simp only [lstep]; split <;> simp [h]
    | stopCall => simp only [lstep]; split <;> simp [h]
    | drainEnd f =>
      simp only [lstep]
      simp [h]

end LongeFormal.Cordis.Loop
