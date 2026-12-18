/-
# novel-direction-mix-seed：混搭选向下卷纲种子、契约核心承诺与人物设定的主角姓名一致性
（#1119 种子；#1125 核心承诺）

## 对应 C# 源
- `src/Longe.Novel.Production.Local/NovelProtagonistName.cs`
  - `TryExtract`：从候选的 `protagonist` 文本里取第一个分隔符之前的片段当姓名；为空、
    超过 8 字或含数字时视为提取失败（返回 `Option.none` 的对位）。
  - `ReplaceInChapters`：按 ordinal 把种子章纲里的 base 姓名替换成被采用主角的姓名；
    任一侧为空或两者相同时**原样返回入参**。
- `src/Longe.Novel.Production.Local/NovelPlanningService.cs`
  - `DecideDirectionAsync`：`isMixedProtagonist`（`protagonistFrom` 解析出的候选 ≠ base 候选）、
    `trialChapters`（默认 `baseConcept.FirstThreeChapters`）、`corePromise`
    （`clause-core-promise` 的正文 `故事承诺：…`）、`mixSeedNote`（待决项文字）、
    `clause-mix-seed-provenance`（`ContractClauseKind.PendingDecision`）。
  - `#1119` 修复前（`origin/main` 918b4bae9）的规则：`trialChapters = baseConcept?.FirstThreeChapters`，
    契约从不因混搭写待决项——冲突只能等章纲逐章自报 `directionImpact=major`。
  - `#1125` 修复前（`origin/main` 6fc80a122，即 #1119 落地后）的规则：种子做了姓名替换，
    但硬约束仍是 `$"故事承诺：{baseConcept.StoryPromise}"`——**逐字沿用 base 候选的故事承诺**，
    里面写着 base 主角的姓名。于是硬约束写一个主角、种子与人物小传写另一个主角，
    各章取舍不一致（真实试写第 1、3、4 章按硬约束写成 base 主角，第 2 章按小传写成
    被采用的主角）。

## 建模
种子章纲与核心承诺都抽象成 `Segment` 序列：`lit` 是普通文本（章节事件/承诺措辞），
`name n` 是一处姓名出现。`rewrite` 只在姓名片段上做替换，文字片段不动，
因此“只换姓名、不改写事件/承诺措辞”是可证的。姓名提取抽象成 `Option String`
（`none` = 提取失败；分隔符表与长度上限由 C# 与单测覆盖）。

`decideLegacy` 是修复前的真实规则（不论是否混搭都原样搬种子与核心承诺、契约里只有固定的
方向关卡），`decideFixed` 是修复后的规则（混搭且两侧都取到姓名才对**种子**做替换；核心承诺
另按 `shouldRenamePromise` 判据替换——base 候选自己的章纲确实把这个片段当姓名用过、且承诺
文本里出现了它；混搭一律写待决项；非混搭逐字不变）。

`shouldRenamePromise` 对位 C# 的 `seedUsesName ∧ corePromise.Contains(baseName)`：姓名提取是
启发式的（`观测员，刚上岛……` 会被提取成「观测员」），所以硬约束不能无条件跟着替换，
否则会把「观测员许汐……」改成「姚舟许汐……」。同名、提取失败、判据不成立时承诺原样保留。

`decideLegacy` 对应 #1119 的修复前；`decideBeforeCorePromise` 对应 #1125 的修复前
（种子已替换、核心承诺原样），它给 #1125 的反例，`decideFixed` 是两条修复的合并结果。

## 抽象掉的东西
- 真实字符串（ordinal 替换、Markdown 渲染）与文档提交/指纹；`lit` 只记“这段不是姓名”。
- 其它契约条款（硬约束/软偏好/来源标注）；只保留“有没有待决项”这一可判定位。
- 同一姓名子串出现在别的角色名字里（C# 会一起替换）——模型按“姓名占位”区分，不建模子串。
- 核心承诺只建模“一个 Segment 序列”；`故事承诺：` 前缀与条款 id/来源由 C# 单测覆盖。
-/

namespace LongeFormal.Novel.DirectionSeed

