/-
# 小说批次：章节阅读边界推导、设定段头部与章节定位（#1126）

## 1. 对应的 C# 源文件与成员锚点
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - `DeriveSceneNodeId`：本章没有自己的结构节点（它要到起草提交 `CommitStepAsync` 才创建）时，
    取「已绑定第 K 章正文、K < N 的章节点里 K 最大者」作阅读边界；只有完全没有已绑定前序章节时
    才用位置回退（第 N 个章节点），且回退不得选中绑定到其他章号正文的节点。
  - `ChapterPositioning`：plan/draft 用户提示里的章节定位段（本次写第 N 章、总纲块 id、
    从第 N-1 章接续并且不重复前序内容；第 1 章没有前序章节）。
  - `CompilePackAsync`：显式 `batch.SceneNodeId` 优先，否则按章号推导。
- `extensions/longe-plugin-novel-context/NovelContextCompiler.cs`
  - `CompileAsync` 的设定段头部：``[设定 文档 r修订]`` → ``[设定 文档 r修订 · 块 id]``
    （未来计划后缀保留）。同一文档的多个块原本共用同一个头部。
  - 正文片段纳入规则：边界已知 ∧ 位置已知 ∧ 位置 ≤ 边界（与 `Novel/Context.lean` 的
    `storyExcerptAllowed` 同一口径）。

## 2. 建模假设
- 结构抽象成**每个阅读位置的绑定章号**（`List (Option Nat)`）：位置先后就是结构的阅读顺序
  （core 的冻结结构按 OrderKey 保存，与 `ReadingPosition` 同口径）；「合成 id 不在快照结构里」
  抽象成 `none`（`boundAt` 越界/未绑定都是 `none`）。
- 每个结构节点最多绑定一个章号；`some none` = 该位置未绑定（卷节点或还没绑定正文的章节点）。
- 已绑定章号沿阅读位置单调不减（真实结构按章号顺序追加，Upsert 只改绑定不改顺序）：
  `Monotone`。下面的可见性定理都以它为前提。
- 正文可见性只依赖「边界位置是否在结构内」与「该章正文节点的位置 ≤ 边界位置」；
  章节正文节点取第一个绑定到该章号的位置（对应编译器 `NodeOf` 的 `FirstOrDefault`）。
- 设定段头部建模为 `(文档 id, 修订, 块 id, 是否未来计划)` 四元组；渲染成字符串只是固定前后缀，
  因此四元组可区分 ⇔ 文本可区分。
- 章节定位建模为章号的函数：本次章号 + 接续章号（第 1 章为 `none`）。

## 3. 抽象掉了什么
- token 预算、断言安全集合、秘密/POV 过滤与文档读取（由 `Novel/Context.lean` 与运行期测试覆盖）；
  章纲目的 `AuthorPlanning` 允许把后章作为「尚未发生的计划」纳入，所以下面的「未来不可见」
  定理针对起草目的（`DraftScene`）。
- 渲染后的提示文本与上下文文本（只证结构化字段的单射性与可区分性）。
- durable 恢复、CAS 与并发（由 `Novel/ProductionBasic.lean` 与批次测试覆盖）。
-/

namespace LongeFormal.Novel.ChapterContinuity

-- ============================================================
-- 1. 领域词汇
-- ============================================================

/-- 快照结构：每个阅读位置绑定哪个章号（`some none` = 该位置未绑定章节正文）。 -/
abbrev Structure := List (Option Nat)

/-- 阅读位置 `i` 的绑定：`some (some k)` = 绑定第 k 章；`some none` = 未绑定；`none` = 越界。 -/
def boundAt (s : Structure) (i : Nat) : Option (Option Nat) := s[i]?

/-- 已绑定章号沿阅读位置单调不减（任意两个已绑定位置，靠后的章号不小）。 -/
def Monotone (s : Structure) : Prop :=
  ∀ i j a b, i < j → j < s.length →
    boundAt s i = some (some a) → boundAt s j = some (some b) → a ≤ b

