/-
# novel-exclusion：作者排除项与候选文本的保守判定

## 对应 C# 源
- `src/Longe.Novel.Production.Local/NovelExclusionMatcher.cs`
  - `Evaluate`：按句/分句切分，只在“出现排除词的那个分句”里看修饰语；
    前置否定（`IsNegatedBefore`）或**后置**否定（`NegationsAfter`，“超能力被禁止”）都算，
    但尾巴必须完整；正向提及、双重否定、否定作用在别的成分上一律记 positive。
  - `IsNegatedBefore`：排除词之前是否有作用到它的否定——
    （A）否定标记（`NegationsBefore`，含“不出现/不写/不涉及/不依赖/不用/不靠/避免/杜绝/拒绝/绝无/毫无”）
    与排除词之间只隔连接词；或光杆「不」**紧贴**排除词（“不穿越”）；
    （C）标记与排除词之间是“普通并列项 + 列表连接符”链（“不写梦境、超能力”“没有魔法与超能力”）。
    命中后回看紧前文本并挡住三种写法：
    （E1）以 `DoubleNegationPrefixes` 结尾 ⇒ 双重否定/情态前缀，语义回到正向
    （“不得不穿越”“没法不穿越”“没有禁止穿越”“取消禁止穿越”“无法避免穿越”“没能避免穿越”）；
    （E2）正反问 ⇒ 提问不是否定（“要不要穿越”“有没有穿越”“写不写穿越”“穿不穿越”）；
    （E3）标记是“别/別”且空隙以「的」开头 ⇒ 这是“其他的”（“还有别的穿越”）。
  - `IsCleanImmediate`：紧接段只能是 `AllowedTails`，或“等/之类/等等 + 合格普通项”（“穿越等元素”）。
  - `IsNegationUnit`：尾巴单元是“否定标记/光杆「不」+ 可选连接词 + 合格普通项”——
    “无天降横财”“无系统”“不托梦”是，“无奈主角却能回到过去”“无处不在的是人心”不是。
  - `IsPlainItem`：普通项 ≤12 字、内部不含分句标点，先去掉 `ExemptNouns`
    （超能力/能力/超能/异能/智能/技能/潜能/本能/能量/社会/要素/天使）再查 `PlainItemForbidden`
    （含新增的 之外/以外/除外/除了/例外）。
  - `IsCleanTail`：排除词之后的尾巴是否构成完整否定——
    尾巴 = 紧接段 + 零个或多个并列单元；
    单元之间的连接符分两类（`IsTailUnitOk`）：逗号类（`，`/`,`）只接否定单元，
    列表类（`、`/`或`/`和`/`与`/`與`/`及`/`以及`/`或者`）还接普通并列项。
- `src/Longe.Novel.Production.Local/NovelPlanningService.cs`
  - `DecideDirectionAsync` 用该判定替代旧的子串匹配。
  - `ConceptSystemPrompt`：（D）要求模型干脆不写被排除的元素（否定句也不写）。

## 建模
分句级投影是 `Occurrence`：`attached`（否定标记是否作用到这个词）、`doubleNegation`（是否双重否定）、
`mentioned`（是否出现）。`polarity` 把它归类为 neg/pos/absent；`clauseViolates` / `verdict` 给出保守结论。

成员级判定另外建成 `Hit`：`marker`（否定标记命中）、`bareNegation`（光杆「不」紧贴）、
`gapOk`（只隔连接词）、`chain`（“普通并列项 + 列表连接符”链）、`after`（后置否定）、
`preceding`（紧前缀）、`tail`（尾巴）。

紧前缀 `Preceding` 记四条**原始事实**，两套规则各自解释它们（G3）：
`legacyDouble`（origin/main 就有的 11 个双重否定前缀）、`modalDouble`（本轮 E1 追加的情态/存在否定/
免于否定/取消类前缀）、`aNotA`（E2 正反问）、`otherBie`（E3「别的」）。
`blocksOriginMain` 只认 `legacyDouble`；`blocks` 还认 `modalDouble` 与 `aNotA`。
`attachesOriginMain` 只有“标记 + 空隙”一条路径；`attaches` 还认光杆「不」与前置链，并排除「别的」。
`exemptsOriginMain` 用旧尾巴规则（末端只能是紧接段）；`exempts =
¬blocks ∧ (attaches ∨ after) ∧ tailComplete` 把后置否定路径（G1）与单元尾巴都纳入。

“附着”和“尾巴”都建成**单元序列**：单元 `Seg` 分否定单元 / 合格的普通并列项 / 不合格项，
连接符 `Link` 分逗号类与列表类，`segOk` 决定某类连接符是否接受某个单元；
`unitOk` 是前置链的收窄规则（G2：只接受「列表连接符 + 合格普通项」）。

## 抽象掉的东西
- 中文词法与标点细节、否定标记词表、连接词白名单、`AllowedTails` 落字——由 C# 规则与单元测试覆盖。
- 普通项的词表细节：长度上限、分句标点、禁止词表、以及 F3 的名词豁免
  （**建模假设**：名词行（超能力/能力/社会/要素…）在 C# 里先被剥掉再查禁止词，因此“超能力”“黑社会”
  可以是合格普通项，而“主角能获得能力”剥掉「能力」后仍含“能/获得”，照样不合格；模型只记
  `Seg.plain` / `Seg.bad` 两种结果，不区分是哪一条词表判定出来的）。
- 语义判断本身：不声称能证明自然语言语义。
-/

namespace LongeFormal.Novel.ExclusionMatching

/-- 一次排除词出现的可判定面。 -/
structure Occurrence where
  /-- 是否出现该排除词。 -/
  mentioned : Bool
  /-- 否定标记是否**作用到这个词**（中间只隔连接词）。 -/
  attached : Bool
  /-- 是否是双重否定（“不是没有…”“不能没有…”）。 -/
  doubleNegation : Bool
  deriving DecidableEq, Repr

/-- 归类：只有“作用到该词、且不是双重否定”的否定才算 negated；其余出现都按正向处理。 -/
inductive Polarity where
  | neg | pos | absent
  deriving DecidableEq, Repr