/-- 章纲种子/核心承诺里的一个片段：普通文本或一处姓名出现。 -/
inductive Segment where
  /-- 普通文本（章节事件/承诺措辞，不被替换）。 -/
  | lit (text : String)
  /-- 一处姓名出现。 -/
  | name (who : String)
  deriving DecidableEq, Repr

/-- 契约条款种类里与本模块相关的可判定位（只区分“是不是待决项”）。 -/
inductive ClauseKind where
  | hardConstraint
  | softPreference
  | freeFill
  | directionGate
  | pendingDecision
  | acceptStyleSample
  | rejectStyleSample
  deriving DecidableEq, Repr

/-- 选向结果的最小面：卷纲种子 + 契约核心承诺 + 契约里出现的条款种类。 -/
structure Outcome where
  /-- 写进 `volume-outline` 的章节种子（`trial-ch1` 块的正文）。 -/
  seed : List Segment
  /-- 契约硬约束 `clause-core-promise` 的正文（`故事承诺：…`）。 -/
  promise : List Segment
  /-- 契约条款种类。 -/
  clauses : List ClauseKind
  deriving DecidableEq, Repr

/-- 单片段替换：文字不动，姓名片段命中 `baseName` 时换成 `adoptedName`。 -/
def mapName (baseName adoptedName : String) : Segment → Segment
  | .lit text => .lit text
  | .name who => .name (if who = baseName then adoptedName else who)

/-- 整份种子/承诺的替换（顺序与片段数不变）。 -/
def rewrite (baseName adoptedName : String) (seed : List Segment) : List Segment :=
  seed.map (mapName baseName adoptedName)

/-- 修复前（`origin/main` 918b4bae9）的真实规则：混搭与否都原样搬 base 候选的
`firstThreeChapters` 与 `StoryPromise`，契约里只有固定的方向关卡，没有待决项。 -/
def decideLegacy (_mixed : Bool) (seed promise : List Segment) : Outcome :=
  { seed := seed, promise := promise, clauses := [.directionGate] }

/-- #1125 的修复前（`origin/main` 6fc80a122）真实规则：#1119 已让种子做姓名替换，
核心承诺仍逐字沿用 base 候选的故事承诺——同一次混搭里两个主角名字并存。 -/
def decideBeforeCorePromise (mixed : Bool) (base adopted : Option String)
    (seed promise : List Segment) : Outcome :=
  if mixed then
    match base, adopted with
    | some baseName, some adoptedName =>
        { seed := rewrite baseName adoptedName seed, promise := promise,
          clauses := [.directionGate, .pendingDecision] }
    | _, _ => { seed := seed, promise := promise, clauses := [.directionGate, .pendingDecision] }
  else
    { seed := seed, promise := promise, clauses := [.directionGate] }

/-- 核心承诺的替换判据：base 候选自己的章纲确实把这个片段当姓名用过
（否则它可能只是“观测员”这类职业词，改硬约束反而把契约改坏），且承诺文本里出现了这个名字。
对位 C# 的 `seedUsesName ∧ corePromise.Contains(baseName)`。 -/
def shouldRenamePromise (baseName : String) (seed promise : List Segment) : Bool :=
  decide (Segment.name baseName ∈ seed) && decide (Segment.name baseName ∈ promise)

/-- 修复后的规则（#1119 + #1125）：混搭时（两侧都取到姓名才替换）种子做姓名替换；
核心承诺按 `shouldRenamePromise` 的同一判据替换（同名或判据不成立时原样保留），
并且**一律**记录待决项；非混搭时与修复前逐字一致。 -/
def decideFixed (mixed : Bool) (base adopted : Option String)
    (seed promise : List Segment) : Outcome :=
  if mixed then
    match base, adopted with
    | some baseName, some adoptedName =>
        if baseName = adoptedName then
          { seed := seed, promise := promise, clauses := [.directionGate, .pendingDecision] }
        else
          { seed := rewrite baseName adoptedName seed,
            promise := if shouldRenamePromise baseName seed promise then
                rewrite baseName adoptedName promise
              else promise,
            clauses := [.directionGate, .pendingDecision] }
    | _, _ => { seed := seed, promise := promise, clauses := [.directionGate, .pendingDecision] }
  else
    { seed := seed, promise := promise, clauses := [.directionGate] }

