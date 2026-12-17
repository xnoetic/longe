状态：fixed（issue [#1120](https://github.com/xnoetic/longe/issues/1120)；回归测试
`tests/Longe.Novel.Export.Tests/NovelExportChapterHeadingTests.cs`，形式化
`LongeFormal/Novel/ExportCompletion.lean` §16）

# novel-export-chapter-heading-duplication —— 成书导出的章标题重复序号与正文标题倒挂

## Severity
High（导出物本身就是交付物：作者/编辑拿到的小说正文会出现 `## 第 1 章 第一章（试写）`
这种把序号写两遍的章标题，且正文里作者写的 `# 小标题` 与章标题同级、甚至更浅，
目录、章节层级与「哪一行是章」全部失真；不是展示偏好问题，是成书结构错误）。

## Source location
- `src/Longe.Novel.Export.Local/NovelExportService.cs`
  - `RenderMarkdown` / `RenderText`（修复点）：修复前各自拼章标题行
    `## 第 {index + 1} 章 {title}`，从不看 `title` 自己是否已经带了章序号，
    也从不看正文第一行是不是标题。
  - `ChapterCharacterCount`：字符数口径只算正文，本次不改（见 Residual）。
- `src/Longe.Novel.Production.Local/NovelBatchEngine.cs`
  - `BuildChapterPrompt` 的 `"draft"` 分支（提示词侧修复点）：修复前没有告诉模型
    `bodyMarkdown` 不许自带章标题，于是模型按 Markdown 习惯又写一遍 `# 第 N 章 …`。
- 真实缺陷样例（M58 真实试写产物 `/Users/eanzhao/Code/longe-artifacts/m58/live-final4/live-trial/book.md`）：

```markdown
## 目录
1. [第 1 章 第一章（试写）](#chapter-1)

## 第 1 章 第一章（试写）
# 第一章 · 旧表进门          ← 正文首标题，层级 1 < 章标题的 2
下午两点，商场三楼的广播在放歌。
...
## 第 3 章 第三章 · 慢的那一格
# 第三章 · 慢的那一格        ← 与章标题同义，重复一遍；序号也写了两遍
```

## Defect
成书结构的三处失真，都发生在同一段渲染逻辑里：

1. **序号重复**：结构标题在开书时是占位（`第 N 章（试写）`），模型写正文时又会写
   `# 第 N 章 真标题`，导出把两者直接拼接 ⇒ `第 N 章 第 N 章 …`。
2. **作者标题被占位盖住**：正文里带本章序号、文字不同的标题（`# 第一章 · 旧表进门`）
   是作者真正想要的章名，但导出仍用结构里的占位标题，且把正文这行原样留在正文里。
3. **层级倒挂**：正文 ATX 标题原样输出，`#`（1 级）比章标题 `##`（2 级）还浅，
   渲染后章标题被淹没，目录与章节层级失去意义。

RED 证据（先加断言、后改实现；`scripts/run-tests.sh Longe.Novel.Export.Tests
--filter FullyQualifiedName~NovelExportChapterHeadingTests`，修复前源码 6 失败 / 2 通过）：

```
Export_MarkdownAndTxt_DoNotRepeatChapterNumberCarriedByTitle [FAIL]
  Expected: "第一章 · 旧表进门"
  Actual:   "第 1 章 第一章 · 旧表进门"
Export_AdoptsBodyHeading_WhenItCarriesThisChapterNumber [FAIL]
  Expected: "第一章 · 旧表进门"
  Actual:   "第 1 章 第一章（试写）"
Export_DropsBodyHeadingThatRepeatsChapterTitle [FAIL]
  Expected: "第三章 · 慢的那一格"
  Actual:   "第 1 章 第三章 · 慢的那一格"
Export_DemotesBodyHeadings_BelowChapterHeading [FAIL]
  正文标题必须深于章标题（##）：# 不是章标题
Export_DemotesMultipleChaptersIndependently [FAIL]
  正文标题必须深于章标题（##）：# 甲小标题
Export_LeavesFencedCodeLinesUntouched [FAIL]
  正文标题必须深于章标题（##）：# 线程小标题
```

通过的 2 条是对照（钉住修复前本来就正确、本次不许改坏的行为）：
`Export_KeepsPrefix_WhenTitleNumberDoesNotMatchPosition`（序号不同必须保留位置前缀）、
`Receipt_CharacterCount_StillCountsStoredBody`（回执字符数口径仍按存储正文）。

## 修复
`RenderMarkdown` / `RenderText` 改为共用同一个 `RenderChapter(position, chapter, demoteHeadings)`：

1. **章标题文本**（`ChapterHeadingText`）：标题自带序号且**等于本章位置** ⇒ 只用标题
   （`## 第一章 · 旧表进门`）；序号不同或没有序号 ⇒ 保留 `第 N 章 ` 前缀
   （`## 第 2 章 第一章`，位置信息不丢）。中文数字（含 `两`）与阿拉伯数字都归一后比较；
   `第三十几章` 这类不确定写法不解析（保前缀，不猜）。
2. **正文首标题**（第一个非空行）：与章标题同义（去掉 `#`、序号前缀、分隔符与空白后相等）
   ⇒ 删掉这一行（连紧随空行）；带**本章**序号但文字不同 ⇒ 用这行当显示标题
   （目录、TXT 章行同源）并删掉；其它情况原样保留（作者的 `# 小标题` 不丢）。
3. **层级降级**（`DemoteChapterHeadings`，仅 Markdown）：整章共用一个位移量
   `shift = max(0, 3 − 最浅正文标题层级)`，`level' = min(level + shift, 6)`，
   因此最浅正文标题落在 `###`、章内相对层级不变、最深封顶 `######`；
   ``` / `~~~` 围栏内的 `#` 行不算标题、不动。TXT 只做上面 1、2（纯正文交付，没有层级概念）。
4. **目录与章标题同源**：目录条目文本直接取 `RenderedChapter.Heading`，
   锚点仍是稳定的 `chapter-{n}`（不依赖各渲染器的标题 slug，改标题不会让旧链接失效）。
5. **提示词**：`NovelBatchEngine` 的 `"draft"` 分支明确要求 `bodyMarkdown`
   只写正文、不要以章标题开头、不要重复章序号（章标题写在 `title` 字段）。

## Lean model / counterexample
`formal/lean/LongeFormal/Novel/ExportCompletion.lean` §16 把规则拆成三个模型：
章标题词元（`HeadingTok`/`ChapterTitle`/`labelCount`）、正文层级（`Line`/`minHeadingLevel`/
`demoteShift`/`demoteLines`）、一章的渲染与目录（`ChapterDraft`/`renderChapter`/`markdownToc`）。

- 反例（修复前规则，`decide`）：
  - `legacy_heading_duplicates_chapter_label : labelCount (legacyHeading 3 {some 3, ["慢的那一格"]}) = 2`
    —— 标题自带「第三章」时，章标题行把序号写了两遍（真实产物
    `## 第 3 章 第三章 · 慢的那一格`）。
  - `legacy_body_heading_sits_at_chapter_depth :
    anyAtOrAboveChapterLevel (legacyDemote sampleChapterBody) = true`
    —— 正文的 `# 第一章 · 旧表进门` 原样留在章标题 `##` 之下（层级倒挂）。
- 回归（修复后规则）：
  - `fixed_heading_single_label`：标题自带本章序号 ⇒ 标题行恰有一个序号标签；
  - `fixed_heading_single_label_sample`：同一章的 `decide` 实例（1 个标签）；
  - `fixed_heading_has_position`：任何情形下章标题行都带本章序号（位置不丢）；
  - `fixed_heading_keeps_foreign_number`：标题带别的序号 ⇒ 位置前缀与该序号都在（不篡改标题）；
  - `fixed_heading_is_legacy_without_number`：标题没写序号时行为与修复前逐字相同（常规章节不受影响）；
  - `resolved_heading_keeps_position` / `unrelated_body_heading_kept`：正文首标题的三种命运里，
    显示标题始终带位置、与章标题无关的小标题不会被删；
  - `fixed_body_headings_below_chapter_heading`：降级后章内每行要么是正文（`level = 0`），
    要么深于章标题层级（`chapterHeadingLevel < level`）；
  - `fixed_no_heading_at_chapter_level`：整章的「落在章标题层级或更浅」的行数为 0；
  - `fixed_body_headings_within_depth`：降级后不超过 `######`；
  - `demoted_relative_order`：同一章内 `a.level ≤ b.level` 在降级后仍成立（相对层级不颠倒）；
  - `rendered_chapter_has_one_heading`：每章渲染结果里恰有一条章标题行（正文不可能冒充章标题）；
  - `toc_text_matches_chapter_heading`：目录文本与章标题行逐项相同（不可能一处改了一处没改）；
  - `toc_anchors_independent_of_text`：锚点只由位置决定，改标题不让已有目录链接失效。

## 关联锚点
`formal/lean/anchors/Novel/ExportCompletion.yaml`：
`NovelExportService.RenderMarkdown(...)`（§15 目录 + §16 同源）、
`NovelExportService.RenderText(...)`、`NovelExportService.RenderChapter(...)`、
`NovelExportService.ChapterHeadingText(...)`、`NovelExportService.DemoteChapterHeadings(...)`；
解析辅助（`NormalizeChapterTitle` / `TryReadChapterNumberPrefix` / `TryReadAtxHeading` /
`TryReadFence`）按「模型把解析结果当输入」登记为 `out-of-scope-with-assumption`。
`NovelBatchEngine` 的提示词改动不在模型内，其锚点哈希随体哈希更新（`Novel/ProductionBasic.yaml`、
`Novel/ProductionGate.yaml`）。

## 浏览器验收
`tests/Longe.WebHost.Browser.Tests/novel-export-flow.test.mjs`：Markdown 下载段新增
「章标题不重复序号」「正文标题都深于章标题」两条断言（夹具章节标题 `第一章`/`第二章`，
期望章标题行 `## 第一章`/`## 第二章`、目录条目 `1. [第一章](#chapter-1)`）。

## Residual / not covered
- **字符数口径不变**：`ChapterCharacterCount` 仍按**存储正文**计（含导出时被删掉的重复标题行）。
  口径改动会牵动回执、测试与站点说明，本单不改；已在
  `Receipt_CharacterCount_StillCountsStoredBody` 与模型注释里钉住。
- TXT 不做层级降级（TXT 没有标题层级概念），只做 1、2 两条去重。
- 未建模的部分：Markdown 链接转义、`~~~` 围栏的具体解析、中文数字解析器本身
  （抽象成 `ChapterTitle.number`）；这些由 `TryReadChapterNumberPrefix` 等锚点的
  `out-of-scope-with-assumption` 登记与 `NovelExportChapterHeadingTests` 的运行期断言覆盖。
- 既有产物字节变了但 `FormatVersion` 仍是 `novel-export-1`：首个 tag 前无外部消费者，
  不做向后兼容承诺；如需对外契约再单独递增版本并更新公开向量。
