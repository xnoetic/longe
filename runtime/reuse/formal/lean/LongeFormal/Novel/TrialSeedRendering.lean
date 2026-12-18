/-
# novel-trial-seed-rendering：卷纲种子 `trial-ch1` 的章号渲染（#1125）

## 对应 C# 源
- `src/Longe.Novel.Production.Local/NovelTrialSeed.cs`（#1125 新增）
  - `StripChapterNumber`：剥掉条目自带的章号前缀（「第一章：」「第1章：」「第 1 章:」等；
    分隔符必需，`第一章风起` 这类正文不剥）。
  - `Render`：标题 `第一阶段大纲（前三章；试写只写第 1 章）` + 逐条 `- 第 i 章：<正文>`。
- `src/Longe.Novel.Production.Local/NovelPlanningService.cs`
  - `DecideDirectionAsync` 的 `trial-ch1` 块：修复前是
    `"# 第一阶段大纲（试写一章）\n\n" + string.Join("\n- ", trialChapters)`，
    章号全靠模型自己在 `firstThreeChapters` 里写，第一条连项目符号都没有。

## 真实缺陷（修复前）
M58 最终真实试写（证据在本机工件目录下的 `m58-followups/1121/live-final/trial/live-trial/`，不入库）里模型
没写章号，标题又说「试写一章」，于是试写章规划把种子卷纲的三条事件都当成第 1 章的内容，
一章写完了三章的事件。`renderLegacy` 就是这条修复前规则（逐条原样拼接、不加章号）。

## 建模
一条章纲的文本抽象成 `Token` 序列：`chapterNo n` = 模型自己写的「第 n 章」，`text s` = 普通正文。
`stripLeading` 从开头连续剥掉章号 token（模型没写就原样返回），`renderFrom start` 给第 i 条
（0 起）加上位置章号 `start + i`。`renderLegacy` 把各条原样拼接、不加任何章号。

`WellFormed` 是模型对候选文本的**假设**：一条章纲最多带一处章号，且若有就在开头
（模型不会在一章里连写「第一章：第二章：」）。位置章号唯一性与不双章号都在这条假设下证明。

## 抽象掉的东西
- 标题文本、`"- "` 项目符号、换行分隔符与 Markdown 渲染：由 C# 单测逐字钉住。
- 正文里的中文数字与全角冒号：模型用 `Nat` 表示章号，C# 的正则表覆盖这些写法。
- 「位置章号是否等于真实章序」不在模型里判断：种子只放前三章，位置即章号。
-/

namespace LongeFormal.Novel.TrialSeedRendering

/-- 章纲文本的一个 token：模型自带的章号或普通正文。 -/
inductive Token where
  /-- 模型自己写的一处「第 n 章」。 -/
  | chapterNo (n : Nat)
  /-- 普通正文。 -/
  | text (s : String)
  deriving DecidableEq, Repr

/-- 一条章纲的文本（token 序列）。 -/
abbrev ChapterText := List Token

/-- 剥掉开头的章号前缀（连续剥，模型没写就原样返回）。 -/
def stripLeading : ChapterText → ChapterText
  | Token.chapterNo _ :: rest => stripLeading rest
  | rest => rest

/-- 修复前（`origin/main` 6fc80a122）的真实渲染规则：逐条**原样**拼接，不带任何位置章号。 -/
def renderLegacy : List ChapterText → List Token
  | [] => []
  | item :: rest => item ++ renderLegacy rest

/-- 修复后的一行：位置章号 + 剥掉自带章号后的正文 token。 -/
structure Line where
  /-- 按位置给出的章号（第一条从 1 开始）。 -/
  number : Nat
  /-- 这一行的 token：位置章号在前，正文在后。 -/
  tokens : List Token
  deriving DecidableEq, Repr

/-- 修复后的逐条渲染（从 `start` 开始编号）。 -/
def renderFrom (start : Nat) : List ChapterText → List Line
  | [] => []
  | item :: rest =>
      { number := start, tokens := Token.chapterNo start :: stripLeading item } ::
        renderFrom (start + 1) rest

/-- 修复后的渲染：第一条是第 1 章。 -/
def renderFixed (items : List ChapterText) : List Line := renderFrom 1 items

/-- 修复后渲染出的 token 流（各行拼接，不含行分隔符）。 -/
def renderFromTokens (start : Nat) : List ChapterText → List Token
  | [] => []
  | item :: rest =>
      Token.chapterNo start :: (stripLeading item ++ renderFromTokens (start + 1) rest)

/-- 修复后渲染的 token 流：第一条是第 1 章。 -/
def renderFixedTokens (items : List ChapterText) : List Token := renderFromTokens 1 items