/-- 片段序列里的文字片段（按顺序），用来证明事件文本/承诺措辞不被改写。 -/
def lits : List Segment → List String
  | [] => []
  | .lit text :: rest => text :: lits rest
  | .name _ :: rest => lits rest

/-- 复现 #1119 的最小种子：第一章写 base 候选的主角“许汐”。
    本条与下面四个反例的句子和人名都是手写的合成文字，不用那次试跑的原文（#144）。 -/
def counterexampleSeed : List Segment :=
  [.lit "第一章：", .name "许汐", .lit "登上补给船，去岛上的气象站接班。"]

/-- 复现 #1125 的最小种子：候选 1（《雾号》）的主角“沈汀”。 -/
def counterexampleSeed1125 : List Segment :=
  [.lit "第一章：", .name "沈汀", .lit "夜里独自守站，发现风向标卡住了。"]

/-- 复现 #1125 的最小核心承诺：硬约束里也写着 base 候选的主角“沈汀”。 -/
def counterexamplePromise : List Segment :=
  [.lit "故事承诺：台风季里，", .name "沈汀", .lit "要一个人守住岛上的气象站。"]

/-- 复现“职业词被当姓名”的最小种子：base 候选的章纲用的是真名“许汐”，不是职业词。 -/
def roleWordSeed : List Segment :=
  [.lit "第一章：", .name "许汐", .lit "登上补给船，去岛上的气象站接班。"]

/-- 复现“职业词被当姓名”的最小核心承诺：文本里写的是“观测员”（C# 会把它提取成姓名）。 -/
def roleWordPromise : List Segment :=
  [.lit "故事承诺：观测员守完这个台风季，才能坐补给船回家。"]

-- 修复前反例（`#eval` 直读）：混搭选向后种子仍只认 base 主角，且契约没有待决项。
#eval (decideLegacy true counterexampleSeed counterexamplePromise).seed
#eval (decideLegacy true counterexampleSeed counterexamplePromise).clauses

-- #1125 修复前反例：种子已替换成“唐澈”，核心承诺仍写 base 主角“沈汀”。
#eval (decideBeforeCorePromise true (some "沈汀") (some "唐澈")
  counterexampleSeed1125 counterexamplePromise).seed
#eval (decideBeforeCorePromise true (some "沈汀") (some "唐澈")
  counterexampleSeed1125 counterexamplePromise).promise

-- #1125 修复后：种子与核心承诺两处都是被采用的主角“唐澈”。
#eval (decideFixed true (some "沈汀") (some "唐澈")
  counterexampleSeed1125 counterexamplePromise).promise

/-- 修复前反例的形式化陈述：混搭选向（采用“姚舟”）下，种子里只有 base 主角“许汐”，
“姚舟”不出现，契约也不含待决项——这正是真实试写里章纲自报 `directionImpact=major` 的来源。 -/
theorem legacy_mixed_seed_knows_only_base_name :
    Segment.name "许汐" ∈ (decideLegacy true counterexampleSeed counterexamplePromise).seed ∧
    Segment.name "姚舟" ∉ (decideLegacy true counterexampleSeed counterexamplePromise).seed ∧
    ClauseKind.pendingDecision ∉
      (decideLegacy true counterexampleSeed counterexamplePromise).clauses := by
  decide

/-- #1125 修复前反例的形式化陈述（按 `origin/main` 6fc80a122 的真实规则）：混搭采用“唐澈”后，
种子已不再写 base 主角，但硬约束的核心承诺仍写“沈汀”、不写“唐澈”——
同一份契约里两个主角名字并存，正是真实试写里第 1、3、4 章写 base 主角、第 2 章写被采用主角的来源。 -/
theorem before_core_promise_keeps_base_name :
    Segment.name "沈汀" ∈
      (decideBeforeCorePromise true (some "沈汀") (some "唐澈")
        counterexampleSeed1125 counterexamplePromise).promise ∧
    Segment.name "唐澈" ∉
      (decideBeforeCorePromise true (some "沈汀") (some "唐澈")
        counterexampleSeed1125 counterexamplePromise).promise ∧
    Segment.name "沈汀" ∉
      (decideBeforeCorePromise true (some "沈汀") (some "唐澈")
        counterexampleSeed1125 counterexamplePromise).seed := by
  decide