def polarity (occurrence : Occurrence) : Polarity :=
  if occurrence.mentioned = false then .absent
  else if occurrence.attached && occurrence.doubleNegation = false then .neg
  else .pos

/-- 一个分句是否已经构成冲突（出现任一正向提及）。 -/
def clauseViolates (clause : List Occurrence) : Bool :=
  clause.any (fun occurrence => polarity occurrence == .pos)

/-- 整体结论：有正向 ⇒ 冲突；只有否定 ⇒ 不冲突；完全没提 ⇒ 不冲突。 -/
inductive Verdict where
  | violated | negatedOnly | notMentioned
  deriving DecidableEq, Repr

def verdict (clauses : List (List Occurrence)) : Verdict :=
  if clauses.any clauseViolates then .violated
  else if clauses.any (fun clause => clause.any (fun o => polarity o == .neg)) then .negatedOnly
  else .notMentioned

/-! ## 回归定理 -/

/-- 是否存在正向提及。 -/
def hasPositive (clauses : List (List Occurrence)) : Bool :=
  clauses.any clauseViolates

/-- 是否存在（作用到该词的）否定。 -/
def hasNegative (clauses : List (List Occurrence)) : Bool :=
  clauses.any (fun clause => clause.any (fun occurrence => polarity occurrence == .neg))

/-- 明确否定（附着的“没有/禁止”）不算违反。 -/
theorem explicit_negation_not_violated (clauses : List (List Occurrence))
    (h : ∀ clause occurrence, clause ∈ clauses → occurrence ∈ clause →
      polarity occurrence = .neg ∨ polarity occurrence = .absent) :
    verdict clauses ≠ .violated := by
  have hno : clauses.any clauseViolates = false := by
    apply List.any_eq_false.mpr
    intro clause hclause
    intro htrue
    rcases List.any_eq_true.mp htrue with ⟨occurrence, hocc, hposTrue⟩
    rcases h clause occurrence hclause hocc with hneg | habsent
    · simp [hneg] at hposTrue
    · simp [habsent] at hposTrue
  unfold verdict
  rw [hno]
  by_cases hn : ∃ clause, clause ∈ clauses ∧ ∃ occurrence, occurrence ∈ clause
      ∧ polarity occurrence = Polarity.neg
  · simp [hn]
  · simp [hn]

/-- 正向提及就是违反（“主角拥有超能力”）。 -/
theorem positive_mention_violates (clauses : List (List Occurrence)) (clause : List Occurrence)
    (occurrence : Occurrence) (hclause : clause ∈ clauses) (hocc : occurrence ∈ clause)
    (hpos : polarity occurrence = .pos) : verdict clauses = .violated := by
  have hclausePos : clauseViolates clause = true := by
    rw [clauseViolates, List.any_eq_true]
    exact ⟨occurrence, hocc, by simp [hpos]⟩
  have hpositives : clauses.any clauseViolates = true := by
    apply List.any_eq_true.mpr
    exact ⟨clause, hclause, hclausePos⟩
  unfold verdict
  rw [hpositives]
  simp

/-- 同一文本里既有否定又有正向：仍按冲突处理，不能因为出现“没有”就放行。 -/
theorem mixed_negation_and_positive_violates (clauses : List (List Occurrence))
    (clause : List Occurrence) (positive : Occurrence)
    (hclause : clause ∈ clauses) (hpos : positive ∈ clause)
    (hposPolarity : polarity positive = .pos) :
    verdict clauses = .violated := by
  exact positive_mention_violates clauses clause positive hclause hpos hposPolarity

/-- 双重否定不能误放行：“不是没有超能力”“不能没有超能力”按正向处理。 -/
theorem double_negation_counts_as_positive (occurrence : Occurrence)
    (hmentioned : occurrence.mentioned = true) (hattached : occurrence.attached = true)
    (hdouble : occurrence.doubleNegation = true) :
    polarity occurrence = .pos := by
  simp [polarity, hmentioned, hattached, hdouble]

/-- 否定作用在别的成分上（连接词不匹配）同样按正向处理。 -/
theorem detached_negation_is_positive (occurrence : Occurrence)
    (hmentioned : occurrence.mentioned = true) (hattached : occurrence.attached = false) :
    polarity occurrence = .pos := by
  simp [polarity, hmentioned, hattached]

/-- 否定只在本分句内有效：另一个分句里的正向提及照样冲突。 -/
theorem negation_elsewhere_does_not_excuse (clauses : List (List Occurrence))
    (violating : List Occurrence) (positive : Occurrence)
    (hposClause : violating ∈ clauses) (hpos : positive ∈ violating)
    (hposPolarity : polarity positive = .pos) :
    verdict clauses = .violated := by
  exact positive_mention_violates clauses violating positive hposClause hpos hposPolarity

/-- 完全没提到排除项时不算冲突。 -/
theorem not_mentioned_not_violated (clauses : List (List Occurrence))
    (h : ∀ clause occurrence, clause ∈ clauses → occurrence ∈ clause →
      polarity occurrence = .absent) :
    verdict clauses ≠ .violated := by
  have hno : clauses.any clauseViolates = false := by
    apply List.any_eq_false.mpr
    intro clause hclause
    intro htrue
    rcases List.any_eq_true.mp htrue with ⟨occurrence, hocc, hposTrue⟩
    have habsent := h clause occurrence hclause hocc
    simp [habsent] at hposTrue
  unfold verdict
  rw [hno]
  by_cases hn : ∃ clause, clause ∈ clauses ∧ ∃ occurrence, occurrence ∈ clause
      ∧ polarity occurrence = Polarity.neg
  · simp [hn]
  · simp [hn]

/-! ## 附着、紧前缀与尾巴：单元 + 连接符序列（NV-011 / NV-017 / NV-018）

真机复核把“什么算否定”的边界一步步推开了：

- NV-009（收紧）：光有否定标记不够，“超能力不存在限制”“被禁止但主角偷偷使用”
  这类改写了语义的句子必须交作者决策——尾巴只能是紧接段（`AllowedTails`）。
