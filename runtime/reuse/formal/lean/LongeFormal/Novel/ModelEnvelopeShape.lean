/-
# novel-model-envelope-shape：模型输出信封的“形状漂移”宽容读取

## 对应 C# 源
- `src/Longe.Novel.Production/INovelGenerationModel.cs`
  - `NovelEnvelopeJson.TryParseArray`：根包装（`{ "concepts": [...] }` 且**恰好一个**数组属性）才解开。
  - `NovelEnvelopeJson.TryParse`：单对象信封。
  - `NovelEnvelopeJson.Flatten`：展平规则（`、` 连接数组元素；`键：值` 再以 `；` 连接对象属性）。
  - `NovelEnvelopeJson.LenientStringConverter.Read`：字符串字段的宽容读取（字符串原样、数字/布尔取
    字面文本、对象/数组展平）。
  - `NovelEnvelopeJson.LenientStringListConverter.Read`：字符串列表字段的宽容读取（单串成一项、
    空白串成空列表、数组逐元素展平、其它容器展平成一项）。
  - `NovelEnvelopeJson.Serialize` / `Canonicalize` / `ToElement`：写出路径，形状与宽容前逐字节一致
    （两个转换器的 `Write` 都写标准 JSON 形状）。
- `src/Longe.Novel.Production.Local/NovelPlanningService.cs`
  - `GenerateConceptsAsync`：概念信封解析入口（真实输出的形状漂移在这里让开书每次 422）。
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - `PlanEnvelopeProbe` / `ChapterDraftEnvelope` 的解析（章纲与起草信封走同一入口）。

## 建模
抽象 JSON 值 `Value`：字符串 / 数字（按字面文本）/ 布尔 / null / 数组 / 对象（有序键值对）。
两类字段各给两套规则：
- 文本字段：`strictText`（只接受字符串）与 `lenientText`（其余形状按 `flatten` 展平）。
- 文本列表字段：`strictList`（只接受字符串数组）与 `lenientList`（单串、空白串、标量、对象、嵌套数组）。

`flatten` 返回**片段序列**（键名、叶子原文、分隔符），`render` 把片段按顺序拼接成实际文本；这样
“不伪造”（每个片段都来自输入或就是结构分隔符）与“不丢内容”（每个叶子原文都是展平片段之一）
都是对着实现里真正使用的规则陈述的。`Payload` 区分“可解析成 `Value`”与“非 JSON / 截断”，
用来陈述“解析失败保持失败”；`unwrapped` 陈述根包装解开的唯一性条件。

## 抽象掉的东西
- 真正的 JSON 词法与解析器：截断/非 JSON 都归为 `Payload.malformed`（谁也不会被宽容成成功）。
- `System.Text.Json` 的类型转换器机制、零拷贝读取与错误定位。
- 字符串空白判定抽象成 `blank`（逐字符 `char.IsWhiteSpace` 的全量判断）。
- 键名只作为展平文本的一部分出现，不建模键重名/转义细节；不建模字段缺席（仍是 null）。
-/

namespace LongeFormal.Novel.ModelEnvelopeShape

/-- 抽象 JSON 值。数字与布尔按**字面文本**建模（展平时就取字面），null 不含叶子内容。 -/
inductive Value where
  | str (text : String)
  | num (literal : String)
  | bool (flag : Bool)
  | null
  | arr (items : List Value)
  | obj (fields : List (String × Value))

/-- 数组元素之间的分隔符（实现：`、`）。 -/
def itemSep : String := "、"

/-- 对象属性之间的分隔符（实现：`；`）。 -/
def fieldSep : String := "；"

/-- 键与值之间的分隔符（实现：`：`）。 -/
def keySep : String := "："

mutual
/-- 输入里全部**内容叶子**的原文：字符串、数字字面、布尔字面。 -/
def leaves : Value → List String
  | .str text => [text]
  | .num literal => [literal]
  | .bool flag => [if flag then "true" else "false"]
  | .null => []
  | .arr items => leavesItems items
  | .obj fields => leavesFields fields

/-- 数组元素逐个取叶子。 -/
def leavesItems : List Value → List String
  | [] => []
  | item :: rest => leaves item ++ leavesItems rest

/-- 对象属性逐个取值叶子。 -/
def leavesFields : List (String × Value) → List String
  | [] => []
  | (_, value) :: rest => leaves value ++ leavesFields rest

/-- 输入里出现在任意深度的键名（展平时会作为文本片段出现）。 -/
def keys : Value → List String
  | .obj fields => keysFields fields
  | .arr items => keysItems items
  | _ => []

/-- 数组元素逐个取键名。 -/
def keysItems : List Value → List String
  | [] => []
  | item :: rest => keys item ++ keysItems rest