/-- 修复后同一条选向：种子不再残留 base 姓名，被采用姓名出现，契约含待决项。 -/
theorem fixed_mixed_seed_follows_adopted_protagonist :
    Segment.name "许汐" ∉
      (decideFixed true (some "许汐") (some "姚舟") counterexampleSeed counterexamplePromise).seed ∧
    Segment.name "姚舟" ∈
      (decideFixed true (some "许汐") (some "姚舟") counterexampleSeed counterexamplePromise).seed ∧
    ClauseKind.pendingDecision ∈
      (decideFixed true (some "许汐") (some "姚舟") counterexampleSeed counterexamplePromise).clauses := by
  decide

/-- #1125 修复后同一条选向：硬约束的核心承诺也不再写 base 主角，改写成被采用主角。 -/
theorem fixed_mixed_core_promise_follows_adopted_protagonist :
    Segment.name "沈汀" ∉
      (decideFixed true (some "沈汀") (some "唐澈")
        counterexampleSeed1125 counterexamplePromise).promise ∧
    Segment.name "唐澈" ∈
      (decideFixed true (some "沈汀") (some "唐澈")
        counterexampleSeed1125 counterexamplePromise).promise ∧
    Segment.name "唐澈" ∈
      (decideFixed true (some "沈汀") (some "唐澈")
        counterexampleSeed1125 counterexamplePromise).seed := by
  decide

/-- 姓名片段相等即构造子相等（唯一构造子的单参构造器）。 -/
theorem name_ne_name {a b : String} (h : a ≠ b) : Segment.name a ≠ Segment.name b := by
  intro hEq
  exact h (Segment.name.inj hEq)

/-- 替换后的姓名片段不会等于被替换的姓名（`baseName ≠ adoptedName`）。 -/
theorem mapName_not_base (baseName adoptedName : String) (hNe : baseName ≠ adoptedName) (seg : Segment) :
    mapName baseName adoptedName seg ≠ Segment.name baseName := by
  cases seg with
  | lit text => simp [mapName]
  | name who =>
      by_cases hWho : who = baseName
      · simp only [mapName, hWho, ite_true]
        intro hEq
        exact hNe (Segment.name.inj hEq).symm
      · simp [mapName, hWho]

/-- 回归定理：混搭且两侧都取到姓名时，种子里不再残留 base 候选的主角姓名。 -/
theorem rewrite_no_base_name (baseName adoptedName : String) (hNe : baseName ≠ adoptedName)
    (seed : List Segment) :
    ∀ seg ∈ rewrite baseName adoptedName seed, seg ≠ Segment.name baseName := by
  intro seg hMem
  obtain ⟨orig, _hOrig, hSeg⟩ := List.mem_map.mp hMem
  rw [← hSeg]
  exact mapName_not_base baseName adoptedName hNe orig

/-- 回归定理：替换不改写章节事件——文字片段序列逐字不变。 -/
theorem rewrite_keeps_literals (baseName adoptedName : String) (seed : List Segment) :
    lits (rewrite baseName adoptedName seed) = lits seed := by
  induction seed with
  | nil => rfl
  | cons head rest ih =>
      cases head with
      | lit text =>
          show text :: lits (rewrite baseName adoptedName rest) = text :: lits rest
          rw [ih]
      | name who =>
          show lits (rewrite baseName adoptedName rest) = lits rest
          rw [ih]

