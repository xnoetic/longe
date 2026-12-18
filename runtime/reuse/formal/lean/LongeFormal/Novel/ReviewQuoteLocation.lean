/-
# novel-review-quote-location：审校引文的定位规则（#1122 补修）

## 对应 C# 源
- `src/Longe.Novel.Review.Local/NovelReviewService.cs`
  - `TryLocateQuote`：先在块正文里做 ordinal 精确查找；失败时把正文与引文各自去掉空白字符
    （`char.IsWhiteSpace`，含换行）后再找一次，命中后把区间映射回原文下标
    （起点 = 命中区间第一个非空白字符的原文下标，终点 = 最后一个非空白字符的原文下标 + 1）；
    去空白后仍不是子串就判失败（`invalid-evidence:quote-mismatch:<doc>/<block>`，原因码不变）。
  - `ValidateFinding`：`NovelSourceRef.Span` 记映射后的区间，`QuoteHash` 对**原文切片**求
    UTF-8 SHA-256 小写 hex（与 core 的 `NovelJson.HashText` 同算法）。
- 真实样本反例：M58 后续在 #1122 落地提交上的真实单章审校里，有 3 条的 quote（其中一条是 major 的章内矛盾）
  把相邻两段拼成一句（丢掉段落之间的空行），内容逐字正确却被精确查找判为 `quote-mismatch`。

## 建模
正文与引文都是 `List Char`；`space` 是空白谓词，`squeeze` 去掉全部空白字符。

`locate text quote` 返回**区间** `(start, length)`，分支与 C# 的 `TryLocateQuote` 逐条对应：

| C# | 模型 |
|---|---|
| `string.IsNullOrEmpty(quote)` ⇒ 不记区间 | `quote = []` ⇒ `none` |
| `IndexOf(quote, Ordinal) >= 0` ⇒ span = 该位置/该长度 | `exactAt text quote = some i` ⇒ `some (i, quote.length)` |
| 去空白后找不到 ⇒ `quote-mismatch` | `findInfix (squeeze text) (squeeze quote) = none` ⇒ `none` |
| 起点 = `ps[h]`、终点 = `ps[h + n - 1] + 1` | `nthNonSpace text h = some s`、`nthNonSpace text (h+n-1) = some last` ⇒ `some (s, last + 1 - s)` |

其中 `nthNonSpace text k` 就是 C# 里 `ps[k]`（第 k 个非空白字符的原文下标，0 起）；
`squeeze quote = []` 或非空白字符数不够时同样 `none`（C# 里 `ps.Length < needle.Length`）。

## 抽象掉
- Unicode 空白全集（`space` 只取空格/换行/回车/制表符四种）与 `StringComparison.Ordinal` 的
  UTF-16 码元语义（模型是 `Char` 列表）。
- SHA-256 本身：模型只保证「被哈希的那段原文切片」就是 `locate` 给出的区间
  （`locate_slice_matches`），哈希算法与切片字符串的构造由 C# 与 xUnit 钉住。
-/

namespace LongeFormal.Novel.ReviewQuoteLocation

/-- 空白谓词（C# `char.IsWhiteSpace` 的常见子集）。 -/
def space (c : Char) : Bool := c = ' ' || c = '\n' || c = '\r' || c = '\t'

/-- 去掉全部空白字符。 -/
def squeeze (s : List Char) : List Char := s.filter (fun c => !space c)

/-- 精确查找：`quote` 在 `text` 里第一次出现的下标（找不到为 `none`，对应 `IndexOf(Ordinal)`）。 -/
def exactAt (text quote : List Char) : Option Nat :=
  (List.range (text.length + 1)).find? (fun i => (text.drop i).take quote.length == quote)

/-- 修复前的规则（Bool 形态，对应 C# 的 `IndexOf >= 0`）。 -/
def legacyHitB (text quote : List Char) : Bool := (exactAt text quote).isSome

