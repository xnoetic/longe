/-
Workbench R-45 to R-47, D-98, #418. 六辔 Agent 第 1 步的定局表、尺子、挑错轮数与同错复发停手。

实现到模型的映射表

| 实现（`runtime/workbench/Longe.Agent/LiupeiGate.cs`） | 模型 |
| --- | --- |
| `LiupeiGateDecisions.AllMet` | `allMet` |
| `LiupeiGateDecisions.Decide` | `decide` |
| `LiupeiGateDecisions.DecideV4` | `decideV4` / `decideQuiet` |
| `LiupeiGateDecisions.AfterChange` | `afterChange` |
| `LiupeiGateDecisions.AcceptYardstick` | `acceptYardstick` |
| `LiupeiGateDecisions.RepeatStuck` | `repeatStuck` |
| `LiupeiGateDecisions.NextRound` | `nextRound` |

方向前提

* 第 1 步不含定局表第 3 格（依据新不新）和第 11 格（收不回的动作放行）。用户要的收不回的动作一律不做，
  只能落到第 13 格，交付卡写明要用户自己做（设计总览 §8）。
* `changed`、`irreversible`、`answerOnly`、`stuck`、`hasYardstick`、`openHeavy` 和各把尺子的结果都由程序从
  会话账上取。执行者的话只能经 `hold_job` 让 `answerOnly` 或 `stuck` 变真，模型里没有「执行者说做完了」这一项。
* `stuck` 汇总四种走不动：同一走法提醒两次仍没照做、当前访问模式不让做、执行者说做不了、同一条重错连续两轮
  原样未消且没有反证（`repeatStuck`）。
* 锚点相同（文件、行区间或符号、类别摘要）由实现判定，模型只看判定结果；锚点算法由单元测试覆盖。
-/
namespace Formal.LiupeiGate

/-- 一把尺子在这一版上的结果。`noResult` 指跑了但没有结果（被拒、超时、断网、没有权限）。 -/
inductive Gauge where
  | notMeasured | pass | newFail | noResult
  deriving DecidableEq

/-- 这一版的挑错。`unavailable` 指派了但一条也没收上来。 -/
inductive Review where
  | notReviewed | reviewed | unavailable
  deriving DecidableEq

/-- 定局表给出的唯一走法。 -/
inductive Move where
  | answer          -- 第 1 格：直接答
  | deliverStuck    -- 第 2 格：交付，写明走不动
  | setYardstick    -- 第 4 格：定尺子
  | fixFinding      -- 第 5 格：改掉，或拿证据说明不改
  | measureQuick    -- 第 6 格
  | fixQuick        -- 第 7 格
  | review          -- 第 8 格：换人挑错
  | measureFull     -- 第 9 格
  | fixFull         -- 第 10 格
  | deliverDone     -- 第 12 格：交付，写「做成了」
  | deliverMissing  -- 第 13 格：交付，写明缺哪样
  deriving DecidableEq

/-- R-45「条件都齐」，第 1 步不查依据新不新。要用户亲自看、他还没点「看过了」的，不算齐。 -/
def allMet (quick full : Gauge) (review : Review) (openHeavy disputed mustLook : Bool) : Bool :=
  quick == .pass && full == .pass && review == .reviewed && !openHeavy && !disputed && !mustLook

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

/-- R-45 定局表（第 1 步）。从上往下，第一条对得上的就是唯一的走法。 -/
def decide (changed irreversible answerOnly stuck hasYardstick openHeavy wantsReview met : Bool)
    (quick full : GaugeClass) : Move :=
  if answerOnly || (!changed && !irreversible) then .answer
  else if stuck then .deliverStuck
  else if !hasYardstick then .setYardstick
  else if openHeavy then .fixFinding
  else if quick == .notMeasured then .measureQuick
  else if quick == .newFail then .fixQuick
  else if wantsReview then .review
  else if full == .notMeasured then .measureFull
  else if full == .newFail then .fixFull
  else if met && !irreversible then .deliverDone
  else .deliverMissing