/-- 前 `n` 个位置里**第一个**绑定到第 `k` 章的节点位置（对应 `NodeOf` 的 FirstOrDefault）。 -/
def firstBinding (s : Structure) (k : Nat) : Nat → Option Nat
  | 0 => none
  | n + 1 =>
    match firstBinding s k n with
    | some p => some p
    | none => if boundAt s n = some (some k) then some n else none

/-- 前 `n` 个位置里**最后一个**绑定到第 `k` 章的节点位置（同一 K 取结构里靠后的节点）。 -/
def lastBinding (s : Structure) (k : Nat) : Nat → Option Nat
  | 0 => none
  | n + 1 => if boundAt s n = some (some k) then some n else lastBinding s k n

/-- 前 `n` 个位置里「已绑定且章号 < chapter」的最大章号。 -/
def maxBelow (s : Structure) (chapter : Nat) : Nat → Option Nat
  | 0 => none
  | n + 1 =>
    let prev := maxBelow s chapter n
    match boundAt s n with
    | some (some k) =>
      if k < chapter then some (match prev with | some m => max m k | none => k) else prev
    | _ => prev

/-- 本章自己已有的结构节点位置。 -/
def ownPos (s : Structure) (chapter : Nat) : Option Nat := firstBinding s chapter s.length

/-- 已绑定前序章节里最大章号。 -/
def previousChapter (s : Structure) (chapter : Nat) : Option Nat := maxBelow s chapter s.length

/-- 最大前序章号对应的节点位置（同一 K 取结构里靠后的节点）。 -/
def previousPos (s : Structure) (chapter : Nat) : Option Nat :=
  match previousChapter s chapter with
  | some k => lastBinding s k s.length
  | none => none

/-- 位置回退：第 N 个章节点（结构只含章节点时即第 N 个位置，1 起算）。 -/
def positionalPos (s : Structure) (chapter : Nat) : Option Nat :=
  if 1 ≤ chapter ∧ chapter ≤ s.length then some (chapter - 1) else none

/-- 前 `n` 个位置都没有绑定任何章号正文（卷节点或还没绑定正文的章节点）。 -/
def prefixUnbound (s : Structure) : Nat → Bool
  | 0 => true
  | n + 1 => prefixUnbound s n && (boundAt s n = some none)

/-- 修复后的位置回退：只有前 N 个章节点全都未绑定章号正文时才采用第 N 个节点。 -/
def positionalFallbackFixed (s : Structure) (chapter : Nat) : Option Nat :=
  match positionalPos s chapter with
  | some p => if prefixUnbound s (p + 1) then some p else none
  | none => none

/-- 修复前：本章节点 → 位置回退 → 合成 id（`none` = 不在结构里）。 -/
def deriveLegacy (s : Structure) (chapter : Nat) : Option Nat :=
  match ownPos s chapter with
  | some p => some p
  | none => positionalPos s chapter

/-- 修复后：本章节点 → 最大已绑定前序章节节点 → 位置回退（不得绑定其他章号）→ 合成 id。 -/
def deriveFixed (s : Structure) (chapter : Nat) : Option Nat :=
  match ownPos s chapter with
  | some p => some p
  | none =>
    match previousPos s chapter with
    | some p => some p
    | none => positionalFallbackFixed s chapter

/-- 批次显式 `SceneNodeId` 优先，否则按章号推导（`batch.SceneNodeId ?? DeriveSceneNodeId`）。 -/
def sceneBoundary (s : Structure) (explicit : Option Nat) (chapter : Nat) : Option Nat :=
  match explicit with
  | some id => some id
  | none => deriveFixed s chapter

/-- 正文片段纳入：边界已知（位置在结构内）∧ 位置已知 ∧ 位置 ≤ 边界。 -/
def bodyVisible (s : Structure) (boundary : Option Nat) (k : Nat) : Bool :=
  match boundary with
  | none => false
  | some b =>
    if b < s.length then
      match firstBinding s k s.length with
      | some p => decide (p ≤ b)
      | none => false
    else false

-- ============================================================
-- 2. 基本搜索引理
-- ============================================================