/-- 回归定理：被替换的姓名一定以被采用姓名出现在结果里（种子确实写了主角姓名时）。 -/
theorem rewrite_maps_base_to_adopted (baseName adoptedName : String) (seed : List Segment)
    (h : Segment.name baseName ∈ seed) : Segment.name adoptedName ∈ rewrite baseName adoptedName seed := by
  exact List.mem_map.mpr ⟨Segment.name baseName, h, by simp [mapName]⟩

/-- 回归定理：若种子里只有 base 主角一个名字，则替换后种子里所有姓名片段都等于人物设定姓名
（验收要求的那条性质的完整形式）。 -/
theorem rewrite_single_protagonist_consistent (baseName adoptedName : String) (seed : List Segment)
    (hOnly : ∀ seg ∈ seed, ∀ who, seg = Segment.name who → who = baseName) :
    ∀ seg ∈ rewrite baseName adoptedName seed, ∀ who, seg = Segment.name who → who = adoptedName := by
  intro seg hMem who hSeg
  obtain ⟨orig, hOrig, hMap⟩ := List.mem_map.mp hMem
  cases orig with
  | lit text =>
      rw [mapName] at hMap
      rw [← hMap] at hSeg
      exact absurd hSeg (by simp)
  | name other =>
      have hOther : other = baseName := hOnly (Segment.name other) hOrig other rfl
      have hEq : Segment.name (if other = baseName then adoptedName else other) = Segment.name who := by
        rw [← hSeg, ← hMap]
        rfl
      have hValue : (if other = baseName then adoptedName else other) = who := Segment.name.inj hEq
      rw [hOther] at hValue
      have hIte : (if baseName = baseName then adoptedName else baseName) = adoptedName := by simp
      rw [hIte] at hValue
      exact hValue.symm

/-- 同名候选（`baseName = adoptedName`）时替换是恒等的：契约里仍写待决项，但种子不被改写。 -/
theorem rewrite_same_name_identity (who : String) (seed : List Segment) :
    rewrite who who seed = seed := by
  induction seed with
  | nil => rfl
  | cons head rest ih =>
      cases head with
      | lit text =>
          show Segment.lit text :: rewrite who who rest = Segment.lit text :: rest
          rw [ih]
      | name other =>
          have hHead : Segment.name (if other = who then who else other) = Segment.name other := by
            by_cases hSame : other = who
            · simp [hSame]
            · simp [hSame]
          show Segment.name (if other = who then who else other) :: rewrite who who rest
              = Segment.name other :: rest
          rw [hHead, ih]

/-- 同名分支：`decideFixed` 不替换（无字可换），种子与承诺原文照旧。 -/
theorem decide_fixed_same_name (who : String) (seed promise : List Segment) :
    decideFixed true (some who) (some who) seed promise
      = { seed := seed, promise := promise, clauses := [.directionGate, .pendingDecision] } := by
  simp [decideFixed]

/-- 异名分支：种子做替换，承诺按 `shouldRenamePromise` 判据决定替换或保留。 -/
theorem decide_fixed_renamed (baseName adoptedName : String) (hNe : baseName ≠ adoptedName)
    (seed promise : List Segment) :
    decideFixed true (some baseName) (some adoptedName) seed promise
      = { seed := rewrite baseName adoptedName seed,
          promise := if shouldRenamePromise baseName seed promise then
              rewrite baseName adoptedName promise
            else promise,
          clauses := [.directionGate, .pendingDecision] } := by
  simp [decideFixed, hNe]

/-- 判据为真时承诺做替换。 -/
theorem fixed_promise_renamed_of_guard (baseName adoptedName : String)
    (hNe : baseName ≠ adoptedName) (seed promise : List Segment)
    (hGuard : shouldRenamePromise baseName seed promise = true) :
    (decideFixed true (some baseName) (some adoptedName) seed promise).promise
      = rewrite baseName adoptedName promise := by
  rw [decide_fixed_renamed baseName adoptedName hNe]
  simp [hGuard]

/-- 判据为假时承诺原样保留（同名、职业词误提取、承诺里没有该姓名都走这里）。 -/
theorem fixed_promise_kept_of_no_guard (baseName adoptedName : String)
    (hNe : baseName ≠ adoptedName) (seed promise : List Segment)
    (hGuard : shouldRenamePromise baseName seed promise = false) :
    (decideFixed true (some baseName) (some adoptedName) seed promise).promise = promise := by
  rw [decide_fixed_renamed baseName adoptedName hNe]
  simp [hGuard]