/-- 对象属性逐个取键名（先本层键，再值里的键）。 -/
def keysFields : List (String × Value) → List String
  | [] => []
  | (name, value) :: rest => name :: (keys value ++ keysFields rest)
end

/-- 把若干片段序列用分隔符连接成一个片段序列。 -/
def joined (sep : String) : List (List String) → List String
  | [] => []
  | [chunks] => chunks
  | chunks :: rest => chunks ++ [sep] ++ joined sep rest

mutual
/-- 展平（与 C# `NovelEnvelopeJson.Flatten` 同一规则），返回片段序列。 -/
def flatten : Value → List String
  | .str text => [text]
  | .num literal => [literal]
  | .bool flag => [if flag then "true" else "false"]
  | .null => []
  | .arr items => joined itemSep (flattenItems items)
  | .obj fields => joined fieldSep (flattenFields fields)

/-- 数组元素逐个展平。 -/
def flattenItems : List Value → List (List String)
  | [] => []
  | item :: rest => flatten item :: flattenItems rest

/-- 对象属性逐个展平成 `键：值`。 -/
def flattenFields : List (String × Value) → List (List String)
  | [] => []
  | (name, value) :: rest => ([name, keySep] ++ flatten value) :: flattenFields rest
end

/-- 片段拼接成文本（实现里就是这些片段顺序拼起来的字符串）。 -/
def concatChunks : List String → String
  | [] => ""
  | chunk :: rest => chunk ++ concatChunks rest

/-- 展平后得到的文本。 -/
def render (value : Value) : String := concatChunks (flatten value)

/-- 空白串判定（抽象 `string.IsNullOrWhiteSpace`）。 -/
def blank (text : String) : Bool := text.all Char.isWhitespace

/-! ## 修复前的严格规则 -/

/-- 修复前：文本字段只接受字符串。 -/
def strictText : Value → Option String
  | .str text => some text
  | _ => none

/-- 数组里每一项是否都是字符串。 -/
def allTexts : List Value → Bool
  | [] => true
  | .str _ :: rest => allTexts rest
  | _ :: _ => false

/-- 取出（已知全是字符串的）数组里的字符串。 -/
def textArray : List Value → List String
  | [] => []
  | .str text :: rest => text :: textArray rest
  | _ :: _ => []

/-- 修复前：文本列表字段只接受字符串数组。 -/
def strictList : Value → Option (List String)
  | .arr items => if allTexts items then some (textArray items) else none
  | _ => none

/-! ## 修复后的宽容规则 -/

/-- 修复后：文本字段接受任意形状；JSON null 仍由序列化器按 null 处理，转换器不被调用。 -/
def lenientText : Value → Option String
  | .null => none
  | value => some (render value)

/-- 修复后：文本列表字段接受单串（空白串为空列表）、数组、标量与其它容器。 -/
def lenientList : Value → Option (List String)
  | .null => none
  | .str text => some (if blank text then [] else [text])
  | .arr items => some (items.map render)
  | value => some (if render value = "" then [] else [render value])

/-- 解析输入：只有真正可解析成 JSON 值的才进规则；非 JSON / 截断一律 `malformed`。 -/
inductive Payload where
  | json (value : Value)
  | malformed

/-- 根包装：根是数组就直接用；根是对象时，**恰好一个**数组属性才解开；其余一律失败。 -/
def unwrapped : Value → Option (List Value)
  | .arr items => some items
  | .obj fields =>
      match fields.filterMap (fun field => match field.2 with
        | .arr items => some items
        | _ => none) with
      | [items] => some items
      | _ => none
  | _ => none

/-- 修复前的数组信封解析。 -/
def strictParseArray : Payload → Option (List String)
  | .json value => strictList value
  | .malformed => none

/-- 修复后的数组信封解析（先解根包装，再按宽容规则读每个元素）。 -/
def lenientParseArray : Payload → Option (List String)
  | .json value =>
      match unwrapped value with
      | some items => some (items.map render)
      | none => none
  | .malformed => none

/-! ## 反例：修复前的规则拒绝两种真实输出形状 -/

/-- 真实输出（32768 上限）的形状：`firstThreeChapters` 是 `{chapter,title,summary}` 对象数组。
    标题与摘要是手写的合成文字，不用那次试跑的原文（#124）。 -/
def chapterValues : List Value :=
  [ .obj [("chapter", .num "1"), ("title", .str "台风前夜"), ("summary", .str "观测员在台风前夜检查风速计")],
    .obj [("chapter", .num "2"), ("title", .str "迟到的补给船"), ("summary", .str "补给船晚了两天才靠岸")],
    .obj [("chapter", .num "3"), ("title", .str "旧日志"), ("summary", .str "站长翻出十年前的观测日志")] ]