- NV-011 / NV-016：排除词后面跟着**另一个并列否定项**（“无神怪、无穿越、无天降横财”）不是改写语义。
- NV-017：附着与尾巴都建成单元序列——否定单元、合格的普通并列项、不合格项；
  连接符分逗号类与列表类；光杆「不」只有紧贴才算否定。
- NV-018（本轮）：真实输出里还有两类错判，**两个方向**都要修。
  1. 假阴性：情态/双重否定前缀（E1：“不得不穿越”“没法不穿越”“没有禁止穿越”“取消禁止穿越”
     “无法避免穿越”）、正反问（E2：“要不要穿越”“有没有穿越”“写不写穿越”“穿不穿越”）、
     「别的」＝其他的（E3：“还有别的穿越”）都被当成否定静默放行；
  2. 假阳性：普通项里的名词（“超能力”含“能”、“黑社会”含“会”）让列表尾巴永远不合格（F3），
     尾巴单元只要求“以否定标记开头”让“无处不在的是人心”混成否定单元（F4），
     前置链夹逗号或被“以外/之外”改写也漏判（F1/F2）。
  另外模型此前漏掉了 C# 已有的**后置否定**路径（G1：“超能力被禁止”），
  前置链的单元接受面也比 C# 宽（G2：只接受「列表连接符 + 合格普通项」），本轮一并对齐。

  落地复核（C1–C3，同一 WIP 的收尾）：
  - C1：正反问（E2）与「别的」（E3）不是“跳过”而是**挡住**——它们预设排除项存在，
    所以 `Preceding.blocks` 也包含 `otherBie`，后置否定同样救不回来
    （“有没有超能力被禁止”“还有别的超能力被禁止”）；
  - C2：部分量化前缀（有人/有些人/大多数人/普通人/一般人…）的否定只作用于一部分人，
    归入 `modalDouble`（前缀词表本身在 C# 里，模型只保留“是不是情态/量化前缀”这个事实）；
    已知副作用（保守方向）：“所有人没有超能力”以「有人」结尾同样被挡；
  - C3：只扩了 C# 的 `NegationsBefore` 词表（不存在/不会有/不可能有/禁用/勿用/严禁），
    不改变模型结构（标记词表本来就是抽象的 `marker` 位）。 -/

/-- 并列单元的种类（词表、长度上限与禁止词表抽象成这三个构造子）。 -/
inductive Seg where
  /-- 否定单元：否定标记/光杆「不」+ 可选连接词 + 合格普通项（F4：“无天降横财”“不托梦”）。 -/
  | negated
  /-- 合格的普通并列项：≤12 字、不含分句标点、去掉名词后不含从句/肯定标记。 -/
  | plain
  /-- 不合格项：含从句/肯定标记（“但/却/会/是/有/偷偷/之外”）、超长、含分句标点或空。 -/
  | bad
  deriving DecidableEq, Repr

/-- 连接符的类别：逗号类只接否定单元，列表类还接合格的普通并列项。 -/
inductive Link where
  /-- 逗号类：`，`／`,`。 -/
  | comma
  /-- 列表类：`、`／`或`／`和`／`与`／`與`／`及`／`以及`／`或者`。 -/
  | list
  deriving DecidableEq, Repr

/-- 某类连接符是否接受某个单元：不合格项一律不接受，逗号类不接受普通并列项。 -/
def segOk : Link → Seg → Bool
  | _, .bad => false
  | .comma, .plain => false
  | _, _ => true

/-- 前置链的单元接受面（G2）：只接受「列表连接符 + 合格普通项」。 -/
def unitOk : Link × Seg → Bool
  | (Link.list, Seg.plain) => true
  | _ => false

/-- 排除词之后的尾巴：紧接段是否合法 + 后续并列单元序列。 -/
structure Tail where
  /-- 紧接排除词、未被连接符切开的那一段是否合法（`AllowedTails` 或“等 + 合格普通项”）。 -/
  immediateOk : Bool
  /-- 后续每个并列单元及其前面的连接符（“、鬼魂托梦”“或天降遗产”）。 -/
  units : List (Link × Seg)
  deriving DecidableEq, Repr

/-- 旧规则（NV-009）：尾巴完整 = 紧接段合法且**没有**后续单元。 -/
def tailCompleteLegacy (tail : Tail) : Bool :=
  tail.immediateOk && tail.units.isEmpty

/-- 新规则（NV-017）：尾巴完整 = 紧接段合法且**每个**单元都被它前面的连接符接受。 -/
def tailComplete (tail : Tail) : Bool :=
  tail.immediateOk && tail.units.all (fun unit => segOk unit.1 unit.2)

/-- 紧前缀的**原始事实**（NV-018 E1–E3）：两套规则各自解释这四条。 -/
structure Preceding where
  /-- 紧前缀以 origin/main 就有的双重否定前缀结尾（不是/并非/绝非/不会/不能/绝不…）。 -/
  legacyDouble : Bool
  /-- 紧前缀以 NV-018 E1 追加的情态/存在否定/免于否定/取消类前缀结尾（不得/没法/没有/取消…）。 -/
  modalDouble : Bool
  /-- 正反问（E2）：紧前一字等于标记第二字（光杆「不」时等于排除词首字）。 -/
  aNotA : Bool
  /-- 「别的/別的」（E3）：标记是 别/別 且空隙以「的」开头——这是“其他的”，不是否定。 -/
  otherBie : Bool
  deriving DecidableEq, Repr

/-- 旧规则只认 origin/main 那 11 个前缀。 -/
def Preceding.blocksOriginMain (pre : Preceding) : Bool := pre.legacyDouble

/-- 新规则：双重否定、情态/量化前缀、正反问与「别的」都不豁免。

「别的」在旧规则里只是“不附着”，于是后置否定还能放行（“还有别的超能力被禁止”）；
它和正反问一样预设排除项存在，所以并入阻挡集（C1）。 -/
def Preceding.blocks (pre : Preceding) : Bool :=
  pre.legacyDouble || pre.modalDouble || pre.aNotA || pre.otherBie

