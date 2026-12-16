/-
作者风格材料（范文/反例）进上下文与创作契约的分段规则（#1121 建议方向 2）。

C# 锚点：
- `src/Longe.Novel.Core/NovelStyleSamples.cs`：`IsAuthorMaterial`、块标签/块 id 前缀/上限常量、
  `Validate`（段数与单段字数、id 前缀）
- `src/Longe.Novel.Context/NovelContextStyleSections.cs`：`NovelBaselineSectionMap.IncludesStyleMaterials`、
  `NovelBaselineSectionMap.Split`（作者基线块 → 硬约束块 / 范文 / 反例）
- `src/Longe.Novel.Production.Local/NovelPlanningService.cs`：`DecideDirectionAsync` 里
  `clause-style-note`（`SoftPreference` + `UserVerbatim = true`，只在 `StyleNote` 非空白时追加）
- `extensions/longe-plugin-novel-context/NovelContextCompiler.cs`：作者基线的
  `AuthorConstraint` 文字来自 `Split(...).ConstraintBlocks`
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`：`BuildStepPrompt` 的 `StyleSample` /
  `StyleCounterSample` 分段标题
- `extensions/longe-plugin-novel-core/LocalNovelStore.Books.cs`：`ValidateStyleSamples`

建模假设：
- 块标签用枚举 `BlockKind` 表达（真实实现是字符串常量比较）；
- 块 id 前缀检查抽象成块上的布尔事实 `idMatchesKind`（真实实现是
  `blockId.StartsWith("style-sample-" | "style-counter-")`），本模型不对字符串前缀做证明，
  只把它当 Validate 的一个输入条件；
- 单段字数用 `String.length`（码点数）表达，真实 C# 用 `string.Length`（UTF-16 码元）；
  两者对上限判定的次序关系是本模型不声称的细节；
- “空白”判定抽象成参数 `blank`（真实实现是 `string.IsNullOrWhiteSpace`），只用到
  “空白就不写条款”这条语义；
- 稿件的字节级一致由“块序列逐元素相等 + 顺序保持”表达，不建模真实序列化。

抽象掉：文档修订、持久化、预算与真实 tokenizer、上下文分段的渲染文字。
-/
namespace LongeFormal.Novel.StyleSamples

/-- 块归属（只有作者块能登记范文/反例）。 -/
inductive Ownership
  | author
  | aiManaged
  deriving DecidableEq, Repr

/-- 与本议题相关的块标签：普通文本、范文、反例。 -/
inductive BlockKind
  | plain
  | styleSample
  | styleCounterSample
  deriving DecidableEq, Repr

/-- 一个内容块；`idMatchesKind` 抽象“块 id 前缀与标签相符”。 -/
structure Block where
  blockId : String
  text : String
  ownership : Ownership
  kind : BlockKind
  idMatchesKind : Bool := true
  deriving DecidableEq, Repr

/-- 上下文编译目的（与 `NovelContextPurpose` 一致：作者规划 / 起草修订 / 审校）。 -/
inductive Purpose
  | authorPlanning
  | draftScene
  | review
  deriving DecidableEq, Repr

/-- 是否是写作样例：只有**作者块**带范文/反例标签才算（AI 块带同标签只是普通基线文本）。 -/
def isAuthorMaterial (b : Block) : Bool :=
  b.ownership == Ownership.author
    && (b.kind == BlockKind.styleSample || b.kind == BlockKind.styleCounterSample)

/-- 硬约束的过滤谓词：写作样例永不进硬约束。 -/
def keepsConstraint (b : Block) : Bool := !isAuthorMaterial b

/-- 作者硬约束块：原顺序、原文字，只是把写作样例摘出去。 -/
def constraintBlocks (bs : List Block) : List Block := bs.filter keepsConstraint

/-- 某目的下是否提供写作样例分段：只有起草/修订提供，章纲与审校都不提供。 -/
def includesStyleMaterials (p : Purpose) : Bool := p == Purpose.draftScene

/-- 某目的下某一类写作样例（按原顺序）。 -/
def styleMaterialOf (p : Purpose) (k : BlockKind) (bs : List Block) : List Block :=
  if includesStyleMaterials p then
    bs.filter (fun b => isAuthorMaterial b && b.kind == k)
  else []

/-- 作者范文块（与目的无关的计数口径，服务端上限用这一口径）。 -/
def authorSamples (bs : List Block) : List Block :=
  bs.filter (fun b => isAuthorMaterial b && b.kind == BlockKind.styleSample)

/-- 作者反例块。 -/
def authorCounters (bs : List Block) : List Block :=
  bs.filter (fun b => isAuthorMaterial b && b.kind == BlockKind.styleCounterSample)

/-- 范文分段里的文本（起草/修订目的）。 -/
def sampleSectionTexts (p : Purpose) (bs : List Block) : List String :=
  (styleMaterialOf p BlockKind.styleSample bs).map Block.text

/-- 反例分段里的文本。 -/
def counterSectionTexts (p : Purpose) (bs : List Block) : List String :=
  (styleMaterialOf p BlockKind.styleCounterSample bs).map Block.text

/-- 硬约束分段里的文本。 -/
def constraintTexts (bs : List Block) : List String := (constraintBlocks bs).map Block.text

theorem ai_managed_is_never_material (b : Block) (h : b.ownership = Ownership.aiManaged) :
    isAuthorMaterial b = false := by
  simp [isAuthorMaterial, h]

theorem author_sample_is_material (b : Block) (h : b.ownership = Ownership.author)
    (hk : b.kind = BlockKind.styleSample) : isAuthorMaterial b = true := by
  simp [isAuthorMaterial, h, hk]

/-- **范文/反例永不进入作者硬约束**（对任意块序列、任意归属与标签组合）。 -/
theorem material_never_enters_constraints (bs : List Block) (b : Block)
    (hm : isAuthorMaterial b = true) : b ∉ constraintBlocks bs := by
  simp only [constraintBlocks, keepsConstraint, List.mem_filter, Bool.not_eq_true]
  intro hconj
  exact absurd hm (by simpa using hconj.2)

/-- 硬约束块是原块序列的子序列：顺序与文字都按原样保留。 -/
theorem constraints_sublist (bs : List Block) : List.Sublist (constraintBlocks bs) bs :=
  List.filter_sublist

/-- 没有写作样例块时，硬约束块就是原块序列（编译结果与修复前逐字节一致）。 -/
theorem no_material_constraints_unchanged (bs : List Block)
    (h : ∀ b ∈ bs, isAuthorMaterial b = false) : constraintBlocks bs = bs := by
  simp only [constraintBlocks]
  rw [List.filter_eq_self]
  intro a ha
  simp [keepsConstraint, h a ha]

/-- 章纲（作者规划）目的拿不到范文分段。 -/
theorem plan_has_no_sample_sections (bs : List Block) :
    sampleSectionTexts Purpose.authorPlanning bs = [] := by
  simp [sampleSectionTexts, styleMaterialOf, includesStyleMaterials]

/-- 章纲（作者规划）目的拿不到反例分段。 -/
theorem plan_has_no_counter_sections (bs : List Block) :
    counterSectionTexts Purpose.authorPlanning bs = [] := by
  simp [counterSectionTexts, styleMaterialOf, includesStyleMaterials]

/-- 审校目的同样不给写作样例分段（范文不是证据）。 -/
theorem review_has_no_style_sections (bs : List Block) :
    sampleSectionTexts Purpose.review bs = [] ∧ counterSectionTexts Purpose.review bs = [] := by
  constructor <;>
    simp [sampleSectionTexts, counterSectionTexts, styleMaterialOf, includesStyleMaterials]

/-- 起草/修订目的下，范文分段就是作者范文块按原顺序（不重排、不去重）。 -/
theorem draft_samples_are_author_samples (bs : List Block) :
    styleMaterialOf Purpose.draftScene BlockKind.styleSample bs = authorSamples bs := by
  simp [styleMaterialOf, includesStyleMaterials, authorSamples]

/-- 起草/修订目的下，反例分段就是作者反例块按原顺序。 -/
theorem draft_counters_are_author_counters (bs : List Block) :
    styleMaterialOf Purpose.draftScene BlockKind.styleCounterSample bs = authorCounters bs := by
  simp [styleMaterialOf, includesStyleMaterials, authorCounters]

/-- AI 块即使带范文标签，也仍然留在硬约束块里（模型不能自己往契约里塞“范文”）。 -/
theorem ai_managed_sample_stays_a_constraint (bs : List Block) (b : Block)
    (h : b.ownership = Ownership.aiManaged) (hk : b.kind = BlockKind.styleSample) :
    b ∈ constraintBlocks (bs ++ [b]) := by
  have hm : isAuthorMaterial b = false := ai_managed_is_never_material b h
  simp only [constraintBlocks, keepsConstraint, List.mem_filter, List.mem_append, List.mem_singleton]
  exact ⟨by simp, by simp [hm]⟩

/-- 由上一结论落到文本层：AI 范文块的原文仍然出现在硬约束文字里。 -/
theorem ai_managed_sample_text_in_constraint_texts (bs : List Block) (b : Block)
    (h : b.ownership = Ownership.aiManaged) (hk : b.kind = BlockKind.styleSample) :
    b.text ∈ constraintTexts (bs ++ [b]) :=
  List.mem_map.mpr ⟨b, ai_managed_sample_stays_a_constraint bs b h hk, rfl⟩

/-- AI 块即使带范文/反例标签，也不会进写作样例分段（按块身份判定，与文本是否重复无关）。 -/
theorem ai_managed_block_not_in_style_sections (bs : List Block) (b : Block) (k : BlockKind)
    (h : b.ownership = Ownership.aiManaged) :
    b ∉ styleMaterialOf Purpose.draftScene k (bs ++ [b]) := by
  have hm : isAuthorMaterial b = false := ai_managed_is_never_material b h
  intro hmem
  simp only [styleMaterialOf, includesStyleMaterials, beq_self_eq_true] at hmem
  split at hmem
  · exact absurd (List.mem_filter.mp hmem).2 (by simp [hm])
  · exact absurd hmem (by simp)

/-- 作者范文块的原文确实出现在范文分段里（不是被静默丢掉，对任意块序列）。 -/
theorem author_sample_text_in_sample_section (bs : List Block) (b : Block)
    (hmem : b ∈ bs) (h : b.ownership = Ownership.author) (hk : b.kind = BlockKind.styleSample) :
    b.text ∈ sampleSectionTexts Purpose.draftScene bs := by
  have hm : isAuthorMaterial b = true := author_sample_is_material b h hk
  have hpred : (isAuthorMaterial b && b.kind == BlockKind.styleSample) = true := by simp [hm, hk]
  refine List.mem_map.mpr ⟨b, ?_, rfl⟩
  simp [styleMaterialOf, includesStyleMaterials, hmem, hpred]

/-! ### 服务端上限：范文最多 3 段、反例最多 2 段、每段最多 1500 字 -/

/-- 上限（与服务端 `NovelStyleSamples` 的常量一致）。 -/
structure Limits where
  maxSamples : Nat
  maxCounters : Nat
  maxCharacters : Nat
  deriving DecidableEq, Repr

/-- 生产上限常量。 -/
def productionLimits : Limits := { maxSamples := 3, maxCounters := 2, maxCharacters := 1500 }

/-- 范文段数。 -/
def sampleCount (bs : List Block) : Nat := (authorSamples bs).length

/-- 反例段数。 -/
def counterCount (bs : List Block) : Nat := (authorCounters bs).length

/-- 提交时的服务端校验：段数、单段字数与块 id 前缀（抽象成块事实）。 -/
def validate (limits : Limits) (bs : List Block) : Bool :=
  decide (sampleCount bs ≤ limits.maxSamples)
    && decide (counterCount bs ≤ limits.maxCounters)
    && bs.all (fun b =>
      !isAuthorMaterial b
        || (decide (b.text.length ≤ limits.maxCharacters) && b.idMatchesKind))

/-- AI 管理块带范文标签不占作者的范文名额。 -/
theorem ai_managed_sample_does_not_consume_quota (bs : List Block) (b : Block)
    (h : b.ownership = Ownership.aiManaged) (hk : b.kind = BlockKind.styleSample) :
    sampleCount (b :: bs) = sampleCount bs := by
  have hm : isAuthorMaterial b = false := ai_managed_is_never_material b h
  have hb : (isAuthorMaterial b && b.kind == BlockKind.styleSample) = false := by simp [hm]
  simp only [sampleCount, authorSamples]
  rw [List.filter_cons_of_neg
    (p := fun x => isAuthorMaterial x && x.kind == BlockKind.styleSample) (by simp [hb])]

/-- 作者范文块占一个名额。 -/
theorem author_sample_consumes_quota (bs : List Block) (b : Block)
    (h : b.ownership = Ownership.author) (hk : b.kind = BlockKind.styleSample) :
    sampleCount (b :: bs) = sampleCount bs + 1 := by
  have hm : isAuthorMaterial b = true := author_sample_is_material b h hk
  have hb : (isAuthorMaterial b && b.kind == BlockKind.styleSample) = true := by simp [hm, hk]
  simp only [sampleCount, authorSamples]
  rw [List.filter_cons_of_pos
    (p := fun x => isAuthorMaterial x && x.kind == BlockKind.styleSample) (by simp [hb])]
  simp

/-- **超段数必被拒**：范文段数超过 3（而上限不超过 3）时校验失败。 -/
theorem over_sample_limit_rejected (limits : Limits) (bs : List Block)
    (h : 3 < sampleCount bs) (hmax : limits.maxSamples ≤ 3) :
    validate limits bs = false := by
  have hlt : limits.maxSamples < sampleCount bs := Nat.lt_of_le_of_lt hmax h
  have hnot : ¬ sampleCount bs ≤ limits.maxSamples := Nat.not_le.mpr hlt
  simp [validate, hnot]

/-- **超反例段数必被拒**。 -/
theorem over_counter_limit_rejected (limits : Limits) (bs : List Block)
    (h : 2 < counterCount bs) (hmax : limits.maxCounters ≤ 2) :
    validate limits bs = false := by
  have hlt : limits.maxCounters < counterCount bs := Nat.lt_of_le_of_lt hmax h
  have hnot : ¬ counterCount bs ≤ limits.maxCounters := Nat.not_le.mpr hlt
  simp [validate, hnot]

/-- 单段超字数必被拒（该块是作者范文/反例）。 -/
theorem over_char_limit_rejected (limits : Limits) (bs : List Block) (b : Block)
    (hmem : b ∈ bs) (hm : isAuthorMaterial b = true)
    (hlen : limits.maxCharacters < b.text.length) :
    validate limits bs = false := by
  have hfalse : ¬ ((fun x => !isAuthorMaterial x
      || (decide (x.text.length ≤ limits.maxCharacters) && x.idMatchesKind)) b = true) := by
    have hnot : ¬ b.text.length ≤ limits.maxCharacters := Nat.not_le.mpr hlen
    simp [hm, hnot]
  have hall : bs.all (fun x => !isAuthorMaterial x
      || (decide (x.text.length ≤ limits.maxCharacters) && x.idMatchesKind)) = false := by
    apply List.all_eq_false.mpr
    exact ⟨b, hmem, hfalse⟩
  simp [validate, hall]

/-- **校验通过 ⇒ 段数与单段字数都在上限内、块 id 前缀合规**（服务端拒绝不是“看起来像”，是充分条件）。 -/
theorem accepted_within_limits (limits : Limits) (bs : List Block)
    (h : validate limits bs = true) :
    sampleCount bs ≤ limits.maxSamples
      ∧ counterCount bs ≤ limits.maxCounters
      ∧ ∀ b ∈ bs, isAuthorMaterial b = true →
          b.text.length ≤ limits.maxCharacters ∧ b.idMatchesKind = true := by
  simp only [validate, Bool.and_eq_true] at h
  obtain ⟨⟨hsamples, hcounters⟩, hall⟩ := h
  have hs : sampleCount bs ≤ limits.maxSamples := of_decide_eq_true hsamples
  have hc : counterCount bs ≤ limits.maxCounters := of_decide_eq_true hcounters
  refine ⟨hs, hc, ?_⟩
  intro b hmem hm
  have hb := List.all_eq_true.mp hall b hmem
  simp only [hm, Bool.not_true, Bool.false_or] at hb
  exact ⟨of_decide_eq_true (Bool.and_eq_true_iff.mp hb).1, (Bool.and_eq_true_iff.mp hb).2⟩

/-- 生产上限下，任意“四段作者范文”的块集合都被拒。 -/
theorem production_rejects_fourth_sample (bs : List Block) (h : 3 < sampleCount bs) :
    validate productionLimits bs = false :=
  over_sample_limit_rejected productionLimits bs h (Nat.le_refl 3)

/-- 生产上限下，任意“三段作者反例”的块集合都被拒。 -/
theorem production_rejects_third_counter (bs : List Block) (h : 2 < counterCount bs) :
    validate productionLimits bs = false :=
  over_counter_limit_rejected productionLimits bs h (Nat.le_refl 2)

/-! ### 开书简报的「风格口味」进创作契约 -/

/-- 一条契约条款：种类、正文、是否作者原话。 -/
structure Clause where
  kind : String
  text : String
  userVerbatim : Bool
  deriving DecidableEq, Repr

/-- 风格口味条款：`blank` 为真（空白）时不写任何条款，否则写软偏好 + 原文逐字。 -/
def styleNoteClause (blank : String → Bool) (note : String) : Option Clause :=
  if blank note then
    none
  else
    some { kind := "softPreference", text := "风格口味：" ++ note, userVerbatim := true }

/-- 空白风格口味不产生条款（选向输出与修复前逐字节一致）。 -/
theorem blank_style_note_adds_no_clause (blank : String → Bool) (note : String)
    (h : blank note = true) : styleNoteClause blank note = none := by
  simp [styleNoteClause, h]

/-- 非空风格口味**一定**产出一条软偏好条款，且文字是前缀 + 作者原话（逐字保留）、标记为原话。 -/
theorem style_note_clause_keeps_verbatim (blank : String → Bool) (note : String)
    (h : blank note = false) (clause : Clause) (hclause : styleNoteClause blank note = some clause) :
    clause.kind = "softPreference" ∧ clause.text = "风格口味：" ++ note ∧ clause.userVerbatim = true := by
  simp [styleNoteClause, h] at hclause
  subst hclause
  exact ⟨rfl, rfl, rfl⟩

/-- 条款存在 ⇔ 风格口味非空白。 -/
theorem style_note_clause_iff_nonblank (blank : String → Bool) (note : String) :
    (styleNoteClause blank note).isSome = true ↔ blank note = false := by
  by_cases h : blank note = true
  · simp [styleNoteClause, h]
  · have hfalse : blank note = false := by
      cases hb : blank note <;> simp_all
    simp [styleNoteClause, hfalse]

end LongeFormal.Novel.StyleSamples