theorem firstBinding_lt (s : Structure) (k : Nat) :
    ∀ (n p : Nat), firstBinding s k n = some p → p < n
  | 0, p, h => by simp [firstBinding] at h
  | n + 1, p, h => by
    simp only [firstBinding] at h
    split at h
    · rename_i q hq
      simp only [Option.some.injEq] at h
      subst h
      exact Nat.lt_succ_of_lt (firstBinding_lt s k n q hq)
    · rename_i hq
      split at h
      · rename_i hb
        simp only [Option.some.injEq] at h
        subst h
        exact Nat.lt_succ_self n
      · simp at h

theorem firstBinding_bound (s : Structure) (k : Nat) :
    ∀ (n p : Nat), firstBinding s k n = some p → boundAt s p = some (some k)
  | 0, p, h => by simp [firstBinding] at h
  | n + 1, p, h => by
    simp only [firstBinding] at h
    split at h
    · rename_i q hq
      simp only [Option.some.injEq] at h
      subst h
      exact firstBinding_bound s k n q hq
    · rename_i hq
      split at h
      · rename_i hb
        simp only [Option.some.injEq] at h
        subst h
        exact hb
      · simp at h

/-- 任何已绑定位置都给出一个不晚于它的第一个命中位置。 -/
theorem firstBinding_le (s : Structure) (k : Nat) :
    ∀ (n i : Nat), i < n → boundAt s i = some (some k) →
      ∃ p, firstBinding s k n = some p ∧ p ≤ i
  | 0, i, hi, _ => by omega
  | n + 1, i, hi, hb => by
    by_cases hin : i < n
    · obtain ⟨p, hp, hle⟩ := firstBinding_le s k n i hin hb
      refine ⟨p, by simp only [firstBinding]; rw [hp], hle⟩
    · have hie : i = n := by omega
      rw [hie] at hb ⊢
      by_cases hq : firstBinding s k n = none
      · refine ⟨n, ?_, Nat.le_refl n⟩
        simp only [firstBinding]
        rw [hq]
        simp [hb]
      · obtain ⟨p, hp⟩ : ∃ p, firstBinding s k n = some p := by
          cases h : firstBinding s k n with
          | none => exact absurd h hq
          | some p => exact ⟨p, rfl⟩
        refine ⟨p, ?_, Nat.le_of_lt (firstBinding_lt s k n p hp)⟩
        simp only [firstBinding]
        rw [hp]

theorem lastBinding_lt (s : Structure) (k : Nat) :
    ∀ (n p : Nat), lastBinding s k n = some p → p < n
  | 0, p, h => by simp [lastBinding] at h
  | n + 1, p, h => by
    simp only [lastBinding] at h
    split at h
    · rename_i hb
      simp only [Option.some.injEq] at h
      subst h
      exact Nat.lt_succ_self n
    · rename_i hb
      exact Nat.lt_succ_of_lt (lastBinding_lt s k n p h)

theorem lastBinding_bound (s : Structure) (k : Nat) :
    ∀ (n p : Nat), lastBinding s k n = some p → boundAt s p = some (some k)
  | 0, p, h => by simp [lastBinding] at h
  | n + 1, p, h => by
    simp only [lastBinding] at h
    split at h
    · rename_i hb
      simp only [Option.some.injEq] at h
      subst h
      exact hb
    · rename_i hb
      exact lastBinding_bound s k n p h

/-- 最后一个命中位置不早于任何已绑定位置。 -/
theorem lastBinding_ge (s : Structure) (k : Nat) :
    ∀ (n i : Nat), i < n → boundAt s i = some (some k) →
      ∃ p, lastBinding s k n = some p ∧ i ≤ p
  | 0, i, hi, _ => by omega
  | n + 1, i, hi, hb => by
    by_cases hie : i = n
    · rw [hie] at hb ⊢
      refine ⟨n, ?_, Nat.le_refl n⟩
      simp only [lastBinding]
      simp [hb]
    · have hin : i < n := by omega
      obtain ⟨p, hp, hle⟩ := lastBinding_ge s k n i hin hb
      simp only [lastBinding]
      by_cases hn : boundAt s n = some (some k)
      · exact ⟨n, by simp [hn], by omega⟩
      · exact ⟨p, by simp [hn, hp], hle⟩