/-- 账上的一版状态，`decideState` 把它接到 `decide`。 -/
structure State where
  changed : Bool
  irreversible : Bool
  answerOnly : Bool
  stuck : Bool
  hasYardstick : Bool
  openHeavy : Bool
  disputed : Bool
  mustLook : Bool
  quick : Gauge
  full : Gauge
  review : Review
  rounds : Nat

def State.met (s : State) : Bool := allMet s.quick s.full s.review s.openHeavy s.disputed s.mustLook

def decideState (s : State) : Move :=
  decide s.changed s.irreversible s.answerOnly s.stuck s.hasYardstick s.openHeavy
    (needsReview s.review s.rounds) s.met (gaugeClass s.quick) (gaugeClass s.full)

/-- R-45「一改就作废」。`rebaseOnly` 指只换了基底、这件活自己的改动一字没变：挑过仍算，量过不算。 -/
def afterChange (rebaseOnly : Bool) (_quick _full : Gauge) (review : Review) : Gauge × Gauge × Review :=
  (.notMeasured, .notMeasured, if rebaseOnly then review else .notReviewed)

def applyChange (rebaseOnly : Bool) (s : State) : State :=
  let (q, f, r) := afterChange rebaseOnly s.quick s.full s.review
  { s with changed := true, quick := q, full := f, review := r }

/-- R-46 第 2、3 款：没有用户动作时只能加；带 `||`、`;` 或后台运行的不收。 -/
def acceptYardstick (userAction keepsAll allClean : Bool) : Bool :=
  allClean && (userAction || keepsAll)

/-- R-47 第 5 款、#418：派出一轮挑错后轮数加一，至多三轮。 -/
def nextRound (rounds : Nat) : Nat := min 3 (rounds + 1)

/-- #418 同错复发停手：从第二轮起，上一轮的某条重错这一轮原样未消，执行者也没走 `settle_finding` 交反证。 -/
def repeatStuck (round : Nat) (sameHeavyStillThere rebutted : Bool) : Bool :=
  2 ≤ round && sameHeavyStillThere && !rebutted

/-! ## 性质 -/

/-- 写「做成了」必有条件都齐，且没有要做的收不回的动作。 -/
theorem done_requires_all_met (s : State) (h : decideState s = .deliverDone) :
    s.met = true ∧ s.irreversible = false := by
  unfold decideState decide at h
  split at h <;> try contradiction
  split at h <;> try contradiction
  split at h <;> try contradiction
  split at h <;> try contradiction
  split at h <;> try contradiction
  split at h <;> try contradiction
  split at h <;> try contradiction
  split at h <;> try contradiction
  split at h <;> try contradiction
  split at h
  · rename_i hm; simp at hm; exact hm
  · contradiction

/-- 写「做成了」时，两把尺子都过、这一版挑过、没有没了结的重错。 -/
theorem done_means_measured_and_reviewed (s : State) (h : decideState s = .deliverDone) :
    s.quick = .pass ∧ s.full = .pass ∧ s.review = .reviewed ∧ s.openHeavy = false := by
  have ⟨hm, _⟩ := done_requires_all_met s h
  simp [State.met, allMet] at hm
  exact ⟨hm.1.1.1.1.1, hm.1.1.1.1.2, hm.1.1.1.2, hm.1.1.2⟩

/-- 执行者只能让结论变弱：说「只是回答」就直接答。 -/
theorem answer_only_never_done (s : State) :
    decideState { s with answerOnly := true } = .answer := by
  simp [decideState, decide]

/-- 执行者说做不了（或程序判走不动）永远换不来「做成了」。 -/
theorem stuck_never_done (s : State) :
    decideState { s with stuck := true } ≠ .deliverDone := by
  simp only [decideState, decide]
  split <;> simp

/-- 「做成了」只在执行者既没说只是回答、也没说做不了时出现。 -/
theorem done_requires_no_hold (s : State) (h : decideState s = .deliverDone) :
    s.answerOnly = false ∧ s.stuck = false := by
  unfold decideState decide at h
  split at h
  · contradiction
  · rename_i h1
    split at h
    · contradiction
    · rename_i h2
      simp at h1 h2
      exact ⟨h1.1, h2⟩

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