/-- `start, start+1, …, start+count-1`。 -/
def seqFrom (start : Nat) : Nat → List Nat
  | 0 => []
  | count + 1 => start :: seqFrom (start + 1) count

/-- token 流里出现的章号（按出现顺序）。 -/
def nums : List Token → List Nat
  | [] => []
  | Token.chapterNo n :: rest => n :: nums rest
  | Token.text _ :: rest => nums rest

/-- token 流里的正文（按顺序）。 -/
def texts : List Token → List String
  | [] => []
  | Token.text s :: rest => s :: texts rest
  | Token.chapterNo _ :: rest => texts rest

/-- 模型侧假设：一条章纲最多带一处章号，且若有就在开头。 -/
def WellFormed (l : ChapterText) : Prop :=
  nums l = [] ∨ ∃ n rest, l = Token.chapterNo n :: rest ∧ nums rest = []

/-- 复现 #1125 的最小输入：模型没写章号的三条种子事件（真实试写这一轮的形态；文字是手写的合成样例，不用那次试跑的原文）。 -/
def unnumberedSeed : List ChapterText :=
  [ [Token.text "登岛接班", Token.text "清点三本旧观测日志"],
    [Token.text "台风前夜加测", Token.text "风向标卡住"],
    [Token.text "上山检修天线", Token.text "等补给船"] ]

-- 修复前反例（`#eval` 直读）：渲染结果里一个章号都没有——试写章规划只能把三条都当第 1 章。
#eval renderLegacy unnumberedSeed
#eval nums (renderLegacy unnumberedSeed)

-- 修复后：三条各自带上位置章号 1 / 2 / 3。
#eval renderFixedTokens unnumberedSeed
#eval nums (renderFixedTokens unnumberedSeed)

/-- 修复前反例的形式化陈述（具体样例）：模型没写章号时，渲染结果里没有任何章号
（真实试写里三条事件因此全被当成第 1 章的内容）。 -/
theorem legacy_unnumbered_render_has_no_chapter_number :
    nums (renderLegacy unnumberedSeed) = [] := by
  decide

/-- `nums` 与 `++` 的分配律。 -/
theorem nums_append (a b : List Token) : nums (a ++ b) = nums a ++ nums b := by
  induction a with
  | nil => rfl
  | cons head rest ih =>
      cases head with
      | chapterNo n =>
          show n :: nums (rest ++ b) = n :: (nums rest ++ nums b)
          rw [ih]
      | text s =>
          show nums (rest ++ b) = nums rest ++ nums b
          exact ih

/-- `texts` 与 `++` 的分配律。 -/
theorem texts_append (a b : List Token) : texts (a ++ b) = texts a ++ texts b := by
  induction a with
  | nil => rfl
  | cons head rest ih =>
      cases head with
      | chapterNo n =>
          show texts (rest ++ b) = texts rest ++ texts b
          exact ih
      | text s =>
          show s :: texts (rest ++ b) = s :: (texts rest ++ texts b)
          rw [ih]

/-- 正文 token 逐字保留：剥掉的只有章号。 -/
theorem texts_strip_leading (item : ChapterText) : texts (stripLeading item) = texts item := by
  induction item with
  | nil => rfl
  | cons head rest ih =>
      cases head with
      | chapterNo n =>
          show texts (stripLeading rest) = texts rest
          exact ih
      | text s =>
          show s :: texts rest = s :: texts rest
          rfl

/-- 没有任何章号的文本剥前缀后原样保留。 -/
theorem strip_leading_of_no_number (l : ChapterText) (h : nums l = []) : stripLeading l = l := by
  cases l with
  | nil => rfl
  | cons head rest =>
      cases head with
      | chapterNo n => simp [nums] at h
      | text s => rfl

/-- 良形文本的剥前缀结果里不再有章号（唯一的章号已被剥掉）。 -/
theorem strip_leading_nums_nil (l : ChapterText) (h : WellFormed l) : nums (stripLeading l) = [] := by
  rcases h with hNo | ⟨n, rest, hEq, hRest⟩
  · rw [strip_leading_of_no_number l hNo]
    exact hNo
  · rw [hEq]
    show nums (stripLeading rest) = []
    rw [strip_leading_of_no_number rest hRest]
    exact hRest