/-- 排除词的一次出现（成员级判定）。 -/
structure Hit where
  /-- 否定标记词表是否命中（“没有/禁止/不出现/不写/毫无…”，词表本身抽象掉）。 -/
  marker : Bool
  /-- 光杆「不」是否紧贴排除词（“不穿越”；“不断穿越/不只是穿越/不能穿越”都不算）。 -/
  bareNegation : Bool
  /-- 标记与排除词之间是否只隔连接词（C# `AllowedConnectors`，含空）。 -/
  gapOk : Bool
  /-- 标记与排除词之间的“普通并列项 + 列表连接符”链（“不写梦境、超能力”）。 -/
  chain : List (Link × Seg)
  /-- 后置否定（G1：“超能力被禁止”“超能力不存在”）。 -/
  after : Bool
  /-- 紧前缀的原始事实（E1–E3）。 -/
  preceding : Preceding
  /-- 尾巴。 -/
  tail : Tail
  deriving DecidableEq, Repr

/-- 前置链合格 ⟺ 非空且每一项都是「列表连接符 + 合格普通项」（G2）。 -/
def chainOk (h : Hit) : Bool :=
  Bool.not h.chain.isEmpty && h.chain.all unitOk

/-- 旧规则（NV-009）：附着 = 标记命中且中间只隔连接词。 -/
def attachesOriginMain (h : Hit) : Bool :=
  h.marker && h.gapOk

/-- 新规则（NV-017/E3）：光杆「不」紧贴，或标记命中且（只隔连接词或前置链成立）；
    「别的」是“其他的”，一律不附着。 -/
def attaches (h : Hit) : Bool :=
  Bool.not h.preceding.otherBie &&
    (h.bareNegation || (h.marker && (h.gapOk || chainOk h)))

/-- 旧规则（origin/main）的豁免判定。 -/
def exemptsOriginMain (h : Hit) : Bool :=
  Bool.not h.preceding.blocksOriginMain && attachesOriginMain h && tailCompleteLegacy h.tail

/-- 当前（NV-018）的豁免判定：（非双重否定/情态前缀/正反问）+（前置或后置否定）+ 尾巴完整。 -/
def exempts (h : Hit) : Bool :=
  Bool.not h.preceding.blocks && (attaches h || h.after) && tailComplete h.tail

/-! ### 命名形状 -/

/-- 没有任何紧前缀特征的基线：否定标记直接修饰排除词（“没有 B”“禁止 B”）。 -/
def noPrefix : Preceding :=
  { legacyDouble := false, modalDouble := false, aNotA := false, otherBie := false }

/-- origin/main 就有的双重否定前缀（“不是没有…”“不能没有…”）。 -/
def legacyDoublePrefix : Preceding := { noPrefix with legacyDouble := true }

/-- E1 的情态/存在否定/免于否定/取消类前缀（“不得不…”“没有禁止…”“无法避免…”）。 -/
def modalDoublePrefix : Preceding := { noPrefix with modalDouble := true }

/-- E2 的正反问（“要不要…”“有没有…”“写不写…”）。 -/
def aNotAPrefix : Preceding := { noPrefix with aNotA := true }

/-- E3 的「别的/別的」＝其他的（“还有别的穿越”）。 -/
def otherBiePrefix : Preceding := { noPrefix with otherBie := true }

/-- 空尾巴（只写“没有 B”）。 -/
def noTail : Tail := { immediateOk := true, units := [] }

/-- 否定标记直接修饰排除词。 -/
def markerHit : Hit :=
  { marker := true, bareNegation := false, gapOk := true, chain := [], after := false,
    preceding := noPrefix, tail := noTail }

/-- 光杆「不」紧贴排除词（“不穿越”）。 -/
def bareHit : Hit := { markerHit with marker := false, bareNegation := true }

/-- 旧词表里没有的否定动词（“不写”在 NV-017 之前不在表内）。 -/
def unlistedMarkerHit : Hit := { markerHit with marker := false }

/-- “普通并列项 + 列表连接符”链（“不写梦境、超能力”“没有魔法与超能力”）。 -/
def chainHit : Hit := { markerHit with gapOk := false, chain := [(Link.list, Seg.plain)] }

/-- 后置否定路径（G1：“超能力被禁止”）。 -/
def afterHit : Hit := { markerHit with marker := false, gapOk := false, after := true }

/-- 正向提及（“主角拥有超能力”）。 -/
def positiveHit : Hit := { markerHit with marker := false, gapOk := false }

/-- origin/main 就有的双重否定（“不是不穿越”“不能没有超能力”）。 -/
def doubleNegationHit : Hit := { markerHit with preceding := legacyDoublePrefix }

/-- origin/main 假阴性①：“没有禁止穿越”——「没有」不在旧的 11 个前缀里。 -/
def notForbidHit : Hit := { markerHit with preceding := modalDoublePrefix }

/-- origin/main 假阴性②：“要不要穿越”“有没有穿越”——标记「不要」「没有」的正反问。 -/
def aNotAHit : Hit := { markerHit with preceding := aNotAPrefix }

/-- origin/main 假阴性③：“还有别的穿越”——「别的」是“其他的”，旧规则照样附着。 -/
def otherBieHit : Hit := { markerHit with preceding := otherBiePrefix }

/-- origin/main 假阴性④：“不得不使用超能力”——标记「不使用」+「不得不」前缀。 -/
def buDeYongHit : Hit := { markerHit with preceding := modalDoublePrefix }

/-- 本轮 WIP 曾误豁免：“主角不得不穿越”（光杆「不」+「不得不」）。 -/
def bareBuDeHit : Hit := { bareHit with preceding := modalDoublePrefix }

/-- 本轮 WIP 曾误豁免：“无法避免穿越”（标记「避免」+「无法」）。 -/
def wuFaAvoidHit : Hit := { markerHit with preceding := modalDoublePrefix }

/-- 本轮 WIP 曾误豁免：“写不写穿越”（标记「不写」+ 正反问）。 -/
def aNotAWriteHit : Hit := { markerHit with preceding := aNotAPrefix }

/-- 本轮 WIP 曾误豁免：“穿不穿越”（光杆「不」+ 正反问）。 -/
def aNotABareHit : Hit := { bareHit with preceding := aNotAPrefix }

