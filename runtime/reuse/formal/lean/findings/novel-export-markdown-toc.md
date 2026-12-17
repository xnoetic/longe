状态：fixed（issue [#1054](https://github.com/xnoetic/longe/issues/1054)；回归测试 `tests/Longe.Novel.Export.Tests/NovelExportTests.Export_MarkdownCarriesOrderedTableOfContents_AndTxtStaysBodyOnly`，形式化 `LongeFormal/Novel/ExportCompletion.lean` §15）

# novel-export-markdown-toc —— Markdown 成书交付缺目录（N12 验收条款未落地）

## Severity
Medium（不阻断导出本身，但 N12 #1054 明确要求「同时给正文生成带目录的 Markdown」；
交付给作者/编辑的 Markdown 没有目录，长书无法按章跳转，验收不能算完成）。

## Source location
- `src/Longe.Novel.Export.Local/NovelExportService.cs`
  - `RenderMarkdown`（修复点）：修复前只输出 `# 标题`、`> 导出清单` 与逐章
    `## 第 N 章 标题` + 正文，没有目录、也没有章节锚点。
  - `ExportAsync` → `RenderArtifact`：Markdown/TXT 都走同一份冻结章节顺序
    （`ordered`），所以目录只需从同一顺序派生，不需要额外状态。

## Defect
N12 验收条款要求 Markdown 带目录；修复前产物是：

```markdown
# 雪落长街

> 导出清单
> - working-draft-export

## 第 1 章 第一章
正文……
## 第 2 章 第二章
正文……
```

正文两章都在，但没有任何目录条目，读者无法从目录跳章。审计（M58 WP-E）把这条列为
Partial 并定点补齐。RED 证据：先加断言再回退实现，`Export_MarkdownCarriesOrderedTableOfContents_AndTxtStaysBodyOnly`
以 `Assert.Contains() Failure: Sub-string not found`（`## 目录`）失败，恢复实现后通过。

## 修复
- `RenderMarkdown` 在导出清单之后、正文之前输出目录：`## 目录` + 有序条目
  `N. [第 N 章 标题](#chapter-N)`；每章标题前写入稳定锚点 `<a id="chapter-N"></a>`，
  序号从 1 递增，条目顺序与冻结章节顺序同源（不依赖各渲染器的标题 slug 算法）。
- 链接文本转义 `\`、`[`、`]`，避免标题里的方括号破坏 `[text](url)`。
- TXT 仍为纯正文交付（无目录、无锚点）；正文字符数口径不变（只算章节正文的非空白字符，
  不含标题、导出清单与目录）。
- `site/pages/novel.md` 的「成书交付」补一句 Markdown 目录说明。

## Lean model / counterexample
`formal/lean/LongeFormal/Novel/ExportCompletion.lean` §15 把目录建模成
`tocEntries = render 的文档 id 序列`（位置即序号，无需额外状态）：

- 反例（修复前规则）：`legacyTocEntries := []`，
  `legacy_toc_drops_every_chapter : (render 样例).length = 2 ∧ (legacyTocEntries 样例).length = 0`
  由 `decide` 给出——正文两章在，目录为空。
- 回归（修复后规则）：
  - `fixed_toc_lists_every_chapter : tocEntries 样例 = [1, 2]`（`decide`）；
  - `toc_length_eq_rendered_chapters`：目录条目数恒等于渲染出的章节数；
  - `toc_entry_is_frozen_chapter`：目录里每一章都来自冻结章节顺序（不会凭空多章）；
  - `toc_length_le_frozen_order`：缺正文只会让目录变短，不会变长；
  - `toc_depends_only_on_frozen_revisions` / `toc_stable_under_later_edits`：
    作者推进工作稿或改非冻结修订时，旧快照的目录逐项不变（目录与冻结语义同源）。

## 关联锚点
`formal/lean/anchors/Novel/ExportCompletion.yaml` 的
`NovelExportService.RenderMarkdown(...)`（role `transition`，claims 见上；`reviewedAt`
为审计基线 `2ea0ed25d1209e92ee9271914dd51b63b09cfe41`）。

## 浏览器验收
- `tests/Longe.WebHost.Browser.Tests/novel-export-flow.test.mjs` 在 Markdown 下载段新增目录断言（目录整段在正文前、条目顺序、`chapter-N` 链与锚点成对、目录不含正文内容），实跑 1/1 通过（27.5s）。

## Residual / not covered
- DOCX/EPUB 适配器仍未实现（本单明确允许：返回 `UnsupportedFormat` 的可行动错误）。
- 目录不含卷/场景层级，只列章节；卷级目录若需要另立条款。
- Markdown 产物字节变了但 `FormatVersion` 仍是 `novel-export-1`：首个 tag 前无外部消费者，
  不做向后兼容承诺；如需对外契约再单独递增版本并更新公开向量。