/-- 良形文本剥前缀后：要么为空，要么以普通正文开头（不会紧跟第二个章号）。 -/
theorem strip_leading_head_is_text (l : ChapterText) (h : WellFormed l) :
    stripLeading l = [] ∨ ∃ s rest, stripLeading l = Token.text s :: rest := by
  rcases h with hNo | ⟨n, rest, hEq, hRest⟩
  · rw [strip_leading_of_no_number l hNo]
    cases l with
    | nil => exact Or.inl rfl
    | cons head tail =>
        cases head with
        | chapterNo k => simp [nums] at hNo
        | text s => exact Or.inr ⟨s, tail, rfl⟩
  · rw [hEq]
    show stripLeading rest = [] ∨ ∃ s tail, stripLeading rest = Token.text s :: tail
    rw [strip_leading_of_no_number rest hRest]
    cases rest with
    | nil => exact Or.inl rfl
    | cons head tail =>
        cases head with
        | chapterNo k => simp [nums] at hRest
        | text s => exact Or.inr ⟨s, tail, rfl⟩

/-- 回归定理：渲染条目数等于输入条目数。 -/
theorem render_fixed_length_aux (start : Nat) (items : List ChapterText) :
    (renderFrom start items).length = items.length := by
  induction items generalizing start with
  | nil => rfl
  | cons head rest ih =>
      show (renderFrom (start + 1) rest).length + 1 = rest.length + 1
      rw [ih (start + 1)]

/-- 回归定理：渲染条目数等于输入条目数。 -/
theorem render_fixed_length (items : List ChapterText) :
    (renderFixed items).length = items.length :=
  render_fixed_length_aux 1 items

/-- 回归定理：各行的章号恰好是 `start, start+1, …`（按顺序，不跳号）。 -/
theorem render_from_numbers (start : Nat) (items : List ChapterText) :
    (renderFrom start items).map Line.number = seqFrom start items.length := by
  induction items generalizing start with
  | nil => rfl
  | cons head rest ih =>
      show start :: (renderFrom (start + 1) rest).map Line.number
          = start :: seqFrom (start + 1) rest.length
      rw [ih (start + 1)]

/-- `seqFrom` 的每个元素都不小于起点。 -/
theorem seq_from_mem_ge (start count k : Nat) (h : k ∈ seqFrom start count) : start ≤ k := by
  induction count generalizing start with
  | zero => simp [seqFrom] at h
  | succ n ih =>
      simp only [seqFrom, List.mem_cons] at h
      rcases h with hEq | hMem
      · omega
      · have hGe := ih (start + 1) hMem
        omega

/-- 回归定理：位置章号互不相同。 -/
theorem seq_from_nodup (start count : Nat) : (seqFrom start count).Nodup := by
  induction count generalizing start with
  | zero => exact List.nodup_nil
  | succ n ih =>
      refine List.nodup_cons.mpr ⟨?_, ih (start + 1)⟩
      intro hMem
      have hGe := seq_from_mem_ge (start + 1) n start hMem
      omega

/-- 回归定理：渲染出的章号互不相同（任意条目数与起点）。 -/
theorem render_from_numbers_nodup (start : Nat) (items : List ChapterText) :
    ((renderFrom start items).map Line.number).Nodup := by
  rw [render_from_numbers]
  exact seq_from_nodup start items.length

/-- 回归定理：第 i 条行（0 起）的章号恰好是 `start + i`——第一条是第 1 章。 -/
theorem render_from_drop_head (start : Nat) (items : List ChapterText) (i : Nat) :
    ∀ (line : Line) (tail : List Line),
      List.drop i (renderFrom start items) = line :: tail → line.number = start + i := by
  induction i generalizing start items with
  | zero =>
      intro line tail h
      cases items with
      | nil => simp [renderFrom] at h
      | cons head rest =>
          cases h
          rfl
  | succ n ih =>
      intro line tail h
      cases items with
      | nil => simp [renderFrom] at h
      | cons head rest =>
          have h' : List.drop n (renderFrom (start + 1) rest) = line :: tail := h
          have hNum := ih (start + 1) rest line tail h'
          omega

/-- 回归定理（起始为 1）：第 i 条的章号恰好是 i + 1。 -/
theorem render_fixed_drop_head (items : List ChapterText) (i : Nat) :
    ∀ (line : Line) (tail : List Line),
      List.drop i (renderFixed items) = line :: tail → line.number = i + 1 := by
  intro line tail h
  have hNum := render_from_drop_head 1 items i line tail h
  omega

/-- 回归定理：任意一行都以位置章号开头。 -/
theorem render_from_line_starts_with_number (start : Nat) (items : List ChapterText)
    (line : Line) (hMem : line ∈ renderFrom start items) :
    ∃ body, line.tokens = Token.chapterNo line.number :: body := by
  induction items generalizing start with
  | nil => simp [renderFrom] at hMem
  | cons head tail ih =>
      simp only [renderFrom, List.mem_cons] at hMem
      rcases hMem with hEq | hMem
      · rw [hEq]
        exact ⟨stripLeading head, rfl⟩
      · exact ih (start + 1) hMem