/-- C1 回归：“有没有超能力被禁止”——正反问挡住，后置否定也救不回来。 -/
def aNotAAfterHit : Hit :=
  { markerHit with marker := false, gapOk := false, after := true, preceding := aNotAPrefix }

/-- 本轮 WIP 曾误豁免：“没有魔法，科技与超能力”——前置链夹了逗号。 -/
def commaChainHit : Hit := { markerHit with gapOk := false, chain := [(Link.comma, Seg.plain)] }

/-- 本轮 WIP 曾误豁免：“禁止超能力与穿越以外的设定”——紧接段被“以外”改写。 -/
def beyondTailHit : Hit := { markerHit with tail := { immediateOk := false, units := [] } }

/-- 本轮 WIP 曾误豁免：“无穿越和魔法之外的设定”——列表单元含“之外”。 -/
def beyondUnitHit : Hit :=
  { markerHit with tail := { immediateOk := true, units := [(Link.list, Seg.bad)] } }

/-- 本轮 WIP 曾误豁免：“无穿越，无奈主角却能回到过去”“无处不在的是人心”。 -/
def clauseAfterHit : Hit :=
  { markerHit with tail := { immediateOk := true, units := [(Link.comma, Seg.bad)] } }

/-- 假阳性回归：“不出现超能力、穿越”——列表连接符接的普通项就是排除词本身。 -/
def termUnitHit : Hit :=
  { markerHit with tail := { immediateOk := true, units := [(Link.list, Seg.plain)] } }

/-- 形状 1 的尾巴：“无穿越、无天降横财”（紧接段为空 + 列表连接符 + 否定单元）。 -/
def shape1Tail : Tail := { immediateOk := true, units := [(Link.list, Seg.negated)] }

/-- 形状 3 的尾巴：“、鬼魂托梦、离奇失踪或天降遗产”（三个普通并列项）。 -/
def shape3Tail : Tail :=
  { immediateOk := true,
    units := [(Link.list, Seg.plain), (Link.list, Seg.plain), (Link.list, Seg.plain)] }

/-- 形状 4/5 的尾巴：“、幻觉或失忆反转”“、鬼怪或反派过于离谱的追杀”（两个普通并列项）。 -/
def shape45Tail : Tail :=
  { immediateOk := true, units := [(Link.list, Seg.plain), (Link.list, Seg.plain)] }

/-! ### 尾巴的保守扩展（旧规则判完整 ⇒ 新规则也判完整） -/

/-- (a) 没有后续单元时，尾巴判定与旧规则完全相同。 -/
theorem tail_complete_extends_legacy (tail : Tail) (h : tail.units = []) :
    tailComplete tail = tailCompleteLegacy tail := by
  simp [tailComplete, tailCompleteLegacy, h]

/-- (a’) 旧规则判完整 ⇒ 新规则也判完整（单元序列是保守扩展）。 -/
theorem tail_complete_of_legacy (tail : Tail) (h : tailCompleteLegacy tail = true) :
    tailComplete tail = true := by
  rcases tail with ⟨immediate, units⟩
  simp only [tailCompleteLegacy, Bool.and_eq_true] at h
  obtain ⟨himmediate, hunits⟩ := h
  cases units with
  | nil => simp [tailComplete, himmediate]
  | cons head rest => simp [List.isEmpty] at hunits

/-! ### E1–E3：两套规则的差别（先给 origin/main 的反例，再给修复后的回归定理） -/

/-- (G3) 新规则挡住的前缀是旧规则的严格超集：origin/main 挡住的双重否定，新规则照样挡住。 -/
theorem blocks_extends_origin_main (pre : Preceding) (h : pre.blocksOriginMain = true) :
    pre.blocks = true := by
  simp only [Preceding.blocksOriginMain] at h
  simp [Preceding.blocks, h]

/-- (E1) 情态前缀一律不豁免（“不得不/没法/无法/难以/没能/不用/没有/取消…”）。 -/
theorem modal_double_never_exempt (h : Hit) :
    exempts { h with preceding := modalDoublePrefix } = false := by
  simp [exempts, Preceding.blocks, modalDoublePrefix, noPrefix]

/-- (E2) 正反问一律不豁免。 -/
theorem a_not_a_never_exempt (h : Hit) :
    exempts { h with preceding := aNotAPrefix } = false := by
  simp [exempts, Preceding.blocks, aNotAPrefix, noPrefix]

/-- (E3) 「别的」一律不附着。 -/
theorem other_bie_never_attaches (h : Hit) :
    attaches { h with preceding := otherBiePrefix } = false := by
  simp [attaches, otherBiePrefix, noPrefix]

/-- (C1) 「别的」挡住整次出现：对**任意** h 成立，包括后置否定为真、尾巴完整的形状
    （“还有别的超能力被禁止”），因此前置与后置否定都救不回来。 -/
theorem other_bie_never_exempt (h : Hit) :
    exempts { h with preceding := otherBiePrefix } = false := by
  simp [exempts, Preceding.blocks, otherBiePrefix, noPrefix]

/-- (C1) 正反问 + 后置否定 + 空尾巴（“有没有超能力被禁止”）：后置否定不能把提问变成否定。 -/
theorem a_not_a_after_not_exempt : exempts aNotAAfterHit = false := by
  simp [exempts, Preceding.blocks, aNotAAfterHit, markerHit, aNotAPrefix, noPrefix]

/-- (f) 双重否定无论尾巴多完整都不豁免（“不是不穿越”“不能没有超能力”）。 -/
theorem double_negation_never_exempt (h : Hit) :
    exempts { h with preceding := legacyDoublePrefix } = false := by
  simp [exempts, Preceding.blocks, legacyDoublePrefix, noPrefix]

/-- (f’) 更一般的形式：只要旧前缀事实为真就不豁免。 -/
theorem double_negation_never_exempt_general (h : Hit)
    (hlegacy : h.preceding.legacyDouble = true) : exempts h = false := by
  simp [exempts, Preceding.blocks, hlegacy]

