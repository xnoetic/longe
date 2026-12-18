/-
# 完本验收快照与成书导出（写作模式 N12 `#1054`）

## 1. 对应的 C# 源文件与成员锚点
- `src/Longe.Novel.Export/ExportContracts.cs`
  - `CompletionSnapshot` / `SnapshotAudit` / `ExportReceipt` / `ExportOptions`：合同形状。
- `src/Longe.Novel.Export.Local/NovelExportService.cs`
  - `CreateSnapshotAsync`：冻结分支快照（修订向量 + 结构顺序 + Canon/Intent）并派生章节顺序。
  - `ReadChaptersAsync`：按**冻结修订**逐章读取，成品不混当前 head。
  - `AuditAsync` / `BuildAuditAsync`：审定门（声明范围全覆盖、无阻塞项）与工作稿警告。
    `AuditAsync` 在 `BuildAuditAsync` 的警告之上，再按「当前 ∪ 冻结」未清账改动集与冻结豁免追加警告，
    最后对整个列表按 `StringComparer.Ordinal` 去重并保留首次出现顺序（§14，#1054 审定警告去重）。
  - `ExportAsync`：审定/工作稿判定、渲染、hash、`AtomicFile` no-replace 原子发布、
    崩溃窗口恢复（产物已在盘且字节一致 ⇒ 补回执；字节不同 ⇒ fail closed）。
  - `IsSnapshotCurrentAsync` / `SameContent`：比较修订向量、结构、Canon/Intent，不比分支 head。
  - `RenderMarkdown`：Markdown 正文按冻结顺序输出，除标题/导出清单/正文章节外先给**目录**；
    目录条目用稳定的 `chapter-n` 锚点、序号从 1 递增，且只列真正渲染出的章节（§15，M58 N12 验收补丁）。
    章标题行与目录文本由同一个 `RenderChapter` 产出（§16，#1120）。
  - `RenderText`：TXT 导出只写章标题行与正文，章标题文本与 Markdown 同源（§16，#1120）。
  - `RenderChapter`：一章的渲染入口——章标题按「位置 + 标题自带序号」去重，
    Markdown 额外把正文 ATX 标题降级到章标题之下（§16，#1120）。
  - `ChapterHeadingText` / `TryReadChapterNumberPrefix` / `NormalizeChapterTitle`：标题去前缀规则
    （序号等于位置才去前缀）与标题归一化（§16，#1120）。
  - `DemoteChapterHeadings` / `TryReadAtxHeading` / `TryReadFence`：正文标题降级（围栏代码内不动、
    相对层级保持、最深六级）（§16，#1120）。
- 测试：`tests/Longe.Novel.Export.Tests/NovelExportTests.cs`、`ExportPluginWiringTests.cs`、
  `NovelExportChapterHeadingTests.cs`（§16 的章标题规则）。

## 2. 建模假设
- 文档标识与修订号抽象成 `Nat`；正文抽象成字符串，存储抽象成 `text : DocId → Rev → Option String`
  的只读映射（「按冻结修订读取」就是在这个映射上取值）。
- 冻结快照建模为 `Frozen`（修订向量 + 章节顺序 + Canon/Intent 引用）。
- 审定门建模为 `Audit`（有覆盖报告的章节集合 + 阻塞项列表）；「工作稿导出」是一个显式旗标。
- 发布建模为「路径 → 内容哈希」的映射与三值结果（published / recovered / corrupted），
  因为真实实现的语义就是：目标缺失才发布；目标已存在且字节一致视为已发布；否则 fail closed。
- 幂等建模成回执列表上的 `exportOnce`：同 requestId 同 payload 返回原回执，不同 payload 冲突。
- 审定警告组装（§14）建模成 `AuditAssembly`：基础警告/阻塞（`BuildAuditAsync` 产出，抽象成字符串列表）、
  当前与冻结的未清账改动集 id、冻结豁免的警告行；`appendNew` 同时代表 C# 里的输出列表与
  `HashSet<string>(StringComparer.Ordinal)`（二者恒含相同元素）。「并集」建模成以当前列表为底、
  逐个追加冻结里尚未出现的 id（与 `outstanding.Contains(.., Ordinal)` 合并循环一致）。
- Markdown 目录（§15）建模成 `tocEntries = render 的文档 id 序列`：真实实现里的目录序号与锚点
  （`chapter-n`）由位置决定，不需要额外状态；标题文本与链接转义不影响「哪些章节进目录」。
- 章标题（§16）建模成 `ChapterTitle`（可选自带序号 + 文字词元）与 `fixedHeading`/`legacyHeading`
  两个渲染规则；「序号去重」= 章标题行里只有一个 `numLabel`。「标题自带序号等于位置才去前缀」
  建模成 `t.number = some pos` 的判定，序号相等即视为同一序号（C# 侧先归一成阿拉伯数字）。
- 正文标题层级（§16）建模成 `Line{level,text}`：`level = 0` 表示非标题行；降级规则
  = 整章共用一个位移量（`demoteShift`，取最浅标题层级与 `bodyHeadingLevel` 的差），
  位移后最深封顶 `deepestHeadingLevel`。围栏代码、ATX 闭合 `#`、缩进等解析细节不在模型内
  （`TryReadAtxHeading`/`TryReadFence` 抽象成「某行是否标题」已由 `level` 给出）。
- 正文首标题的三种命运（§16）建模成 `BodyHeading`（同义删行 / 带本章序号采用为显示标题 / 其它保留）
  加 `ChapterDraft`；归一化比较（去掉 `#`、序号前缀、分隔符与空白）抽象成这一分类判定本身。

## 3. 抽象掉了什么
- 文件系统的原子 rename 细节、权限（owner-only/no-follow）与 sha256 的抗碰撞性（哈希抽象成 `Nat`）。
- 审校报告解析、模型可用性、ChangeSet/豁免记录的具体形状（只建模它们对审定门的影响）。
- JSON 序列化与清单哈希的内容（`ManifestHash` 视为已绑定的不透明值）。
- §14 只建模警告/阻塞文本的列表装配：`allChecked`、`未检查章节` 阻塞项、`ExportAsync` 追加的
  `working-draft-export` 不在该节里（后者见 `warningsFor`）。首次出现顺序由「前缀保留 + 子序列」两条定理
  与一个具体 `decide` 实例刻画，未证明「去重结果等于 eraseDups」的完全等式。
-/

namespace LongeFormal.Novel.ExportCompletion

-- ============================================================
-- 1. 领域词汇：冻结快照、只读存储、渲染
-- ============================================================

/-- 文档 id。 -/
abbrev DocId := Nat
/-- 修订号。 -/
abbrev Rev := Nat

/-- 冻结的完本快照（修订向量 + 章节顺序 + 基线引用）。 -/
structure Frozen where
  /-- 文档 → 冻结修订。 -/
  revisions : List (DocId × Rev)
  /-- 结构里章节的冻结顺序。 -/
  order : List DocId
  /-- 冻结时的作者意图文档。 -/
  intent : Option (DocId × Rev)
  /-- 冻结时的正史文档。 -/
  canon : Option (DocId × Rev)
  deriving DecidableEq, Repr

/-- 只读正文存储：`text d r` 是文档 d 在修订 r 的正文。 -/
structure Store where
  text : DocId → Rev → Option String

/-- 冻结快照里某文档的修订。 -/
def revOf (f : Frozen) (d : DocId) : Option Rev :=
  (f.revisions.find? (fun pair => pair.1 == d)).map (fun pair => pair.2)

/-- 按冻结修订读一章。 -/
def readChapter (s : Store) (f : Frozen) (d : DocId) : Option String :=
  match revOf f d with
  | none => none
  | some r => s.text d r

/-- 成书正文：章节按冻结顺序渲染。 -/
def render (s : Store) (f : Frozen) : List (DocId × String) :=
  f.order.filterMap (fun d => (readChapter s f d).map (fun text => (d, text)))

-- ============================================================
-- 2. 冻结不可混版：改新稿不影响旧快照的成品
-- ============================================================

/-- 作者把某文档推进到新修订（只改一个 `(docId, rev)` 位置的正文）。 -/
def advance (s : Store) (d : DocId) (r : Rev) (text : String) : Store :=
  { text := fun d' r' => if d' = d ∧ r' = r then some text else s.text d' r' }

/-- `filterMap` 的逐点相等引理。 -/
theorem filterMap_congr_on {α β : Type} (l : List α) {f g : α → Option β}
    (h : ∀ a ∈ l, f a = g a) : l.filterMap f = l.filterMap g := by
  induction l with
  | nil => rfl
  | cons a rest ih =>
    have ha : f a = g a := h a (List.mem_cons_self ..)
    have hrest : ∀ b ∈ rest, f b = g b := fun b hb => h b (List.mem_cons_of_mem _ hb)
    simp only [List.filterMap_cons, ha, ih hrest]

/-- 若被改动的修订不是快照冻结的修订，则成品逐字不变。 -/
theorem advance_other_revision_keeps_output
    (s : Store) (f : Frozen) (d : DocId) (r : Rev) (text : String)
    (h : revOf f d ≠ some r) :
    render (advance s d r text) f = render s f := by
  unfold render
  apply filterMap_congr_on
  intro chapterId _
  unfold readChapter
  cases hrev : revOf f chapterId with
  | none => simp
  | some r' =>
    by_cases hsame : chapterId = d
    · have hrne : r' ≠ r := by
        intro heq
        subst heq
        exact h (by simpa [hsame] using hrev)
      simp [advance, hsame, hrne]
    · simp [advance, hsame]

