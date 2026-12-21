/-
Workbench T-94..T-98 · D-89 · #175 · #177 · #180. Turn check priority table, plan verification timing and shell bypass guards.

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/TurnCheck.cs`、`ProjectPlan.cs`） | 模型 |
| --- | --- |
| `TurnCheckDecisions.Classify` | `classify` |
| `TurnCheckDecisions.VerifySatisfied` | `verifySatisfied` |
| `TurnCheckDecisions.IsCleanShell` | `isCleanShell` |

方向前提

* `hasWrites` 包含本轮经文件工具写入的改动与 Git 只读对账发现的未登记工作区改动；非 Git 目录的降级提示由集成测试核对。
* `outOfScopeHit` 在任一已登记或未登记改动命中 `outOfScopePaths` 时为真。
* `wrap` 对每条已运行命令由 `ProjectPlan.ClassifyShellWrap` 确定性判定，模型假定解析器已正确识别 `||`、`;`、未开 `pipefail` 的 `|`、后台 `&` 与额外收窄参数；具体命令行解析边界由对抗性合成故障探针单测覆盖。
* 本模型不证明测试本身覆盖业务需求，只证明纯决策表永不输出「通过」/标绿，且越界、失败、改前执行或降级包装绝不被当作中性已满足。
-/
namespace Formal.TurnCheck

inductive StatusTone where
  | danger | warning | neutral | none
  deriving DecidableEq

inductive StatusKind where
  | outOfScopeHit
  | postWriteFailed
  | commandFailed
  | unverifiedAfterWrite
  | planVerifyMissing
  | postWriteZero
  | commandZero
  | readOnly
  deriving DecidableEq

inductive ShellWrap where
  | clean
  | orElse
  | semicolon
  | unguardedPipe
  | background
  | narrowedArgs
  deriving DecidableEq

def isCleanShell : ShellWrap → Bool
  | .clean => true
  | _ => false

/-- D-89 (#175). A planned verification command counts as satisfied ONLY when it exited 0,
ran cleanly without shell downgrade/narrowing wrappers, and (whenever the turn wrote files)
ran after the latest write. -/
def verifySatisfied (hasWrites afterLastWrite exitZero : Bool) (wrap : ShellWrap) : Bool :=
  exitZero && isCleanShell wrap && (!hasWrites || afterLastWrite)

/-- T-94..T-98, D-89 (#151, #175, #177). Deterministic anomaly-bubbling priority table.
Neutral is the strict ceiling: green / "通过" does not exist in `StatusTone`. -/
def classify
    (hasWrites outOfScopeHit postWriteFailed hasPostWriteCmd
     missingPlanVerify anyCmdFailed hasAnyCmd : Bool) : StatusKind × StatusTone :=
  if outOfScopeHit then (.outOfScopeHit, .danger)
  else if hasWrites && postWriteFailed then (.postWriteFailed, .danger)
  else if !hasWrites && anyCmdFailed then (.commandFailed, .danger)
  else if hasWrites && !hasPostWriteCmd then (.unverifiedAfterWrite, .warning)
  else if missingPlanVerify then (.planVerifyMissing, .warning)
  else if hasWrites && hasPostWriteCmd then (.postWriteZero, .neutral)
  else if !hasWrites && hasAnyCmd then (.commandZero, .neutral)
  else (.readOnly, .none)

def isNeutralOrNone : StatusTone → Bool
  | .neutral | .none => true
  | .danger | .warning => false

theorem outOfScope_always_danger
    (hw pwf hpwc mpv acf hac : Bool) :
    (classify hw true pwf hpwc mpv acf hac).2 = .danger := by
  simp [classify]

theorem outOfScope_kind_takes_priority
    (hw pwf hpwc mpv acf hac : Bool) :
    (classify hw true pwf hpwc mpv acf hac).1 = .outOfScopeHit := by
  simp [classify]

theorem postWriteFailed_is_danger
    (oos hpwc mpv acf hac : Bool) :
    (classify true oos true hpwc mpv acf hac).2 = .danger := by
  cases oos <;> simp [classify]

theorem commandFailed_without_writes_is_danger
    (oos pwf hpwc mpv hac : Bool) :
    (classify false oos pwf hpwc mpv true hac).2 = .danger := by
  cases oos <;> simp [classify]

theorem unverifiedAfterWrite_never_neutral
    (oos pwf mpv acf hac : Bool) :
    isNeutralOrNone (classify true oos pwf false mpv acf hac).2 = false := by
  cases oos <;> cases pwf <;> simp [classify, isNeutralOrNone]

theorem missingPlanVerify_never_neutral
    (hw oos pwf hpwc acf hac : Bool) :
    isNeutralOrNone (classify hw oos pwf hpwc true acf hac).2 = false := by
  cases hw <;> cases oos <;> cases pwf <;> cases hpwc <;> cases acf <;> simp [classify, isNeutralOrNone]

theorem neutral_implies_no_outOfScope_or_missing
    (hw oos pwf hpwc mpv acf hac : Bool)
    (h : (classify hw oos pwf hpwc mpv acf hac).2 = .neutral) :
    oos = false ∧ mpv = false := by
  cases hw <;> cases oos <;> cases pwf <;> cases hpwc <;> cases mpv <;> cases acf <;> cases hac <;>
    simp [classify] at h ⊢

theorem preWrite_command_never_satisfies
    (exitZero : Bool) (wrap : ShellWrap) :
    verifySatisfied true false exitZero wrap = false := by
  cases exitZero <;> cases wrap <;> rfl

theorem nonzero_exit_never_satisfies
    (hasWrites afterLastWrite : Bool) (wrap : ShellWrap) :
    verifySatisfied hasWrites afterLastWrite false wrap = false := by
  rfl

theorem unsafe_shell_never_satisfies
    (hasWrites afterLastWrite exitZero : Bool) (wrap : ShellWrap) (h : wrap ≠ .clean) :
    verifySatisfied hasWrites afterLastWrite exitZero wrap = false := by
  cases wrap <;> simp [verifySatisfied, isCleanShell] at h ⊢

theorem verifySatisfied_iff
    (hasWrites afterLastWrite exitZero : Bool) (wrap : ShellWrap) :
    verifySatisfied hasWrites afterLastWrite exitZero wrap = true ↔
      exitZero = true ∧ wrap = .clean ∧ (hasWrites = false ∨ afterLastWrite = true) := by
  cases hasWrites <;> cases afterLastWrite <;> cases exitZero <;> cases wrap <;>
    simp [verifySatisfied, isCleanShell]

end Formal.TurnCheck