/-- (a’’) 没有光杆「不」、没有前置链、也不是「别的」时，附着判定与旧规则完全相同。 -/
theorem attaches_extends_origin_main (h : Hit)
    (hbare : h.bareNegation = false) (hchain : h.chain = [])
    (hbie : h.preceding.otherBie = false) :
    attaches h = attachesOriginMain h := by
  simp [attaches, attachesOriginMain, chainOk, hbare, hchain, hbie]

/-- 旧规则判豁免、且三处扩展都没被触发时，新规则照样豁免（旧结论没有被削弱）。 -/
theorem exempts_extends_origin_main (h : Hit)
    (hmodal : h.preceding.modalDouble = false) (hanotA : h.preceding.aNotA = false)
    (hbie : h.preceding.otherBie = false) :
    exemptsOriginMain h = true → exempts h = true := by
  intro hlegacy
  simp only [exemptsOriginMain, Bool.and_eq_true] at hlegacy
  obtain ⟨⟨hlegacyDouble, hmarkerGap⟩, htailLegacy⟩ := hlegacy
  have hlegacyDouble' : h.preceding.legacyDouble = false := by
    simpa [Preceding.blocksOriginMain] using hlegacyDouble
  have hmarkerGap' : h.marker = true ∧ h.gapOk = true := by
    simpa [attachesOriginMain, Bool.and_eq_true] using hmarkerGap
  have htail : tailComplete h.tail = true := tail_complete_of_legacy h.tail htailLegacy
  simp [exempts, Preceding.blocks, attaches, hlegacyDouble', hmodal, hanotA, hbie,
    hmarkerGap'.1, hmarkerGap'.2, htail]

/-! ### origin/main 上就存在的假阴性（修复前反例 + 修复后回归定理） -/

/-- origin/main 的假阴性①：“没有禁止穿越”——旧规则把「禁止」当成明确否定而放行。 -/
theorem origin_main_exempts_not_forbid : exemptsOriginMain notForbidHit = true := rfl

/-- 修复后①：“没有禁止穿越”是情态前缀 + 否定标记，必须交作者决策。 -/
theorem not_forbid_not_exempt : exempts notForbidHit = false :=
  modal_double_never_exempt markerHit

/-- origin/main 的假阴性②：“要不要穿越”“有没有穿越”被当成否定放行。 -/
theorem origin_main_exempts_a_not_a : exemptsOriginMain aNotAHit = true := rfl

/-- 修复后②：正反问是提问，不是否定。 -/
theorem a_not_a_not_exempt : exempts aNotAHit = false :=
  a_not_a_never_exempt markerHit

/-- origin/main 的假阴性③：“还有别的穿越”——「别的」是“其他的”，旧规则照样附着。 -/
theorem origin_main_exempts_other_bie : exemptsOriginMain otherBieHit = true := rfl

/-- 修复后③：「别的」不附着，尾巴再干净也不豁免。 -/
theorem other_bie_not_exempt : exempts otherBieHit = false := by
  simp [exempts, attaches, otherBieHit, markerHit, otherBiePrefix, noPrefix]

/-- origin/main 的假阴性④：“不得不使用超能力”——「不得不」抵掉了「不使用」的否定。 -/
theorem origin_main_exempts_bu_de_yong : exemptsOriginMain buDeYongHit = true := rfl

/-- 修复后④。 -/
theorem bu_de_yong_not_exempt : exempts buDeYongHit = false :=
  modal_double_never_exempt markerHit

/-- 回归：“主角不得不穿越”（光杆「不」+「不得不」）不再是豁免。 -/
theorem bare_bu_de_not_exempt : exempts bareBuDeHit = false :=
  modal_double_never_exempt bareHit

/-- 回归：“无法避免穿越”。 -/
theorem wu_fa_avoid_not_exempt : exempts wuFaAvoidHit = false :=
  modal_double_never_exempt markerHit

/-- 回归：“写不写穿越”。 -/
theorem a_not_a_write_not_exempt : exempts aNotAWriteHit = false :=
  a_not_a_never_exempt markerHit

/-- 回归：“穿不穿越”（光杆「不」的正反问）。 -/
theorem a_not_a_bare_not_exempt : exempts aNotABareHit = false :=
  a_not_a_never_exempt bareHit

/-! ### 附着的正向面 -/

/-- 否定标记直接修饰排除词 ⇒ 豁免。 -/
theorem marker_hit_exempts : exempts markerHit = true := rfl

/-- 光杆「不」紧贴排除词 ⇒ 豁免。 -/
theorem bare_hit_exempts : exempts bareHit = true := rfl

/-- 前置链的每一项都是「列表连接符 + 合格普通项」⇒ 豁免。 -/
theorem chain_hit_exempts : exempts chainHit = true := rfl

/-- (e) 正向提及（既没标记也没紧贴「不」、也没有后置否定）无论尾巴多完整都不豁免。 -/
theorem positive_not_exempt (tail : Tail) :
    exempts { positiveHit with tail := tail } = false := by
  simp [exempts, attaches, positiveHit, markerHit]

/-! ### 前置链（F1 / G2） -/

/-- 链里只要有一项不满足 `unitOk`，`all` 就是 false。 -/
theorem all_false_of_member {units : List (Link × Seg)} {unit : Link × Seg}
    (hmem : unit ∈ units) (hbad : unitOk unit = false) :
    units.all unitOk = false := by
  induction units with
  | nil => simp at hmem
  | cons head rest ih =>
    rcases List.mem_cons.mp hmem with rfl | hrest
    · simp [hbad]
    · simp [ih hrest]

/-- (G2) 前置链只接受「列表连接符 + 合格普通项」。 -/
theorem chain_requires_unit_ok (h : Hit) (unit : Link × Seg) (hmem : unit ∈ h.chain)
    (hbad : unitOk unit = false) : chainOk h = false := by
  have hall := all_false_of_member hmem hbad
  simp [chainOk, hall]

/-- (G2) 逗号类连接符不能出现在前置链里（F1：“没有魔法，科技与超能力”）。 -/
theorem chain_comma_not_attached (h : Hit) (hmem : (Link.comma, Seg.plain) ∈ h.chain) :
    chainOk h = false := by
  apply chain_requires_unit_ok h _ hmem
  rfl