/-- 要做的收不回的动作在第 1 步一律做不成「做成了」。 -/
theorem irreversible_never_done (s : State) :
    decideState { s with irreversible := true } ≠ .deliverDone := by
  intro h
  have ⟨_, hi⟩ := done_requires_all_met _ h
  simp at hi

/-- 任何改动之后量过归零，这一版改了自己的内容时挑过也归零。 -/
theorem change_resets_gauges (rebaseOnly : Bool) (s : State) :
    (applyChange rebaseOnly s).quick = .notMeasured ∧ (applyChange rebaseOnly s).full = .notMeasured := by
  simp [applyChange, afterChange]

theorem own_change_resets_review (s : State) :
    (applyChange false s).review = .notReviewed := by
  simp [applyChange, afterChange]

/-- 改动之后不可能直接写「做成了」。 -/
theorem change_never_done (rebaseOnly : Bool) (s : State) :
    decideState (applyChange rebaseOnly s) ≠ .deliverDone := by
  intro h
  have ⟨hq, _⟩ := done_means_measured_and_reviewed _ h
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
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h; contradiction
  split at h
  · rename_i hw; simp [needsReview] at hw; exact hw.2
  · split at h; contradiction
    split at h; contradiction
    split at h <;> contradiction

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
  simp [decideState, decide, repeatStuck, h2, hc, ha]

/-! ## 没有走不出来的情形

程序自己办的三种走法（量小尺、挑错、量全尺）在没有新改动时各自让下面的度量严格变小：
没量的尺子数，加上还能挑的轮数。所以程序自己不会兜圈子；只有「修 → 改动 → 重量」这一种圈，
靠执行者的步数上限停（R-45 最后一款）。 -/

def pending (s : State) : Nat :=
  (if s.quick == .notMeasured then 1 else 0) + (if s.full == .notMeasured then 1 else 0) +
  (if needsReview s.review s.rounds then 1 else 0) + (3 - s.rounds)

/-- 量完一把尺子：结果不再是「没量」。 -/
def measured (result : Gauge) : Gauge := if result == .notMeasured then .noResult else result

/-- 挑完一轮：轮数加一，这一版记作挑过或做不到。 -/
def afterReview (s : State) (got : Bool) : State :=
  { s with rounds := nextRound s.rounds, review := if got then .reviewed else .unavailable }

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

/-! ## 第四版扩展（#456、D-145）：道管过程、法管核账与「全绿不免审」 -/

/-- 会向执行者发催促提醒或强制打回的走法。第四版「不言」（`noNag = true`）绝不产出这些走法。 -/
def isNagMove : Move → Bool
  | .setYardstick | .fixFinding | .fixQuick | .fixFull => true
  | _ => false

/-- 第四版道家少干预分支（`noNag = true`）：程序不发强打回工单，只自办测量与保底复核，随后按账面如实交付。 -/
def decideQuiet (alwaysReviewGreen changed irreversible answerOnly stuck hasYardstick wantsReview met : Bool)
    (quick full : GaugeClass) : Move :=
  if answerOnly || (!changed && !irreversible) then .answer
  else if stuck then .deliverStuck
  else if !hasYardstick then .deliverMissing
  else if quick == .notMeasured then .measureQuick
  else if full == .notMeasured then .measureFull
  else if alwaysReviewGreen && wantsReview then .review
  else if met && !irreversible then .deliverDone
  else .deliverMissing

/-- 第四版带开关定局表：`noNag = false, alwaysReviewGreen = true` 时与第三版对照组 `decide` 逐点等价。 -/
def decideV4 (noNag alwaysReviewGreen : Bool)
    (changed irreversible answerOnly stuck hasYardstick openHeavy wantsReview met : Bool)
    (quick full : GaugeClass) : Move :=
  if noNag then
    decideQuiet alwaysReviewGreen changed irreversible answerOnly stuck hasYardstick wantsReview met quick full
  else
    decide changed irreversible answerOnly stuck hasYardstick openHeavy (alwaysReviewGreen && wantsReview) met quick full