/-- 真实输出（8192 上限）的形状：`minimalWorldRules` 等列表字段给成了**一个字符串**。
    文字是手写的合成句子，不用那次试跑的原文（#124）。 -/
def singleStringRules : String := "海岛气象站，没有超自然现象。台风过境按真实节奏推进。"

/-- 反例 1（修复前）：对象数组的三章被判“不可解析”，真实开书就此 422。 -/
theorem legacy_list_rejects_object_array_chapters :
    strictList (.arr chapterValues) = none := by decide

/-- 反例 2（修复前）：列表字段给单个字符串同样被判“不可解析”。 -/
theorem legacy_list_rejects_single_string :
    strictList (.str singleStringRules) = none := by decide

/-- 反例 3（修复前）：文本字段给成对象也被判“不可解析”。 -/
theorem legacy_text_rejects_object :
    strictText (.obj [("章", .str "第一章")]) = none := by decide

/-- 修复后同一形状可读出 3 条文本（每条都含原对象里的标题与摘要原文，见下一节不丢内容定理）。 -/
theorem lenient_list_reads_object_array_chapters :
    lenientList (.arr chapterValues) = some (chapterValues.map render) := rfl

/-- 修复后，单个字符串成为一项（不再整段丢弃）。 -/
theorem lenient_list_reads_single_string :
    lenientList (.str singleStringRules) = some [singleStringRules] := by
  simp [lenientList, singleStringRules, blank]

/-! ## (a) 保守扩展：修复前接受的输入，修复后给出完全相同的结果 -/

/-- 字符串值的展平就是它自己（实现里字符串原样返回，不做 trim、不改写）。 -/
theorem render_str (text : String) : render (.str text) = text := by
  simp [render, flatten, concatChunks]

/-- 修复后的文本字段规则在旧规则接受的输入上结果不变。 -/
theorem lenient_text_extends_strict (value : Value) (text : String)
    (h : strictText value = some text) : lenientText value = some text := by
  match value with
  | .str original =>
      simp only [strictText, Option.some.injEq] at h
      subst h
      simp only [lenientText, render_str]
  | .num _ => simp [strictText] at h
  | .bool _ => simp [strictText] at h
  | .null => simp [strictText] at h
  | .arr _ => simp [strictText] at h
  | .obj _ => simp [strictText] at h

/-- 全字符串数组的展平就是逐项取原文（展平不在良构输入上引入任何改动）。 -/
theorem allTexts_true_map_render (items : List Value) (h : allTexts items = true) :
    items.map render = textArray items := by
  induction items with
  | nil => rfl
  | cons item rest ih =>
      cases item with
      | str text =>
          simp only [allTexts] at h
          simp only [List.map_cons, textArray, ih h, render_str]
      | num _ => simp [allTexts] at h
      | bool _ => simp [allTexts] at h
      | null => simp [allTexts] at h
      | arr _ => simp [allTexts] at h
      | obj _ => simp [allTexts] at h

/-- 修复后的列表字段规则在旧规则接受的输入上结果不变。 -/
theorem lenient_list_extends_strict (value : Value) (texts : List String)
    (h : strictList value = some texts) : lenientList value = some texts := by
  match value with
  | .arr items =>
      simp only [strictList] at h
      by_cases hall : allTexts items = true
      · simp only [hall, ite_true, Option.some.injEq] at h
        subst h
        simp only [lenientList, allTexts_true_map_render items hall]
      · simp [hall] at h
  | .str _ => simp [strictList] at h
  | .num _ => simp [strictList] at h
  | .bool _ => simp [strictList] at h
  | .null => simp [strictList] at h
  | .obj _ => simp [strictList] at h

/-- 数组根形状上的保守扩展：修复前接受，修复后结果完全相同（不需要根包装）。 -/
theorem strict_array_extends_lenient (items : List Value) (texts : List String)
    (h : strictParseArray (.json (.arr items)) = some texts) :
    lenientParseArray (.json (.arr items)) = some texts := by
  simp only [strictParseArray, strictList] at h
  by_cases hall : allTexts items = true
  · simp only [hall, ite_true, Option.some.injEq] at h
    subst h
    simp only [lenientParseArray, unwrapped, allTexts_true_map_render items hall]
  · simp [hall] at h

/-! ## (b) 不伪造、不丢内容 -/