/-- (G2) 否定单元也不能出现在前置链里（链里每一项都必须是合格普通项）。 -/
theorem chain_negated_not_attached (h : Hit) (link : Link)
    (hmem : (link, Seg.negated) ∈ h.chain) : chainOk h = false := by
  apply chain_requires_unit_ok h _ hmem
  cases link <;> rfl

/-- 本轮 WIP 曾误豁免：“没有魔法，科技与超能力”——链里夹了逗号 ⇒ 不附着。 -/
theorem comma_chain_not_attached : attaches commaChainHit = false := by
  simp [attaches, chainOk, commaChainHit, markerHit, unitOk]

/-- 于是“没有魔法，科技与超能力”必须交作者决策。 -/
theorem comma_chain_not_exempt : exempts commaChainHit = false := by
  have hblocks : commaChainHit.preceding.blocks = false := by
    simp [commaChainHit, markerHit, noPrefix, Preceding.blocks]
  have htail : tailComplete commaChainHit.tail = true := rfl
  have hafter : commaChainHit.after = false := rfl
  simp [exempts, hblocks, comma_chain_not_attached, htail, hafter]

/-- 前置统摄式否定的反例：“不写梦境、超能力”“没有魔法与超能力”——旧规则要求中间只隔连接词。 -/
theorem legacy_rejects_prefix_chain : exemptsOriginMain chainHit = false := rfl

/-- 前置统摄式否定修复后：链里的每一项都是合格的普通并列项。 -/
theorem prefix_chain_exempts : exempts chainHit = true := rfl

/-! ### 尾巴（F1–F4 / G1） -/

/-- 序列里只要有一个单元是 `segOk` 判 false 的，`all` 就是 false。 -/
theorem all_segOk_false_of_member {units : List (Link × Seg)} {unit : Link × Seg}
    (hmem : unit ∈ units) (hbad : segOk unit.1 unit.2 = false) :
    units.all (fun item => segOk item.1 item.2) = false := by
  induction units with
  | nil => simp at hmem
  | cons head rest ih =>
    rcases List.mem_cons.mp hmem with rfl | hrest
    · simp [hbad]
    · simp [ih hrest]

/-- (b) 尾巴里出现任何一个不合格项（“主角会飞”“超能力是主线”“无处不在的是人心”）⇒ 尾巴不完整。 -/
theorem bad_unit_not_complete (immediate : Bool) (before rest : List (Link × Seg)) (link : Link) :
    tailComplete ⟨immediate, before ++ (link, .bad) :: rest⟩ = false := by
  have hmem : (link, .bad) ∈ before ++ (link, .bad) :: rest := by simp
  have hbad : segOk link .bad = false := by simp [segOk]
  simp [tailComplete, all_segOk_false_of_member hmem hbad]

/-- (b’) 于是不合格项出现在尾巴里时，前置否定再明确也不豁免。 -/
theorem bad_unit_not_exempt (h : Hit) (immediate : Bool)
    (before rest : List (Link × Seg)) (link : Link) :
    exempts { h with tail := ⟨immediate, before ++ (link, .bad) :: rest⟩ } = false := by
  simp [exempts, bad_unit_not_complete]

/-- (c) 逗号类连接符接普通并列项：一样不完整（“无穿越，主角有超能力”）。 -/
theorem comma_plain_not_complete (immediate : Bool) (before rest : List (Link × Seg)) :
    tailComplete ⟨immediate, before ++ (.comma, .plain) :: rest⟩ = false := by
  have hmem : (.comma, .plain) ∈ before ++ ((.comma, .plain) : Link × Seg) :: rest := by simp
  have hbad : segOk Link.comma Seg.plain = false := by simp [segOk]
  simp [tailComplete, all_segOk_false_of_member hmem hbad]

/-- (c’) 逗号类接普通并列项同样不豁免。 -/
theorem comma_plain_not_exempt (h : Hit) (immediate : Bool)
    (before rest : List (Link × Seg)) :
    exempts { h with tail := ⟨immediate, before ++ (.comma, .plain) :: rest⟩ } = false := by
  simp [exempts, comma_plain_not_complete]

/-- (F4) “无穿越，无奈主角却能回到过去”“无处不在的是人心”：逗号后是不合格项 ⇒ 不豁免。 -/
theorem clause_unit_not_exempt : exempts clauseAfterHit = false := by
  simp [exempts, tailComplete, clauseAfterHit, markerHit, segOk]

/-- (F4) 正向面：“无穿越，无系统”——逗号类接的确实是否定单元时，尾巴完整。 -/
theorem negated_unit_after_comma_complete :
    tailComplete ⟨true, [(Link.comma, Seg.negated)]⟩ = true := rfl

/-- (F4) 于是“无穿越，无系统，无金手指”是完整否定。 -/
theorem negated_unit_after_comma_exempts :
    exempts { markerHit with tail := ⟨true, [(Link.comma, Seg.negated)]⟩ } = true := rfl

/-- (F2) “无穿越和魔法之外的设定”：列表连接符接的单元含“之外” ⇒ 不合格 ⇒ 不豁免。 -/
theorem beyond_unit_not_exempt : exempts beyondUnitHit = false := by
  simp [exempts, tailComplete, beyondUnitHit, markerHit, segOk]

/-- (F3) 假阳性回归：“不出现超能力、穿越”——「穿越」去掉名词后没有禁止词，是合格普通项。 -/
theorem term_unit_tail_exempts : exempts termUnitHit = true := rfl

/-- (G1) 后置否定路径：“超能力被禁止”——前置不附着，但后置否定成立且尾巴完整 ⇒ 豁免。 -/
theorem after_only_exempts : exempts afterHit = true := rfl

/-- (G1) 旧模型的漏项：origin/main 的模型没有后置否定路径，同一形状被判不豁免。 -/
theorem origin_main_no_after_path : exemptsOriginMain afterHit = false := rfl

