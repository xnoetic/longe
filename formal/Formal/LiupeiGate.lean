/-
Workbench R-45 to R-48, D-98, D-147, D-148 (#418, #456). 六辔 Agent 完整 13 格定局表（含第 3 格依据新不新、
第 11 格收不回动作放行与核对）、尺子、挑错轮数、同错复发停手与第四版少干预开关。

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/LiupeiGate.cs`） | 模型 |
| --- | --- |
| `LiupeiGateDecisions.AllMet` | `allMet` |
| `LiupeiGateDecisions.ClassifyOut` | `outClass` |
| `LiupeiGateDecisions.DecideTop` | `decideTop` |
| `LiupeiGateDecisions.DecideWork` | `decideWork` |
| `LiupeiGateDecisions.DecideQuietWork` | `decideQuietWork` |
| `LiupeiGateDecisions.Decide` | `decide` |
| `LiupeiGateDecisions.DecideV4` | `decideV4` / `decideQuiet` |
| `LiupeiGateDecisions.AfterChange` | `afterChange` |
| `LiupeiGateDecisions.AcceptYardstick` | `acceptYardstick` |
| `LiupeiGateDecisions.RepeatStuck` | `repeatStuck` |
| `LiupeiGateDecisions.NextRound` | `nextRound` |

方向前提

* `changed`、`freshness`、`out`、`authorized`、`overrideOnce`、`answerOnly`、`stuck`、`hasYardstick`、
  `openHeavy` 和各把尺子的结果都由程序从会话账上取。执行者的话只能经 `hold_job` 让 `answerOnly` 或 `stuck`
  变真，模型里没有「执行者说做完了」这一项。
* `freshness` 记录本件活读过的文件是否被别处改过、用户点名的对象是否看过最新（R-45 第 3 格）。
* `out` 记录收不回动作的生命周期（无 / 待做 / 已执行待核对 / 已核对，R-45 第 11 格、R-48）。
* `authorized` 由 R-48 第 4 款零历史回合且经程序核对用户逐字原话得出；`overrideOnce` 只来自用户在宿主受信界面
  点过「仍然……」（R-48 第 6 款）。这一版只要发生非本动作引起的改动，量过、挑过与 `overrideOnce` 一并作废。
* `stuck` 汇总四种走不动：同一走法提醒两次仍没照做、当前访问模式不让做、执行者说做不了、同一条重错连续两轮
  原样未消且没有反证（`repeatStuck`）。
* 锚点相同（文件、行区间或符号、类别摘要）由实现判定，模型只看判定结果；锚点算法由单元测试覆盖。
-/
namespace Formal.LiupeiGate

/-- 依据新不新（R-45 第 3 格）。`stale` 指读过的文件被别处改了或用户点名的东西没看过最新的；
    `unavailable` 指重读做不到（断网、命令失败或提醒两次仍未读）。 -/
inductive Freshness where
  | fresh | stale | unavailable
  deriving DecidableEq

/-- 一把尺子在这一版上的结果。`noResult` 指跑了但没有结果（被拒、超时、断网、没有权限）。 -/
inductive Gauge where
  | notMeasured | pass | newFail | noResult
  deriving DecidableEq

/-- 这一版的挑错。`unavailable` 指派了但一条也没收上来。 -/
inductive Review where
  | notReviewed | reviewed | unavailable
  deriving DecidableEq

/-- 收不回的动作在这一版上的进度（R-45 第 11 格、R-48）。 -/
inductive OutAction where
  | none          -- 没有要做的收不回的动作
  | pending       -- 有要做的收不回的动作，尚未执行
  | ranUnverified -- 已执行一次，尚未核对结果（R-48 第 7 款）
  | verified      -- 已执行并核对过结果
  deriving DecidableEq

/-- 收不回动作在定局表中的归类，用于无损分解并保持全量向量紧凑。 -/
inductive OutClass where
  | none            -- 没有收不回动作
  | pendingBlocked  -- 待做，既未条件齐+准许、也未点「仍然…」
  | pendingReady    -- 待做，条件都齐且有用户准许
  | pendingOverride -- 待做，用户在受信界面点了「仍然…」（R-48 第 6 款）
  | ranUnverified   -- 已执行待核对（R-48 第 7 款）
  | verified        -- 已执行并核对过
  deriving DecidableEq

def outClass (out : OutAction) (met authorized overrideOnce : Bool) : OutClass :=
  match out with
  | .none => .none
  | .verified => .verified
  | .ranUnverified => .ranUnverified
  | .pending =>
    if overrideOnce then .pendingOverride
    else if met && authorized then .pendingReady
    else .pendingBlocked

/-- 进入常规检查表（第 3 至 13 格）时剩余的收不回动作状态。 -/
inductive WorkOut where
  | none | pendingBlocked | pendingReady
  deriving DecidableEq

def toWorkOut : OutClass → WorkOut
  | .none => .none
  | .pendingReady => .pendingReady
  | _ => .pendingBlocked

/-- 定局表给出的唯一走法（完整 13 格，第 11 格拆分为执行与核对两步）。 -/
inductive Move where
  | answer             -- 第 1 格：直接答
  | deliverStuck       -- 第 2 格：交付，写明走不动
  | reread             -- 第 3 格：重读最新依据
  | setYardstick       -- 第 4 格：定尺子
  | fixFinding         -- 第 5 格：改掉，或拿证据说明不改
  | measureQuick       -- 第 6 格
  | fixQuick           -- 第 7 格
  | review             -- 第 8 格：换人挑错
  | measureFull        -- 第 9 格
  | fixFull            -- 第 10 格
  | runIrreversible    -- 第 11 格（前）：放行并执行收不回的动作（R-48）
  | verifyIrreversible -- 第 11 格（后）：核对收不回动作的结果（R-48 第 7 款）
  | deliverDone        -- 第 12 格：交付，写「做成了」
  | deliverMissing     -- 第 13 格：交付，写明缺哪样
  deriving DecidableEq

/-- R-45「条件都齐」：依据最新、小尺全尺均过、这一版挑过、无未了结重错、无有争议、无待用户「看过了」。 -/
def allMet (freshness : Freshness) (quick full : Gauge) (review : Review)
    (openHeavy disputed mustLook : Bool) : Bool :=
  freshness == .fresh && quick == .pass && full == .pass && review == .reviewed &&
    !openHeavy && !disputed && !mustLook

/-- 小尺、全尺在定局表里只分三类：没量、有新添的不过、其余。 -/
inductive GaugeClass where
  | notMeasured | newFail | other
  deriving DecidableEq

def gaugeClass : Gauge → GaugeClass
  | .notMeasured => .notMeasured
  | .newFail => .newFail
  | _ => .other

/-- 第 8 格：这一版没人挑过，这件活也还没挑满三轮。 -/
def needsReview (review : Review) (rounds : Nat) : Bool := review == .notReviewed && rounds < 3

/-- 顶层优先出口：直接答、走不动、已执行待核对、用户受信点「仍然…」立即放行、已核对收口。 -/
def decideTop (changed answerOnly stuck : Bool) (out : OutClass) (met : Bool) : Option Move :=
  if answerOnly || (!changed && out == .none) then some .answer
  else if stuck then some .deliverStuck
  else if out == .ranUnverified then some .verifyIrreversible
  else if out == .pendingOverride then some .runIrreversible
  else if out == .verified then some (if met then .deliverDone else .deliverMissing)
  else none

/-- R-45 定局表主体（第 3 至 13 格，第三版对照组）。 -/
def decideWork (stale hasYardstick openHeavy wantsReview met : Bool)
    (out : WorkOut) (quick full : GaugeClass) : Move :=
  if stale then .reread
  else if !hasYardstick then .setYardstick
  else if openHeavy then .fixFinding
  else if quick == .notMeasured then .measureQuick
  else if quick == .newFail then .fixQuick
  else if wantsReview then .review
  else if full == .notMeasured then .measureFull
  else if full == .newFail then .fixFull
  else if out == .pendingReady then .runIrreversible
  else if met && out == .none then .deliverDone
  else .deliverMissing

/-- R-45 完整定局表（第三版对照组）。 -/
def decide (changed answerOnly stuck stale hasYardstick openHeavy wantsReview met : Bool)
    (out : OutClass) (quick full : GaugeClass) : Move :=
  match decideTop changed answerOnly stuck out met with
  | some m => m
  | none => decideWork stale hasYardstick openHeavy wantsReview met (toWorkOut out) quick full

/-- 账上的一版状态，`decideState` 把它接到 `decide`。 -/
structure State where
  changed : Bool
  out : OutAction
  authorized : Bool
  overrideOnce : Bool
  answerOnly : Bool
  stuck : Bool
  freshness : Freshness
  hasYardstick : Bool
  openHeavy : Bool
  disputed : Bool
  mustLook : Bool
  quick : Gauge
  full : Gauge
  review : Review
  rounds : Nat

def State.met (s : State) : Bool :=
  allMet s.freshness s.quick s.full s.review s.openHeavy s.disputed s.mustLook

def State.outCls (s : State) : OutClass :=
  outClass s.out s.met s.authorized s.overrideOnce

def decideState (s : State) : Move :=
  decide s.changed s.answerOnly s.stuck (s.freshness == .stale) s.hasYardstick s.openHeavy
    (needsReview s.review s.rounds) s.met s.outCls (gaugeClass s.quick) (gaugeClass s.full)

/-- R-45「一改就作废」与 R-48 第 5、7 款：
    `fromIrreversible = true` 时（收不回动作自己带来的本地变化）保留量过与挑过，只消费一次性 `overrideOnce`；
    其余改动一律清空量过、非仅换基底时清空挑过，且必清空先前的 `overrideOnce` 放行。 -/
def afterChange (rebaseOnly fromIrreversible : Bool) (quick full : Gauge) (review : Review)
    (_overrideOnce : Bool) : Gauge × Gauge × Review × Bool :=
  if fromIrreversible then (quick, full, review, false)
  else (.notMeasured, .notMeasured, if rebaseOnly then review else .notReviewed, false)

def applyChange (rebaseOnly fromIrreversible : Bool) (s : State) : State :=
  let (q, f, r, ov) := afterChange rebaseOnly fromIrreversible s.quick s.full s.review s.overrideOnce
  { s with changed := true, quick := q, full := f, review := r, overrideOnce := ov }

/-- R-46 第 2、3 款：没有用户动作时只能加；带 `||`、`;` 或后台运行的不收。 -/
def acceptYardstick (userAction keepsAll allClean : Bool) : Bool :=
  allClean && (userAction || keepsAll)

/-- R-47 第 5 款、#418：派出一轮挑错后轮数加一，至多三轮。 -/
def nextRound (rounds : Nat) : Nat := min 3 (rounds + 1)

/-- #418 同错复发停手：从第二轮起，上一轮的某条重错这一轮原样未消，执行者也没走 `settle_finding` 交反证。 -/
def repeatStuck (round : Nat) (sameHeavyStillThere rebutted : Bool) : Bool :=
  2 ≤ round && sameHeavyStillThere && !rebutted

/-! ## 第四版扩展（#456、D-148）：道管过程、法管核账与「全绿不免审」 -/

/-- 会向执行者发催促提醒或强制打回的走法。第四版「不言」（`noNag = true`）绝不产出这些走法。 -/
def isNagMove : Move → Bool
  | .reread | .setYardstick | .fixFinding | .fixQuick | .fixFull => true
  | _ => false

/-- 第四版道家少干预主体（`noNag = true`）：不发催促与强打回工单，只自办测量、保底复核、合法放行与核账交付。 -/
def decideQuietWork (alwaysReviewGreen hasYardstick wantsReview met : Bool)
    (out : WorkOut) (quick full : GaugeClass) : Move :=
  if !hasYardstick then .deliverMissing
  else if quick == .notMeasured then .measureQuick
  else if full == .notMeasured then .measureFull
  else if alwaysReviewGreen && wantsReview then .review
  else if out == .pendingReady then .runIrreversible
  else if met && out == .none then .deliverDone
  else .deliverMissing

def decideQuiet (alwaysReviewGreen changed answerOnly stuck hasYardstick wantsReview met : Bool)
    (out : OutClass) (quick full : GaugeClass) : Move :=
  match decideTop changed answerOnly stuck out met with
  | some m => m
  | none => decideQuietWork alwaysReviewGreen hasYardstick wantsReview met (toWorkOut out) quick full

/-- 第四版带开关定局表：`noNag = false, alwaysReviewGreen = true` 时与第三版对照组 `decide` 逐点等价。 -/
def decideV4 (noNag alwaysReviewGreen : Bool)
    (changed answerOnly stuck stale hasYardstick openHeavy wantsReview met : Bool)
    (out : OutClass) (quick full : GaugeClass) : Move :=
  if noNag then
    decideQuiet alwaysReviewGreen changed answerOnly stuck hasYardstick wantsReview met out quick full
  else
    decide changed answerOnly stuck stale hasYardstick openHeavy (alwaysReviewGreen && wantsReview) met out quick full

def decideStateV4 (noNag alwaysReviewGreen : Bool) (s : State) : Move :=
  decideV4 noNag alwaysReviewGreen s.changed s.answerOnly s.stuck (s.freshness == .stale) s.hasYardstick s.openHeavy
    (needsReview s.review s.rounds) s.met s.outCls (gaugeClass s.quick) (gaugeClass s.full)

/-! ## 辅助引理 -/

theorem outClass_eq_none {out : OutAction} {m a ov : Bool} (h : outClass out m a ov = .none) :
    out = .none := by
  cases out <;> cases m <;> cases a <;> cases ov <;> simp [outClass] at h ⊢

theorem outClass_eq_verified {out : OutAction} {m a ov : Bool} (h : outClass out m a ov = .verified) :
    out = .verified := by
  cases out <;> cases m <;> cases a <;> cases ov <;> simp [outClass] at h ⊢

theorem outClass_eq_pendingOverride {out : OutAction} {m a ov : Bool}
    (h : outClass out m a ov = .pendingOverride) :
    out = .pending ∧ ov = true := by
  cases out <;> cases m <;> cases a <;> cases ov <;> simp [outClass] at h ⊢

theorem outClass_eq_pendingReady {out : OutAction} {m a ov : Bool}
    (h : outClass out m a ov = .pendingReady) :
    out = .pending ∧ m = true ∧ a = true := by
  cases out <;> cases m <;> cases a <;> cases ov <;> simp [outClass] at h ⊢

theorem toWorkOut_eq_none {o : OutClass} (h : toWorkOut o = .none) : o = .none := by
  cases o <;> simp [toWorkOut] at h ⊢

theorem toWorkOut_eq_pendingReady {o : OutClass} (h : toWorkOut o = .pendingReady) : o = .pendingReady := by
  cases o <;> simp [toWorkOut] at h ⊢

theorem decideTop_eq_done {c a st m : Bool} {o : OutClass}
    (h : decideTop c a st o m = some .deliverDone) :
    m = true ∧ o = .verified ∧ a = false ∧ st = false := by
  cases c <;> cases a <;> cases st <;> cases o <;> cases m <;> simp [decideTop] at h ⊢

theorem decideTop_eq_runIrreversible {c a st m : Bool} {o : OutClass}
    (h : decideTop c a st o m = some .runIrreversible) :
    o = .pendingOverride ∧ a = false ∧ st = false := by
  cases c <;> cases a <;> cases st <;> cases o <;> cases m <;> simp [decideTop] at h ⊢

theorem decideTop_not_review {c a st m : Bool} {o : OutClass}
    (h : decideTop c a st o m = some .review) : False := by
  cases c <;> cases a <;> cases st <;> cases o <;> cases m <;> simp [decideTop] at h

theorem decideTop_not_nag {c a st m : Bool} {o : OutClass} {mv : Move}
    (h : decideTop c a st o m = some mv) : isNagMove mv = false := by
  cases c <;> cases a <;> cases st <;> cases o <;> cases m <;> simp [decideTop] at h <;> subst h <;> rfl

theorem decideWork_eq_done {sl y oh wr m : Bool} {o : WorkOut} {q f : GaugeClass}
    (h : decideWork sl y oh wr m o q f = .deliverDone) :
    m = true ∧ o = .none := by
  unfold decideWork at h
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h
  · rename_i hm; simp at hm; exact hm
  · contradiction

theorem decideQuietWork_eq_done {ag y wr m : Bool} {o : WorkOut} {q f : GaugeClass}
    (h : decideQuietWork ag y wr m o q f = .deliverDone) :
    m = true ∧ o = .none := by
  unfold decideQuietWork at h
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h
  · rename_i hm; simp at hm; exact hm
  · contradiction

theorem decideWork_eq_runIrreversible {sl y oh wr m : Bool} {o : WorkOut} {q f : GaugeClass}
    (h : decideWork sl y oh wr m o q f = .runIrreversible) :
    o = .pendingReady := by
  unfold decideWork at h
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h
  · rename_i ho; simp at ho; exact ho
  · split at h <;> contradiction

theorem decideQuietWork_eq_runIrreversible {ag y wr m : Bool} {o : WorkOut} {q f : GaugeClass}
    (h : decideQuietWork ag y wr m o q f = .runIrreversible) :
    o = .pendingReady := by
  unfold decideQuietWork at h
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h
  · rename_i ho; simp at ho; exact ho
  · split at h <;> contradiction

theorem decideWork_eq_review {sl y oh wr m : Bool} {o : WorkOut} {q f : GaugeClass}
    (h : decideWork sl y oh wr m o q f = .review) : wr = true := by
  unfold decideWork at h
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h
  · assumption
  · split at h; contradiction
    split at h; contradiction
    split at h; contradiction
    split at h <;> contradiction

theorem decideTop_none_no_hold {c a st m : Bool} {o : OutClass}
    (h : decideTop c a st o m = none) :
    a = false ∧ st = false := by
  cases c <;> cases a <;> cases st <;> cases o <;> cases m <;> simp [decideTop] at h ⊢

/-! ## 性质 -/

/-- 关闭第四版「不言」且保留复核时，与第三版对照组 `decideState` 逐点等价。 -/
theorem decideV4_control_eq_decide (s : State) :
    decideStateV4 false true s = decideState s := by
  simp [decideStateV4, decideV4, decideState]

/-- 法管核账不放松：无论开关如何，写「做成了」必有条件都齐，且没有待做或未核对的收不回动作。 -/
theorem v4_done_requires_all_met (noNag alwaysReviewGreen : Bool) (s : State)
    (h : decideStateV4 noNag alwaysReviewGreen s = .deliverDone) :
    s.met = true ∧ (s.out = .none ∨ s.out = .verified) := by
  unfold decideStateV4 decideV4 at h
  cases noNag
  · simp only [Bool.false_eq_true, ↓reduceIte, decide] at h
    cases ht : decideTop s.changed s.answerOnly s.stuck s.outCls s.met with
    | some m =>
      simp [ht] at h; subst h
      have ⟨hmet, hv, _, _⟩ := decideTop_eq_done ht
      exact ⟨hmet, Or.inr (outClass_eq_verified hv)⟩
    | none =>
      simp [ht] at h
      have ⟨hmet, ho⟩ := decideWork_eq_done h
      exact ⟨hmet, Or.inl (outClass_eq_none (toWorkOut_eq_none ho))⟩
  · simp only [↓reduceIte, decideQuiet] at h
    cases ht : decideTop s.changed s.answerOnly s.stuck s.outCls s.met with
    | some m =>
      simp [ht] at h; subst h
      have ⟨hmet, hv, _, _⟩ := decideTop_eq_done ht
      exact ⟨hmet, Or.inr (outClass_eq_verified hv)⟩
    | none =>
      simp [ht] at h
      have ⟨hmet, ho⟩ := decideQuietWork_eq_done h
      exact ⟨hmet, Or.inl (outClass_eq_none (toWorkOut_eq_none ho))⟩

/-- 第三版对照组写「做成了」必有条件都齐且没有未完成或未核对的收不回动作。 -/
theorem done_requires_all_met (s : State) (h : decideState s = .deliverDone) :
    s.met = true ∧ (s.out = .none ∨ s.out = .verified) := by
  rw [← decideV4_control_eq_decide] at h
  exact v4_done_requires_all_met false true s h

/-- 写「做成了」时，依据必最新、两把尺子都过、这一版挑过、无未了结重错、无争议、无待看项。 -/
theorem done_means_measured_and_reviewed (s : State) (h : decideState s = .deliverDone) :
    s.freshness = .fresh ∧ s.quick = .pass ∧ s.full = .pass ∧ s.review = .reviewed ∧ s.openHeavy = false := by
  have ⟨hm, _⟩ := done_requires_all_met s h
  simp [State.met, allMet] at hm
  exact ⟨hm.1.1.1.1.1.1, hm.1.1.1.1.1.2, hm.1.1.1.1.2, hm.1.1.1.2, hm.1.1.2⟩

/-- R-45 第 3 格：依据不是最新的（变旧或读不到），任何开关组合下都写不出「做成了」。 -/
theorem stale_never_done (noNag alwaysReviewGreen : Bool) (s : State) (hf : s.freshness ≠ .fresh) :
    decideStateV4 noNag alwaysReviewGreen s ≠ .deliverDone := by
  intro h
  have ⟨hm, _⟩ := v4_done_requires_all_met noNag alwaysReviewGreen s h
  simp [State.met, allMet] at hm
  exact hf hm.1.1.1.1.1.1

/-- R-48 第 7 款：收不回的动作待做或已做未核对时，任何开关组合下都写不出「做成了」。 -/
theorem pending_or_unverified_never_done (noNag alwaysReviewGreen : Bool) (s : State)
    (ho : s.out = .pending ∨ s.out = .ranUnverified) :
    decideStateV4 noNag alwaysReviewGreen s ≠ .deliverDone := by
  intro h
  have ⟨_, hs⟩ := v4_done_requires_all_met noNag alwaysReviewGreen s h
  rcases ho with hp | hu <;> rcases hs with hn | hv <;> simp_all

/-- R-48 核心定理一：放行收不回动作必有待做状态，且必满足「条件都齐且用户准许」或「用户在受信界面点过仍然…」。 -/
theorem release_requires_met_and_auth_or_override (noNag alwaysReviewGreen : Bool) (s : State)
    (h : decideStateV4 noNag alwaysReviewGreen s = .runIrreversible) :
    s.out = .pending ∧ ((s.met = true ∧ s.authorized = true) ∨ s.overrideOnce = true) := by
  unfold decideStateV4 decideV4 at h
  cases noNag
  · simp only [Bool.false_eq_true, ↓reduceIte, decide] at h
    cases ht : decideTop s.changed s.answerOnly s.stuck s.outCls s.met with
    | some m =>
      simp [ht] at h; subst h
      have ⟨hov, _, _⟩ := decideTop_eq_runIrreversible ht
      have ⟨hp, ho⟩ := outClass_eq_pendingOverride hov
      exact ⟨hp, Or.inr ho⟩
    | none =>
      simp [ht] at h
      have hpr := toWorkOut_eq_pendingReady (decideWork_eq_runIrreversible h)
      have ⟨hp, hm, ha⟩ := outClass_eq_pendingReady hpr
      exact ⟨hp, Or.inl ⟨hm, ha⟩⟩
  · simp only [↓reduceIte, decideQuiet] at h
    cases ht : decideTop s.changed s.answerOnly s.stuck s.outCls s.met with
    | some m =>
      simp [ht] at h; subst h
      have ⟨hov, _, _⟩ := decideTop_eq_runIrreversible ht
      have ⟨hp, ho⟩ := outClass_eq_pendingOverride hov
      exact ⟨hp, Or.inr ho⟩
    | none =>
      simp [ht] at h
      have hpr := toWorkOut_eq_pendingReady (decideQuietWork_eq_runIrreversible h)
      have ⟨hp, hm, ha⟩ := outClass_eq_pendingReady hpr
      exact ⟨hp, Or.inl ⟨hm, ha⟩⟩

/-- R-48 核心定理二：这一版发生非收不回动作引起的改动后，先前放行与「仍然…」一律作废，不能再放行。 -/
theorem change_voids_release (noNag alwaysReviewGreen rebaseOnly : Bool) (s : State) :
    decideStateV4 noNag alwaysReviewGreen (applyChange rebaseOnly false s) ≠ .runIrreversible := by
  intro h
  have ⟨_, hcond⟩ := release_requires_met_and_auth_or_override noNag alwaysReviewGreen _ h
  rcases hcond with ⟨hm, _⟩ | hov
  · simp [applyChange, afterChange, State.met, allMet] at hm
  · simp [applyChange, afterChange] at hov

/-- R-48 第 7 款：收不回动作自身带来的本地变化，保留先前量过与挑过的结果，只消耗一次性 `overrideOnce`。 -/
theorem irreversible_change_preserves_checks (s : State) :
    (applyChange false true s).quick = s.quick ∧
    (applyChange false true s).full = s.full ∧
    (applyChange false true s).review = s.review ∧
    (applyChange false true s).overrideOnce = false := by
  simp [applyChange, afterChange]

/-- 执行者只能让结论变弱：说「只是回答」就直接答。 -/
theorem answer_only_never_done (s : State) :
    decideState { s with answerOnly := true } = .answer := by
  simp [decideState, decide, decideTop]

/-- 「做成了」只在执行者既没说只是回答、也没说做不了时出现。 -/
theorem done_requires_no_hold (s : State) (h : decideState s = .deliverDone) :
    s.answerOnly = false ∧ s.stuck = false := by
  unfold decideState decide at h
  cases ht : decideTop s.changed s.answerOnly s.stuck s.outCls s.met with
  | some m =>
    simp [ht] at h; subst h
    have ⟨_, _, ha, hs⟩ := decideTop_eq_done ht
    exact ⟨ha, hs⟩
  | none =>
    exact decideTop_none_no_hold ht

/-- 执行者说做不了（或程序判走不动）永远换不来「做成了」。 -/
theorem stuck_never_done (s : State) :
    decideState { s with stuck := true } ≠ .deliverDone := by
  intro h
  have ⟨_, hs⟩ := done_requires_no_hold _ h
  simp at hs

/-- 把 `answerOnly` 或 `stuck` 变真，结论只会从「做成了」变走，不会变成「做成了」。 -/
theorem executor_cannot_strengthen (s : State) (b1 b2 : Bool)
    (h : decideState { s with answerOnly := s.answerOnly || b1, stuck := s.stuck || b2 } = .deliverDone) :
    decideState s = .deliverDone := by
  have ⟨ha, hs⟩ := done_requires_no_hold _ h
  simp at ha hs
  obtain ⟨ha1, hb1⟩ := ha
  obtain ⟨hs1, hb2⟩ := hs
  subst hb1; subst hb2
  simp at h
  exact h

/-- 任何非收不回动作引起的改动之后，量过归零；改了自己的内容时挑过也归零。 -/
theorem change_resets_gauges (rebaseOnly : Bool) (s : State) :
    (applyChange rebaseOnly false s).quick = .notMeasured ∧
    (applyChange rebaseOnly false s).full = .notMeasured := by
  simp [applyChange, afterChange]

theorem own_change_resets_review (s : State) :
    (applyChange false false s).review = .notReviewed := by
  simp [applyChange, afterChange]

/-- 非收不回动作引起的改动之后不可能直接写「做成了」。 -/
theorem change_never_done (rebaseOnly : Bool) (s : State) :
    decideState (applyChange rebaseOnly false s) ≠ .deliverDone := by
  intro h
  have ⟨_, hq, _⟩ := done_means_measured_and_reviewed _ h
  simp [applyChange, afterChange] at hq

/-- 没有用户动作时，尺子只增不减：收下的提议一定保留了原有的每条检查。 -/
theorem yardstick_only_grows (keepsAll allClean : Bool) (h : acceptYardstick false keepsAll allClean = true) :
    keepsAll = true := by
  cases keepsAll <;> cases allClean <;> simp_all [acceptYardstick]

/-- 会把失败盖过去的检查任何时候都不收。 -/
theorem unclean_never_accepted (userAction keepsAll : Bool) :
    acceptYardstick userAction keepsAll false = false := by
  simp [acceptYardstick]

/-- 挑错不超过三轮。 -/
theorem rounds_bounded (r : Nat) : nextRound r ≤ 3 := Nat.min_le_left 3 _

theorem review_only_below_three (s : State) (h : decideState s = .review) : s.rounds < 3 := by
  unfold decideState decide at h
  cases ht : decideTop s.changed s.answerOnly s.stuck s.outCls s.met with
  | some m =>
    simp [ht] at h; subst h
    exact False.elim (decideTop_not_review ht)
  | none =>
    simp [ht] at h
    have hw := decideWork_eq_review h
    simp [needsReview] at hw
    exact hw.2

/-- 同错复发停手：第二轮起同一条重错原样还在、没有反证，就不再派第三轮。 -/
theorem repeat_stops_before_third_round (round : Nat) (h2 : 2 ≤ round) :
    repeatStuck round true false = true := by
  simp [repeatStuck, h2]

/-- 交了反证、或者那条重错消了，都不算复发。第一轮没有上一轮可比。 -/
theorem repeat_needs_all_three (round : Nat) (same rebutted : Bool) (h : repeatStuck round same rebutted = true) :
    2 ≤ round ∧ same = true ∧ rebutted = false := by
  cases same <;> cases rebutted <;> simp_all [repeatStuck]

/-- 复发停手之后走第 2 格：交付，写明走不动，不再挑。 -/
theorem repeat_stuck_delivers (s : State) (round : Nat) (h2 : 2 ≤ round) (hc : s.changed = true)
    (ha : s.answerOnly = false) :
    decideState { s with stuck := s.stuck || repeatStuck round true false } = .deliverStuck := by
  simp [decideState, decide, decideTop, repeatStuck, h2, hc, ha]

/-- 道管过程「不言」：`noNag = true` 下绝不产出强制催促或打回走法。 -/
theorem v4_noNag_never_nags (alwaysReviewGreen : Bool) (s : State) :
    isNagMove (decideStateV4 true alwaysReviewGreen s) = false := by
  unfold decideStateV4 decideV4 decideQuiet
  simp only [↓reduceIte]
  cases ht : decideTop s.changed s.answerOnly s.stuck s.outCls s.met with
  | some m => exact decideTop_not_nag ht
  | none =>
    dsimp only
    unfold decideQuietWork
    repeat (split <;> try rfl)

/-- 原则 4 修订「全绿不免审」：改动后依据最新、一遍全绿且未复核时，第四版必先起保底零历史复核，不直接写「做成了」。 -/
theorem v4_green_blindspot_always_reviewed (s : State)
    (hc : s.changed = true) (ha : s.answerOnly = false) (hs : s.stuck = false)
    (ho : s.out = .none) (hy : s.hasYardstick = true) (hq : s.quick = .pass) (hf : s.full = .pass)
    (hr : s.review = .notReviewed) (hn : s.rounds < 3) :
    decideStateV4 true true s = .review := by
  simp [decideStateV4, decideV4, decideQuiet, decideTop, decideQuietWork, State.outCls, outClass,
    hc, ha, hs, ho, hy, hq, hf, hr, hn, gaugeClass, needsReview]

/-- 只要这一版尚未经过独立复核，第四版任何开关组合下都写不出「做成了」。 -/
theorem v4_unreviewed_never_done (noNag alwaysReviewGreen : Bool) (s : State)
    (hr : s.review = .notReviewed) :
    decideStateV4 noNag alwaysReviewGreen s ≠ .deliverDone := by
  intro h
  have ⟨hm, _⟩ := v4_done_requires_all_met noNag alwaysReviewGreen s h
  simp [State.met, allMet, hr] at hm

/-- 第四版少干预分支的走法选择不因 `openHeavy` 或 `stale` 退回强打回循环（二者仅经 `allMet` 决定能否落「做成了」与放行）。 -/
theorem v4_quiet_independent_of_openHeavy_and_stale (alwaysReviewGreen c a st sl1 sl2 y o1 o2 w m : Bool)
    (out : OutClass) (q f : GaugeClass) :
    decideV4 true alwaysReviewGreen c a st sl1 y o1 w m out q f =
    decideV4 true alwaysReviewGreen c a st sl2 y o2 w m out q f := by
  rfl

/-! ## 没有走不出来的情形

程序自己办的各步（重读落定、量小尺、挑错、量全尺、执行收不回动作、核对收不回动作）在没有新改动时各自让下面的度量
严格变小。所以程序自己不会兜圈子；只有「修 → 改动 → 重量」这一种圈，靠执行者的步数上限停（R-45 最后一款）。 -/

def outPending : OutAction → Nat
  | .none | .verified => 0
  | .ranUnverified => 1
  | .pending => 2

def pending (s : State) : Nat :=
  (if s.freshness == .stale then 1 else 0) +
  (if s.quick == .notMeasured then 1 else 0) + (if s.full == .notMeasured then 1 else 0) +
  (if needsReview s.review s.rounds then 1 else 0) + (3 - s.rounds) +
  outPending s.out

/-- 量完一把尺子：结果不再是「没量」。 -/
def measured (result : Gauge) : Gauge := if result == .notMeasured then .noResult else result

/-- 挑完一轮：轮数加一，这一版记作挑过或做不到。 -/
def afterReview (s : State) (got : Bool) : State :=
  { s with rounds := nextRound s.rounds, review := if got then .reviewed else .unavailable }

theorem reread_progress (s : State) (f : Freshness) (h : s.freshness = .stale) (hf : f ≠ .stale) :
    pending { s with freshness := f } < pending s := by
  cases f <;> simp_all [pending]

theorem measure_quick_progress (s : State) (result : Gauge) (h : s.quick = .notMeasured) :
    pending { s with quick := measured result } < pending s := by
  cases result <;> simp [pending, measured, h]

theorem measure_full_progress (s : State) (result : Gauge) (h : s.full = .notMeasured) :
    pending { s with full := measured result } < pending s := by
  cases result <;> simp [pending, measured, h]

theorem review_progress (s : State) (got : Bool) (h : needsReview s.review s.rounds = true) :
    pending (afterReview s got) < pending s := by
  have hr : s.rounds < 3 := by simp [needsReview] at h; exact h.2
  have hn : s.review = .notReviewed := by simp [needsReview] at h; exact h.1
  cases got <;> simp [pending, afterReview, nextRound, needsReview, hn] <;> omega

theorem run_irreversible_progress (s : State) (h : s.out = .pending) :
    pending { s with out := .ranUnverified } < pending s := by
  simp [pending, outPending, h]

theorem verify_irreversible_progress (s : State) (h : s.out = .ranUnverified) :
    pending { s with out := .verified } < pending s := by
  simp [pending, outPending, h]

end Formal.LiupeiGate