/-- 连接后的片段里只可能出现：某个子序列的片段，或分隔符本身。 -/
theorem joined_mem_input (subsets : List (List String)) (sep : String) (chunk : String)
    (h : chunk ∈ joined sep subsets) :
    chunk = sep ∨ ∃ subset ∈ subsets, chunk ∈ subset := by
  induction subsets with
  | nil => simp [joined] at h
  | cons first rest ih =>
      cases rest with
      | nil =>
          simp only [joined] at h
          exact Or.inr ⟨first, by simp, h⟩
      | cons second tail =>
          simp only [joined, List.mem_append, List.mem_singleton] at h
          rcases h with (hfirst | hsep) | hrest
          · exact Or.inr ⟨first, by simp, hfirst⟩
          · exact Or.inl hsep
          · rcases ih hrest with hsep' | ⟨subset, hmem, hin⟩
            · exact Or.inl hsep'
            · exact Or.inr ⟨subset, by simp [hmem], hin⟩

/-- 排在首位的片段：它的任何成员都在连接结果里（单元素列表时连接就是它自己）。 -/
theorem mem_joined_head (sep : String) (first : List String) (chunks : List (List String))
    (chunk : String) (h : chunk ∈ first) : chunk ∈ joined sep (first :: chunks) := by
  cases chunks with
  | nil => simpa [joined] using h
  | cons next rest =>
      simp only [joined, List.mem_append]
      exact Or.inl (Or.inl h)

/-- 后面片段的成员，在首位片段插到前面之后仍在连接结果里。 -/
theorem mem_joined_tail (sep : String) (first : List String) (chunks : List (List String))
    (chunk : String) (h : chunk ∈ joined sep chunks) :
    chunk ∈ joined sep (first :: chunks) := by
  cases chunks with
  | nil => simp [joined] at h
  | cons next rest =>
      cases rest with
      | nil =>
          simp only [joined] at h ⊢
          exact List.mem_append.mpr (Or.inr h)
      | cons second more =>
          simp only [joined]
          exact List.mem_append.mpr (Or.inr h)

/-- 元素在列表里，它的展平片段就在 `flattenItems` 里。 -/
theorem flattenItems_mem_of_mem (items : List Value) (item : Value) (h : item ∈ items) :
    flatten item ∈ flattenItems items := by
  induction items with
  | nil => simp at h
  | cons first rest ih =>
      simp only [flattenItems, List.mem_cons] at h ⊢
      rcases h with rfl | hrest
      · exact Or.inl rfl
      · exact Or.inr (ih hrest)

/-- 属性在列表里，它的 `键：值` 片段就在 `flattenFields` 里。 -/
theorem flattenFields_mem_of_mem (fields : List (String × Value)) (field : String × Value)
    (h : field ∈ fields) :
    ([field.1, keySep] ++ flatten field.2) ∈ flattenFields fields := by
  induction fields with
  | nil => simp at h
  | cons first rest ih =>
      simp only [flattenFields, List.mem_cons] at h ⊢
      rcases h with rfl | hrest
      · exact Or.inl rfl
      · exact Or.inr (ih hrest)

/-- `键：值` 片段里的成员：是键名、是 `：`，或者是值里的片段。 -/
theorem pair_chunks (name : String) (value : Value) (chunk : String)
    (h : chunk ∈ [name, keySep] ++ flatten value) :
    chunk = name ∨ chunk = keySep ∨ chunk ∈ flatten value := by
  rcases List.mem_append.mp h with hname | hvalue
  · rcases List.mem_cons.mp hname with rfl | hcolon
    · exact Or.inl rfl
    · rcases List.mem_cons.mp hcolon with rfl | hnil
      · exact Or.inr (Or.inl rfl)
      · simp at hnil
  · exact Or.inr (Or.inr hvalue)

/-- 元素在列表里，它的叶子就在 `leavesItems` 里。 -/
theorem leavesItems_mem_of_mem (items : List Value) (item : Value) (leaf : String)
    (hitem : item ∈ items) (hleaf : leaf ∈ leaves item) : leaf ∈ leavesItems items := by
  induction items with
  | nil => simp at hitem
  | cons first rest ih =>
      simp only [leavesItems, List.mem_append, List.mem_cons] at hitem ⊢
      rcases hitem with rfl | hitem
      · exact Or.inl hleaf
      · exact Or.inr (ih hitem)

/-- 元素在列表里，它的键名就在 `keysItems` 里。 -/
theorem keysItems_mem_of_mem (items : List Value) (item : Value) (key : String)
    (hitem : item ∈ items) (hkey : key ∈ keys item) : key ∈ keysItems items := by
  induction items with
  | nil => simp at hitem
  | cons first rest ih =>
      simp only [keysItems, List.mem_append, List.mem_cons] at hitem ⊢
      rcases hitem with rfl | hitem
      · exact Or.inl hkey
      · exact Or.inr (ih hitem)

