/-
# LongeFormal.Cordis.GuaranteeIndex —— Cordis 保证索引 checker 的结构语义模型

## 对应源（anchors 清单逐条登记）
- scripts/check-cordis-guarantees.mjs：`checkGuaranteeIndex`（矩阵完备性循环、
  必需 adapter 声明检查、cell 键引用合法性检查、`guaranteeIds` 非空回链校验、
  n/a·blocked 状态纪律）、`MATRIX_REQUIRED_ADAPTERS`、`MATRIX_PLATFORMS`、
  `MATRIX_CAPABILITIES`、`MATRIX_CELL_STATUSES` 常量。
- scripts/check-cordis-guarantees.test.mjs：`删掉必需 adapter 及其全部格不能逃逸检查`、
  `平台轴缺冻结 OS 或含非 OS 项失败`、`矩阵格缺/未知 guaranteeIds 回链失败`、
  `not-supported 无理由与 blocked 缺 blockedNote 失败`、
  `空 guaranteeIds / 空白理由 / 空白 blockedNote / 删 adapter 行保留格被拒`（四反例），
  以及 ECMAScript trim 空白集的成员/非成员枚举回归（NBSP/BOM/VT 等被拒，
  U+0085/U+180E/U+200B 不误纳）。
- tests/Longe.Evidence.Tests/CordisGuaranteesCheckerBridgeTests.cs：启动真实
  `node scripts/check-cordis-guarantees.mjs <index>` 执行 shipped 索引（exit 0）与
  四个 mutation 索引（exit 1 + 对应问题文案）——行为证据，不是生产实现锚点。
- public/cordis-guarantees/index.json：被检数据（14 条保证、5 adapter × 3 平台 ×
  7 能力 = 105 格，R01 冻结）。

## 建模假设
- adapter / platform / capability / guarantee id 抽象为 `String`；cell 键为
  `String × String × String` 三元组（真实 JSON 的 `"a|p|c"` 三段键拼接格式不建模，
  键结构合法性以「三段均引用已声明轴」投影）。
- checker 语义取其布尔核心，与 JS 实现逐条对应：
  1. 完备性：`(声明 adapter ∪ 冻结必需 adapter) × 声明平台 × 冻结能力` 每格存在；
  2. 必需 adapter 声明：`MATRIX_REQUIRED_ADAPTERS ⊆ 声明 adapters`；
  3. cell 键引用合法：每格的 adapter/platform 引用声明轴、capability 引用冻结轴；
  4. 平台轴双向覆盖冻结 OS；
  5. 回链：每格 `guaranteeIds` 非空且逐个指向已登记保证（空数组即拒绝，
     不因「无可验证回链」而通过）；
  6. 状态纪律：n/a·not-supported 带非空白协议理由；blocked 带非空白
     blockedNote 且不携带 n/a 理由；required 不携带理由。四态无 pass 态。
     空白判定与真实 JS 对齐：`isWs` 精确建模 ECMAScript `trim()` 的
     WhiteSpace + LineTerminator 集合（含 VT/FF/NBSP/BOM/Zs/行分隔符，
     不含 U+0085/U+180E/U+200B）；修复前草稿只有空格/Tab/LF/CR 四字符
     （`oldIsWs`），NBSP 等理由会被误判非空白——见 finding
     guarantees-trim-whitespace-model-defect 与脚本侧枚举回归。
- 修复前后的差别有两组：完备性与必需声明（finding
  guarantees-matrix-adapter-deletion-escape）；trim 空白集（finding
  guarantees-trim-whitespace-model-defect）。`oldPass` 同时采用旧空白判定。

## 抽象掉的东西（不影响上述六类检查的语义）
- JSON 解析、`existsSync` 路径存在性、`#成员锚点`/`#用例名` 格式、ID 正则、
  URL/绝对路径/`..` 拒绝、withdrawn 纪律、evidence 字段结构与退出码——
  这些与完备性/声明/键合法/回链/状态纪律正交，定理不经过它们。
-/
namespace LongeFormal.Cordis.GuaranteeIndex

/-- 验收格状态；真实枚举是 `required|blocked|n/a|not-supported`，没有 pass 态。 -/
inductive CellStatus where
  | required | blocked | na | notSupported
  deriving DecidableEq, Repr

abbrev CellKey := String × String × String