theorem maxBelow_lt (s : Structure) (chapter : Nat) :
    ∀ (n m : Nat), maxBelow s chapter n = some m → m < chapter
  | 0, m, h => by simp [maxBelow] at h
  | n + 1, m, h => by
    simp only [maxBelow] at h
    split at h
    · rename_i k hk
      split at h
      · rename_i hlt
        split at h
        · rename_i m' hm'
          simp only [Option.some.injEq] at h
          subst h
          have := maxBelow_lt s chapter n m' hm'
          omega
        · simp only [Option.some.injEq] at h
          subst h
          omega
      · exact maxBelow_lt s chapter n m h
    · rename_i hb
      exact maxBelow_lt s chapter n m h

theorem maxBelow_exists (s : Structure) (chapter : Nat) :
    ∀ (n m : Nat), maxBelow s chapter n = some m →
      ∃ i, i < n ∧ boundAt s i = some (some m)
  | 0, m, h => by simp [maxBelow] at h
  | n + 1, m, h => by
    simp only [maxBelow] at h
    split at h
    · rename_i k hk
      split at h
      · rename_i hlt
        split at h
        · rename_i m' hm'
          simp only [Option.some.injEq] at h
          subst h
          by_cases hle : m' ≤ k
          · exact ⟨n, Nat.lt_succ_self n, by rw [Nat.max_eq_right hle]; exact hk⟩
          · have hlt' : k < m' := by omega
            obtain ⟨i, hi, hb⟩ := maxBelow_exists s chapter n m' hm'
            exact ⟨i, Nat.lt_succ_of_lt hi,
              by rw [Nat.max_eq_left (Nat.le_of_lt hlt')]; exact hb⟩
        · simp only [Option.some.injEq] at h
          subst h
          exact ⟨n, Nat.lt_succ_self n, hk⟩
      · obtain ⟨i, hi, hb⟩ := maxBelow_exists s chapter n m h
        exact ⟨i, Nat.lt_succ_of_lt hi, hb⟩
    · rename_i hb
      obtain ⟨i, hi, hb⟩ := maxBelow_exists s chapter n m h
      exact ⟨i, Nat.lt_succ_of_lt hi, hb⟩

/-- 最大前序章号不小子任何已绑定的前序章号。 -/
theorem maxBelow_ge (s : Structure) (chapter : Nat) :
    ∀ (n i k : Nat), i < n → boundAt s i = some (some k) → k < chapter →
      ∃ m, maxBelow s chapter n = some m ∧ k ≤ m
  | 0, i, k, hi, _, _ => by omega
  | n + 1, i, k, hi, hb, hk => by
    by_cases hin : i < n
    · obtain ⟨m', hm', hle⟩ := maxBelow_ge s chapter n i k hin hb hk
      cases hbn : boundAt s n with
      | none => exact ⟨m', by simp [maxBelow, hm', hbn], hle⟩
      | some inner =>
        cases inner with
        | none => exact ⟨m', by simp [maxBelow, hm', hbn], hle⟩
        | some b =>
          by_cases hblt : b < chapter
          · exact ⟨max m' b, by simp [maxBelow, hm', hbn, hblt], by omega⟩
          · exact ⟨m', by simp [maxBelow, hm', hbn, hblt], hle⟩
    · have hie : i = n := by omega
      rw [hie] at hb
      have hbn : boundAt s n = some (some k) := hb
      cases hprev2 : maxBelow s chapter n with
      | none =>
        exact ⟨k, by simp [maxBelow, hbn, hk, hprev2], Nat.le_refl k⟩
      | some m' =>
        exact ⟨max m' k, by simp [maxBelow, hbn, hk, hprev2], by omega⟩

/-- 前缀全未绑定 ⇒ 前缀里每个位置都只是“没有章号正文”。 -/
theorem prefixUnbound_unbound (s : Structure) :
    ∀ (n i : Nat), prefixUnbound s n = true → i < n → boundAt s i = some none
  | 0, i, _, hi => by omega
  | n + 1, i, h, hi => by
    simp only [prefixUnbound, Bool.and_eq_true] at h
    obtain ⟨hpre, hn⟩ := h
    by_cases hin : i < n
    · exact prefixUnbound_unbound s n i hpre hin
    · have hie : i = n := by omega
      rw [hie]
      simpa using hn