/-- 属性在列表里，值里的叶子也在 `leavesFields` 里。 -/
theorem leavesFields_mem_of_mem (fields : List (String × Value)) (field : String × Value)
    (leaf : String) (hfield : field ∈ fields) (hleaf : leaf ∈ leaves field.2) :
    leaf ∈ leavesFields fields := by
  induction fields with
  | nil => simp at hfield
  | cons first rest ih =>
      simp only [leavesFields, List.mem_append, List.mem_cons] at hfield ⊢
      rcases hfield with rfl | hfield
      · exact Or.inl hleaf
      · exact Or.inr (ih hfield)

/-- 属性在列表里，本层键名就在 `keysFields` 里。 -/
theorem keysFields_mem_of_name (fields : List (String × Value)) (field : String × Value)
    (h : field ∈ fields) : field.1 ∈ keysFields fields := by
  induction fields with
  | nil => simp at h
  | cons first rest ih =>
      simp only [keysFields, List.mem_cons] at h ⊢
      rcases h with rfl | hrest
      · exact Or.inl rfl
      · exact Or.inr (List.mem_append.mpr (Or.inr (ih hrest)))

/-- 属性在列表里，值里的键名也在 `keysFields` 里。 -/
theorem keysFields_mem_of_keys (fields : List (String × Value)) (field : String × Value)
    (key : String) (h : field ∈ fields) (hkey : key ∈ keys field.2) :
    key ∈ keysFields fields := by
  induction fields with
  | nil => simp at h
  | cons first rest ih =>
      simp only [keysFields, List.mem_cons] at h ⊢
      rcases h with rfl | hrest
      · exact Or.inr (List.mem_append.mpr (Or.inl hkey))
      · exact Or.inr (List.mem_append.mpr (Or.inr (ih hrest)))

mutual
/-- 每个值的展平片段都来自输入（或字段键名、结构分隔符）；不新造内容。 -/
theorem flatten_mem_input : (value : Value) → (chunk : String) → chunk ∈ flatten value →
    chunk ∈ leaves value ∨ chunk ∈ keys value ∨
      chunk = itemSep ∨ chunk = fieldSep ∨ chunk = keySep
  | .str text, chunk, h => by
      simp only [flatten, List.mem_singleton] at h
      subst h
      exact Or.inl (by simp [leaves])
  | .num literal, chunk, h => by
      simp only [flatten, List.mem_singleton] at h
      subst h
      exact Or.inl (by simp [leaves])
  | .bool flag, chunk, h => by
      simp only [flatten, List.mem_singleton] at h
      subst h
      exact Or.inl (by simp [leaves])
  | .null, chunk, h => by simp [flatten] at h
  | .arr items, chunk, h => by
      have hjoined : chunk ∈ joined itemSep (flattenItems items) := by
        simpa only [flatten] using h
      rcases flattenItems_in items chunk hjoined with hleaf | hkey | hsep | hfsep | hksep
      · exact Or.inl (by simpa only [leaves] using hleaf)
      · exact Or.inr (Or.inl (by simpa only [keys] using hkey))
      · exact Or.inr (Or.inr (Or.inl hsep))
      · exact Or.inr (Or.inr (Or.inr (Or.inl hfsep)))
      · exact Or.inr (Or.inr (Or.inr (Or.inr hksep)))
  | .obj fields, chunk, h => by
      have hjoined : chunk ∈ joined fieldSep (flattenFields fields) := by
        simpa only [flatten] using h
      rcases flattenFields_in fields chunk hjoined with hleaf | hkey | hsep | hfsep | hksep
      · exact Or.inl (by simpa only [leaves] using hleaf)
      · exact Or.inr (Or.inl (by simpa only [keys] using hkey))
      · exact Or.inr (Or.inr (Or.inl hsep))
      · exact Or.inr (Or.inr (Or.inr (Or.inl hfsep)))
      · exact Or.inr (Or.inr (Or.inr (Or.inr hksep)))