/-- 验收格：状态 + n/a·not-supported 协议理由 + blocked 说明 + 保证回链。 -/
structure Cell where
  status : CellStatus
  reason : Option String
  blockedNote : Option String
  guaranteeIds : List String
  deriving DecidableEq, Repr

/-- 被检索引的结构投影。 -/
structure GIndex where
  adapters : List String
  platforms : List String
  cells : List (CellKey × Cell)
  guaranteeIds : List String
  deriving DecidableEq, Repr

/-- 冻结 OS 平台轴（`MATRIX_PLATFORMS`）。 -/
def frozenPlatforms : List String := ["osx-arm64", "linux-x64", "win-x64"]

/-- 冻结必需 adapter（`MATRIX_REQUIRED_ADAPTERS`）：JSON 不能靠删行移除的外部能力面。 -/
def requiredAdapters : List String := ["mcp", "typert", "wasm"]

/-- 冻结能力键（`MATRIX_CAPABILITIES`）。 -/
def frozenCapabilities : List String :=
  ["apply-publish", "lifecycle-cleanup", "generation-fencing", "disconnect-reconnect",
   "rollback", "unknown-invocation", "diagnostics"]

def memberb (x : String) : List String → Bool
  | [] => false
  | y :: ys => (x == y) || memberb x ys

theorem memberb_iff {x : String} {l : List String} : memberb x l = true ↔ x ∈ l := by
  induction l with
  | nil => simp [memberb]
  | cons y ys ih =>
    simp only [memberb, Bool.or_eq_true, beq_iff_eq, ih, List.mem_cons]

/-- 码点是否属于 ECMAScript `String.prototype.trim` 剥离的 WhiteSpace + LineTerminator
集合（ES2015+）：TAB/LF/VT/FF/CR/SP、NBSP(U+00A0)、BOM/ZWNBSP(U+FEFF)、
Zs 类别（U+1680、U+2000–U+200A、U+202F、U+205F、U+3000）与行分隔符
U+2028/U+2029。有意不含 U+0085(NEL)、U+180E(MVS) 与 U+200B(ZWSP)——
真实 `trim()` 不剥离它们（scripts/check-cordis-guarantees.test.mjs 有同一集合的枚举回归）。 -/
def isEcmaWsNat (v : Nat) : Bool :=
  v == 0x0009 || v == 0x000A || v == 0x000B || v == 0x000C || v == 0x000D
    || v == 0x0020 || v == 0x00A0 || v == 0x1680
    || (decide (0x2000 ≤ v) && decide (v ≤ 0x200A))
    || v == 0x2028 || v == 0x2029 || v == 0x202F || v == 0x205F
    || v == 0x3000 || v == 0xFEFF

/-- 字符是否为 ECMAScript trim 空白。 -/
def isWs (c : Char) : Bool := isEcmaWsNat c.val.toNat

/-- 修复前模型采用的 4 字符空白集（空格/Tab/LF/CR）。它是 ECMAScript 空白集的
真子集，不能覆盖 NBSP/BOM/VT/FF 与 Unicode 空格——见 finding
guarantees-trim-whitespace-model-defect 的历史缺陷反例。 -/
def oldIsWsNat (v : Nat) : Bool := v == 9 || v == 10 || v == 13 || v == 32

/-- 修复前的字符空白判定。 -/
def oldIsWs (c : Char) : Bool := oldIsWsNat c.val.toNat

/-- 非空白字符串判定（对应 JS 的 `reason.trim() === ""` 拒绝：全空白即空白）。
经 `String.toList` 显式展开，保证内核 decide 可约。 -/
def nonBlank (s : String) : Bool := !(s.toList.all isWs)

/-- 修复前的非空白判定（4 字符空白集）。 -/
def oldNonBlank (s : String) : Bool := !(s.toList.all oldIsWs)

/-- 可选字符串存在且非空白。 -/
def nonBlankSome (o : Option String) : Bool :=
  match o with
  | none => false
  | some s => nonBlank s

/-- 修复前的可选字符串非空白判定。 -/
def oldNonBlankSome (o : Option String) : Bool :=
  match o with
  | none => false
  | some s => oldNonBlank s

/-- 两个字符串列表的笛卡尔积（保持第一个列表的顺序）。 -/
def crossProduct (xs ys : List String) : List (String × String) :=
  xs.flatMap fun x => ys.map fun y => (x, y)