/-- 某位置的逐字匹配给出「连续子串」分解。 -/
theorem infix_of_take_drop (hay needle : List Char) (k : Nat)
    (h : (hay.drop k).take needle.length = needle) :
    ∃ pre suf, hay = pre ++ needle ++ suf := by
  have hdropLength : (hay.drop k).drop needle.length = hay.drop (k + needle.length) := by
    rw [List.drop_drop]
  refine ⟨hay.take k, hay.drop (k + needle.length), ?_⟩
  have h1 : hay = hay.take k ++ hay.drop k := (List.take_append_drop k hay).symm
  have h2 : hay.drop k = needle ++ hay.drop (k + needle.length) := by
    conv => lhs; rw [← List.take_append_drop needle.length (hay.drop k), h, hdropLength]
  conv => lhs; rw [h1, h2]
  rw [List.append_assoc]

/-- 去空白后在 `hay` 里找 `needle` 第一次出现的位置（对应 `(squeeze text).IndexOf(needle)`）。 -/
def findInfix (hay needle : List Char) : Option Nat :=
  (List.range (hay.length + 1)).find? (fun i => (hay.drop i).take needle.length == needle)

/-- 第 `k` 个非空白字符的原文下标（C# 里的 `ps[k]`；0 起，找不到为 `none`）。 -/
def nthNonSpace : List Char → Nat → Option Nat
  | [], _ => none
  | c :: rest, k =>
      if space c then (nthNonSpace rest k).map (fun i => i + 1)
      else if k = 0 then some 0
      else (nthNonSpace rest (k - 1)).map (fun i => i + 1)

/-- 修复后的定位规则：返回**区间** `(起点, 长度)`；分支顺序与 C# `TryLocateQuote` 一致。 -/
def locate (text quote : List Char) : Option (Nat × Nat) :=
  if quote = [] then none
  else
    match exactAt text quote with
    | some i => some (i, quote.length)
    | none =>
        let needle := squeeze quote
        if needle = [] then none
        else
          match findInfix (squeeze text) needle with
          | none => none
          | some h =>
              match nthNonSpace text h, nthNonSpace text (h + needle.length - 1) with
              | some start, some last => some (start, last + 1 - start)
              | _, _ => none

/-! ### 基础引理：精确查找与去空白 -/

/-- `exactAt` 命中 ⇒ 引文确实是正文里从该下标开始的子串。 -/
theorem exactAt_spec (text quote : List Char) (i : Nat) (h : exactAt text quote = some i) :
    (text.drop i).take quote.length = quote := by
  unfold exactAt at h
  have := List.find?_some h
  simpa using this

theorem squeeze_append (a b : List Char) :
    squeeze (a ++ b) = squeeze a ++ squeeze b := by
  simp [squeeze, List.filter_append]

/-- 精确命中 ⇒ 去空白后的引文是去空白后正文的连续子串（修复前规则是修复后规则的特例）。 -/
theorem infix_of_exact (text quote : List Char) (i : Nat)
    (h : (text.drop i).take quote.length = quote) :
    ∃ pre suf, squeeze text = pre ++ squeeze quote ++ suf := by
  have hdropLength : (text.drop i).drop quote.length = text.drop (i + quote.length) := by
    rw [List.drop_drop]
  refine ⟨squeeze (text.take i), squeeze (text.drop (i + quote.length)), ?_⟩
  have h1 : squeeze text = squeeze (text.take i) ++ squeeze (text.drop i) := by
    conv => lhs; rw [← List.take_append_drop i text]
    rw [squeeze_append]
  have h2 : squeeze (text.drop i)
      = squeeze quote ++ squeeze (text.drop (i + quote.length)) := by
    conv => lhs; rw [← List.take_append_drop quote.length (text.drop i), h, hdropLength]
    rw [squeeze_append]
  rw [h1, h2, List.append_assoc]

/-- `findInfix` 命中 ⇒ `needle` 是从该位置开始的子串。 -/
theorem findInfix_spec (hay needle : List Char) (i : Nat) (h : findInfix hay needle = some i) :
    (hay.drop i).take needle.length = needle := by
  unfold findInfix at h
  have := List.find?_some h
  simpa using this