/-- `&&` 结果为真时右侧分量为真（内核级小引理，避免依赖 Bool 库命名）。 -/
theorem and_right_of_eq_true {a b : Bool} (h : (a && b) = true) : b = true := by
  cases b with
  | false => simp at h
  | true => rfl

/-- 判据为真说明 base 姓名确实出现在承诺里（`&&` 的第二个合取项）。 -/
theorem guard_implies_promise_mem (baseName : String) (seed promise : List Segment)
    (hGuard : shouldRenamePromise baseName seed promise = true) :
    Segment.name baseName ∈ promise := by
  unfold shouldRenamePromise at hGuard
  exact of_decide_eq_true (and_right_of_eq_true hGuard)

/-- 回归定理：两个候选的主角同名时，种子逐字保持（没有可冲突的姓名），契约仍写待决项。 -/
theorem fixed_same_name_keeps_seed (who : String) (seed promise : List Segment) :
    (decideFixed true (some who) (some who) seed promise).seed = seed := by
  rw [decide_fixed_same_name]

/-- #1125 回归定理：两个候选的主角同名时核心承诺也逐字保持（输出与修复前一致）。 -/
theorem fixed_same_name_keeps_promise (who : String) (seed promise : List Segment) :
    (decideFixed true (some who) (some who) seed promise).promise = promise := by
  rw [decide_fixed_same_name]

/-- 回归定理：混搭且两侧都取到姓名、且姓名不同时，`volume-outline` 种子里的姓名与人物设定一致。 -/
theorem fixed_mixed_removes_base_name (baseName adoptedName : String) (hNe : baseName ≠ adoptedName)
    (seed promise : List Segment) :
    ∀ seg ∈ (decideFixed true (some baseName) (some adoptedName) seed promise).seed,
      seg ≠ Segment.name baseName := by
  intro seg hMem
  rw [decide_fixed_renamed baseName adoptedName hNe] at hMem
  exact rewrite_no_base_name baseName adoptedName hNe seed seg hMem

/-- #1125 回归定理（任意输入）：混搭异名、且替换判据成立时，契约核心承诺里不再残留 base 姓名。 -/
theorem fixed_mixed_core_promise_removes_base_name (baseName adoptedName : String)
    (hNe : baseName ≠ adoptedName) (seed promise : List Segment)
    (hGuard : shouldRenamePromise baseName seed promise = true) :
    ∀ seg ∈ (decideFixed true (some baseName) (some adoptedName) seed promise).promise,
      seg ≠ Segment.name baseName := by
  intro seg hMem
  rw [fixed_promise_renamed_of_guard baseName adoptedName hNe seed promise hGuard] at hMem
  exact rewrite_no_base_name baseName adoptedName hNe promise seg hMem

/-- #1125 回归定理（任意输入）：混搭异名时，核心承诺的措辞（非姓名文本）逐字不变——
无论判据是否成立、是否替换，都只可能换姓名，不改写承诺本身。 -/
theorem fixed_mixed_core_promise_keeps_literals (baseName adoptedName : String)
    (hNe : baseName ≠ adoptedName) (seed promise : List Segment) :
    lits ((decideFixed true (some baseName) (some adoptedName) seed promise).promise)
      = lits promise := by
  cases hGuard : shouldRenamePromise baseName seed promise with
  | true =>
      rw [fixed_promise_renamed_of_guard baseName adoptedName hNe seed promise hGuard]
      exact rewrite_keeps_literals baseName adoptedName promise
  | false =>
      rw [fixed_promise_kept_of_no_guard baseName adoptedName hNe seed promise hGuard]