/-- 回归定理：剥前缀后再加位置章号，行内**不会出现双章号**——位置章号之后紧跟的不再是章号。 -/
theorem render_from_no_double_number (start : Nat) (items : List ChapterText)
    (hItems : ∀ item ∈ items, WellFormed item) :
    ∀ (line : Line), line ∈ renderFrom start items →
      ∀ (n : Nat) (rest : List Token),
        line.tokens ≠ Token.chapterNo line.number :: Token.chapterNo n :: rest := by
  intro line hMem n rest
  induction items generalizing start with
  | nil => simp [renderFrom] at hMem
  | cons head tail ih =>
      have hHead : WellFormed head := hItems head (by simp)
      have hTail : ∀ item ∈ tail, WellFormed item := fun item hi => hItems item (by simp [hi])
      simp only [renderFrom, List.mem_cons] at hMem
      rcases hMem with hEq | hMem
      · subst hEq
        intro hContra
        have hBody := (List.cons.inj hContra).2
        rcases strip_leading_head_is_text head hHead with hNil | ⟨s, body, hText⟩
        · rw [hNil] at hBody
          cases hBody
        · rw [hText] at hBody
          cases hBody
      · exact ih (start + 1) hTail hMem

/-- 回归定理：剥前缀只丢章号，正文 token 逐字保留（渲染不吞内容）。 -/
theorem render_fixed_keeps_text (start : Nat) (items : List ChapterText) :
    texts (renderFromTokens start items) = texts (renderLegacy items) := by
  induction items generalizing start with
  | nil => rfl
  | cons head rest ih =>
      show texts (stripLeading head ++ renderFromTokens (start + 1) rest)
          = texts (head ++ renderLegacy rest)
      rw [texts_append, texts_append, texts_strip_leading, ih (start + 1)]

/-- 逐行 token 的拼接。 -/
def lineTokensOf : List Line → List Token
  | [] => []
  | line :: rest => line.tokens ++ lineTokensOf rest

/-- 桥接引理：token 流就是逐行 token 的拼接（两个递归必须同步演化，否则一方的定理会失真）。 -/
theorem render_from_tokens_eq_lines (start : Nat) (items : List ChapterText) :
    renderFromTokens start items = lineTokensOf (renderFrom start items) := by
  induction items generalizing start with
  | nil => rfl
  | cons head rest ih =>
      show Token.chapterNo start :: (stripLeading head ++ renderFromTokens (start + 1) rest)
          = (Token.chapterNo start :: stripLeading head) ++ lineTokensOf (renderFrom (start + 1) rest)
      rw [List.cons_append, ih (start + 1)]

/-- 修复前反例的一般形式：**任意**条目列表，只要每条都没写章号，渲染结果里就没有任何章号
——不是只有一个固定样例。 -/
theorem legacy_unnumbered_render_general (items : List ChapterText)
    (h : ∀ item ∈ items, nums item = []) : nums (renderLegacy items) = [] := by
  induction items with
  | nil => rfl
  | cons head rest ih =>
      have hHead : nums head = [] := h head (by simp)
      have hRest : ∀ item ∈ rest, nums item = [] := fun item hi => h item (by simp [hi])
      show nums (head ++ renderLegacy rest) = []
      rw [nums_append, hHead, List.nil_append, ih hRest]

/-- 回归定理（任意良形输入）：渲染 token 流里的章号恰好是 `start … start+n-1`，
位置固定、不跳号、不重复（模型自带的章号已被剥掉）。 -/
theorem render_from_tokens_numbers (start : Nat) (items : List ChapterText)
    (h : ∀ item ∈ items, WellFormed item) :
    nums (renderFromTokens start items) = seqFrom start items.length := by
  induction items generalizing start with
  | nil => rfl
  | cons head rest ih =>
      have hHead : WellFormed head := h head (by simp)
      have hTail : ∀ item ∈ rest, WellFormed item := fun item hi => h item (by simp [hi])
      show start :: nums (stripLeading head ++ renderFromTokens (start + 1) rest)
          = start :: seqFrom (start + 1) rest.length
      rw [nums_append, strip_leading_nums_nil head hHead, List.nil_append, ih (start + 1) hTail]

/-- 回归定理（起始为 1）：渲染 token 流里的章号恰好是 `1 … n`——每条一个、按位置、不重复。 -/
theorem render_fixed_tokens_numbers (items : List ChapterText)
    (h : ∀ item ∈ items, WellFormed item) :
    nums (renderFixedTokens items) = seqFrom 1 items.length :=
  render_from_tokens_numbers 1 items h

end LongeFormal.Novel.TrialSeedRendering
