/-
# novel-contract-document：创作契约作为“文档正文”的可读渲染

## 对应 C# 源
- `src/Longe.Novel.Production.Local/NovelContractDocument.cs`
  - `Render`：把版本化 `CreativeContract` 渲染成 Markdown 正文；每条条款的 `Text` 逐字保留，
    另起一行标注条款 id、种类、来源与“作者原话/AI 推断”。
- `src/Longe.Novel.Production.Local/NovelPlanningService.cs`
  - `DecideDirectionAsync` 的契约文档块使用 `NovelContractDocument.Render(contract)`，
    不再把 memo/指纹用的规范 JSON 塞进正文（默认 encoder 会把中文写成 `\uXXXX`）。

## 建模
两份渲染器：`document`（正文，人读）与 `json`（memo/指纹用规范 JSON）。抽象上 JSON 会把
非 ASCII 文本写成转义串 `\u` 前缀，正文渲染器原样保留。`render` 逐条映射，`provenance`
标出该句是作者原话还是 AI 推断。

版本行（#1124）单独建模为 `VersionLine`：`label` 是这一行的名称（`契约修订` / `契约版本`）、
`revision` 是 `CreativeContract.Revision`、`disclaimsDocumentRevision` 表示是否写明
“文档修订号另计”。`claimsDocumentRevision` 判定这一行是否会被读者当成**契约文档**的修订号，
`consistentWithDocument` 判定它在给定文档修订号下是否自相矛盾。

## 抽象掉的东西
- 真正的 JSON 编码器与 Markdown 解析器；`\u` 只是“不可读转义”的抽象标记。
- 文档块、修订号与 ownership 的存储细节。
- 版本行的字面拼接（`NovelContractDocument.Render` 里 `- 契约版本：{Revision}（…）` 那一段的
  字符串模板）：模型只记标签与免责声明，字面文案由 C# 与单测覆盖。
-/

namespace LongeFormal.Novel.ContractDocument

/-- 一条契约条款（与 `CreativeContractClause` 同构的最小面）。 -/
structure Clause where
  clauseId : String
  text : String
  userVerbatim : Bool
  deriving DecidableEq, Repr

/-- 两种用途的渲染器。 -/
inductive Renderer where
  | document
  | json
  deriving DecidableEq, Repr

/-- 单条条款的渲染：正文原句；JSON 编码用 `\u` 前缀代表被转义的中文。 -/
def renderClause (renderer : Renderer) (clause : Clause) : String :=
  match renderer with
  | .document => clause.text
  | .json => "\\u" ++ clause.text

/-- 整份契约的渲染（逐条，顺序不变）。 -/
def render (renderer : Renderer) (clauses : List Clause) : List String :=
  clauses.map (renderClause renderer)

/-- 条款来源标注：作者原话 vs AI 推断（正文里显式可读）。 -/
def provenance (clause : Clause) : String :=
  if clause.userVerbatim then "作者原话" else "AI 推断"

/-- 正文渲染逐字保留原句。 -/
theorem document_keeps_text (clause : Clause) :
    renderClause .document clause = clause.text := rfl

/-- 正文里每一条条款的原句都出现（不会被改写或省略）。 -/
theorem document_contains_every_clause (clauses : List Clause) (clause : Clause)
    (h : clause ∈ clauses) : clause.text ∈ render .document clauses := by
  exact List.mem_map.mpr ⟨clause, h, rfl⟩

/-- 正文行数等于条款数（不丢条款）。 -/
theorem document_length_matches (clauses : List Clause) :
    (render .document clauses).length = clauses.length := by
  simp [render]

/-- memo/指纹用的 JSON 渲染是有损的（不可读），所以不能拿它当文档正文。 -/
theorem json_render_is_not_the_text (clause : Clause) :
    renderClause .json clause ≠ clause.text := by
  intro hEq
  have hlen : ("\\u" ++ clause.text).length = clause.text.length := congrArg String.length hEq
  simp at hlen

/-- 正文渲染不会伪造转义：`\u` 只会出现在 JSON 渲染里。 -/
theorem document_render_has_no_escape_prefix (clause : Clause)
    (h : ¬ clause.text.startsWith "\\u") :
    ¬ (renderClause .document clause).startsWith "\\u" := by
  simpa [document_keeps_text] using h