/-- 某个位置上逐字匹配 ⇒ `findInfix` 命中（`find?` 的完备性）。 -/
theorem findInfix_some_of_prefix (hay needle : List Char) (i : Nat)
    (h : (hay.drop i).take needle.length = needle) : (findInfix hay needle).isSome := by
  by_cases hi : i < hay.length + 1
  · have hmem : i ∈ List.range (hay.length + 1) := List.mem_range.mpr hi
    unfold findInfix
    cases hfind : (List.range (hay.length + 1)).find?
        (fun j => (hay.drop j).take needle.length == needle)
    · have := (List.find?_eq_none.mp hfind) i hmem
      rw [beq_iff_eq.mpr h] at this
      simp at this
    · rfl
  · -- 下标越界时该等式强制 `needle = []`，用下标 0 当见证
    have hnil : hay.drop i = [] := by
      rw [List.drop_eq_nil_iff]
      omega
    rw [hnil] at h
    have hneedle : needle = [] := by simpa using h.symm
    subst hneedle
    unfold findInfix
    cases hfind : (List.range (hay.length + 1)).find?
        (fun j => (hay.drop j).take ([] : List Char).length == [])
    · have hmem0 : 0 ∈ List.range (hay.length + 1) := List.mem_range.mpr (by omega)
      have := (List.find?_eq_none.mp hfind) 0 hmem0
      simp at this
    · rfl

/-- `needle` 在 `hay` 里出现过 ⇒ `findInfix` 命中（完备性）。 -/
theorem findInfix_some_of_infix (hay needle : List Char)
    (h : ∃ i, (hay.drop i).take needle.length = needle) : (findInfix hay needle).isSome := by
  obtain ⟨i, hi⟩ := h
  exact findInfix_some_of_prefix hay needle i hi

/-! ### 基础引理：非空白字符的下标序列（`ps`） -/

/-- 首字符是空白时，`squeeze` 跳过它。 -/
theorem squeeze_cons_space {c : Char} {s : List Char} (h : space c = true) :
    squeeze (c :: s) = squeeze s := by
  simp [squeeze, h]

/-- 首字符非空白时，`squeeze` 保留它。 -/
theorem squeeze_cons_char {c : Char} {s : List Char} (h : space c = false) :
    squeeze (c :: s) = c :: squeeze s := by
  simp [squeeze, h]

/-- 跳过首字符（空白）。 -/
theorem nthNonSpace_space_cons {c : Char} {rest : List Char} (hsp : space c = true) (k : Nat) :
    nthNonSpace (c :: rest) k = (nthNonSpace rest k).map (fun i => i + 1) := by
  simp [nthNonSpace, hsp]

/-- 首字符是非空白字符时，第 0 个就是它自己。 -/
theorem nthNonSpace_char_zero {c : Char} {rest : List Char} (hsp : space c = false) :
    nthNonSpace (c :: rest) 0 = some 0 := by
  simp [nthNonSpace, hsp]

/-- 首字符是非空白字符时，第 k+1 个是 rest 里的第 k 个（下标 +1）。 -/
theorem nthNonSpace_char_succ {c : Char} {rest : List Char} (hsp : space c = false) (k : Nat) :
    nthNonSpace (c :: rest) (k + 1) = (nthNonSpace rest k).map (fun i => i + 1) := by
  simp [nthNonSpace, hsp]

/-- `Option.map (·+1)` 命中 ⇒ 原值命中且差 1。 -/
theorem map_succ_some {o : Option Nat} {v : Nat} (h : o.map (fun i => i + 1) = some v) :
    ∃ w, o = some w ∧ w + 1 = v := by
  cases o with
  | none => simp at h
  | some w => exact ⟨w, rfl, by simpa using h⟩