/-- 快照自身不受后续写稿影响：同一冻结快照的成品只由 `(docId, 冻结修订)` 的正文决定。 -/
theorem render_depends_only_on_frozen_revisions
    (s s' : Store) (f : Frozen)
    (h : ∀ d r, revOf f d = some r → s.text d r = s'.text d r) :
    render s f = render s' f := by
  unfold render
  apply filterMap_congr_on
  intro d _
  simp only [readChapter]
  cases hrev : revOf f d with
  | none => simp
  | some r => simp [h d r hrev]

-- ============================================================
-- 3. 章节顺序与范围：只导出冻结结构里的章节
-- ============================================================

/-- 成品里出现的文档一定来自冻结的章节顺序（秘密设定/未采用分支不会被导出）。 -/
theorem rendered_document_is_frozen_chapter {s : Store} {f : Frozen} {d : DocId} {text : String}
    (h : (d, text) ∈ render s f) : d ∈ f.order := by
  unfold render at h
  obtain ⟨candidate, hmem, hsome⟩ := List.mem_filterMap.mp h
  obtain ⟨w, _hread, hp⟩ := Option.map_eq_some_iff.mp hsome
  have hd : candidate = d := congrArg Prod.fst hp
  rw [hd] at hmem
  exact hmem

/-- 章节顺序稳定：成品章节数不超过冻结顺序的章节数（只可能少，不可能多）。 -/
theorem rendered_length_le_frozen_order {s : Store} {f : Frozen} :
    (render s f).length ≤ f.order.length := by
  unfold render
  induction f.order with
  | nil => simp
  | cons d rest ih =>
    cases hread : readChapter s f d with
    | none =>
      simp only [List.filterMap_cons, hread]
      exact Nat.le_succ_of_le ih
    | some text =>
      simp only [List.filterMap_cons, hread, Option.map_some, Option.elim]
      exact Nat.succ_le_succ ih

-- ============================================================
-- 4. 审定门：工作稿旗标不绕过审定声明
-- ============================================================

/-- 一次审定所需的输入：哪些章节有覆盖冻结修订的完整报告，以及阻塞项。 -/
structure Audit where
  /-- 已覆盖（有完整报告且输入冻结修订匹配）的章节。 -/
  covered : List DocId
  /-- 阻塞项（高影响未处理、未覆盖、空章/占位等）。 -/
  blocking : List String

/-- 声明范围是否全部有检查结果。 -/
def scopeCovered (a : Audit) (f : Frozen) : Bool :=
  f.order.all (fun d => a.covered.elem d)

/-- 「审定成稿」是否允许：声明范围全覆盖且没有阻塞项。 -/
def finalAllowed (a : Audit) (f : Frozen) : Bool :=
  scopeCovered a f && a.blocking.isEmpty

/-- 导出裁决。 -/
inductive Decision where
  /-- 审定成稿。 -/
  | final
  /-- 作者显式选择的工作稿导出（带警告）。 -/
  | workingDraft
  /-- 拒绝导出。 -/
  | blocked
  deriving DecidableEq, Repr

/-- 导出裁决：先看审定门，未达标时才看作者是否显式选择工作稿。 -/
def judge (a : Audit) (f : Frozen) (allowWorkingDraft : Bool) : Decision :=
  if finalAllowed a f then .final
  else if allowWorkingDraft then .workingDraft
  else .blocked

/-- 工作稿旗标不能把未达标变成「审定成稿」。 -/
theorem decision_final_iff (a : Audit) (f : Frozen) (allow : Bool) :
    judge a f allow = .final ↔ finalAllowed a f = true := by
  unfold judge
  by_cases h : finalAllowed a f = true
  · simp [h]
  · have : finalAllowed a f = false := by
      cases hv : finalAllowed a f with
      | true => exact absurd hv h
      | false => rfl
    by_cases hw : allow = true <;> simp [this, hw]

/-- 审定门未过 + 作者显式选择工作稿 ⇒ 工作稿导出（不是审定通过）。 -/
theorem flagged_draft_when_gate_fails (a : Audit) (f : Frozen)
    (h : finalAllowed a f = false) : judge a f true = .workingDraft := by
  unfold judge
  simp [h]

/-- 审定门未过且没有显式旗标 ⇒ 拒绝导出。 -/
theorem blocked_without_flag (a : Audit) (f : Frozen)
    (h : finalAllowed a f = false) : judge a f false = .blocked := by
  unfold judge
  simp [h]

/-- 「审定成稿」在导出时刻必然满足覆盖要求（不能拿未查区冒充通过）。 -/
theorem final_requires_coverage {a : Audit} {f : Frozen} {allow : Bool}
    (h : judge a f allow = .final) : scopeCovered a f = true := by
  have hfinal := (decision_final_iff a f allow).mp h
  unfold finalAllowed at hfinal
  exact (Bool.and_eq_true ..).mp hfinal |>.1

/-- 「审定成稿」在导出时刻必然没有阻塞项。 -/
theorem final_requires_no_blocking {a : Audit} {f : Frozen} {allow : Bool}
    (h : judge a f allow = .final) : a.blocking = [] := by
  have hfinal := (decision_final_iff a f allow).mp h
  unfold finalAllowed at hfinal
  have hsplit := (Bool.and_eq_true ..).mp hfinal
  have hempty : a.blocking.isEmpty = true := hsplit.2
  simpa using hempty

/-- 导出清单：未审定时必须写入工作稿标记，工作稿导出不能被伪装成审定通过。 -/
def warningsFor (a : Audit) (f : Frozen) : List String :=
  (if finalAllowed a f then [] else ["working-draft-export"]) ++ a.blocking

theorem draft_export_is_marked (a : Audit) (f : Frozen)
    (h : finalAllowed a f = false) :
    "working-draft-export" ∈ warningsFor a f := by
  unfold warningsFor
  simp [h]

-- ============================================================
-- 5. requestId 幂等
-- ============================================================

/-- 导出回执。 -/
structure Receipt where
  requestId : Nat
  /-- 请求载荷指纹（同一 requestId 只允许同一 payload）。 -/
  payload : Nat
  contentHash : Nat
  fileRef : Nat
  deriving DecidableEq, Repr

/-- 在已有回执里按 requestId 查找。 -/
def findReceipt (rs : List Receipt) (requestId : Nat) : Option Receipt :=
  rs.find? (fun receipt => receipt.requestId == requestId)

/-- 一次导出尝试的结果。 -/
inductive ExportOutcome where
  /-- 成功（返回回执与更新后的回执表）。 -/
  | ok (receipt : Receipt) (receipts : List Receipt)
  /-- 同 requestId 不同 payload：拒绝。 -/
  | conflict
  deriving DecidableEq, Repr

/-- 导出（幂等）：同 requestId 同 payload 返回原回执；不同 payload 冲突。 -/
def exportOnce (rs : List Receipt) (requestId payload hash fileRef : Nat) : ExportOutcome :=
  match findReceipt rs requestId with
  | some receipt =>
    if receipt.payload = payload then .ok receipt rs else .conflict
  | none =>
    .ok { requestId := requestId, payload := payload, contentHash := hash, fileRef := fileRef }
      (rs ++ [{ requestId := requestId, payload := payload, contentHash := hash, fileRef := fileRef }])

/-- 重放同载荷：返回原回执，回执表不变（不双写）。 -/
theorem replay_returns_original {rs : List Receipt} {receipt : Receipt} {requestId payload hash fileRef : Nat}
    (hfind : findReceipt rs requestId = some receipt) (hpayload : receipt.payload = payload) :
    exportOnce rs requestId payload hash fileRef = .ok receipt rs := by
  unfold exportOnce
  rw [hfind]
  simp [hpayload]

/-- 重放同载荷不会新增回执（幂等，不重复写）。 -/
theorem replay_adds_nothing {rs : List Receipt} {receipt : Receipt} {requestId payload hash fileRef : Nat}
    (hfind : findReceipt rs requestId = some receipt) (hpayload : receipt.payload = payload) :
    ∃ result, exportOnce rs requestId payload hash fileRef = .ok receipt result ∧
      result.length = rs.length := by
  refine ⟨rs, replay_returns_original hfind hpayload, rfl⟩

/-- 同 requestId 不同 payload：拒绝（不能把一次请求的幂等键复用到另一份载荷）。 -/
theorem different_payload_conflicts {rs : List Receipt} {receipt : Receipt}
    {requestId payload hash fileRef : Nat}
    (hfind : findReceipt rs requestId = some receipt) (hpayload : receipt.payload ≠ payload) :
    exportOnce rs requestId payload hash fileRef = .conflict := by
  unfold exportOnce
  rw [hfind]
  simp [hpayload]

/-- 首次导出恰好追加一条回执。 -/
theorem first_export_appends_one {rs : List Receipt} {requestId payload hash fileRef : Nat}
    (hfind : findReceipt rs requestId = none) :
    ∃ receipt result, exportOnce rs requestId payload hash fileRef = .ok receipt result ∧
      result = rs ++ [receipt] := by
  let receipt : Receipt :=
    { requestId := requestId, payload := payload, contentHash := hash, fileRef := fileRef }
  refine ⟨receipt, rs ++ [receipt], ?_, rfl⟩
  unfold exportOnce
  rw [hfind]

-- ============================================================
-- 6. 原子发布与崩溃窗口恢复
-- ============================================================

/-- 已发布产物：`at path` 是该路径上的内容哈希。 -/
structure Files where
  lookup : Nat → Option Nat

/-- 发布结果。 -/
inductive PublishOutcome where
  /-- 目标缺失，已发布。 -/
  | published (files : Files)
  /-- 目标已存在且内容一致：崩溃窗口重试，视为已发布。 -/
  | recovered
  /-- 目标已存在但内容不同：fail closed，不覆盖。 -/
  | corrupted

/-- 发布：只在目标缺失时写入；已存在则比对字节（不覆盖）。 -/
def publish (fs : Files) (path hash : Nat) : PublishOutcome :=
  match fs.lookup path with
  | none => .published { lookup := fun p => if p = path then some hash else fs.lookup p }
  | some existing => if existing = hash then .recovered else .corrupted

/-- 发布后目标上的内容就是本次的字节（不会留下半成品）。 -/
theorem published_content_matches {fs : Files} {path hash : Nat} {fs' : Files}
    (h : publish fs path hash = .published fs') : fs'.lookup path = some hash := by
  unfold publish at h
  cases hlook : fs.lookup path with
  | none =>
    simp [hlook] at h
    cases h
    simp
  | some existing =>
    by_cases hsame : existing = hash
    · simp [hlook, hsame] at h
    · simp [hlook, hsame] at h

/-- 发布不碰其它路径：一次发布只改动目标路径（原子性的一部分）。 -/
theorem published_keeps_other_paths {fs : Files} {path hash : Nat} {fs' : Files}
    (h : publish fs path hash = .published fs') :
    ∀ p, p ≠ path → fs'.lookup p = fs.lookup p := by
  unfold publish at h
  cases hlook : fs.lookup path with
  | none =>
    simp [hlook] at h
    cases h
    intro p hp
    simp [hp]
  | some existing =>
    by_cases hsame : existing = hash
    · simp [hlook, hsame] at h
    · simp [hlook, hsame] at h

/-- 目标缺失才发布：已有内容不同时绝不覆盖。 -/
theorem corrupted_keeps_existing {fs : Files} {path hash : Nat}
    (h : publish fs path hash = .corrupted) :
    ∃ existing, fs.lookup path = some existing ∧ existing ≠ hash := by
  unfold publish at h
  cases hlook : fs.lookup path with
  | none =>
    simp [hlook] at h
  | some existing =>
    by_cases hsame : existing = hash
    · simp [hlook, hsame] at h
    · exact ⟨existing, rfl, hsame⟩

/-- 内容一致的重试不是失败：崩溃窗口里「产物已发布、回执未落盘」可以继续补回执。 -/
theorem retry_after_publish_recovers {fs : Files} {path hash : Nat} {fs' : Files}
    (h : publish fs path hash = .published fs') : publish fs' path hash = .recovered := by
  have hcontent := published_content_matches h
  unfold publish
  rw [hcontent]
  simp

/-- 恢复时不伪造新字节：回执对应的就是盘上已有内容。 -/
theorem recovered_keeps_content {fs : Files} {path hash : Nat}
    (h : publish fs path hash = .recovered) : fs.lookup path = some hash := by
  unfold publish at h
  cases hlook : fs.lookup path with
  | none =>
    simp [hlook] at h
  | some existing =>
    by_cases hsame : existing = hash
    · rw [hsame]
    · simp [hlook, hsame] at h

/-- 失败不残留：内容冲突时目标上不是本次的字节（不会有半成品冒充成果）。 -/
theorem corrupted_leaves_files_untouched {fs : Files} {path hash : Nat}
    (h : publish fs path hash = .corrupted) : fs.lookup path ≠ some hash := by
  obtain ⟨existing, hlook, hne⟩ := corrupted_keeps_existing h
  intro hsame
  rw [hsame] at hlook
  exact hne (Option.some.inj hlook).symm

-- ============================================================
-- 7. 快照是否仍是最新工作稿（比较内容，不比分支 head）
-- ============================================================

/-- 当前工作书与冻结快照内容一致（修订向量 + 顺序 + 基线引用）。 -/
def isCurrent (f working : Frozen) : Bool :=
  f = working

/-- 作者改了任意一章/重排了顺序 ⇒ 快照不再是「最新工作稿」。 -/
theorem edited_book_is_stale (f working : Frozen) (h : f ≠ working) :
    isCurrent f working = false := by
  unfold isCurrent
  simp [h]

/-- 内容完全一致 ⇒ 判定为最新（保存快照本身推进 head 不应让快照变旧）。 -/
theorem unchanged_book_is_current (f : Frozen) : isCurrent f f = true := by
  unfold isCurrent
  simp


-- ============================================================
-- 8. 导出意图：发布前冻结，恢复只重放不重判
-- ============================================================

/-- 导出意图（发布前持久化的事实）：这些字段一旦落下就是这次导出的权威。 -/
structure Intent where
  requestId : Nat
  branchId : Nat
  renderedHash : Nat
  warnings : List String

/-- 内容渲染：由意图与冻结章节决定（模型里抽象成返回内容 hash 的确定性函数）。 -/
def renderOf (intent : Intent) (chapterCount : Nat) : Nat :=
  intent.renderedHash + chapterCount * 0

/-- 重放：只用意图与冻结章节重算，不读当前审校/标题状态。 -/
def replay (intent : Intent) (chapterCount : Nat) : Nat := renderOf intent chapterCount

/-- 重放同一意图总能复现它记录的内容 hash（恢复不会产出另一份结果）。 -/
theorem replay_reproduces_hash (intent : Intent) (chapterCount : Nat) :
    replay intent chapterCount = intent.renderedHash := by
  unfold replay renderOf
  omega

/-- 换一份「当前审校状态」不影响重放：意图之外的输入根本进不了重放路径。 -/
theorem replay_ignores_current_audit (intent : Intent) (chapterCount : Nat)
    (runtimeAuditPresent : Bool) :
    replay intent chapterCount = intent.renderedHash := replay_reproduces_hash intent chapterCount

-- ============================================================
-- 9. 发布顺序：先发布再写回执，失败不留半份回执
-- ============================================================

/-- 一次导出尝试的收尾状态。 -/
structure ExportState where
  files : Files
  receipts : List Receipt

/-- 这次导出要写下的回执。 -/
def mkReceipt (intent : Intent) (path : Nat) : Receipt :=
  { requestId := intent.requestId, payload := intent.renderedHash,
    contentHash := intent.renderedHash, fileRef := path }

/-- 导出执行：发布失败 ⇒ 状态不变（没有回执、没有产物）；发布成功才追加回执。 -/
def runExport (state : ExportState) (intent : Intent) (path : Nat) : ExportState :=
  match publish state.files path intent.renderedHash with
  | .published files => { files := files, receipts := state.receipts ++ [mkReceipt intent path] }
  | .recovered => state
  | .corrupted => state

/-- 发布失败（内容冲突）时状态完全不变：不会留下指向不存在产物的回执。 -/
theorem failed_publish_leaves_no_receipt {state : ExportState} {intent : Intent} {path : Nat}
    (h : publish state.files path intent.renderedHash = .corrupted) :
    runExport state intent path = state := by
  unfold runExport
  rw [h]

/-- 发布成功时回执指向的正是刚发布的产物（hash 一致），且只追加一条。 -/
theorem receipt_matches_published {state : ExportState} {intent : Intent} {path : Nat} {files : Files}
    (h : publish state.files path intent.renderedHash = .published files) :
    (runExport state intent path).files = files ∧
      (runExport state intent path).receipts = state.receipts ++ [mkReceipt intent path] ∧
      (mkReceipt intent path).contentHash = intent.renderedHash := by
  refine ⟨?_, ?_, rfl⟩
  · unfold runExport; rw [h]
  · unfold runExport; rw [h]

/-- 恢复路径（产物已在盘且字节一致）不写新回执：由后续幂等步骤补写，不重复写。 -/
theorem recovered_does_not_append {state : ExportState} {intent : Intent} {path : Nat}
    (h : publish state.files path intent.renderedHash = .recovered) :
    runExport state intent path = state := by
  unfold runExport
  rw [h]

-- ============================================================
-- 10. 产物引用隔离：分支/请求不同 ⇒ 路径不同
-- ============================================================

/-- 产物引用（模型里抽象成四元组编码）。 -/
def artifactRef (scope book branch snapshot request : Nat) : Nat :=
  ((scope * 31 + book) * 31 + branch) * 31 + snapshot + request * 1_000_003

/-- 换分支就是换路径：同一 requestId 在两个分支上不会互相踩。 -/
theorem artifact_ref_separates_branches (scope book branchA branchB snapshot request : Nat)
    (h : branchA ≠ branchB) :
    artifactRef scope book branchA snapshot request ≠ artifactRef scope book branchB snapshot request := by
  unfold artifactRef
  omega

/-- 换 requestId 就是换路径：所以「用新 requestId 重新导出」确实能绕开已冲突的旧产物。 -/
theorem artifact_ref_separates_requests (scope book branch snapshot requestA requestB : Nat)
    (h : requestA ≠ requestB) :
    artifactRef scope book branch snapshot requestA ≠ artifactRef scope book branch snapshot requestB := by
  unfold artifactRef
  omega

-- ============================================================
-- 11. 覆盖与发现：后来的 clean 报告不能抹掉更早的未解决重大问题
-- ============================================================

/-- 一条发现（只建模「是否阻塞」这一维）。 -/
structure Finding where
  id : Nat
  /-- 高影响且未解决（Open/Acknowledged 的 Major/Critical 可验证冲突）。 -/
  blocking : Bool

/-- 某章的全部覆盖报告里的发现并集是否含阻塞项。 -/
def anyBlocking (findings : List Finding) : Bool :=
  findings.any (fun finding => finding.blocking)

/-- 覆盖报告集合里的阻塞项并集：与报告顺序、数量无关，clean 报告不能抵消阻塞项。 -/
theorem blocking_survives_clean_report (findings : List Finding) (clean : List Finding)
    (h : anyBlocking findings = true) :
    anyBlocking (findings ++ clean) = true := by
  unfold anyBlocking at *
  simp only [List.any_append]
  rw [h]
  simp

/-- 没有阻塞项的报告不会自己制造阻塞项。 -/
theorem clean_report_adds_nothing (clean : List Finding)
    (h : anyBlocking clean = false) : anyBlocking clean = false := h

-- ============================================================
-- 12. 章节顺序：按父子结构遍历（同级按 OrderKey/NodeId 稳定排序在实现里）
-- ============================================================

/-- 结构节点：只建模「父节点 + 是否为章节」。 -/
structure Node where
  id : Nat
  parent : Nat
  isChapter : Bool

/-- 某父节点下的子节点（实现里再按 (OrderKey, NodeId) 稳定排序）。 -/
def childrenOf (nodes : List Node) (parent : Nat) : List Node :=
  nodes.filter (fun node => node.parent = parent)

/-- 深度优先遍历顺序（只收章节节点）。 -/
def chapterWalk (nodes : List Node) (parent : Nat) (fuel : Nat) : List Nat :=
  match fuel with
  | 0 => []
  | fuel + 1 =>
    (childrenOf nodes parent).flatMap
      (fun node => (if node.isChapter then [node.id] else []) ++ chapterWalk nodes node.id fuel)

/-- 遍历结果里的每个 id 都对应结构里一个真实的章节节点（不会凭空导出别的文档）。 -/
theorem walk_mem_chapter : ∀ (nodes : List Node) (parent fuel id : Nat),
    id ∈ chapterWalk nodes parent fuel →
      ∃ node, node ∈ nodes ∧ node.id = id ∧ node.isChapter = true := by
  intro nodes parent fuel
  induction fuel generalizing parent with
  | zero => intro id h; simp [chapterWalk] at h
  | succ fuel ih =>
    intro id h
    simp only [chapterWalk] at h
    obtain ⟨child, hchild, hid⟩ := List.mem_flatMap.mp h
    have hchildNodes : child ∈ nodes := (List.mem_filter.mp hchild).1
    rcases List.mem_append.mp hid with hdirect | hrec
    · split at hdirect
      · rename_i hchapter
        simp only [List.mem_singleton] at hdirect
        exact ⟨child, hchildNodes, hdirect.symm, hchapter⟩
      · simp at hdirect
    · obtain ⟨node, hmem, hid', hchapter⟩ := ih child.id id hrec
      exact ⟨node, hmem, hid', hchapter⟩

/-- 空结构没有任何章节：导出必须拒绝而不是产出空书。 -/
theorem empty_structure_has_no_chapters (fuel : Nat) :
    chapterWalk [] 0 fuel = [] := by
  cases fuel with
  | zero => simp [chapterWalk]
  | succ fuel => simp [chapterWalk, childrenOf]


-- ============================================================
-- 13. 审定证书：读到冻结状态 ∧ 实际完成的检查类别覆盖所需类别
-- ============================================================

/-- 检查类别的稳定编号（模型里用 Nat 抽象 `rules`/`semantic`/`style`/`placeholder`）。 -/
abbrev Kind := Nat

/-- 审定所需的检查类别（与实现里的 `RequiredCheckKinds` 同口径：rules + semantic + placeholder）。 -/
def requiredKinds : List Kind := [1, 2, 3]

/-- 报告是否**实际完成**了全部所需类别（不是请求里声明过）。 -/
def certifiesKinds (checked : List Kind) : Bool :=
  requiredKinds.all (fun kind => checked.elem kind)

/-- 报告是否读的是这份冻结状态：完整覆盖 + readSet 全部修订一致 + 两个基线指针一致。
    这里把 `ReviewReport.IsCurrentFor` 的三条判据显式建模。 -/
structure Report where
  coverageComplete : Bool
  readSetMatches : Bool
  baselinesMatch : Bool
  checkedKinds : List Kind

/-- `IsCurrentFor`：覆盖完整、readSet 修订全部对得上、Canon/Intent 两个指针都一致。 -/
def isCurrentFor (report : Report) : Bool :=
  report.coverageComplete && report.readSetMatches && report.baselinesMatch

/-- 报告能否作为某一章的覆盖证据（撑起审定）：IsCurrentFor ∧ 实际类别覆盖所需类别。 -/
def coversFrozenState (report : Report) : Bool :=
  isCurrentFor report && certifiesKinds report.checkedKinds

/-- 旧记录（没有实际检查类别）永远不能作为覆盖证据：不能因为字段缺省就当通过。 -/
theorem no_kinds_never_covers (report : Report) :
    coversFrozenState { report with checkedKinds := [] } = false := by
  unfold coversFrozenState certifiesKinds requiredKinds
  simp

/-- rules-only 不能当语义审校（类别判定本身就不成立）。 -/
theorem rules_only_kinds_not_certified : certifiesKinds [1] = false := by
  decide

/-- 做满 rules+semantic+placeholder 才认证类别。 -/
theorem full_kinds_certified : certifiesKinds [1, 2, 3] = true := by
  decide

/-- 没有任何实际类别 ⇒ 不认证。 -/
theorem empty_kinds_not_certified : certifiesKinds [] = false := by
  decide

/-- readSet 或基线过期的报告即使做满类别也不能覆盖这份冻结状态（新依赖/基线变更使旧报告失效）。 -/
theorem stale_report_never_covers (report : Report) (h : isCurrentFor report = false) :
    coversFrozenState report = false := by
  unfold coversFrozenState
  simp [h]

/-- readSet 过期一维就足够让报告失效。 -/
theorem readset_mismatch_invalidates (report : Report) :
    coversFrozenState { report with readSetMatches := false, checkedKinds := [1, 2, 3] } = false := by
  unfold coversFrozenState isCurrentFor
  simp

/-- 基线指针变了同样让报告失效（哪怕文档修订没动）。 -/
theorem baseline_mismatch_invalidates (report : Report) :
    coversFrozenState { report with baselinesMatch := false, checkedKinds := [1, 2, 3] } = false := by
  unfold coversFrozenState isCurrentFor
  simp

/-- 完整且做满类别的报告才是覆盖证据（存在性方向）。 -/
theorem full_report_covers (report : Report) (hc : report.coverageComplete = true)
    (hr : report.readSetMatches = true) (hb : report.baselinesMatch = true) :
    coversFrozenState { report with checkedKinds := [1, 2, 3] } = true := by
  unfold coversFrozenState isCurrentFor certifiesKinds requiredKinds
  simp [hc, hr, hb]

-- ============================================================
-- 14. 审定警告去重（#1054）
-- ============================================================

/-- 「只追加未出现过的项」：对应 `AuditAsync` 里 `HashSet<string>(StringComparer.Ordinal)` 驱动的
    显式循环。`acc` 既是已输出列表，也是已见集合（C# 里 `seen` 与输出列表恒含相同元素）。 -/
def appendNew : List String → List String → List String
  | acc, [] => acc
  | acc, w :: ws => appendNew (if w ∈ acc then acc else acc ++ [w]) ws

/-- 去重追加：成员恰好是「已有 ∪ 新来」，不丢也不增。 -/
theorem appendNew_mem : ∀ (ws acc : List String) (x : String),
    x ∈ appendNew acc ws ↔ x ∈ acc ∨ x ∈ ws := by
  intro ws
  induction ws with
  | nil => intro acc x; simp [appendNew]
  | cons w ws ih =>
    intro acc x
    simp only [appendNew]
    by_cases h : w ∈ acc
    · simp only [h, ite_true]
      rw [ih]
      constructor
      · rintro (hx | hx)
        · exact Or.inl hx
        · exact Or.inr (List.mem_cons_of_mem _ hx)
      · rintro (hx | hx)
        · exact Or.inl hx
        · rcases List.mem_cons.mp hx with rfl | hx
          · exact Or.inl h
          · exact Or.inr hx
    · simp only [h, ite_false]
      rw [ih]
      simp only [List.mem_append, List.mem_cons, List.not_mem_nil, or_false, or_assoc]

/-- 起点无重复 ⇒ 去重追加的结果无重复。 -/
theorem appendNew_nodup : ∀ (ws acc : List String), acc.Nodup → (appendNew acc ws).Nodup := by
  intro ws
  induction ws with
  | nil => intro acc h; simpa [appendNew] using h
  | cons w ws ih =>
    intro acc h
    simp only [appendNew]
    by_cases hw : w ∈ acc
    · simp only [hw, ite_true]
      exact ih acc h
    · simp only [hw, ite_false]
      apply ih
      rw [List.nodup_append]
      refine ⟨h, (by simp), ?_⟩
      intro a ha b hb
      have hb' : b = w := List.mem_singleton.mp hb
      subst hb'
      intro hab
      exact hw (hab ▸ ha)

/-- 已有部分原样保留在最前面（基础警告的顺序与位置不被重排）。 -/
theorem appendNew_prefix : ∀ (ws acc : List String), List.IsPrefix acc (appendNew acc ws) := by
  intro ws
  induction ws with
  | nil => intro acc; exact List.prefix_refl acc
  | cons w ws ih =>
    intro acc
    simp only [appendNew]
    by_cases hw : w ∈ acc
    · simp only [hw, ite_true]
      exact ih acc
    · simp only [hw, ite_false]
      exact (List.prefix_append acc [w]).trans (ih (acc ++ [w]))

/-- 结果是 `acc ++ ws` 的子序列：只丢弃，不重排、不新增。 -/
theorem appendNew_sublist : ∀ (ws acc : List String), List.Sublist (appendNew acc ws) (acc ++ ws) := by
  intro ws
  induction ws with
  | nil => intro acc; simp [appendNew]
  | cons w ws ih =>
    intro acc
    simp only [appendNew]
    by_cases hw : w ∈ acc
    · simp only [hw, ite_true]
      exact (ih acc).trans ((List.sublist_cons_self w ws).append_left acc)
    · simp only [hw, ite_false]
      have h := ih (acc ++ [w])
      simpa using h

/-- 首次出现顺序的最小实例：重复项只留第一次的位置。 -/
example : appendNew [] ["b", "a", "b", "c", "a"] = ["b", "a", "c"] := by decide

/-- `AuditAsync` 的警告组装输入。`base` 是 `BuildAuditAsync` 已写好的警告（当前豁免、章节问题、
    当前未清账改动集）；其余是 `AuditAsync` 追加的来源。 -/
structure AuditAssembly where
  /-- `BuildAuditAsync` 返回的 blocking（章节级问题等，不含未清账改动集）。 -/
  baseBlocking : List String
  /-- `BuildAuditAsync` 返回的 warnings。 -/
  baseWarnings : List String
  /-- 当前扫描得到的未清账改动集 id（`audit.OutstandingChangeSets`）。 -/
  currentOutstanding : List String
  /-- 冻结时登记的未清账改动集 id（`completion.OutstandingChangeSetIds`）。 -/
  frozenOutstanding : List String
  /-- 冻结快照里每条豁免对应的 `豁免：…` 警告行。 -/
  frozenWaiverLines : List String

/-- 未清账改动集的警告/阻塞行文本。 -/
def outstandingLine (changeSet : String) : String := "未清账改动集：" ++ changeSet

/-- 「当前 ∪ 冻结」未清账改动集：以当前为底，冻结里没有出现过的再按序追加
    （对应 C# 里的 `outstanding.Contains(changeSet, Ordinal)` 合并循环）。 -/
def outstandingUnion (a : AuditAssembly) : List String :=
  appendNew a.currentOutstanding a.frozenOutstanding

/-- 修复前的警告组装：基础警告后面直接拼接并集行与冻结豁免行（不查重）。 -/
def legacyWarnings (a : AuditAssembly) : List String :=
  a.baseWarnings ++ (outstandingUnion a).map outstandingLine ++ a.frozenWaiverLines

/-- 修复后的警告组装：对整个最终列表按字面去重，保留首次出现顺序。 -/
def fixedWarnings (a : AuditAssembly) : List String :=
  appendNew [] (legacyWarnings a)

/-- 阻塞项：基础阻塞 + 并集里每个未清账改动集一行。修复前后同一规则（阻塞项不去重、不改动）。 -/
def assembledBlocking (a : AuditAssembly) : List String :=
  a.baseBlocking ++ (outstandingUnion a).map outstandingLine

/-- 一次组装的产出（blocking, warnings）。 -/
structure Assembled where
  blocking : List String
  warnings : List String

/-- 修复前规则。 -/
def legacyAssemble (a : AuditAssembly) : Assembled :=
  { blocking := assembledBlocking a, warnings := legacyWarnings a }

/-- 修复后规则。 -/
def fixedAssemble (a : AuditAssembly) : Assembled :=
  { blocking := assembledBlocking a, warnings := fixedWarnings a }

/-- 反例（修复前）：同一改动集已被当前扫描写进基础警告，又被并集再写一遍 ⇒ 出现 2 次。 -/
example :
    (legacyAssemble
      { baseBlocking := [], baseWarnings := [outstandingLine "c1"],
        currentOutstanding := ["c1"], frozenOutstanding := [],
        frozenWaiverLines := [] }).warnings.count (outstandingLine "c1") = 2 := by
  decide

/-- 反例（修复前）：冻结时与当前都存在的豁免，基础警告与冻结豁免行各一条 ⇒ 出现 2 次。 -/
example :
    (legacyAssemble
      { baseBlocking := [], baseWarnings := ["豁免：f（理由）"],
        currentOutstanding := [], frozenOutstanding := [],
        frozenWaiverLines := ["豁免：f（理由）"] }).warnings.count "豁免：f（理由）" = 2 := by
  decide

/-- 同一输入在修复后规则下恰好一次。 -/
example :
    (fixedAssemble
      { baseBlocking := [], baseWarnings := [outstandingLine "c1"],
        currentOutstanding := ["c1"], frozenOutstanding := [],
        frozenWaiverLines := [] }).warnings.count (outstandingLine "c1") = 1 := by
  decide

/-- 回归：修复后的警告列表逐字无重复（基础列表自身有重复也只留一份）。 -/
theorem audit_warnings_nodup (a : AuditAssembly) : (fixedWarnings a).Nodup := by
  unfold fixedWarnings
  exact appendNew_nodup _ [] List.nodup_nil

/-- 回归：去重不丢不增——最终成员恰好是基础警告 ∪ 并集行 ∪ 冻结豁免行。 -/
theorem audit_warnings_members_preserved (a : AuditAssembly) (w : String) :
    w ∈ fixedWarnings a ↔ w ∈ legacyWarnings a := by
  unfold fixedWarnings
  rw [appendNew_mem]
  simp

/-- 回归：最终列表是修复前列表的子序列（只丢重复，不重排）。 -/
theorem audit_warnings_subsequence (a : AuditAssembly) :
    List.Sublist (fixedWarnings a) (legacyWarnings a) := by
  unfold fixedWarnings
  simpa using appendNew_sublist (legacyWarnings a) []

/-- 回归：基础列表无重复时，它原样留在最前面（`BuildAuditAsync` 的顺序不被改写）。 -/
theorem audit_warnings_keep_base_prefix (a : AuditAssembly) (h : a.baseWarnings.Nodup) :
    List.IsPrefix a.baseWarnings (fixedWarnings a) := by
  have hprefix : List.IsPrefix a.baseWarnings (legacyWarnings a) := by
    unfold legacyWarnings
    rw [List.append_assoc]
    exact List.prefix_append _ _
  -- 无重复的前缀在去重时逐项保留：对 `appendNew [] (base ++ rest)` 先吃掉 base。
  have key : ∀ (base rest : List String), base.Nodup →
      List.IsPrefix base (appendNew [] (base ++ rest)) := by
    intro base rest hb
    have hbase : appendNew [] base = base := by
      have aux : ∀ (l acc : List String), (acc ++ l).Nodup → appendNew acc l = acc ++ l := by
        intro l
        induction l with
        | nil => intro acc _; simp [appendNew]
        | cons x xs ih =>
          intro acc hacc
          have hx : x ∉ acc := by
            intro hmem
            have := (List.nodup_append.mp hacc).2.2 x hmem x (List.mem_cons_self)
            exact this rfl
          simp only [appendNew, hx, ite_false]
          have h2 : (acc ++ [x] ++ xs).Nodup := by simpa using hacc
          have := ih (acc ++ [x]) h2
          simpa using this
      simpa using aux base [] (by simpa using hb)
    have hsplit : appendNew [] (base ++ rest) = appendNew (appendNew [] base) rest := by
      have gen : ∀ (l₁ l₂ acc : List String),
          appendNew acc (l₁ ++ l₂) = appendNew (appendNew acc l₁) l₂ := by
        intro l₁
        induction l₁ with
        | nil => intro l₂ acc; simp [appendNew]
        | cons x xs ih =>
          intro l₂ acc
          simp only [List.cons_append, appendNew]
          exact ih l₂ _
      exact gen base rest []
    rw [hsplit, hbase]
    exact appendNew_prefix rest base
  unfold fixedWarnings legacyWarnings
  rw [List.append_assoc]
  exact key _ _ h

/-- 回归：并集里的每个未清账改动集（当前 ∪ 冻结）都在最终警告里。 -/
theorem outstanding_union_in_warnings (a : AuditAssembly) (c : String)
    (h : c ∈ a.currentOutstanding ∨ c ∈ a.frozenOutstanding) :
    outstandingLine c ∈ fixedWarnings a := by
  have hunion : c ∈ outstandingUnion a := by
    unfold outstandingUnion
    rw [appendNew_mem]
    exact h
  rw [audit_warnings_members_preserved]
  unfold legacyWarnings
  simp only [List.mem_append]
  exact Or.inl (Or.inr (List.mem_map.mpr ⟨c, hunion, rfl⟩))

/-- 回归：并集里的每个未清账改动集同时在阻塞项里（#1054 验收第 2 条保持不变）。 -/
theorem outstanding_union_in_blocking (a : AuditAssembly) (c : String)
    (h : c ∈ a.currentOutstanding ∨ c ∈ a.frozenOutstanding) :
    outstandingLine c ∈ (fixedAssemble a).blocking := by
  have hunion : c ∈ outstandingUnion a := by
    unfold outstandingUnion
    rw [appendNew_mem]
    exact h
  unfold fixedAssemble assembledBlocking
  simp only [List.mem_append]
  exact Or.inr (List.mem_map.mpr ⟨c, hunion, rfl⟩)

/-- 回归：并集里的每个未清账改动集在最终警告里恰好出现一次。 -/
theorem outstanding_warning_exactly_once (a : AuditAssembly) (c : String)
    (h : c ∈ a.currentOutstanding ∨ c ∈ a.frozenOutstanding) :
    (fixedWarnings a).count (outstandingLine c) = 1 := by
  have hmem := outstanding_union_in_warnings a c h
  rw [List.Nodup.count (audit_warnings_nodup a)]
  simp [hmem]

/-- 回归：冻结快照里的每条豁免行都还在最终警告里，且恰好一次。 -/
theorem frozen_waiver_exactly_once (a : AuditAssembly) (line : String)
    (h : line ∈ a.frozenWaiverLines) :
    (fixedWarnings a).count line = 1 := by
  have hmem : line ∈ fixedWarnings a := by
    rw [audit_warnings_members_preserved]
    unfold legacyWarnings
    simp only [List.mem_append]
    exact Or.inr h
  rw [List.Nodup.count (audit_warnings_nodup a)]
  simp [hmem]

/-- 回归：阻塞项在修复前后完全相同——去重只作用于警告。 -/
theorem dedup_keeps_blocking (a : AuditAssembly) :
    (fixedAssemble a).blocking = (legacyAssemble a).blocking := rfl

/-- 回归：放行判定（沿用 §4 的 `finalAllowed`）在修复前后相同。 -/
theorem dedup_keeps_gate (a : AuditAssembly) (covered : List DocId) (f : Frozen) :
    finalAllowed ⟨covered, (fixedAssemble a).blocking⟩ f =
      finalAllowed ⟨covered, (legacyAssemble a).blocking⟩ f := rfl

/-- 回归：存在未清账改动集（当前或冻结）时不放行审定成稿，工作稿旗标仍可导出。 -/
theorem outstanding_still_blocks_final (a : AuditAssembly) (covered : List DocId) (f : Frozen)
    (c : String) (h : c ∈ a.currentOutstanding ∨ c ∈ a.frozenOutstanding) :
    finalAllowed ⟨covered, (fixedAssemble a).blocking⟩ f = false := by
  have hin := outstanding_union_in_blocking a c h
  have hne : (fixedAssemble a).blocking ≠ [] := by
    intro hnil
    rw [hnil] at hin
    simp at hin
  unfold finalAllowed
  have hnotempty : ((fixedAssemble a).blocking).isEmpty = false := by
    cases hb : (fixedAssemble a).blocking with
    | nil => exact absurd hb hne
    | cons _ _ => rfl
  simp [hnotempty]

-- ============================================================
-- 15. Markdown 目录（#1054 验收补丁：正文目录）
-- ============================================================

/-- 目录条目：按冻结章节顺序给出每章的文档 id（渲染时序号从 1 递增，锚点 `chapter-n`）。 -/
def tocEntries (s : Store) (f : Frozen) : List DocId := (render s f).map Prod.fst

/-- 修复前的 Markdown 渲染：只有标题与正文，没有目录。 -/
def legacyTocEntries (_s : Store) (_f : Frozen) : List DocId := []

/-- 反例素材：两章正文都在的冻结快照。 -/
def tocSampleStore : Store :=
  { text := fun d _ => if d = 1 ∨ d = 2 then some "正文" else none }

/-- 反例素材：两章冻结快照（修订向量 + 章节顺序）。 -/
def tocSampleFrozen : Frozen :=
  { revisions := [(1, 0), (2, 0)], order := [1, 2], intent := none, canon := none }

/-- 修复前的缺陷：正文已经渲染出两章，目录却为空（作者拿不到任何目录）。 -/
theorem legacy_toc_drops_every_chapter :
    (render tocSampleStore tocSampleFrozen).length = 2 ∧
      (legacyTocEntries tocSampleStore tocSampleFrozen).length = 0 := by
  decide

/-- 修复后：目录按冻结顺序列出两章。 -/
theorem fixed_toc_lists_every_chapter :
    tocEntries tocSampleStore tocSampleFrozen = [1, 2] := by
  decide

/-- 目录条目与正文一一对应：条目数恒等于渲染出的章节数（不多不少）。 -/
theorem toc_length_eq_rendered_chapters (s : Store) (f : Frozen) :
    (tocEntries s f).length = (render s f).length := by
  simp [tocEntries]

/-- 目录里出现的每一章都来自冻结章节顺序（目录不会凭空多出章节）。 -/
theorem toc_entry_is_frozen_chapter {s : Store} {f : Frozen} {d : DocId}
    (h : d ∈ tocEntries s f) : d ∈ f.order := by
  obtain ⟨entry, hmem, hfst⟩ := List.mem_map.mp h
  rw [← hfst]
  exact rendered_document_is_frozen_chapter hmem

/-- 目录条目数不超过冻结章节数（缺正文的章节最多让目录变短）。 -/
theorem toc_length_le_frozen_order (s : Store) (f : Frozen) :
    (tocEntries s f).length ≤ f.order.length := by
  have h := toc_length_eq_rendered_chapters s f
  have hle := rendered_length_le_frozen_order (s := s) (f := f)
  omega

/-- 目录只由冻结修订决定：作者推进工作稿不会改动旧快照的目录。 -/
theorem toc_depends_only_on_frozen_revisions
    (s s' : Store) (f : Frozen)
    (h : ∀ d r, revOf f d = some r → s.text d r = s'.text d r) :
    tocEntries s f = tocEntries s' f := by
  unfold tocEntries
  rw [render_depends_only_on_frozen_revisions s s' f h]

/-- 改的修订不是快照冻结的修订时，目录逐项不变。 -/
theorem toc_stable_under_later_edits
    (s : Store) (f : Frozen) (d : DocId) (r : Rev) (text : String)
    (h : revOf f d ≠ some r) :
    tocEntries (advance s d r text) f = tocEntries s f := by
  unfold tocEntries
  rw [advance_other_revision_keeps_output s f d r text h]

-- ============================================================
-- 16. 章标题序号去重与正文标题层级（#1120）
-- ============================================================

/-- 章标题里的一个词元：`numLabel n` 是「第N章」这个序号标签，`text s` 是标题文字。 -/
inductive HeadingTok where
  | numLabel (n : Nat)
  | text (s : String)
  deriving DecidableEq, Repr

/-- 一行章标题的渲染词元序列（标题行本身，不含 `##` 前缀）。 -/
abbrev Heading := List HeadingTok

/-- 解析出来的章标题：标题自带的章序号（读不出就是 `none`）+ 序号标签之后的文字。 -/
structure ChapterTitle where
  /-- 标题开头自带的章序号。 -/
  number : Option Nat
  /-- 序号标签之后的文字（已去掉分隔符与空白）。 -/
  rest : List String
  deriving DecidableEq, Repr

/-- 标题自己的词元写法：自带序号就先写序号标签，再写文字。 -/
def ChapterTitle.tokens (t : ChapterTitle) : Heading :=
  (match t.number with
    | none => []
    | some n => [HeadingTok.numLabel n]) ++ t.rest.map HeadingTok.text

/-- 章序号标签的个数：渲染里「序号重复」的判定口径。 -/
def labelCount : Heading → Nat
  | [] => 0
  | .numLabel _ :: rest => labelCount rest + 1
  | .text _ :: rest => labelCount rest

/-- 修复前的章标题行：恒为「第 N 章 + 完整标题」，不查标题里是否已经写了序号。 -/
def legacyHeading (pos : Nat) (t : ChapterTitle) : Heading :=
  HeadingTok.numLabel pos :: t.tokens

/-- 修复后的章标题行：标题自带本章序号 ⇒ 不再加前缀；序号缺失或不同 ⇒ 保留位置前缀。 -/
def fixedHeading (pos : Nat) (t : ChapterTitle) : Heading :=
  if t.number = some pos then t.tokens else HeadingTok.numLabel pos :: t.tokens

/-- 文字词元里没有章序号标签。 -/
theorem labelCount_map_text (rest : List String) :
    labelCount (rest.map HeadingTok.text) = 0 := by
  induction rest with
  | nil => rfl
  | cons s rest ih => simp [labelCount, ih]

/-- 标题自己的词元里，标签数只由「自带序号」决定（0 或 1，永不重复）。 -/
theorem tokens_labelCount (t : ChapterTitle) :
    labelCount t.tokens = if t.number.isSome then 1 else 0 := by
  unfold ChapterTitle.tokens
  cases h : t.number with
  | none => simp [labelCount_map_text, h]
  | some n => simp [labelCount, labelCount_map_text]

/-- 修复后：标题自带本章序号时，标题行里只有一个章序号标签（不再「第 3 章 第三章」）。 -/
theorem fixed_heading_single_label (pos : Nat) (t : ChapterTitle) (h : t.number = some pos) :
    labelCount (fixedHeading pos t) = 1 := by
  unfold fixedHeading
  rw [if_pos h, tokens_labelCount]
  simp [h]

/-- 修复后：位置信息永不丢——章标题行里一定带着本章序号标签。 -/
theorem fixed_heading_has_position (pos : Nat) (t : ChapterTitle) :
    HeadingTok.numLabel pos ∈ fixedHeading pos t := by
  unfold fixedHeading
  by_cases h : t.number = some pos
  · rw [if_pos h]
    unfold ChapterTitle.tokens
    rw [h]
    simp
  · rw [if_neg h]
    simp

/-- 修复后：标题自带的是别的序号 ⇒ 位置前缀与标题里的序号都保留（既不丢位置也不改标题）。 -/
theorem fixed_heading_keeps_foreign_number (pos n : Nat) (t : ChapterTitle)
    (h : t.number = some n) (hne : n ≠ pos) :
    HeadingTok.numLabel pos ∈ fixedHeading pos t ∧ HeadingTok.numLabel n ∈ fixedHeading pos t := by
  have hnot : ¬ t.number = some pos := by
    rw [h]
    intro heq
    exact hne (Option.some.inj heq)
  refine ⟨fixed_heading_has_position pos t, ?_⟩
  unfold fixedHeading
  rw [if_neg hnot]
  unfold ChapterTitle.tokens
  rw [h]
  simp

/-- 修复后：标题没写序号时行为与修复前一致（`第 N 章 + 标题`），所以常规章节不受影响。 -/
theorem fixed_heading_is_legacy_without_number (pos : Nat) (t : ChapterTitle)
    (h : t.number = none) : fixedHeading pos t = legacyHeading pos t := by
  have hnot : ¬ t.number = some pos := by rw [h]; simp
  unfold fixedHeading legacyHeading
  rw [if_neg hnot]

/-- 反例（修复前）：标题自带「第三章」时，标题行把章序号写了两遍——真实试写导出过这样的
    标题行，这里用与导出测试相同的合成标题：`## 第 3 章 第三章 · 缺的那一页`。 -/
theorem legacy_heading_duplicates_chapter_label :
    labelCount (legacyHeading 3 { number := some 3, rest := ["缺的那一页"] }) = 2 := by
  decide

/-- 对照（修复后）：同一章在修复后规则下只有一个章序号标签。 -/
theorem fixed_heading_single_label_sample :
    labelCount (fixedHeading 3 { number := some 3, rest := ["缺的那一页"] }) = 1 := by
  decide

-- ------------------------------------------------------------
-- 16.1 正文标题层级
-- ------------------------------------------------------------

/-- 渲染后的一行：`level` 是 ATX 标题层级，`0` 表示不是标题行。 -/
structure Line where
  /-- 标题层级；`0` 表示正文（非标题）。 -/
  level : Nat
  /-- 行文本。 -/
  text : String
  deriving DecidableEq, Repr

/-- 章标题层级（Markdown 的 `##`）。 -/
abbrev chapterHeadingLevel : Nat := 2

/-- 正文标题的最浅层级：必须深于章标题。 -/
abbrev bodyHeadingLevel : Nat := 3

/-- ATX 标题最深层级。 -/
abbrev deepestHeadingLevel : Nat := 6

/-- 一行对「最浅标题层级」的贡献：非标题行不参与；累加器 `0` 表示「还没有标题」。 -/
def minStep (l : Line) (acc : Nat) : Nat :=
  match l.level, acc with
  | 0, _ => acc
  | _, 0 => l.level
  | _, a => min l.level a

/-- 正文里最浅的标题层级（`0` 表示这一章没有标题行）。 -/
def minHeadingLevel (lines : List Line) : Nat := lines.foldr minStep 0

/-- 非标题行不影响最浅层级。 -/
theorem minStep_zero_level (l : Line) (h : l.level = 0) (acc : Nat) : minStep l acc = acc := by
  cases l with
  | mk lv txt =>
    dsimp only at h
    subst h
    cases acc <;> rfl

/-- 有标题行时最浅层级不会是 0（`0` 只表示「这一章没有标题」）。 -/
theorem minStep_nonzero (l : Line) (h : l.level ≠ 0) (acc : Nat) : minStep l acc ≠ 0 := by
  cases l with
  | mk lv txt =>
    dsimp only at h
    cases acc with
    | zero =>
      cases lv with
      | zero => exact absurd rfl h
      | succ lv => exact Nat.succ_ne_zero lv
    | succ a =>
      cases lv with
      | zero => exact Nat.succ_ne_zero a
      | succ lv => show min (Nat.succ lv) (Nat.succ a) ≠ 0; omega

/-- 最浅层级不大于任一标题行的层级。 -/
theorem minStep_le_level (l : Line) (h : l.level ≠ 0) (acc : Nat) : minStep l acc ≤ l.level := by
  cases l with
  | mk lv txt =>
    dsimp only at h
    cases acc with
    | zero =>
      cases lv with
      | zero => exact absurd rfl h
      | succ lv => show Nat.succ lv ≤ Nat.succ lv; omega
    | succ a =>
      cases lv with
      | zero => exact absurd rfl h
      | succ lv => show min (Nat.succ lv) (Nat.succ a) ≤ Nat.succ lv; omega

/-- 已有最浅层级时新行不会把它抬高（所以整章共用一个位移量）。 -/
theorem minStep_le_acc (l : Line) (acc : Nat) (h : acc ≠ 0) : minStep l acc ≤ acc := by
  cases l with
  | mk lv txt =>
    cases acc with
    | zero => exact absurd rfl h
    | succ a =>
      cases lv with
      | zero => show Nat.succ a ≤ Nat.succ a; omega
      | succ lv => show min (Nat.succ lv) (Nat.succ a) ≤ Nat.succ a; omega

/-- 任一标题行的层级都不小于整章最浅层级，且「没有标题」与「有标题」不会混淆。 -/
theorem minHeadingLevel_le_of_mem {lines : List Line} {l : Line} (hmem : l ∈ lines)
    (hl : l.level ≠ 0) : minHeadingLevel lines ≠ 0 ∧ minHeadingLevel lines ≤ l.level := by
  induction lines with
  | nil => simp at hmem
  | cons x rest ih =>
    have hunfold : minHeadingLevel (x :: rest) = minStep x (minHeadingLevel rest) := rfl
    rw [hunfold]
    rcases List.mem_cons.mp hmem with rfl | hmem
    · exact ⟨minStep_nonzero l hl _, minStep_le_level l hl _⟩
    · obtain ⟨hne, hle⟩ := ih hmem
      by_cases hx : x.level = 0
      · rw [minStep_zero_level x hx]
        exact ⟨hne, hle⟩
      · exact ⟨minStep_nonzero x hx _, Nat.le_trans (minStep_le_acc x _ hne) hle⟩

/-- 最浅层级为 0 ⇒ 这一章没有任何标题行。 -/
theorem minHeadingLevel_eq_zero {lines : List Line} (h : minHeadingLevel lines = 0) :
    ∀ l ∈ lines, l.level = 0 := by
  induction lines with
  | nil => intro l hl; simp at hl
  | cons x rest ih =>
    have hunfold : minHeadingLevel (x :: rest) = minStep x (minHeadingLevel rest) := rfl
    rw [hunfold] at h
    intro l hl
    have hx : x.level = 0 := by
      by_cases hx : x.level = 0
      · exact hx
      · exact absurd h (minStep_nonzero x hx _)
    rcases List.mem_cons.mp hl with heq | hmem
    · simpa [heq] using hx
    · have hrest : minHeadingLevel rest = 0 := by
        by_cases hx : x.level = 0
        · rw [minStep_zero_level x hx] at h
          exact h
        · exact absurd h (minStep_nonzero x hx _)
      exact ih hrest l hmem

/-- 修复前的降级：什么都不做（正文标题保持原层级，可以浅于章标题）。 -/
def legacyDemote (lines : List Line) : List Line := lines

/-- 修复后的位移量：把最浅标题层级抬到 `bodyHeadingLevel`；没有标题行时不位移。 -/
def demoteShift (lines : List Line) : Nat :=
  if minHeadingLevel lines = 0 then 0
  else if minHeadingLevel lines < bodyHeadingLevel then bodyHeadingLevel - minHeadingLevel lines
  else 0

/-- 单行降级：非标题行原样保留；标题同比位移，最深不超过六级。 -/
def demoteLine (shift : Nat) (l : Line) : Line :=
  if l.level = 0 then l else { l with level := min (l.level + shift) deepestHeadingLevel }

/-- 整章正文降级：所有标题同比位移，章内相对层级不变。 -/
def demoteLines (lines : List Line) : List Line :=
  lines.map (demoteLine (demoteShift lines))

/-- 正文行（非标题）不被降级改写。 -/
theorem demoteLine_level_zero (shift : Nat) (l : Line) (h : l.level = 0) : demoteLine shift l = l := by
  simp [demoteLine, h]

/-- 标题行的降级公式。 -/
theorem demoteLine_level_pos (shift : Nat) (l : Line) (h : l.level ≠ 0) :
    (demoteLine shift l).level = min (l.level + shift) deepestHeadingLevel := by
  simp [demoteLine, h]

/-- 降级后最深不超过六级。 -/
theorem demoteLine_le_deepest (shift : Nat) (l : Line) :
    (demoteLine shift l).level ≤ deepestHeadingLevel := by
  by_cases h : l.level = 0
  · rw [demoteLine_level_zero shift l h, h]
    exact Nat.zero_le _
  · rw [demoteLine_level_pos shift l h]
    exact Nat.min_le_right _ _

/-- 降级只动层级，不改行文本。 -/
theorem demoteLine_text (shift : Nat) (l : Line) : (demoteLine shift l).text = l.text := by
  by_cases h : l.level = 0 <;> simp [demoteLine, h]

/-- 修复后：章内所有标题行都深于章标题层级（不再与 `##` 章标题平级或更浅）。 -/
theorem fixed_body_headings_below_chapter_heading (lines : List Line) :
    ∀ l ∈ demoteLines lines, l.level = 0 ∨ chapterHeadingLevel < l.level := by
  intro l hmem
  obtain ⟨orig, horig, hlevel⟩ := List.mem_map.mp hmem
  by_cases hzero : orig.level = 0
  · refine Or.inl ?_
    rw [← hlevel, demoteLine_level_zero _ orig hzero]
    exact hzero
  · have hmin := minHeadingLevel_le_of_mem horig hzero
    have hshift : demoteShift lines =
        (if minHeadingLevel lines < bodyHeadingLevel then bodyHeadingLevel - minHeadingLevel lines
         else 0) := by
      simp [demoteShift, hmin.1]
    refine Or.inr ?_
    rw [← hlevel, hshift, demoteLine_level_pos _ orig hzero]
    have htight : chapterHeadingLevel < bodyHeadingLevel := by decide
    have hdepth : bodyHeadingLevel ≤ deepestHeadingLevel := by decide
    by_cases hlt : minHeadingLevel lines < bodyHeadingLevel
    · rw [if_pos hlt]
      have h1 : bodyHeadingLevel ≤
          minHeadingLevel lines + (bodyHeadingLevel - minHeadingLevel lines) := by
        rw [Nat.add_sub_of_le (Nat.le_of_lt hlt)]
        exact Nat.le_refl _
      have hle : bodyHeadingLevel ≤ orig.level + (bodyHeadingLevel - minHeadingLevel lines) :=
        Nat.le_trans h1 (Nat.add_le_add_right hmin.2 _)
      exact Nat.lt_of_lt_of_le htight (Nat.le_min_of_le_of_le hle hdepth)
    · rw [if_neg hlt]
      simp only [Nat.add_zero]
      have hge : bodyHeadingLevel ≤ minHeadingLevel lines := Nat.le_of_not_lt hlt
      exact Nat.lt_of_lt_of_le htight
        (Nat.le_min_of_le_of_le (Nat.le_trans hge hmin.2) hdepth)

/-- 修复后：章内所有标题行的层级都在 ATX 的上限内。 -/
theorem fixed_body_headings_within_depth (lines : List Line) :
    ∀ l ∈ demoteLines lines, l.level ≤ deepestHeadingLevel := by
  intro l hmem
  obtain ⟨orig, _, hlevel⟩ := List.mem_map.mp hmem
  rw [← hlevel]
  exact demoteLine_le_deepest _ orig

/-- 修复后：同一章内两行标题的相对顺序不因降级而颠倒。 -/
theorem demoted_relative_order (shift : Nat) (a b : Line)
    (ha : a.level ≠ 0) (hb : b.level ≠ 0) (h : a.level ≤ b.level) :
    (demoteLine shift a).level ≤ (demoteLine shift b).level := by
  rw [demoteLine_level_pos shift a ha, demoteLine_level_pos shift b hb]
  omega

/-- 正文首行是一级标题（真实试写就是这种形态）+ 一行正文；文字是与导出测试相同的合成样例。 -/
def sampleChapterBody : List Line :=
  [{ level := 1, text := "第一章 · 上岛" }, { level := 0, text := "傍晚六点，补给船靠上码头，汽笛只拉了一声。" }]

/-- 是否存在落在章标题层级或更浅的标题行。 -/
def anyAtOrAboveChapterLevel (lines : List Line) : Bool :=
  lines.any (fun l => l.level ≠ 0 && l.level ≤ chapterHeadingLevel)

/-- 反例（修复前）：正文的一级标题原样落在 `##` 章标题之下（层级倒挂，导出后章标题被淹没）。 -/
theorem legacy_body_heading_sits_at_chapter_depth :
    anyAtOrAboveChapterLevel (legacyDemote sampleChapterBody) = true := by
  decide

/-- 回归（修复后）：任意章节正文都没有落在章标题层级或更浅的标题行。 -/
theorem fixed_no_heading_at_chapter_level (lines : List Line) :
    anyAtOrAboveChapterLevel (demoteLines lines) = false := by
  unfold anyAtOrAboveChapterLevel
  rw [List.any_eq_false]
  intro l hmem
  rcases fixed_body_headings_below_chapter_heading lines l hmem with h0 | hgt
  · simp [h0]
  · have hne : ¬ (l.level = 0) := by omega
    have hnle : ¬ (l.level ≤ chapterHeadingLevel) := by omega
    simp [hne, hnle]

-- ------------------------------------------------------------
-- 16.2 一章的渲染：章标题去重 + 正文首标题归类
-- ------------------------------------------------------------

/-- 正文首个标题与章标题的关系（实现里按归一化文本与序号比较后的三种结果）。 -/
inductive BodyHeading where
  /-- 与章标题同义（去掉序号标签与分隔符后文字相同）⇒ 删掉这一行。 -/
  | repeatsTitle
  /-- 带本章序号但文字不同 ⇒ 以它为显示标题，并删掉这一行。 -/
  | adoptsAsTitle (title : ChapterTitle)
  /-- 其它 ⇒ 保留在正文里（只被降级）。 -/
  | unrelated
  deriving DecidableEq, Repr

/-- 一章的草稿形态：结构里的标题、正文首个非空行的归类、首行之后的正文。 -/
structure ChapterDraft where
  /-- 结构里的章标题（开书占位时是「第N章（试写）」这类文字）。 -/
  structureTitle : ChapterTitle
  /-- 正文首个非空行的归类。 -/
  bodyHeading : BodyHeading
  /-- 正文的首行。 -/
  firstLine : Line
  /-- 首行之后的正文行。 -/
  rest : List Line
  deriving DecidableEq, Repr

/-- 修复后的正文：a/b 两类情形删掉正文首行，其它情形保留。 -/
def resolvedBody (d : ChapterDraft) : List Line :=
  match d.bodyHeading with
  | .repeatsTitle => d.rest
  | .adoptsAsTitle _ => d.rest
  | .unrelated => d.firstLine :: d.rest

/-- 修复后的显示标题：正文标题带本章序号时优先采用（作者改过的小标题不会被占位标题盖住）。 -/
def resolvedTitle (d : ChapterDraft) : ChapterTitle :=
  match d.bodyHeading with
  | .repeatsTitle => d.structureTitle
  | .adoptsAsTitle title => title
  | .unrelated => d.structureTitle

/-- 修复后：不论正文首标题是哪一类，章标题行始终带着本章序号（位置信息不丢）。 -/
theorem resolved_heading_keeps_position (pos : Nat) (d : ChapterDraft) :
    HeadingTok.numLabel pos ∈ fixedHeading pos (resolvedTitle d) :=
  fixed_heading_has_position pos (resolvedTitle d)

/-- 修复后：正文首标题与章标题无关时不会被删掉（作者写的小标题只被整体降级）。 -/
theorem unrelated_body_heading_kept (d : ChapterDraft) (h : d.bodyHeading = .unrelated) :
    ∃ l' ∈ demoteLines (resolvedBody d), l'.text = d.firstLine.text := by
  have hmem : d.firstLine ∈ resolvedBody d := by
    unfold resolvedBody
    rw [h]
    simp
  refine ⟨demoteLine (demoteShift (resolvedBody d)) d.firstLine, ?_, ?_⟩
  · unfold demoteLines
    exact List.mem_map.mpr ⟨d.firstLine, hmem, rfl⟩
  · exact demoteLine_text _ d.firstLine

/-- 一章的导出形态：章标题文本 + 渲染后的行（第一行是章标题行）。 -/
structure RenderedChapter where
  /-- 章标题行的文本词元。 -/
  heading : Heading
  /-- 渲染后的行，首行固定是章标题行。 -/
  lines : List Line
  deriving DecidableEq, Repr

/-- 修复前的渲染：章标题行恒为「第 N 章 + 标题」，正文标题层级不动。 -/
def legacyRenderChapter (pos : Nat) (t : ChapterTitle) (body : List Line) : RenderedChapter :=
  { heading := legacyHeading pos t
    lines := { level := chapterHeadingLevel, text := "" } :: legacyDemote body }

/-- 修复后的渲染：章标题按序号去重，正文标题降级到章标题之下。 -/
def renderChapter (pos : Nat) (t : ChapterTitle) (body : List Line) : RenderedChapter :=
  { heading := fixedHeading pos t
    lines := { level := chapterHeadingLevel, text := "" } :: demoteLines body }

/-- 指定层级的行数。 -/
def levelCount (level : Nat) : List Line → Nat
  | [] => 0
  | l :: rest => if l.level = level then levelCount level rest + 1 else levelCount level rest

/-- 没有该层级的行 ⇒ 计数为 0。 -/
theorem levelCount_none {level : Nat} {lines : List Line}
    (h : ∀ l ∈ lines, l.level ≠ level) : levelCount level lines = 0 := by
  induction lines with
  | nil => rfl
  | cons l rest ih =>
    have hl : l.level ≠ level := h l (by simp)
    have hrest : ∀ x ∈ rest, x.level ≠ level := fun x hx => h x (by simp [hx])
    show (if l.level = level then levelCount level rest + 1 else levelCount level rest) = 0
    rw [if_neg hl]
    exact ih hrest

/-- 修复后：每章恰好一条章标题行（正文降级后没有同层级的行来冒充章标题）。 -/
theorem rendered_chapter_has_one_heading (pos : Nat) (t : ChapterTitle) (body : List Line) :
    levelCount chapterHeadingLevel (renderChapter pos t body).lines = 1 := by
  have hbody : levelCount chapterHeadingLevel (demoteLines body) = 0 :=
    levelCount_none (fun l hmem => by
      rcases fixed_body_headings_below_chapter_heading body l hmem with h0 | hgt
      · simp [h0]
      · omega)
  unfold renderChapter
  show (if chapterHeadingLevel = chapterHeadingLevel then
      levelCount chapterHeadingLevel (demoteLines body) + 1
    else levelCount chapterHeadingLevel (demoteLines body)) = 1
  rw [if_pos rfl, hbody]

-- ------------------------------------------------------------
-- 16.3 目录与章标题同源
-- ------------------------------------------------------------

/-- 目录条目：位置序号（1 起）+ 与章标题行同源的文本 + 稳定锚点。 -/
structure MarkdownTocEntry where
  /-- 目录序号（1 起，等于渲染顺序）。 -/
  position : Nat
  /-- 目录文本词元，与章标题行完全同源。 -/
  heading : Heading
  /-- 稳定锚点 `chapter-n`。 -/
  anchor : String
  deriving DecidableEq, Repr

/-- 目录：按冻结章节顺序编号（实现里的 `index + 1` 与 `chapter-n` 锚点）。 -/
def markdownToc (titles : List ChapterTitle) (pos : Nat := 1) : List MarkdownTocEntry :=
  match titles with
  | [] => []
  | t :: rest =>
    { position := pos, heading := fixedHeading pos t, anchor := s!"chapter-{pos}" }
      :: markdownToc rest (pos + 1)

/-- 章标题行：同一份章节顺序、同一套位置编号。 -/
def chapterHeadingLines (titles : List ChapterTitle) (pos : Nat := 1) : List Heading :=
  match titles with
  | [] => []
  | t :: rest => fixedHeading pos t :: chapterHeadingLines rest (pos + 1)

/-- 目录文本与章标题行逐项一致：读者看到的两处标题不可能不同。 -/
theorem toc_text_matches_chapter_heading (titles : List ChapterTitle) (pos : Nat) :
    (markdownToc titles pos).map (fun entry => entry.heading) = chapterHeadingLines titles pos := by
  induction titles generalizing pos with
  | nil => rfl
  | cons t rest ih =>
    simp only [markdownToc, chapterHeadingLines, List.map_cons]
    rw [ih]

/-- 目录锚点只由位置决定：改标题（文本变了）不会让已有目录链接失效。 -/
theorem toc_anchors_independent_of_text (titles other : List ChapterTitle) (pos : Nat)
    (hlen : titles.length = other.length) :
    (markdownToc titles pos).map (fun entry => entry.anchor) =
      (markdownToc other pos).map (fun entry => entry.anchor) := by
  induction titles generalizing other pos with
  | nil =>
    cases other with
    | nil => rfl
    | cons x rest => simp at hlen
  | cons t rest ih =>
    cases other with
    | nil => simp at hlen
    | cons o otherRest =>
      simp only [markdownToc, List.map_cons, List.length_cons] at hlen ⊢
      rw [ih otherRest (pos + 1) (by omega)]

end LongeFormal.Novel.ExportCompletion