/-- (G1) 后置否定也不能救回被改写的尾巴（“超能力不存在限制”“被禁止但主角偷偷使用”）。 -/
theorem after_with_bad_tail_not_exempt :
    exempts { afterHit with tail := ⟨false, []⟩ } = false := by
  simp [exempts, afterHit, markerHit, tailComplete]

/-- (d) 紧接段本身不合法（“不存在限制”“是不可能的”“以外的设定”）⇒ 尾巴不完整。 -/
theorem incomplete_immediate_not_complete (units : List (Link × Seg)) :
    tailComplete ⟨false, units⟩ = false := by
  simp [tailComplete]

/-- (d’) 本轮 WIP 曾误豁免：“禁止超能力与穿越以外的设定”。 -/
theorem beyond_tail_not_exempt : exempts beyondTailHit = false := by
  simp [exempts, beyondTailHit, markerHit, tailComplete]

/-- (h) 尾巴不完整时，否定再明确也不豁免。 -/
theorem incomplete_tail_not_exempt (h : Hit) (htail : tailComplete h.tail = false) :
    exempts h = false := by
  simp [exempts, htail]

/-- (i) 完整、明确的否定才豁免（前置或后置都算）。 -/
theorem complete_negation_exempts (h : Hit)
    (hblocks : h.preceding.blocks = false)
    (hatt : (attaches h || h.after) = true) (htail : tailComplete h.tail = true) :
    exempts h = true := by
  simp [exempts, hblocks, hatt, htail]

/-- (j) 全由列表连接符接的合格单元（否定单元或普通并列项）组成 ⇒ 尾巴完整。 -/
theorem list_units_complete (units : List (Link × Seg))
    (hlink : ∀ unit ∈ units, unit.1 = Link.list)
    (hseg : ∀ unit ∈ units, unit.2 = Seg.negated ∨ unit.2 = Seg.plain) :
    tailComplete ⟨true, units⟩ = true := by
  have hall : units.all (fun unit => segOk unit.1 unit.2) = true := by
    apply List.all_eq_true.mpr
    intro unit hmem
    rw [hlink unit hmem]
    rcases hseg unit hmem with h | h <;> rw [h] <;> rfl
  simp [tailComplete, hall]

/-- (j’) 具体的形状 3：三个列表连接符接的普通并列项。 -/
theorem plain_items_after_list_complete : tailComplete shape3Tail = true := rfl

/-! ### 五种真实句式（形状取自 M58 真机输出；下面的句子是与 `NovelPlanningTests` 相同的手写合成样例，不是真机原文） -/

/-- 形状 1 的反例：“近海小岛，无神怪、无穿越、无天降横财。” -/
theorem legacy_rejects_shape1 : exemptsOriginMain { markerHit with tail := shape1Tail } = false := rfl

/-- 形状 1 修复后：并列的另一个否定项不是改写语义。 -/
theorem shape1_exempts : exempts { markerHit with tail := shape1Tail } = true := rfl

/-- 形状 2 的反例：“只写眼前的日子，无任何离奇巧合；不托梦、不显灵、不穿越。” -/
theorem legacy_rejects_shape2 : exemptsOriginMain { bareHit with tail := noTail } = false := rfl

/-- 形状 2 修复后：光杆「不」紧贴排除词算否定。 -/
theorem shape2_exempts : exempts { bareHit with tail := noTail } = true := rfl

/-- 形状 3 的反例：“不出现超能力、鬼魂托梦、离奇失踪或天降遗产。” -/
theorem legacy_rejects_shape3 : exemptsOriginMain { markerHit with tail := shape3Tail } = false := rfl

/-- 形状 3 修复后：列表连接符接的普通并列项不推翻否定。 -/
theorem shape3_exempts : exempts { markerHit with tail := shape3Tail } = true := rfl

/-- 形状 4 的反例：“不写超能力、幻觉或失忆反转。”（旧词表没有「不写」，尾巴也不允许普通项）。 -/
theorem legacy_rejects_shape4 :
    exemptsOriginMain { unlistedMarkerHit with tail := shape45Tail } = false := rfl

/-- 形状 4 修复后：词表补上「不写」+ 普通并列项。 -/
theorem shape4_exempts : exempts { markerHit with tail := shape45Tail } = true := rfl

/-- 形状 5 的反例：“不出现超能力、鬼怪或反派过于离谱的追杀。” -/
theorem legacy_rejects_shape5 : exemptsOriginMain { markerHit with tail := shape45Tail } = false := rfl

/-- 形状 5 修复后。 -/
theorem shape5_exempts : exempts { markerHit with tail := shape45Tail } = true := rfl

#eval exemptsOriginMain notForbidHit
#eval exempts notForbidHit
#eval exemptsOriginMain aNotAHit
#eval exempts aNotAHit
#eval exemptsOriginMain otherBieHit
#eval exempts otherBieHit
#eval exemptsOriginMain buDeYongHit
#eval exempts buDeYongHit
#eval exempts bareBuDeHit
#eval exempts wuFaAvoidHit
#eval exempts aNotAWriteHit
#eval exempts aNotABareHit
#eval exempts aNotAAfterHit
#eval exempts { otherBieHit with after := true }
#eval exempts commaChainHit
#eval exempts beyondTailHit
#eval exempts beyondUnitHit
#eval exempts clauseAfterHit
#eval exempts termUnitHit
#eval exempts afterHit
#eval exempts { afterHit with tail := ⟨false, []⟩ }
#eval exemptsOriginMain afterHit
#eval exempts positiveHit
#eval exempts doubleNegationHit
#eval exemptsOriginMain { markerHit with tail := shape1Tail }
#eval exempts { markerHit with tail := shape1Tail }
#eval exemptsOriginMain { bareHit with tail := noTail }
#eval exempts { bareHit with tail := noTail }
#eval exemptsOriginMain { markerHit with tail := shape3Tail }
#eval exempts { markerHit with tail := shape3Tail }
#eval exemptsOriginMain { unlistedMarkerHit with tail := shape45Tail }
#eval exempts { markerHit with tail := shape45Tail }
#eval exemptsOriginMain chainHit
#eval exempts chainHit

end LongeFormal.Novel.ExclusionMatching