/-- 三个字符串列表的笛卡尔积（保持第一个列表的顺序）。 -/
def crossProduct3 (xs ys zs : List String) : List (String × String × String) :=
  xs.flatMap fun a => ys.flatMap fun p => zs.map fun c => (a, p, c)

def GIndex.cellKeys (idx : GIndex) : List CellKey := idx.cells.map Prod.fst

/-- 格状态纪律：n/a·not-supported 必须带非空白协议理由；blocked 必须带非空白
blockedNote 且不携带 n/a 理由；required 不携带理由。四态里没有 pass 态——
blocked/n/a 无法伪装成「已通过」，至多伪装成「不在验收范围」，而那需要
非空白理由字段；空白字符串与缺失同罪。 -/
def Cell.disciplineOk (c : Cell) : Bool :=
  match c.status with
  | .na | .notSupported => nonBlankSome c.reason
  | .blocked => nonBlankSome c.blockedNote && c.reason.isNone
  | .required => c.reason.isNone

/-- 修复前的状态纪律判定：结构相同，但空白集用 4 字符版本。 -/
def Cell.oldDisciplineOk (c : Cell) : Bool :=
  match c.status with
  | .na | .notSupported => oldNonBlankSome c.reason
  | .blocked => oldNonBlankSome c.blockedNote && c.reason.isNone
  | .required => c.reason.isNone

/-- 回链检查：guaranteeIds 非空且逐个指向已登记的保证——空数组直接拒绝，
不因「无可验证回链」而当作通过。 -/
def backlinksOk (gids : List String) (registered : List String) : Bool :=
  match gids with
  | [] => false
  | _ => gids.all (fun gid => memberb gid registered)

def GIndex.backlinksResolve (idx : GIndex) : Bool :=
  idx.cells.all (fun kv => backlinksOk kv.2.guaranteeIds idx.guaranteeIds)

/-- 平台轴纪律：声明平台与冻结 OS 平台双向覆盖（缺冻结 OS、混入 scope/运行时
分类都失败）。 -/
def GIndex.platformsFrozen (idx : GIndex) : Bool :=
  frozenPlatforms.all (fun p => memberb p idx.platforms)
    && idx.platforms.all (fun p => memberb p frozenPlatforms)

/-- 必需 adapter 声明：冻结必需 adapter 必须出现在声明的 adapters 里——
删 adapter 行（即使全部格保留）直接拒绝。 -/
def GIndex.requiredAdaptersDeclared (idx : GIndex) : Bool :=
  requiredAdapters.all (fun a => memberb a idx.adapters)

/-- cell 键引用合法：每格的 adapter/platform 引用声明轴、capability 引用冻结轴
（引用未声明轴的格即「未登记的 adapter/平台」问题）。 -/
def GIndex.cellKeysLegal (idx : GIndex) : Bool :=
  idx.cells.all fun kv =>
    memberb kv.1.1 idx.adapters && memberb kv.1.2.1 idx.platforms
      && memberb kv.1.2.2 frozenCapabilities

/-- 对给定 adapter 集合的完备性：每个 (adapter, 声明平台, 能力) 格都必须存在——
缺格即漏报。 -/
def completeOver (adapters : List String) (idx : GIndex) : Bool :=
  adapters.all fun a =>
    idx.platforms.all fun p =>
      frozenCapabilities.all fun c =>
        idx.cellKeys.any fun k => k == (a, p, c)

/-- 修复前规则（旧草稿）：完备性只遍历索引自己声明的 adapters，无独立的必需
adapter 声明检查；状态纪律用修复前的 4 字符空白集。 -/
def GIndex.oldPass (idx : GIndex) : Bool :=
  completeOver idx.adapters idx && idx.platformsFrozen && idx.backlinksResolve
    && idx.cells.all (fun kv => kv.2.oldDisciplineOk) && idx.cellKeysLegal

/-! ## 修复前后空白判定的单调性（供 fixedPass ⇒ oldPass 与缺陷回归共用） -/

/-- 修复前的 4 字符空白集是 ECMAScript trim 空白集的子集：逐字符蕴含。 -/
theorem oldIsWs_implies_isWs (c : Char) (h : oldIsWs c = true) : isWs c = true := by
  simp only [oldIsWs, oldIsWsNat] at h
  simp only [isWs, isEcmaWsNat]
  generalize c.val.toNat = v at h ⊢
  have h' : v = 9 ∨ v = 10 ∨ v = 13 ∨ v = 32 := by
    simpa only [Bool.or_eq_true, beq_iff_eq, or_assoc] using h
  rcases h' with h | h | h | h <;> (rw [h]; decide)