/-- 数组展平片段逐个来自元素或 `、`。 -/
theorem flattenItems_in : (items : List Value) → (chunk : String) →
    chunk ∈ joined itemSep (flattenItems items) →
    chunk ∈ leavesItems items ∨ chunk ∈ keysItems items ∨
      chunk = itemSep ∨ chunk = fieldSep ∨ chunk = keySep
  | [], chunk, h => by simp [flattenItems, joined] at h
  | [item], chunk, h => by
      simp only [flattenItems, joined] at h
      rcases flatten_mem_input item chunk h with hleaf | hkey | hsep | hfsep | hksep
      · exact Or.inl (leavesItems_mem_of_mem [item] item chunk (by simp) hleaf)
      · exact Or.inr (Or.inl (keysItems_mem_of_mem [item] item chunk (by simp) hkey))
      · exact Or.inr (Or.inr (Or.inl hsep))
      · exact Or.inr (Or.inr (Or.inr (Or.inl hfsep)))
      · exact Or.inr (Or.inr (Or.inr (Or.inr hksep)))
  | item :: second :: tail, chunk, h => by
      have hunion : chunk ∈ flatten item ++ [itemSep] ++
          joined itemSep (flattenItems (second :: tail)) := by
        simpa only [flattenItems, joined] using h
      rcases List.mem_append.mp hunion with hfirst | hrest
      · rcases List.mem_append.mp hfirst with hin | hsep
        · rcases flatten_mem_input item chunk hin with hleaf | hkey | hsep' | hfsep | hksep
          · exact Or.inl (leavesItems_mem_of_mem _ item chunk (by simp) hleaf)
          · exact Or.inr (Or.inl (keysItems_mem_of_mem _ item chunk (by simp) hkey))
          · exact Or.inr (Or.inr (Or.inl hsep'))
          · exact Or.inr (Or.inr (Or.inr (Or.inl hfsep)))
          · exact Or.inr (Or.inr (Or.inr (Or.inr hksep)))
        · exact Or.inr (Or.inr (Or.inl (by simpa using hsep)))
      · rcases flattenItems_in (second :: tail) chunk hrest with hleaf | hkey | hsep | hfsep | hksep
        · exact Or.inl (by
            simp only [leavesItems]
            exact List.mem_append.mpr (Or.inr hleaf))
        · exact Or.inr (Or.inl (by
            simp only [keysItems]
            exact List.mem_append.mpr (Or.inr hkey)))
        · exact Or.inr (Or.inr (Or.inl hsep))
        · exact Or.inr (Or.inr (Or.inr (Or.inl hfsep)))
        · exact Or.inr (Or.inr (Or.inr (Or.inr hksep)))

/-- 对象展平片段逐个来自键名、`：`、值片段或 `；`。 -/
theorem flattenFields_in : (fields : List (String × Value)) → (chunk : String) →
    chunk ∈ joined fieldSep (flattenFields fields) →
    chunk ∈ leavesFields fields ∨ chunk ∈ keysFields fields ∨
      chunk = itemSep ∨ chunk = fieldSep ∨ chunk = keySep
  | [], chunk, h => by simp [flattenFields, joined] at h
  | [field], chunk, h => by
      simp only [flattenFields, joined] at h
      rcases pair_chunks field.1 field.2 chunk h with hname | hcolon | hvalue
      · exact Or.inr (Or.inl (by
          subst hname
          exact keysFields_mem_of_name [field] field (by simp)))
      · exact Or.inr (Or.inr (Or.inr (Or.inr (by simpa using hcolon))))
      · rcases flatten_mem_input field.2 chunk hvalue with hleaf | hkey | hsep | hfsep | hksep
        · exact Or.inl (leavesFields_mem_of_mem [field] field chunk (by simp) hleaf)
        · exact Or.inr (Or.inl (keysFields_mem_of_keys [field] field chunk (by simp) hkey))
        · exact Or.inr (Or.inr (Or.inl hsep))
        · exact Or.inr (Or.inr (Or.inr (Or.inl hfsep)))
        · exact Or.inr (Or.inr (Or.inr (Or.inr hksep)))
  | field :: second :: tail, chunk, h => by
      have hunion : chunk ∈ ([field.1, keySep] ++ flatten field.2) ++ [fieldSep] ++
          joined fieldSep (flattenFields (second :: tail)) := by
        simpa only [flattenFields, joined] using h
      rcases List.mem_append.mp hunion with hfirst | hrest
      · rcases List.mem_append.mp hfirst with hpair | hsep
        · rcases pair_chunks field.1 field.2 chunk hpair with hname | hcolon | hvalue
          · exact Or.inr (Or.inl (by
              subst hname
              exact keysFields_mem_of_name _ field (by simp)))
          · exact Or.inr (Or.inr (Or.inr (Or.inr (by simpa using hcolon))))
          · rcases flatten_mem_input field.2 chunk hvalue with hleaf | hkey | hsep' | hfsep | hksep
            · exact Or.inl (leavesFields_mem_of_mem _ field chunk (by simp) hleaf)
            · exact Or.inr (Or.inl (keysFields_mem_of_keys _ field chunk (by simp) hkey))
            · exact Or.inr (Or.inr (Or.inl hsep'))
            · exact Or.inr (Or.inr (Or.inr (Or.inl hfsep)))
            · exact Or.inr (Or.inr (Or.inr (Or.inr hksep)))
        · exact Or.inr (Or.inr (Or.inr (Or.inl (by simpa using hsep))))
      · rcases flattenFields_in (second :: tail) chunk hrest with hleaf | hkey | hsep | hfsep | hksep
        · exact Or.inl (by
            simp only [leavesFields]
            exact List.mem_append.mpr (Or.inr hleaf))
        · refine Or.inr (Or.inl ?_)
          simp only [keysFields, List.mem_cons]
          exact Or.inr (List.mem_append.mpr (Or.inr hkey))
        · exact Or.inr (Or.inr (Or.inl hsep))
        · exact Or.inr (Or.inr (Or.inr (Or.inl hfsep)))
        · exact Or.inr (Or.inr (Or.inr (Or.inr hksep)))
end

mutual
/-- 输入里的每个叶子原文都是展平结果的一个片段（不丢内容；`render` 就是这些片段的顺序拼接）。 -/
theorem leaves_mem_flatten : (value : Value) → (leaf : String) → leaf ∈ leaves value →
    leaf ∈ flatten value
  | .str text, leaf, h => by simpa [leaves, flatten] using h
  | .num literal, leaf, h => by simpa [leaves, flatten] using h
  | .bool flag, leaf, h => by simpa [leaves, flatten] using h
  | .null, leaf, h => by simp [leaves] at h
  | .arr items, leaf, h => by
      have hin : leaf ∈ leavesItems items := by simpa only [leaves] using h
      simpa only [flatten] using leavesItems_mem_flatten items leaf hin
  | .obj fields, leaf, h => by
      have hin : leaf ∈ leavesFields fields := by simpa only [leaves] using h
      simpa only [flatten] using leavesFields_mem_flatten fields leaf hin

/-- 数组的叶子都在元素展平结果的连接里。 -/
theorem leavesItems_mem_flatten : (items : List Value) → (leaf : String) →
    leaf ∈ leavesItems items → leaf ∈ joined itemSep (flattenItems items)
  | [], leaf, h => by simp [leavesItems] at h
  | item :: rest, leaf, h => by
      simp only [leavesItems, List.mem_append] at h
      rcases h with hitem | hrest
      · exact mem_joined_head itemSep (flatten item) (flattenItems rest) leaf
          (leaves_mem_flatten item leaf hitem)
      · exact mem_joined_tail itemSep (flatten item) (flattenItems rest) leaf
          (leavesItems_mem_flatten rest leaf hrest)

/-- 对象的叶子都在属性展平结果的连接里（键名与分隔符不参与“不丢内容”）。 -/
theorem leavesFields_mem_flatten : (fields : List (String × Value)) → (leaf : String) →
    leaf ∈ leavesFields fields → leaf ∈ joined fieldSep (flattenFields fields)
  | [], leaf, h => by simp [leavesFields] at h
  | (name, value) :: rest, leaf, h => by
      simp only [leavesFields, List.mem_append] at h
      rcases h with hvalue | hrest
      · exact mem_joined_head fieldSep ([name, keySep] ++ flatten value) (flattenFields rest) leaf
          (List.mem_append.mpr (Or.inr (leaves_mem_flatten value leaf hvalue)))
      · exact mem_joined_tail fieldSep ([name, keySep] ++ flatten value) (flattenFields rest) leaf
          (leavesFields_mem_flatten rest leaf hrest)
end

/-- 单串列表规则（`blank` 分支）读出的那一项就是原字符串。 -/
theorem mem_of_blank_ite (text : String) (items : List String)
    (h : (if blank text then ([] : List String) else [text]) = items)
    (item : String) (hmem : item ∈ items) : item = text := by
  rw [← h] at hmem
  by_cases hblank : blank text = true
  · simp [hblank] at hmem
  · simp only [hblank, Bool.false_eq_true, ite_false] at hmem
    simpa using hmem

/-- 标量/容器回落规则（`render = ""` 分支）读出的那一项就是该值的展平文本。 -/
theorem mem_of_ite_list (text : String) (items : List String)
    (h : (if text = "" then ([] : List String) else [text]) = items)
    (item : String) (hmem : item ∈ items) : item = text := by
  rw [← h] at hmem
  by_cases htext : text = ""
  · simp [htext] at hmem
  · simp only [htext, ite_false] at hmem
    simpa using hmem

/-- 直接子值：数组元素 / 对象属性值。 -/
def children : Value → List Value
  | .arr items => items
  | .obj fields => fields.map (fun field => field.2)
  | _ => []

/-- 列表字段读出的每一项都是某个输入子值的展平文本，或整个输入值的展平文本；
不会有新造文本（实现里列表项只来自 `Flatten`）。 -/
theorem lenient_list_items_come_from_input (value : Value) (items : List String)
    (h : lenientList value = some items) (item : String) (hmem : item ∈ items) :
    item = render value ∨ item ∈ (children value).map render := by
  match value with
  | .null => simp [lenientList] at h
  | .str text =>
      simp only [lenientList, Option.some.injEq] at h
      exact Or.inl (by simpa [render_str text] using mem_of_blank_ite text items h item hmem)
  | .arr array =>
      simp only [lenientList, Option.some.injEq] at h
      subst h
      exact Or.inr hmem
  | .num literal =>
      simp only [lenientList, Option.some.injEq] at h
      exact Or.inl (mem_of_ite_list (render (.num literal)) items h item hmem)
  | .bool flag =>
      simp only [lenientList, Option.some.injEq] at h
      exact Or.inl (mem_of_ite_list (render (.bool flag)) items h item hmem)
  | .obj fields =>
      simp only [lenientList, Option.some.injEq] at h
      exact Or.inl (mem_of_ite_list (render (.obj fields)) items h item hmem)

/-! ## (c) 解析失败保持失败 -/

/-- 非 JSON / 截断的输入在修复前后都“无效”：宽容只放宽形状，不伪造成功。 -/
theorem malformed_stays_invalid :
    strictParseArray .malformed = none ∧ lenientParseArray .malformed = none := by
  constructor <;> rfl

/-- 根对象只有一个**非数组**属性时（既不是数组根，也不是合法包装）仍然无效。 -/
theorem non_array_root_without_wrapper_stays_invalid (field : String × Value)
    (hnotArray : ∀ items, field.2 ≠ .arr items) :
    lenientParseArray (.json (.obj [field])) = none := by
  obtain ⟨name, value⟩ := field
  cases value with
  | arr items => exact absurd rfl (hnotArray items)
  | str text => simp [lenientParseArray, unwrapped]
  | num literal => simp [lenientParseArray, unwrapped]
  | bool flag => simp [lenientParseArray, unwrapped]
  | null => simp [lenientParseArray, unwrapped]
  | obj fields => simp [lenientParseArray, unwrapped]

/-! ## (d) 根包装只在“恰好一个数组属性”时解开 -/

/-- 根是数组：直接按数组解析（与修复前一致，不需要包装）。 -/
theorem unwrapped_passthrough (items : List Value) :
    unwrapped (.arr items) = some items := rfl

/-- 根对象恰好一个数组属性：解开那个数组。 -/
theorem unwrapped_single_array (name : String) (items : List Value) :
    unwrapped (.obj [(name, .arr items)]) = some items := by
  simp [unwrapped]

/-- 根对象有**两个**数组属性：不猜哪一个才是列表，维持失败。 -/
theorem unwrapped_ambiguous_two_arrays (first second : String) (left right : List Value) :
    unwrapped (.obj [(first, .arr left), (second, .arr right)]) = none := by
  simp [unwrapped]

/-- 根对象**零个**数组属性：维持失败。 -/
theorem unwrapped_zero_arrays (first second : String) (left right : Value)
    (hleft : ∀ items, left ≠ .arr items) (hright : ∀ items, right ≠ .arr items) :
    unwrapped (.obj [(first, left), (second, right)]) = none := by
  cases left with
  | arr items => exact absurd rfl (hleft items)
  | str text => simp [unwrapped]
  | num literal => simp [unwrapped]
  | bool flag => simp [unwrapped]
  | null => simp [unwrapped]
  | obj fields => simp [unwrapped]

end LongeFormal.Novel.ModelEnvelopeShape

open LongeFormal.Novel.ModelEnvelopeShape

-- 反例（修复前规则）：两种真实输出形状都被拒绝。
#eval strictList (.arr chapterValues)                            -- none
#eval strictList (.str singleStringRules)                        -- none
#eval strictText (.obj [("章", .str "第一章")])                    -- none
-- 修复后规则：同一批输入可读，且保留原文与叶子。
#eval (lenientList (.arr chapterValues)).map List.length         -- some 3
#eval lenientList (.str singleStringRules)                       -- some [...]
#eval lenientList (.str "   ")                                   -- some []
#eval render (chapterValues.getD 0 (.str ""))                    -- 展平后的第一项
#eval leaves (chapterValues.getD 0 (.str ""))                    -- 叶子原文全在
-- 根包装只在恰好一个数组属性时解开。
#eval (unwrapped (.obj [("concepts", .arr chapterValues)])).map List.length   -- some 3
#eval (unwrapped (.obj [("concepts", .arr chapterValues),
                         ("chapters", .arr [])])).map List.length             -- none
#eval (unwrapped (.obj [("name", .str "废土书店")])).map List.length          -- none
-- 解析失败保持失败。
#eval lenientParseArray .malformed                               -- none