/-- #1125 回归定理（任意输入）：混搭异名且判据成立时，核心承诺里的 base 姓名确实以被采用姓名出现。 -/
theorem fixed_mixed_core_promise_maps_base_to_adopted (baseName adoptedName : String)
    (hNe : baseName ≠ adoptedName) (seed promise : List Segment)
    (hGuard : shouldRenamePromise baseName seed promise = true) :
    Segment.name adoptedName ∈
      (decideFixed true (some baseName) (some adoptedName) seed promise).promise := by
  rw [fixed_promise_renamed_of_guard baseName adoptedName hNe seed promise hGuard]
  exact rewrite_maps_base_to_adopted baseName adoptedName promise
    (guard_implies_promise_mem baseName seed promise hGuard)

/-- #1125 回归定理（具体反例）：职业词被当姓名、base 候选的章纲并没有把它当姓名用时，
判据不成立，硬约束的核心承诺逐字保留（不会被替换成“被采用主角名 + 原职业词”那种坏文本）。 -/
theorem fixed_role_word_extraction_keeps_promise :
    (decideFixed true (some "观测员") (some "唐澈") roleWordSeed roleWordPromise).promise
      = roleWordPromise := by
  decide

/-- 回归定理：混搭（含提取失败）时契约**一定**有待决项，作者不必等章纲逐章重新发现。 -/
theorem fixed_mixed_records_pending_decision (base adopted : Option String)
    (seed promise : List Segment) :
    ClauseKind.pendingDecision ∈ (decideFixed true base adopted seed promise).clauses := by
  cases base with
  | none =>
      cases adopted <;> simp [decideFixed]
  | some baseName =>
      cases adopted with
      | none => simp [decideFixed]
      | some adoptedName =>
          by_cases hSame : baseName = adoptedName
          · simp [decideFixed, hSame]
          · cases hGuard : shouldRenamePromise baseName seed promise <;>
              simp [decideFixed, hSame, hGuard]

/-- 回归定理：姓名提取失败时种子原样保留（不猜姓名），但待决项照写。 -/
theorem fixed_extraction_failure_keeps_seed (baseName : String) (seed promise : List Segment) :
    (decideFixed true (some baseName) none seed promise).seed = seed := by
  simp [decideFixed]

/-- #1125 回归定理：姓名提取失败时核心承诺也原样保留（不猜姓名）。 -/
theorem fixed_extraction_failure_keeps_promise (baseName : String) (seed promise : List Segment) :
    (decideFixed true (some baseName) none seed promise).promise = promise := by
  simp [decideFixed]

/-- 回归定理：非混搭时输出与修复前逐字一致——种子与核心承诺不变，契约里也没有待决项。 -/
theorem fixed_nonmixed_unchanged (base adopted : Option String) (seed promise : List Segment) :
    decideFixed false base adopted seed promise = decideLegacy false seed promise := by
  simp [decideFixed, decideLegacy]

/-- 分歧定理：修复前（#1125 未修）与修复后的规则只在“混搭 ∧ 两侧都取到姓名 ∧ 异名”时
产出不同的核心承诺——其余分支的输出完全相同，因此非混搭/同名/提取失败的输出逐字不变。 -/
theorem before_and_fixed_promise_agree_outside_rename (mixed : Bool) (base adopted : Option String)
    (seed promise : List Segment)
    (hNot : ¬ (mixed = true ∧ ∃ b a, base = some b ∧ adopted = some a ∧ b ≠ a)) :
    (decideBeforeCorePromise mixed base adopted seed promise).promise
      = (decideFixed mixed base adopted seed promise).promise := by
  cases mixed with
  | false => simp [decideBeforeCorePromise, decideFixed]
  | true =>
      cases base with
      | none =>
          cases adopted <;> simp [decideBeforeCorePromise, decideFixed]
      | some baseName =>
          cases adopted with
          | none => simp [decideBeforeCorePromise, decideFixed]
          | some adoptedName =>
              by_cases hEq : baseName = adoptedName
              · rw [hEq]
                simp [decideBeforeCorePromise, decideFixed, rewrite_same_name_identity]
              · exact absurd ⟨rfl, baseName, adoptedName, rfl, rfl, hEq⟩ hNot

end LongeFormal.Novel.DirectionSeed