/-- 「第 k 个非空白字符存在」⇔ `k` 小于非空白字符总数。 -/
theorem nthNonSpace_isSome (text : List Char) (k : Nat) :
    (nthNonSpace text k).isSome ↔ k < (squeeze text).length := by
  induction text generalizing k with
  | nil => simp [nthNonSpace, squeeze]
  | cons c rest ih =>
      by_cases hsp : space c = true
      · have hsqueeze : squeeze (c :: rest) = squeeze rest := by simp [squeeze, hsp]
        rw [hsqueeze]
        unfold nthNonSpace
        rw [if_pos hsp]
        rw [Option.isSome_map]
        exact ih k
      · have hsp' : space c = false := by simpa using hsp
        have hsqueeze : squeeze (c :: rest) = c :: squeeze rest := by simp [squeeze, hsp']
        rw [hsqueeze, List.length_cons]
        unfold nthNonSpace
        rw [if_neg (by simp [hsp'])]
        by_cases hk : k = 0
        · subst hk
          simp
        · rw [if_neg hk]
          rw [Option.isSome_map]
          rw [ih (k - 1)]
          omega

/-- 下标序列给出的位置一定是正文里的合法下标。 -/
theorem nthNonSpace_lt_length (text : List Char) (k i : Nat)
    (h : nthNonSpace text k = some i) : i < text.length := by
  induction text generalizing k i with
  | nil => simp [nthNonSpace] at h
  | cons c rest ih =>
      by_cases hsp : space c = true
      · rw [nthNonSpace_space_cons hsp] at h
        obtain ⟨j, hj, rfl⟩ := map_succ_some h
        have := ih k j hj
        simp only [List.length_cons]
        omega
      · have hsp' : space c = false := by simpa using hsp
        cases k with
        | zero =>
            rw [nthNonSpace_char_zero hsp'] at h
            simp only [Option.some.injEq] at h
            subst h
            simp
        | succ k' =>
            rw [nthNonSpace_char_succ hsp'] at h
            obtain ⟨j, hj, rfl⟩ := map_succ_some h
            have := ih k' j hj
            simp only [List.length_cons]
            omega

/-- 前缀切片：取到第 k 个非空白字符为止，去空白后就是去空白正文的前 k+1 个。 -/
theorem take_matches (t : List Char) (k l : Nat) (hl : nthNonSpace t k = some l) :
    squeeze (t.take (l + 1)) = (squeeze t).take (k + 1) := by
  induction t generalizing k l with
  | nil => simp [nthNonSpace] at hl
  | cons c rest ih =>
      by_cases hsp : space c = true
      · rw [nthNonSpace_space_cons hsp] at hl
        obtain ⟨l', hl', rfl⟩ := map_succ_some hl
        have hsqueeze : squeeze (c :: rest) = squeeze rest := squeeze_cons_space hsp
        rw [hsqueeze, show (c :: rest).take (l' + 1 + 1) = c :: rest.take (l' + 1) by
          simp [List.take_succ_cons]]
        rw [show squeeze (c :: rest.take (l' + 1)) = squeeze (rest.take (l' + 1)) by
          simp [squeeze, hsp]]
        rw [ih k l' hl']
      · have hsp' : space c = false := by simpa using hsp
        have hsqueeze : squeeze (c :: rest) = c :: squeeze rest := squeeze_cons_char hsp'
        cases k with
        | zero =>
            rw [nthNonSpace_char_zero hsp'] at hl
            simp only [Option.some.injEq] at hl
            subst hl
            simp [squeeze, hsp']
        | succ k' =>
            rw [nthNonSpace_char_succ hsp'] at hl
            obtain ⟨l', hl', rfl⟩ := map_succ_some hl
            rw [hsqueeze, show (c :: rest).take (l' + 1 + 1) = c :: rest.take (l' + 1) by
              simp [List.take_succ_cons]]
            rw [show (c :: squeeze rest).take (k' + 1 + 1) = c :: (squeeze rest).take (k' + 1) by
              simp [List.take_succ_cons]]
            rw [show squeeze (c :: rest.take (l' + 1)) = c :: squeeze (rest.take (l' + 1)) by
              simp [squeeze, hsp']]
            rw [ih k' l' hl']

/-- 第 `h` 个到第 `h + n` 个非空白字符之间的原文切片，去空白后恰好等于去空白正文的对应片段。 -/
theorem slice_matches (text : List Char) (h n start last : Nat)
    (hs : nthNonSpace text h = some start) (hl : nthNonSpace text (h + n) = some last) :
    squeeze ((text.drop start).take (last + 1 - start)) = ((squeeze text).drop h).take (n + 1) := by
  induction text generalizing h n start last with
  | nil => simp [nthNonSpace] at hs
  | cons c rest ih =>
      by_cases hsp : space c = true
      · rw [nthNonSpace_space_cons hsp] at hs hl
        obtain ⟨start', hstart', rfl⟩ := map_succ_some hs
        obtain ⟨last', hlast', rfl⟩ := map_succ_some hl
        have hsqueeze : squeeze (c :: rest) = squeeze rest := squeeze_cons_space hsp
        have hdrop : (c :: rest).drop (start' + 1) = rest.drop start' := by simp
        have htake : last' + 1 + 1 - (start' + 1) = last' + 1 - start' := by omega
        rw [hsqueeze, hdrop, htake]
        exact ih h n start' last' hstart' hlast'
      · have hsp' : space c = false := by simpa using hsp
        have hsqueeze : squeeze (c :: rest) = c :: squeeze rest := squeeze_cons_char hsp'
        cases h with
        | zero =>
            -- h = 0：start = 0，剩下的命题只和 take 有关
            rw [nthNonSpace_char_zero hsp'] at hs
            simp only [Option.some.injEq] at hs
            subst hs
            rw [show 0 + n = n from by omega] at hl
            simpa [hsqueeze, List.drop_zero] using take_matches (c :: rest) n last hl
        | succ h' =>
            rw [show h' + 1 + n = (h' + n) + 1 from by omega] at hl
            rw [nthNonSpace_char_succ hsp'] at hs hl
            obtain ⟨start', hstart', rfl⟩ := map_succ_some hs
            obtain ⟨last', hlast', rfl⟩ := map_succ_some hl
            have hdrop : (c :: rest).drop (start' + 1) = rest.drop start' := by simp
            have htake : last' + 1 + 1 - (start' + 1) = last' + 1 - start' := by omega
            rw [hsqueeze, hdrop, htake, List.drop_succ_cons]
            exact ih h' n start' last' hstart' hlast'

/-- 位置更靠后的非空白字符，其原文下标不会更小。 -/
theorem nthNonSpace_le (text : List Char) (h k start last : Nat)
    (hs : nthNonSpace text h = some start) (hl : nthNonSpace text (h + k) = some last) :
    start ≤ last := by
  induction text generalizing h k start last with
  | nil => simp [nthNonSpace] at hs
  | cons c rest ih =>
      by_cases hsp : space c = true
      · rw [nthNonSpace_space_cons hsp] at hs hl
        obtain ⟨start', hstart', rfl⟩ := map_succ_some hs
        obtain ⟨last', hlast', rfl⟩ := map_succ_some hl
        have := ih h k start' last' hstart' hlast'
        omega
      · have hsp' : space c = false := by simpa using hsp
        cases h with
        | zero =>
            rw [nthNonSpace_char_zero hsp'] at hs
            simp only [Option.some.injEq] at hs
            subst hs
            omega
        | succ h' =>
            rw [show h' + 1 + k = (h' + k) + 1 from by omega] at hl
            rw [nthNonSpace_char_succ hsp'] at hs hl
            obtain ⟨start', hstart', rfl⟩ := map_succ_some hs
            obtain ⟨last', hlast', rfl⟩ := map_succ_some hl
            have := ih h' k start' last' hstart' hlast'
            omega

/-! ### 定位规则的性质 -/

/-- 归一化分支的取值（先精确未命中、needle 非空、`findInfix` 命中、两端下标都存在）。 -/
theorem locate_of_normalized (text quote : List Char) (hne : quote ≠ [])
    (hExactNone : exactAt text quote = none) (hneedle : squeeze quote ≠ [])
    (hit start last : Nat)
    (hFind : findInfix (squeeze text) (squeeze quote) = some hit)
    (hs : nthNonSpace text hit = some start)
    (hl : nthNonSpace text (hit + (squeeze quote).length - 1) = some last) :
    locate text quote = some (start, last + 1 - start) := by
  unfold locate
  rw [if_neg hne, hExactNone, if_neg hneedle, hFind]
  simp [hs, hl]

/-- ① 精确命中时，修复后的规则给出与精确定位**相同**的区间。 -/
theorem locate_exact_same_span (text quote : List Char) (i : Nat) (hne : quote ≠ [])
    (h : exactAt text quote = some i) :
    locate text quote = some (i, quote.length) := by
  unfold locate
  rw [if_neg hne, h]

/-- ② 切片可靠性：命中的区间切片去空白后，恰好等于引文去空白后的内容
（`QuoteHash` 哈希的就是这段原文）。 -/
theorem locate_slice_matches (text quote : List Char) (s l : Nat)
    (h : locate text quote = some (s, l)) :
    squeeze ((text.drop s).take l) = squeeze quote := by
  by_cases hempty : quote = []
  · unfold locate at h
    rw [if_pos hempty] at h
    simp at h
  · by_cases hneedle : squeeze quote = []
    · -- 引文去空白后为空：locate 恒为 none，与假设矛盾
      unfold locate at h
      rw [if_neg hempty] at h
      cases hExact : exactAt text quote with
      | none =>
          rw [hExact, if_pos hneedle] at h
          simp at h
      | some i =>
          -- 精确命中时 l = quote.length，而 squeeze quote = [] ⇒ 切片去空白为空
          rw [hExact] at h
          simp only [Option.some.injEq, Prod.mk.injEq] at h
          obtain ⟨rfl, rfl⟩ := h
          rw [exactAt_spec text quote i hExact, hneedle]
    · unfold locate at h
      rw [if_neg hempty] at h
      cases hExact : exactAt text quote with
      | some i =>
          rw [hExact] at h
          simp only [Option.some.injEq, Prod.mk.injEq] at h
          obtain ⟨rfl, rfl⟩ := h
          rw [exactAt_spec text quote i hExact]
      | none =>
          rw [hExact, if_neg hneedle] at h
          cases hFind : findInfix (squeeze text) (squeeze quote) with
          | none =>
              rw [hFind] at h
              simp at h
          | some hit =>
              rw [hFind] at h
              dsimp only at h
              have hlen : 0 < (squeeze quote).length := by
                cases hq : squeeze quote with
                | nil => exact absurd hq hneedle
                | cons _ _ => simp
              cases hStart : nthNonSpace text hit with
              | none =>
                  rw [hStart] at h
                  simp at h
              | some start =>
                  cases hLast : nthNonSpace text (hit + (squeeze quote).length - 1) with
                  | none =>
                      rw [hStart, hLast] at h
                      simp at h
                  | some last =>
                      rw [hStart, hLast] at h
                      simp only [Option.some.injEq, Prod.mk.injEq] at h
                      obtain ⟨rfl, rfl⟩ := h
                      have hlast' : nthNonSpace text (hit + ((squeeze quote).length - 1))
                          = some last := by
                        rw [show hit + ((squeeze quote).length - 1)
                            = hit + (squeeze quote).length - 1 from by omega]
                        exact hLast
                      have hslice := slice_matches text hit ((squeeze quote).length - 1)
                        start last hStart hlast'
                      rw [show (squeeze quote).length - 1 + 1 = (squeeze quote).length from by omega]
                        at hslice
                      rw [← findInfix_spec (squeeze text) (squeeze quote) hit hFind]
                      exact hslice

/-- ③ 去空白后不是子串时仍然拒绝（修复后不放宽内容）。 -/
theorem locate_none_of_not_infix (text quote : List Char)
    (h : ¬ ∃ pre suf, squeeze text = pre ++ squeeze quote ++ suf) :
    locate text quote = none := by
  unfold locate
  by_cases hempty : quote = []
  · rw [if_pos hempty]
  · rw [if_neg hempty]
    cases hExact : exactAt text quote with
    | some i => exact absurd (infix_of_exact text quote i (exactAt_spec text quote i hExact)) h
    | none =>
        by_cases hneedle : squeeze quote = []
        · rw [if_pos hneedle]
        · rw [if_neg hneedle]
          cases hFind : findInfix (squeeze text) (squeeze quote) with
          | none => rfl
          | some hit =>
              exact absurd
                (infix_of_take_drop (squeeze text) (squeeze quote) hit
                  (findInfix_spec (squeeze text) (squeeze quote) hit hFind)) h

/-- ④ 区间落在正文范围内（引文非空时长度为正，见 `locate_length_pos`）。 -/
theorem locate_bounds (text quote : List Char) (s l : Nat)
    (h : locate text quote = some (s, l)) : s + l ≤ text.length := by
  by_cases hempty : quote = []
  · unfold locate at h
    rw [if_pos hempty] at h
    simp at h
  · by_cases hneedle : squeeze quote = []
    · unfold locate at h
      rw [if_neg hempty] at h
      cases hExact : exactAt text quote with
      | none =>
          rw [hExact, if_pos hneedle] at h
          simp at h
      | some i =>
          rw [hExact] at h
          simp only [Option.some.injEq, Prod.mk.injEq] at h
          obtain ⟨rfl, rfl⟩ := h
          have hlen : quote.length ≤ (text.drop i).length := by
            have := congrArg List.length (exactAt_spec text quote i hExact)
            simp at this ⊢
            omega
          simp only [List.length_drop] at hlen
          have hpos : 0 < quote.length := List.length_pos_iff.mpr hempty
          omega
    · unfold locate at h
      rw [if_neg hempty] at h
      cases hExact : exactAt text quote with
      | some i =>
          rw [hExact] at h
          simp only [Option.some.injEq, Prod.mk.injEq] at h
          obtain ⟨rfl, rfl⟩ := h
          have hlen : quote.length ≤ (text.drop i).length := by
            have := congrArg List.length (exactAt_spec text quote i hExact)
            simp at this ⊢
            omega
          simp only [List.length_drop] at hlen
          have hpos : 0 < quote.length := List.length_pos_iff.mpr hempty
          omega
      | none =>
          rw [hExact, if_neg hneedle] at h
          cases hFind : findInfix (squeeze text) (squeeze quote) with
          | none =>
              rw [hFind] at h
              simp at h
          | some hit =>
              rw [hFind] at h
              dsimp only at h
              have hlen : 0 < (squeeze quote).length := by
                cases hq : squeeze quote with
                | nil => exact absurd hq hneedle
                | cons _ _ => simp
              cases hStart : nthNonSpace text hit with
              | none =>
                  rw [hStart] at h
                  simp at h
              | some start =>
                  cases hLast : nthNonSpace text (hit + (squeeze quote).length - 1) with
                  | none =>
                      rw [hStart, hLast] at h
                      simp at h
                  | some last =>
                      rw [hStart, hLast] at h
                      simp only [Option.some.injEq, Prod.mk.injEq] at h
                      obtain ⟨rfl, rfl⟩ := h
                      have hlastLt := nthNonSpace_lt_length text
                        (hit + (squeeze quote).length - 1) last hLast
                      have hstartLe : start ≤ last :=
                        nthNonSpace_le text hit ((squeeze quote).length - 1) start last hStart (by
                          rw [show hit + ((squeeze quote).length - 1)
                              = hit + (squeeze quote).length - 1 from by omega]
                          exact hLast)
                      omega

/-- 引文非空且命中时，返回的区间长度为正。 -/
theorem locate_length_pos (text quote : List Char) (s l : Nat) (hne : quote ≠ [])
    (h : locate text quote = some (s, l)) : 0 < l := by
  by_cases hq : squeeze quote = []
  · -- 纯空白引文：只有精确命中一条路，此时 l = quote.length > 0
    unfold locate at h
    rw [if_neg hne] at h
    cases hExact : exactAt text quote with
    | none =>
        rw [hExact, if_pos hq] at h
        simp at h
    | some i =>
        rw [hExact] at h
        simp only [Option.some.injEq, Prod.mk.injEq] at h
        obtain ⟨rfl, rfl⟩ := h
        exact List.length_pos_iff.mpr hne
  · have hpos : 0 < (squeeze quote).length := List.length_pos_iff.mpr hq
    have hslice := locate_slice_matches text quote s l h
    have hle : (squeeze quote).length ≤ l := by
      rw [← hslice]
      calc (squeeze ((text.drop s).take l)).length
          ≤ ((text.drop s).take l).length := List.length_filter_le _ _
        _ ≤ l := List.length_take_le ..
    omega

/-- ⑤ 完备性（本次缺陷的回归定理）：去空白后能匹配就一定定位成功。 -/
theorem locate_complete (text quote : List Char) (hneedle : squeeze quote ≠ [])
    (h : ∃ pre suf, squeeze text = pre ++ squeeze quote ++ suf) :
    (locate text quote).isSome := by
  obtain ⟨pre, suf, hsplit⟩ := h
  have hin : ((squeeze text).drop pre.length).take (squeeze quote).length = squeeze quote := by
    rw [hsplit, List.append_assoc, List.drop_left, List.take_left]
  unfold locate
  by_cases hempty : quote = []
  · -- 空引文的 needle 也是空，与 `hneedle` 矛盾
    have : squeeze quote = [] := by rw [hempty]; rfl
    exact absurd this hneedle
  · rw [if_neg hempty]
    cases hExact : exactAt text quote with
    | some i => rfl
    | none =>
        dsimp only
        rw [if_neg hneedle]
        have hsome := findInfix_some_of_prefix (squeeze text) (squeeze quote) pre.length hin
        obtain ⟨hit, hhit⟩ := Option.isSome_iff_exists.mp hsome
        rw [hhit]
        have hlenTotal : hit + (squeeze quote).length ≤ (squeeze text).length := by
          have hspec := findInfix_spec (squeeze text) (squeeze quote) hit hhit
          have hmin : min (squeeze quote).length ((squeeze text).drop hit).length
              = (squeeze quote).length := by
            simpa [List.length_take] using congrArg List.length hspec
          have hle : (squeeze quote).length ≤ ((squeeze text).drop hit).length :=
            hmin ▸ Nat.min_le_right _ _
          rw [List.length_drop] at hle
          have hpos : 0 < (squeeze quote).length := List.length_pos_iff.mpr hneedle
          omega
        have hneedleLen : 0 < (squeeze quote).length := by
          cases hq : squeeze quote with
          | nil => exact absurd hq hneedle
          | cons _ _ => simp
        have hfirst := (nthNonSpace_isSome text hit).mpr (by omega)
        obtain ⟨start, hstart⟩ := Option.isSome_iff_exists.mp hfirst
        have hlast := (nthNonSpace_isSome text (hit + (squeeze quote).length - 1)).mpr (by omega)
        obtain ⟨last, hlast⟩ := Option.isSome_iff_exists.mp hlast
        simp [hstart, hlast]

/-! ### 反例（修复前） -/

/-- 跨段落拼接的最小形态：正文「甲。⏎⏎乙。」，引文把两段拼成「甲。乙。」。 -/
def crossParagraphText : List Char := ['甲', '。', '\n', '\n', '乙', '。']

/-- 模型引文：丢掉段落之间的空行。 -/
def crossParagraphQuote : List Char := ['甲', '。', '乙', '。']

/-- 反例（修复前）：内容逐字正确（去空白后完全一致），精确查找却找不到，整条被拒。 -/
theorem legacy_rejects_cross_paragraph :
    legacyHitB crossParagraphText crossParagraphQuote = false := by
  decide

/-- 修复后：同一条引文命中，区间从 0 开始、长度 6（覆盖两段之间的空行）。 -/
theorem cross_paragraph_span :
    locate crossParagraphText crossParagraphQuote = some (0, 6) := by
  decide

/-- 该区间切片就是含空行的原文（`QuoteHash` 哈希的正是这 6 个字符）。 -/
theorem cross_paragraph_slice :
    (crossParagraphText.drop 0).take 6 = ['甲', '。', '\n', '\n', '乙', '。'] := by
  decide

end LongeFormal.Novel.ReviewQuoteLocation