/-- 前缀全未绑定 ⇒ 前缀里不可能有任何章号的正文。 -/
theorem prefixUnbound_no_chapter (s : Structure) (k : Nat) :
    ∀ (n i : Nat), prefixUnbound s n = true → i < n → boundAt s i ≠ some (some k)
  | n, i, h, hi, hb => by
    have := prefixUnbound_unbound s n i h hi
    rw [this] at hb
    simp at hb

/-- 单调结构里，「靠后的章号更大」蕴含位置靠后。 -/
theorem position_lt_of_chapter_lt (s : Structure) (hmono : Monotone s)
    {i j a b : Nat} (hi : i < s.length) (hj : j < s.length)
    (ha : boundAt s i = some (some a)) (hb : boundAt s j = some (some b)) (hab : a < b) :
    i < j := by
  refine Classical.byContradiction fun hlt => ?_
  have hji : j ≤ i := Nat.le_of_not_lt hlt
  rcases Nat.lt_or_eq_of_le hji with hji' | hji'
  · have := hmono j i b a hji' hi hb ha
    omega
  · rw [hji'] at hb
    rw [ha] at hb
    simp at hb
    omega

-- ============================================================
-- 3. 修复前反例（按修复前的真实规则）
-- ============================================================

/-- 真实试写的结构：只有第 1、2 章节点（第 3 章节点还没创建）。 -/
def sample12 : Structure := [some 1, some 2]

/-- 结构只有第 1、2、4 章节点（推导第 3 章时旧位置回退会取到第 4 章）。 -/
def sample124 : Structure := [some 1, some 2, some 4]

/-- 结构只有第 5、6 章节点（位置回退会取到后章）。 -/
def sample56 : Structure := [some 5, some 6]

/-- 结构 [第 5 章节点, 未绑定章节点]：旧位置回退推导第 2 章会取未绑定节点当边界。 -/
def sample5none : Structure := [some 5, none]

/-- 反例 (i)：修复前推导第 3 章得到合成 id（不在结构里），第 2 章正文不可见。 -/
theorem legacy_misses_earlier_bodies :
    deriveLegacy sample12 3 = none ∧ bodyVisible sample12 (deriveLegacy sample12 3) 2 = false := by
  decide

/-- 反例 (ii)：修复前的位置回退把第 4 章节点当边界，第 4 章（未来）正文可见。 -/
theorem legacy_leaks_future_body :
    deriveLegacy sample124 3 = some 2 ∧ bodyVisible sample124 (deriveLegacy sample124 3) 4 = true := by
  decide

/-- 修复后同一结构里第 2 章正文可见。 -/
theorem fixed_sees_earlier_bodies :
    deriveFixed sample12 3 = some 1 ∧ bodyVisible sample12 (deriveFixed sample12 3) 2 = true := by
  decide

/-- 修复后同一结构里第 4 章（未来）正文不可见，第 2 章仍可见。 -/
theorem fixed_hides_future_body :
    deriveFixed sample124 3 = some 1 ∧
      bodyVisible sample124 (deriveFixed sample124 3) 4 = false ∧
      bodyVisible sample124 (deriveFixed sample124 3) 2 = true := by
  decide

/-- 修复后的位置回退不选中绑定到其他章号的节点（第 1 章没有前序章节）。 -/
theorem fixed_rejects_other_chapter_on_positional_fallback :
    deriveFixed sample56 1 = none := by
  decide

/-- 反例 (iii)：旧位置回退把 [第 5 章节点, 未绑定节点] 的第 2 个节点当边界，第 5 章（未来）可见。 -/
theorem legacy_leaks_through_unbound_position :
    deriveLegacy sample5none 2 = some 1 ∧
      bodyVisible sample5none (deriveLegacy sample5none 2) 5 = true := by
  decide

/-- 修复后同一结构推导第 2 章退回合成 id，第 5 章正文不可见。 -/
theorem fixed_rejects_mostly_bound_positional_fallback :
    deriveFixed sample5none 2 = none ∧
      bodyVisible sample5none (deriveFixed sample5none 2) 5 = false := by
  decide

-- ============================================================
-- 4. 修复后的一般性质
-- ============================================================

/-- 本章已有结构节点时，推导结果就是它。 -/
theorem fixed_uses_own_node (s : Structure) (chapter p : Nat)
    (h : ownPos s chapter = some p) : deriveFixed s chapter = some p := by
  simp [deriveFixed, h]

/-- 显式 `SceneNodeId` 优先：给了显式边界就逐字使用，不再按章号推导。 -/
theorem explicit_scene_boundary_wins (s : Structure) (id chapter : Nat) :
    sceneBoundary s (some id) chapter = some id := by
  simp [sceneBoundary]

/-- 有前序章节时，边界就是「最大前序章号对应的最后一个已绑定节点」，且该节点在结构内。 -/
theorem fixed_boundary_is_previous_node (s : Structure) (chapter k : Nat)
    (hown : ownPos s chapter = none) (hprev : previousChapter s chapter = some k) :
    ∃ p, previousPos s chapter = some p ∧ deriveFixed s chapter = some p := by
  obtain ⟨j0, hj0, hbj0⟩ := maxBelow_exists s chapter s.length k hprev
  obtain ⟨p, hp, _⟩ := lastBinding_ge s k s.length j0 hj0 hbj0
  refine ⟨p, by simp [previousPos, hprev, hp], by simp [deriveFixed, hown, previousPos, hprev, hp]⟩

/-- 起草目的下，所有已绑定前序章节（K < N）的正文都可见（修复前看不到）。 -/
theorem fixed_sees_all_earlier_chapters (s : Structure) (chapter chapter' : Nat)
    (hmono : Monotone s) (hown : ownPos s chapter = none)
    (hk : chapter' < chapter)
    (hex : ∃ i, i < s.length ∧ boundAt s i = some (some chapter')) :
    bodyVisible s (deriveFixed s chapter) chapter' = true := by
  obtain ⟨i', hi', hbi'⟩ := hex
  -- 最大前序章号 m 不小子 chapter'。
  obtain ⟨m, hm, hcm⟩ := maxBelow_ge s chapter s.length i' chapter' hi' hbi' hk
  have hmlt : m < chapter := maxBelow_lt s chapter s.length m hm
  -- m 对应的最后一个节点 p 在结构内。
  obtain ⟨j0, hj0, hbj0⟩ := maxBelow_exists s chapter s.length m hm
  obtain ⟨p, hp, hjp⟩ := lastBinding_ge s m s.length j0 hj0 hbj0
  have hplt : p < s.length := lastBinding_lt s m s.length p hp
  have hpb : boundAt s p = some (some m) := lastBinding_bound s m s.length p hp
  -- chapter' 的正文节点 q 不晚于 p。
  obtain ⟨q, hq, hqi⟩ := firstBinding_le s chapter' s.length i' hi' hbi'
  have hqb : boundAt s q = some (some chapter') := firstBinding_bound s chapter' s.length q hq
  have hqlt : q < s.length := firstBinding_lt s chapter' s.length q hq
  have hqle : q ≤ p := by
    rcases Nat.lt_or_eq_of_le hcm with hlt | heq
    · have := position_lt_of_chapter_lt s hmono hqlt hplt hqb hpb hlt
      omega
    · have hbmi : boundAt s i' = some (some m) := by rw [← heq]; exact hbi'
      obtain ⟨p', hp', hi'p'⟩ := lastBinding_ge s m s.length i' hi' hbmi
      have hpp : p' = p := by
        rw [hp] at hp'
        simpa using hp'.symm
      omega
  have hderive : deriveFixed s chapter = some p := by
    simp [deriveFixed, hown, previousPos, previousChapter, hm, hp]
  simp [bodyVisible, hderive, hplt, hq, hqle]

/-- 起草目的下，所有章号 ≥ N 的已绑定正文都不可见（修复前会泄漏未来正文）。

两个分支都覆盖：有前序章节时边界是最大前序章节点，前 N 个章节点全未绑定时边界是第 N 个章节点。
前提只有「章号沿阅读位置单调不减」与「本章没有自己的节点」。 -/
theorem fixed_hides_later_chapters (s : Structure) (chapter k : Nat)
    (hmono : Monotone s) (hown : ownPos s chapter = none)
    (hk : chapter ≤ k) (hex : ∃ i, i < s.length ∧ boundAt s i = some (some k)) :
    bodyVisible s (deriveFixed s chapter) k = false := by
  obtain ⟨i, hi, hbi⟩ := hex
  obtain ⟨q, hq, _⟩ := firstBinding_le s k s.length i hi hbi
  have hqb : boundAt s q = some (some k) := firstBinding_bound s k s.length q hq
  have hqlt : q < s.length := firstBinding_lt s k s.length q hq
  cases hpc : previousChapter s chapter with
  | some m =>
    -- 有前序章节：边界 = 最大前序章号对应的最后一个节点 p，且 p < q。
    have hmlt : m < chapter := maxBelow_lt s chapter s.length m hpc
    obtain ⟨j0, hj0, hbj0⟩ := maxBelow_exists s chapter s.length m hpc
    obtain ⟨p, hp, _⟩ := lastBinding_ge s m s.length j0 hj0 hbj0
    have hplt : p < s.length := lastBinding_lt s m s.length p hp
    have hpb : boundAt s p = some (some m) := lastBinding_bound s m s.length p hp
    have hpq : p < q := position_lt_of_chapter_lt s hmono hplt hqlt hpb hqb (by omega)
    have hderive : deriveFixed s chapter = some p := by
      simp [deriveFixed, hown, previousPos, hpc, hp]
    have hnot : ¬ q ≤ p := by omega
    simp [bodyVisible, hderive, hplt, hq, hnot]
  | none =>
    cases hpp : positionalPos s chapter with
    | none =>
      have hderive : deriveFixed s chapter = none := by
        simp [deriveFixed, hown, previousPos, hpc, positionalFallbackFixed, hpp]
      simp [bodyVisible, hderive]
    | some p =>
      by_cases hpre : prefixUnbound s (p + 1) = true
      · -- 前 N 个章节点全未绑定：q 不可能落在它们的任何位置里。
        have hpv : p = chapter - 1 := by
          unfold positionalPos at hpp
          split at hpp
          · simpa using hpp.symm
          · simp at hpp
        have hple : chapter ≤ s.length := by
          unfold positionalPos at hpp
          split at hpp
          · omega
          · simp at hpp
        have hplt : p < s.length := by omega
        have hqgt : p < q := by
          refine Classical.byContradiction fun hnp => ?_
          have hqp : q ≤ p := Nat.le_of_not_lt hnp
          have hqpre : q < p + 1 := by omega
          have hnone := prefixUnbound_unbound s (p + 1) q hpre hqpre
          have hdiff : some none ≠ some (some k) := by simp
          exact hdiff (hnone.symm.trans hqb)
        have hderive : deriveFixed s chapter = some p := by
          simp [deriveFixed, hown, previousPos, hpc, positionalFallbackFixed, hpp, hpre]
        have hnot : ¬ q ≤ p := by omega
        simp [bodyVisible, hderive, hplt, hq, hnot]
      · have hderive : deriveFixed s chapter = none := by
          simp [deriveFixed, hown, previousPos, hpc, positionalFallbackFixed, hpp, hpre]
        simp [bodyVisible, hderive]

/-- `[第 5 章节点, 未绑定章节点]` 满足章号单调（只有一个已绑定位置）。 -/
theorem sample5none_monotone : Monotone sample5none := by
  intro i j a b hij hj ha hb
  match j with
  | 0 => omega
  | 1 => simp [sample5none, boundAt] at hb
  | n + 2 =>
    simp only [sample5none, List.length_cons, List.length_nil] at hj
    omega

/-- 一般定理覆盖位置回退分支：该结构推导第 2 章时第 5 章正文不可见。 -/
theorem sample5none_hides_future_body :
    bodyVisible sample5none (deriveFixed sample5none 2) 5 = false :=
  fixed_hides_later_chapters sample5none 2 5 sample5none_monotone
    (by decide) (by decide) ⟨0, by decide, by decide⟩

-- ============================================================
-- 5. 设定段头部：块 id 单射（修复前同文档多块共用头部）
-- ============================================================

/-- 设定段头部字段：(文档 id, 修订, 块 id, 是否未来计划)。 -/
structure SettingHeader where
  /-- 文档 id（如 `volume-outline`）。 -/
  documentId : String
  /-- 文档修订号。 -/
  revision : Nat
  /-- 块 id（如 `trial-ch1` / `ch2-plan`）。 -/
  blockId : String
  /-- 是否未来计划（头部后缀「未来计划，不是已发生事实」）。 -/
  futurePlan : Bool
  deriving DecidableEq, Repr

/-- 修复后的头部：带块 id。 -/
def headerOf (documentId : String) (revision : Nat) (blockId : String)
    (futurePlan : Bool) : SettingHeader :=
  { documentId, revision, blockId, futurePlan }

/-- 修复前的头部：不带块 id（渲染文本因此与块无关）。 -/
def legacyHeaderOf (documentId : String) (revision : Nat) (_blockId : String)
    (futurePlan : Bool) : SettingHeader :=
  { documentId, revision, blockId := "", futurePlan }

/-- 修复后头部对块 id 单射：同文档同修订的两个块，块 id 不同则头部不同。 -/
theorem header_block_injective (documentId : String) (revision : Nat) (futurePlan : Bool)
    (blockA blockB : String)
    (h : headerOf documentId revision blockA futurePlan =
      headerOf documentId revision blockB futurePlan) : blockA = blockB := by
  simpa [headerOf] using h

/-- 修复前的反例：同文档同修订的两个不同块得到同一个头部。 -/
theorem legacy_header_collides :
    legacyHeaderOf "volume-outline" 4 "trial-ch1" false =
      legacyHeaderOf "volume-outline" 4 "ch2-plan" false := by
  decide

/-- 反例里的两个块 id 确实不同（所以头部相同不是「块相同」造成的）。 -/
theorem legacy_header_block_ids_differ : ("trial-ch1" : String) ≠ "ch2-plan" := by
  decide

/-- 修复后同样的两个块头部不同。 -/
theorem fixed_header_distinguishes_blocks :
    headerOf "volume-outline" 4 "trial-ch1" false ≠
      headerOf "volume-outline" 4 "ch2-plan" false := by
  decide

-- ============================================================
-- 6. 章节定位文本
-- ============================================================

/-- 用户提示里的章节定位（对应 `ChapterPositioning`）：本次章号 + 接续章号。 -/
structure Positioning where
  /-- 本次写第几章。 -/
  chapter : Nat
  /-- 从第几章接续；第 1 章没有前序章节。 -/
  continuesFrom : Option Nat
  deriving DecidableEq, Repr

/-- 定位只由章号决定：第 1 章没有接续，第 N ≥ 2 章接续第 N-1 章。 -/
def positioningOf (chapter : Nat) : Positioning :=
  { chapter := chapter
    continuesFrom := if chapter ≥ 2 then some (chapter - 1) else none }

/-- 不同章号的定位不同。 -/
theorem positioning_distinguishes_chapters (a b : Nat) (h : a ≠ b) :
    positioningOf a ≠ positioningOf b := by
  intro he
  have hchapter : (positioningOf a).chapter = (positioningOf b).chapter := by rw [he]
  simp [positioningOf] at hchapter
  exact h hchapter

/-- 第 1 章不含接续说明。 -/
theorem first_chapter_has_no_continuation : (positioningOf 1).continuesFrom = none := by
  simp [positioningOf]

/-- 第 N ≥ 2 章接续第 N-1 章。 -/
theorem later_chapter_continues_previous (n : Nat) (h : n ≥ 2) :
    (positioningOf n).continuesFrom = some (n - 1) := by
  simp [positioningOf, h]

end LongeFormal.Novel.ChapterContinuity