def decideStateV4 (noNag alwaysReviewGreen : Bool) (s : State) : Move :=
  decideV4 noNag alwaysReviewGreen s.changed s.irreversible s.answerOnly s.stuck s.hasYardstick s.openHeavy
    (needsReview s.review s.rounds) s.met (gaugeClass s.quick) (gaugeClass s.full)

/-- 关闭第四版「不言」且保留复核时，与第三版对照组 `decideState` 逐点等价。 -/
theorem decideV4_control_eq_decide (s : State) :
    decideStateV4 false true s = decideState s := by
  simp [decideStateV4, decideV4, decideState]

/-- 道管过程「不言」：`noNag = true` 下绝不产出强制催促或打回走法。 -/
theorem v4_noNag_never_nags (alwaysReviewGreen : Bool) (s : State) :
    isNagMove (decideStateV4 true alwaysReviewGreen s) = false := by
  unfold decideStateV4 decideV4 decideQuiet
  simp only [↓reduceIte]
  repeat (split <;> try rfl)

/-- 法管核账不放松：无论开关如何，写「做成了」依然必有条件全齐且非收不回动作。 -/
theorem v4_done_requires_all_met (noNag alwaysReviewGreen : Bool) (s : State)
    (h : decideStateV4 noNag alwaysReviewGreen s = .deliverDone) :
    s.met = true ∧ s.irreversible = false := by
  cases noNag
  · unfold decideStateV4 decideV4 decide at h
    simp only [Bool.false_eq_true, ↓reduceIte] at h
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h
    · rename_i hm; simp at hm; exact hm
    · contradiction
  · unfold decideStateV4 decideV4 decideQuiet at h
    simp only [↓reduceIte] at h
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h <;> try contradiction
    split at h
    · rename_i hm; simp at hm; exact hm
    · contradiction

/-- 原则 4 修订「全绿不免审」：改动后一遍全绿且未复核时，第四版必先起保底零历史复核，不直接写「做成了」。 -/
theorem v4_green_blindspot_always_reviewed (s : State)
    (hc : s.changed = true) (ha : s.answerOnly = false) (hs : s.stuck = false)
    (hy : s.hasYardstick = true) (hq : s.quick = .pass) (hf : s.full = .pass)
    (hr : s.review = .notReviewed) (hn : s.rounds < 3) :
    decideStateV4 true true s = .review := by
  simp [decideStateV4, decideV4, decideQuiet, hc, ha, hs, hy, hq, hf, hr, hn, gaugeClass, needsReview]

/-- 只要这一版尚未经过独立复核，第四版任何开关组合下都写不出「做成了」。 -/
theorem v4_unreviewed_never_done (noNag alwaysReviewGreen : Bool) (s : State)
    (hr : s.review = .notReviewed) :
    decideStateV4 noNag alwaysReviewGreen s ≠ .deliverDone := by
  intro h
  have ⟨hm, _⟩ := v4_done_requires_all_met noNag alwaysReviewGreen s h
  simp [State.met, allMet, hr] at hm

/-- 收不回的动作在第四版任何开关组合下依然绝不落「做成了」（二柄 / 善闭）。 -/
theorem v4_irreversible_never_done (noNag alwaysReviewGreen : Bool) (s : State) :
    decideStateV4 noNag alwaysReviewGreen { s with irreversible := true } ≠ .deliverDone := by
  intro h
  have ⟨_, hi⟩ := v4_done_requires_all_met noNag alwaysReviewGreen _ h
  simp at hi

/-- 第四版少干预分支的走法选择不因 `openHeavy` 退回强打回循环（重错仅经 `allMet` 决定能否落「做成了」）。 -/
theorem v4_quiet_independent_of_openHeavy (alwaysReviewGreen c i a st y o1 o2 w m : Bool)
    (q f : GaugeClass) :
    decideV4 true alwaysReviewGreen c i a st y o1 w m q f =
    decideV4 true alwaysReviewGreen c i a st y o2 w m q f := by
  rfl

end Formal.LiupeiGate