/-- 逆否方向（判定取值）：修复后规则判非空白 ⇒ 旧规则判非空白——扩集只可能
把更多理由判为空白，不会把原本的空白判回非空白。 -/
theorem isWs_false_implies_oldIsWs_false (c : Char) (h : isWs c = false) :
    oldIsWs c = false := by
  cases ho : oldIsWs c
  · rfl
  · have := oldIsWs_implies_isWs c ho
    rw [h] at this
    exact absurd this (by decide)

theorem nonBlank_implies_oldNonBlank (s : String) (h : nonBlank s = true) :
    oldNonBlank s = true := by
  unfold nonBlank at h
  rw [Bool.not_eq_true'] at h
  obtain ⟨c, hc, hnc⟩ := List.all_eq_false.mp h
  have hFalse : isWs c = false := by
    cases hv : isWs c
    · rfl
    · exact absurd hv hnc
  unfold oldNonBlank
  rw [Bool.not_eq_true']
  exact List.all_eq_false.mpr
    ⟨c, hc, by rw [isWs_false_implies_oldIsWs_false c hFalse]; exact Bool.false_ne_true⟩

theorem nonBlankSome_implies_oldNonBlankSome (o : Option String)
    (h : nonBlankSome o = true) : oldNonBlankSome o = true := by
  cases o with
  | none => simp [nonBlankSome] at h
  | some s => exact nonBlank_implies_oldNonBlank s h

theorem disciplineOk_implies_oldDisciplineOk (c : Cell) (h : c.disciplineOk = true) :
    c.oldDisciplineOk = true := by
  obtain ⟨s, r, n, g⟩ := c
  cases s <;>
    simp only [Cell.disciplineOk, Cell.oldDisciplineOk, Bool.and_eq_true_iff] at h ⊢
  · exact h
  · exact ⟨nonBlankSome_implies_oldNonBlankSome n h.1, h.2⟩
  · exact nonBlankSome_implies_oldNonBlankSome r h
  · exact nonBlankSome_implies_oldNonBlankSome r h

/-- 修复后规则：完备性遍历声明 adapter 与冻结必需 adapter 的并集，且必需
adapter 必须被声明。 -/
def GIndex.fixedPass (idx : GIndex) : Bool :=
  completeOver (idx.adapters ++ requiredAdapters) idx && idx.platformsFrozen
    && idx.requiredAdaptersDeclared && idx.cellKeysLegal && idx.backlinksResolve
    && idx.cells.all (fun kv => kv.2.disciplineOk)

/-! ## 诚实索引与逃逸反例（finding guarantees-matrix-adapter-deletion-escape） -/

/-- 必需 adapter 各自回链的保证 ID。 -/
def guaranteeOf : String → String
  | "mcp" => "CG-MCP-001"
  | _ => "CG-TYPERT-001"

def requiredCell (a p c : String) : CellKey × Cell :=
  ((a, p, c),
   { status := .required, reason := none, blockedNote := none,
     guaranteeIds := [guaranteeOf a] : Cell })

/-- 三个冻结必需 adapter × 三平台 × 七能力的全部 63 格，全部 required 并回链。 -/
def allRequiredCells : List (CellKey × Cell) :=
  (crossProduct3 requiredAdapters frozenPlatforms frozenCapabilities).map
    fun t => requiredCell t.1 t.2.1 t.2.2

/-- 替换指定键的格，其余保持不变。 -/
def replaceCell (k : CellKey) (f : CellKey × Cell → CellKey × Cell) :
    List (CellKey × Cell) → List (CellKey × Cell)
  | [] => []
  | kv :: rest => if kv.1 == k then f kv :: rest else kv :: replaceCell k f rest

/-- 只改格的状态与理由字段，回链保持。 -/
def withStatus (kv : CellKey × Cell) (s : CellStatus) (r n : Option String) :
    CellKey × Cell :=
  (kv.1,
   { status := s, reason := r, blockedNote := n,
     guaranteeIds := kv.2.guaranteeIds })

/-- 诚实最小索引：恰好覆盖三个冻结必需 adapter 的全部格。 -/
def honestIndex : GIndex where
  adapters := requiredAdapters
  platforms := frozenPlatforms
  cells := allRequiredCells
  guaranteeIds := ["CG-MCP-001", "CG-TYPERT-001"]

/-- 攻击一（历史缺陷反例）：删掉整个 mcp adapter 行连同全部 mcp 格（typert/wasm
原样保留）。保证条目保留（回链仍解析）、平台轴不动——旧规则只遍历幸存的
adapters，完备性对 mcp 的缺席失明。 -/
def escapeIndex : GIndex where
  adapters := ["typert", "wasm"]
  platforms := frozenPlatforms
  cells := allRequiredCells.filter fun kv => kv.1.1 != "mcp"
  guaranteeIds := ["CG-MCP-001", "CG-TYPERT-001"]

/-- 攻击二：每格回链清空——格是齐的、轴是全的，但没有任何可验证回链。 -/
def emptyBacklinkIndex : GIndex where
  adapters := requiredAdapters
  platforms := frozenPlatforms
  cells := allRequiredCells.map fun kv => (kv.1, { kv.2 with guaranteeIds := [] })
  guaranteeIds := ["CG-MCP-001", "CG-TYPERT-001"]

/-- 攻击三：全部格标 n/a，理由为单个空白字符——「有理由字段」但内容为空白。 -/
def blankReasonIndex : GIndex where
  adapters := requiredAdapters
  platforms := frozenPlatforms
  cells := allRequiredCells.map fun kv =>
    (kv.1, { kv.2 with status := .na, reason := some " " })
  guaranteeIds := ["CG-MCP-001", "CG-TYPERT-001"]

/-- 攻击四：全部格标 blocked，blockedNote 为空字符串——缺环境如实标注了状态
但说明为空。 -/
def blankBlockedNoteIndex : GIndex where
  adapters := requiredAdapters
  platforms := frozenPlatforms
  cells := allRequiredCells.map fun kv =>
    (kv.1, { kv.2 with status := .blocked, blockedNote := some "" })
  guaranteeIds := ["CG-MCP-001", "CG-TYPERT-001"]

/-- 攻击五：删 mcp adapter 行但保留全部 mcp 格——格齐全，行没了。 -/
def danglingAdapterIndex : GIndex where
  adapters := ["typert", "wasm"]
  platforms := frozenPlatforms
  cells := allRequiredCells
  guaranteeIds := ["CG-MCP-001", "CG-TYPERT-001"]

#eval honestIndex.oldPass           -- true：诚实索引通过旧规则
#eval honestIndex.fixedPass         -- true：也通过修复后规则
#eval escapeIndex.oldPass           -- true：旧规则下删行逃逸成功（历史缺陷）
#eval escapeIndex.fixedPass         -- false：修复后规则拒绝
#eval emptyBacklinkIndex.fixedPass  -- false：空回链被拒
#eval blankReasonIndex.fixedPass    -- false：空白理由被拒
#eval blankBlockedNoteIndex.fixedPass -- false：空白 blockedNote 被拒
#eval danglingAdapterIndex.fixedPass  -- false：删 adapter 行（保留格）被拒

/-! ## 反例与回归：五个攻击全部被修复后规则拒绝 -/

/-- 历史缺陷反例（旧规则）：删掉整个 mcp adapter 行 + 全部格仍通过旧完备性检查。 -/
theorem escape_passes_old_rule : escapeIndex.oldPass = true := by decide

/-- 同一反例在修复后规则下失败：mcp ∈ requiredAdapters，其格必须存在。 -/
theorem escape_fails_fixed_rule : escapeIndex.fixedPass = false := by decide

/-- 攻击二：空回链数组不是可验证回链——非空性与登记解析都在检查范围内。 -/
theorem empty_backlink_fails : emptyBacklinkIndex.fixedPass = false := by decide

/-- 攻击三：n/a 的理由为空白字符串与缺失同罪。 -/
theorem blank_reason_fails : blankReasonIndex.fixedPass = false := by decide

/-- 攻击四：blocked 的说明为空白字符串与缺失同罪。 -/
theorem blank_blocked_note_fails : blankBlockedNoteIndex.fixedPass = false := by decide

/-- 攻击五：删必需 adapter 行（即使全部格保留）被必需声明与键合法性双重拒绝。 -/
theorem dangling_adapter_row_fails : danglingAdapterIndex.fixedPass = false := by decide

/-- 诚实索引在修复后规则下仍通过（修复不误伤）。 -/
theorem honest_passes_fixed_rule : honestIndex.fixedPass = true := by decide

/-! ## 修复回归：冻结轴完备性、声明与回链的一般定理 -/

theorem completeOver_subset {l₁ l₂ : List String} (hsub : ∀ x ∈ l₁, x ∈ l₂) (idx : GIndex)
    (h : completeOver l₂ idx = true) : completeOver l₁ idx = true := by
  unfold completeOver at h ⊢
  exact List.all_eq_true.mpr fun a ha => List.all_eq_true.mp h a (hsub a ha)

/-- 修复后规则严格强于旧规则（对同一索引集合而言）：fixedPass ⇒ oldPass。
注意两组修复方向相反：完备性并集收紧了旧规则；trim 空白集扩大了旧规则。 -/
theorem fixed_pass_implies_old_pass (idx : GIndex) (h : idx.fixedPass = true) :
    idx.oldPass = true := by
  simp only [GIndex.fixedPass, Bool.and_eq_true_iff] at h
  obtain ⟨⟨⟨⟨⟨h1, h2⟩, _⟩, h4⟩, h5⟩, h6⟩ := h
  have h6' : idx.cells.all (fun kv => kv.2.oldDisciplineOk) = true :=
    List.all_eq_true.mpr fun kv hkv =>
      disciplineOk_implies_oldDisciplineOk kv.2 (List.all_eq_true.mp h6 kv hkv)
  rw [GIndex.oldPass]
  simp only [Bool.and_eq_true_iff]
  exact ⟨⟨⟨⟨completeOver_subset (fun _ hx => List.mem_append.mpr (Or.inl hx)) idx h1,
    h2⟩, h5⟩, h6'⟩, h4⟩

/-- 主回归定理：修复后规则下，冻结必需 adapter × 声明平台 × 冻结能力的每一格
都必须存在——删 adapter 行（连同或不连同格）不再可能通过检查。 -/
theorem fixed_pass_keeps_required_cells (idx : GIndex) (h : idx.fixedPass = true)
    {a p c : String} (ha : a ∈ requiredAdapters) (hp : p ∈ idx.platforms)
    (hc : c ∈ frozenCapabilities) :
    (a, p, c) ∈ idx.cellKeys := by
  simp only [GIndex.fixedPass, Bool.and_eq_true_iff] at h
  obtain ⟨⟨⟨⟨⟨h1, _⟩, _⟩, _⟩, _⟩, _⟩ := h
  have hAll := List.all_eq_true.mp h1
  have hA := hAll a (List.mem_append.mpr (Or.inr ha))
  have hP := List.all_eq_true.mp hA p hp
  have hC : (idx.cellKeys.any fun k => k == (a, p, c)) = true :=
    List.all_eq_true.mp hP c hc
  obtain ⟨k, hk, hkEq⟩ := List.any_eq_true.mp hC
  have hkEq' : k = (a, p, c) := eq_of_beq hkEq
  exact hkEq' ▸ hk

/-- 回链非空且已登记：通过修复后规则的索引里每格都带至少一个已登记保证 ID
——空回链（vacuous backlink）不能冒充通过。 -/
theorem fixed_pass_backlinks_nonempty_registered (idx : GIndex) (h : idx.fixedPass = true)
    (kv : CellKey × Cell) (hkv : kv ∈ idx.cells) :
    kv.2.guaranteeIds ≠ [] ∧ ∀ gid ∈ kv.2.guaranteeIds, gid ∈ idx.guaranteeIds := by
  simp only [GIndex.fixedPass, Bool.and_eq_true_iff] at h
  obtain ⟨⟨⟨⟨⟨_, _⟩, _⟩, _⟩, hBack⟩, _⟩ := h
  have hCell : backlinksOk kv.2.guaranteeIds idx.guaranteeIds = true :=
    List.all_eq_true.mp hBack kv hkv
  constructor
  · intro hEmpty
    rw [hEmpty] at hCell
    simp only [backlinksOk] at hCell
    exact absurd hCell (by decide)
  · intro gid hgid
    have hMember : memberb gid idx.guaranteeIds = true := by
      cases hIds : kv.2.guaranteeIds with
      | nil => simp [hIds] at hgid
      | cons _ _ =>
          rw [hIds] at hgid hCell
          simp only [backlinksOk] at hCell
          exact List.all_eq_true.mp hCell gid hgid
    exact memberb_iff.mp hMember

/-- 必需 adapter 声明：通过修复后规则的索引必须声明每个冻结必需 adapter——
删行（保留格）不再可能。 -/
theorem fixed_pass_declares_required_adapters (idx : GIndex) (h : idx.fixedPass = true)
    {a : String} (ha : a ∈ requiredAdapters) : a ∈ idx.adapters := by
  simp only [GIndex.fixedPass, Bool.and_eq_true_iff] at h
  obtain ⟨⟨⟨⟨⟨_, _⟩, hReq⟩, _⟩, _⟩, _⟩ := h
  exact memberb_iff.mp (List.all_eq_true.mp hReq a ha)

/-- cell 键引用合法：通过修复后规则的索引里每格的 adapter/platform 引用声明轴、
capability 引用冻结轴。 -/
theorem fixed_pass_cell_keys_reference_declared_axes (idx : GIndex)
    (h : idx.fixedPass = true) (kv : CellKey × Cell) (hkv : kv ∈ idx.cells) :
    kv.1.1 ∈ idx.adapters ∧ kv.1.2.1 ∈ idx.platforms ∧ kv.1.2.2 ∈ frozenCapabilities := by
  simp only [GIndex.fixedPass, Bool.and_eq_true_iff] at h
  obtain ⟨⟨⟨⟨⟨_, _⟩, _⟩, hKeys⟩, _⟩, _⟩ := h
  have hCell := List.all_eq_true.mp hKeys kv hkv
  simp only [Bool.and_eq_true_iff] at hCell
  obtain ⟨⟨hA, hP⟩, hC⟩ := hCell
  exact ⟨memberb_iff.mp hA, memberb_iff.mp hP, memberb_iff.mp hC⟩

/-- 平台轴冻结：声明平台不能只挑冻结 OS 的子集——该反例对声明平台的格是齐的
（完备性本身通过），失败来自平台轴纪律本身。 -/
def missingPlatformIndex : GIndex where
  adapters := requiredAdapters
  platforms := ["osx-arm64"]
  cells := (crossProduct3 requiredAdapters ["osx-arm64"] frozenCapabilities).map
    fun t => requiredCell t.1 t.2.1 t.2.2
  guaranteeIds := ["CG-MCP-001", "CG-TYPERT-001"]

#eval completeOver (missingPlatformIndex.adapters ++ requiredAdapters) missingPlatformIndex
-- true：格对声明平台是齐的
#eval missingPlatformIndex.fixedPass -- false：平台轴缺冻结 OS 被拒

theorem frozen_platform_subset_fails : missingPlatformIndex.fixedPass = false := by decide

/-! ## 状态纪律与回链不冒充通过（具体格级反例） -/

/-- 诚实完备索引里把一格改成无理由 n/a。 -/
def honestNaNoReason : GIndex where
  adapters := requiredAdapters
  platforms := frozenPlatforms
  cells := replaceCell ("mcp", "osx-arm64", "apply-publish")
      (fun kv => withStatus kv CellStatus.na none none) allRequiredCells
  guaranteeIds := ["CG-MCP-001", "CG-TYPERT-001"]

/-- 诚实完备索引里把一格改成无 blockedNote 的 blocked。 -/
def honestBlockedNoNote : GIndex where
  adapters := requiredAdapters
  platforms := frozenPlatforms
  cells := replaceCell ("mcp", "osx-arm64", "apply-publish")
      (fun kv => withStatus kv CellStatus.blocked none none) allRequiredCells
  guaranteeIds := ["CG-MCP-001", "CG-TYPERT-001"]

/-- 格回链未登记保证 ID（保证清单被清空），格本身是齐的。 -/
def honestDanglingBacklink : GIndex where
  adapters := requiredAdapters
  platforms := frozenPlatforms
  cells := allRequiredCells
  guaranteeIds := []

/-- n/a 无协议理由：格是齐的、回链是好的，仍失败——n/a 不能无理由地冒充
「不在验收范围」。 -/
theorem na_without_reason_fails : honestNaNoReason.fixedPass = false := by decide

/-- blocked 缺 blockedNote：缺环境必须如实标注 blocked 并说明缺什么，不能裸标。 -/
theorem blocked_without_note_fails : honestBlockedNoNote.fixedPass = false := by decide

/-- 悬空回链：格指向未登记的保证 ID，失败。 -/
theorem dangling_backlink_fails : honestDanglingBacklink.fixedPass = false := by decide

/-! ## 模型缺陷：ECMAScript trim 空白集建模过窄（finding guarantees-trim-whitespace-model-defect） -/

/-- 全部格标 n/a 且协议理由为给定字符串——用于空白集成员/非成员回归。 -/
def reasonAllIndex (reason : String) : GIndex where
  adapters := requiredAdapters
  platforms := frozenPlatforms
  cells := allRequiredCells.map fun kv =>
    (kv.1, { kv.2 with status := CellStatus.na, reason := some reason })
  guaranteeIds := ["CG-MCP-001", "CG-TYPERT-001"]

/-- 全部格标 n/a，理由为单个 NBSP (U+00A0)。 -/
def nbspReasonIndex : GIndex := reasonAllIndex "\u00A0"

/-- 全部格标 n/a，理由为单个 NEL (U+0085)——JS trim 不剥离，不得误判为空白。 -/
def nelReasonIndex : GIndex := reasonAllIndex "\u0085"

/-- 全部格标 n/a，理由为单个 ZWSP (U+200B)——JS trim 不剥离。 -/
def zwspReasonIndex : GIndex := reasonAllIndex "\u200B"

/-- 历史缺陷反例（旧 4 字符空白规则）：NBSP 理由被 oldNonBlank 判为非空白，
整份索引在旧规则下通过——而真实 JS `trim()` 会剥掉 NBSP，checker 必然拒绝。 -/
theorem nbsp_reason_passes_old_whitespace_rule : nbspReasonIndex.oldPass = true := by
  decide

/-- 模型缺陷回归：修复后规则（ECMAScript 空白集）拒绝 NBSP 理由。 -/
theorem nbsp_reason_fails_fixed_whitespace_rule : nbspReasonIndex.fixedPass = false := by
  decide

/-- 不误纳方向：NEL (U+0085) 不是 ECMAScript 空白，单个 NEL 理由仍视为非空白，
修复后规则不拒绝整份索引。 -/
theorem nel_reason_passes_fixed_rule : nelReasonIndex.fixedPass = true := by decide

/-- 不误纳方向：ZWSP (U+200B) 不是 ECMAScript 空白，理由仍视为非空白。 -/
theorem zwsp_reason_passes_fixed_rule : zwspReasonIndex.fixedPass = true := by decide

/-- 旧规则下 NBSP 字符本身即被判非空白（缺陷直接来源）。 -/
theorem oldIsWs_nbsp_is_false : oldIsWs '\u00A0' = false := by decide

/-! ### ECMAScript 空白集成员与非成员（内核 decide 钉住具体字符） -/

theorem vt_is_trim_ws : isWs '\u000B' = true := by decide

theorem ff_is_trim_ws : isWs '\u000C' = true := by decide

theorem nbsp_is_trim_ws : isWs '\u00A0' = true := by decide

theorem ogham_space_is_trim_ws : isWs '\u1680' = true := by decide

theorem en_quad_is_trim_ws : isWs '\u2000' = true := by decide

theorem figure_space_is_trim_ws : isWs '\u2007' = true := by decide

theorem hair_space_is_trim_ws : isWs '\u200A' = true := by decide

theorem line_separator_is_trim_ws : isWs '\u2028' = true := by decide

theorem paragraph_separator_is_trim_ws : isWs '\u2029' = true := by decide

theorem narrow_nbsp_is_trim_ws : isWs '\u202F' = true := by decide

theorem math_space_is_trim_ws : isWs '\u205F' = true := by decide

theorem ideographic_space_is_trim_ws : isWs '\u3000' = true := by decide

theorem bom_is_trim_ws : isWs '\uFEFF' = true := by decide

theorem nel_is_not_trim_ws : isWs '\u0085' = false := by decide

theorem mvs_is_not_trim_ws : isWs '\u180E' = false := by decide

theorem zwsp_is_not_trim_ws : isWs '\u200B' = false := by decide

theorem bell_is_not_trim_ws : isWs '\u0007' = false := by decide

#eval nbspReasonIndex.oldPass           -- true：旧规则把 NBSP 理由当非空白（缺陷）
#eval nbspReasonIndex.fixedPass         -- false：修复后拒绝 NBSP 空白理由
#eval nelReasonIndex.fixedPass          -- true：U+0085 不误判为空白
#eval zwspReasonIndex.fixedPass         -- true：U+200B 不误判为空白

end LongeFormal.Cordis.GuaranteeIndex