/-- 契约正文版本行的名称（与 `NovelContractDocument.Render` 的标签一致）。 -/
inductive VersionLabel where
  /-- 修复前（`origin/main` 918b4bae9）的标签：把 `CreativeContract.Revision` 说成“契约修订”。 -/
  | contractRevision
  /-- 修复后的标签：只声明“契约版本”，并显式写“文档修订号另计”。 -/
  | contractVersion
  deriving DecidableEq, Repr

/-- 标签的可读文字（正文里就是这样写的）。 -/
def labelText : VersionLabel → String
  | .contractRevision => "契约修订"
  | .contractVersion => "契约版本"

/-- 正文里的版本行。 -/
structure VersionLine where
  /-- 这一行叫“契约修订”还是“契约版本”。 -/
  label : VersionLabel
  /-- `CreativeContract.Revision`：开书选向时生成，只有 1 次。 -/
  revision : Nat
  /-- 是否写明“文档修订号另计”（契约文档自己的修订号会随作者写入前进）。 -/
  disclaimsDocumentRevision : Bool
  deriving DecidableEq, Repr

/-- 修复前渲染出的版本行：标签“契约修订”，且没有“文档修订号另计”的声明。 -/
def legacyVersionLine (revision : Nat) : VersionLine :=
  { label := .contractRevision, revision := revision, disclaimsDocumentRevision := false }

/-- 修复后渲染出的版本行。 -/
def versionLine (revision : Nat) : VersionLine :=
  { label := .contractVersion, revision := revision, disclaimsDocumentRevision := true }

/-- 这一行是否自称“契约修订”（读者会把它当成契约**文档**的修订号）。 -/
def claimsDocumentRevision (line : VersionLine) : Bool :=
  line.label == VersionLabel.contractRevision

/-- 这一行与给定文档修订号是否相容：不自称“契约修订”，或声明的号确实等于文档修订号。 -/
def consistentWithDocument (line : VersionLine) (documentRevision : Nat) : Bool :=
  if line.label == VersionLabel.contractRevision then line.revision == documentRevision else true

-- 修复前反例（`#eval` 直读）：标签“契约修订”、号是 1，而作者写完风格校准后文档修订号是 2。
#eval labelText (legacyVersionLine 1).label
#eval (legacyVersionLine 1).revision
#eval consistentWithDocument (legacyVersionLine 1) 2

/-- 修复前反例：作者写完风格校准块后文档修订号是 2，正文版本行却写着“契约修订：r1”
（`CreativeContract.Revision` 开书恒为 1），两者不相容——真实试写第 3 章复核（
live-final4 轮 `llm-responses.jsonl` 第 12 条）
为此报了一条待确认。 -/
theorem legacy_line_contradicts_document_revision :
    consistentWithDocument (legacyVersionLine 1) 2 = false := by
  decide

/-- 回归定理：修复后的版本行对**任意**文档修订号都相容（不再与文档修订号混淆）。 -/
theorem version_line_consistent_with_any_document_revision (revision documentRevision : Nat) :
    consistentWithDocument (versionLine revision) documentRevision = true := by
  simp [consistentWithDocument, versionLine]

/-- 回归定理：修复后的版本行不再自称“契约修订”。 -/
theorem version_line_does_not_claim_document_revision (revision : Nat) :
    claimsDocumentRevision (versionLine revision) = false := by
  simp [claimsDocumentRevision, versionLine]

/-- 回归定理：改文案不丢信息——版本行仍报同一个契约版本，并写明文档修订号另计。 -/
theorem version_line_keeps_contract_revision (revision : Nat) :
    (versionLine revision).revision = revision ∧
    (versionLine revision).disclaimsDocumentRevision = true := by
  simp [versionLine]

/-- 版本标签的文字确实是“契约版本”，不再出现“契约修订”。 -/
theorem version_label_text (revision : Nat) :
    labelText (versionLine revision).label = "契约版本" := rfl

/-- 作者原话在正文里有可见标注（审计可读）。 -/
theorem provenance_marks_author (clause : Clause) (h : clause.userVerbatim = true) :
    provenance clause = "作者原话" := by
  simp [provenance, h]

/-- AI 推断同样显式标注，不会被当成作者原话。 -/
theorem provenance_marks_inference (clause : Clause) (h : clause.userVerbatim = false) :
    provenance clause = "AI 推断" := by
  simp [provenance, h]

end LongeFormal.Novel.ContractDocument
