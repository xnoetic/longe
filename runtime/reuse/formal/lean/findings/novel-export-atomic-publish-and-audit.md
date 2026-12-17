状态：fixed（provider 回归 `tests/Longe.Novel.Export.Tests/NovelExportTests.cs`、`ExportPluginWiringTests.cs` 14 tests PASS；Lean 回归 `LongeFormal.Novel.ExportCompletion`）

# novel-export-atomic-publish-and-audit —— 导出重试在「产物已发布、回执未落盘」时永久失败；空章/未完成占位不阻塞审定导出（#1054）

## Severity
High（第一条：崩溃窗口后的重试永远拿不到回执，作者会看到「导出失败」而磁盘上明明有一份完整产物，重试也永远失败；
第二条：带未完成占位或空章的稿子可以被当作「审定成稿」导出，等于把未完成内容伪装成定稿。）

## 源码位置
- `src/Longe.Novel.Export.Local/NovelExportService.cs`
  - `ExportAsync`：渲染 → `AtomicFile.WriteAsync(..., AtomicFileTargetExpectation.Missing, ...)` →
    发布后 hash 复核 → 追加回执记录。
    修复前对「目标已存在」没有恢复分支：发布成功而回执写失败（进程崩溃/记录提交失败）后，重试一律抛
    `AtomicFileExpectationException`，产物在盘上却永远没有回执。
  - `AuditAsync` / `BuildAuditAsync`：审定门只看「每章是否有覆盖冻结修订的完整审校报告」与
    「高影响未处理发现」，不看正文本身。修复前空章与 `TODO/待补/待定…` 占位既不阻塞审定导出，
    也不进工作稿导出清单。
- `src/Longe.Novel.Export/ExportContracts.cs`：`SnapshotAudit.FinalExportAllowed` /
  `WorkingDraftExportAllowed`、`ExportReceipt.Warnings`（合同未变，只是 provider 真的用起来）。
- `extensions/longe-plugin-novel-export/`（新增）：`NovelExportEntry` 继承 provider 装配，
  包内同时交付 `Longe.Novel.Export.Local.dll`；`tests/.../ExportPluginWiringTests.cs` 验收
  「两个服务由插件提供、指向同一 provider、卸载后撤销」。

## Defect（修复前）
1. **发布-回执崩溃窗口不可恢复**：`AtomicFileTargetExpectation.Missing` 在目标已存在时抛异常，
   provider 直接向上抛。同样的 requestId 重试仍然命中「已存在」⇒ 永久失败；磁盘上留着一份没有回执的
   产物（外部无法通过回执校验与下载获取）。
2. **空章/占位不被拦截**：`BuildAuditAsync` 只查审校报告覆盖与发现状态，因此
   「第二章正文是 TODO」「第三章正文为空」的稿子会被判为 `FinalExportAllowed = true`，
   与 #1054「检查异常空章、未完成占位」直接冲突。

## 修复
1. `ExportAsync` 捕获 `AtomicFileExpectationException`：读回已存在产物，
   - 字节与本次渲染（hash）一致 ⇒ 判为「已发布、只缺回执」，继续补回执（崩溃窗口恢复）；
   - 字节不同 ⇒ `NovelException(novel/corrupt)` 明确要求换 requestId，绝不静默覆盖。
2. `BuildAuditAsync` 按冻结修订读取每章正文：
   - 正文全空白 ⇒ 阻塞项 + 警告「空章（冻结修订没有正文）」；
   - 命中 `TODO/TBD/FIXME/待补/待定/待写/【待/（待` 等占位标记 ⇒ 阻塞项 + 警告「未完成占位」；
   两者都进 `Warnings`，所以作者显式选择工作稿导出时能在导出清单里看到。

## Lean 模型 / 反例
`LongeFormal/Novel/ExportCompletion.lean`（`Frozen` / `Store` / `render` / `Audit` / `judge` /
`Receipt` / `exportOnce` / `Files` / `publish`）：
- `published_content_matches` / `published_keeps_other_paths`：发布要么把目标写成完整字节，要么不动；
  一次发布只改目标路径（原子，不残留半成品）。
- `corrupted_keeps_existing` / `corrupted_leaves_files_untouched`（反例侧）：目标已存在且内容不同时
  provider 必须 fail closed，不得覆盖。
- `retry_after_publish_recovers` / `recovered_keeps_content`（修复回归）：同字节的重试是「已发布」，
  恢复时回执指向盘上已有的内容，不伪造新字节。
- `decision_final_iff`（∀）：工作稿旗标不能把未达标变成 `final`。
- `final_requires_coverage` / `final_requires_no_blocking`（∀）：`final` ⇒ 声明范围全覆盖且无阻塞项
  （空章/占位修复后进入阻塞项，因此被这两条覆盖）。
- `flagged_draft_when_gate_fails` / `blocked_without_flag` / `draft_export_is_marked`：
  未达标 + 显式旗标 ⇒ 工作稿导出且在清单里写明 `working-draft-export`；无旗标 ⇒ 拒绝。
- `replay_returns_original` / `replay_adds_nothing` / `different_payload_conflicts` /
  `first_export_appends_one`（∀）：requestId 幂等语义与「不同 payload 拒绝」。
- `advance_other_revision_keeps_output` / `render_depends_only_on_frozen_revisions`（∀）：
  改新稿不影响旧快照成品（不混版）。
- `rendered_document_is_frozen_chapter` / `rendered_length_le_frozen_order`（∀）：
  只导出冻结结构里的章节（秘密设定/未采用分支不进成稿）。
- `edited_book_is_stale` / `unchanged_book_is_current`：快照「是否最新」比内容，不比分支 head。

## 回归测试
- `Export_RetryAfterPublicationWithoutReceipt_RecoversInsteadOfFailing`
- `Export_ExistingArtifactWithDifferentContent_FailsClosedInsteadOfOverwriting`
- `Export_EmptyChapterOrPlaceholder_BlocksFinalButIsVisibleInWorkingDraft`
- `Export_ExcludesDocumentsOutsideFrozenChapterStructure`
- `Artifact_IsOwnerOnlyAndHiddenFromOtherScopes`
- `Export_UnsupportedFormats_LeaveNoArtifactBehind`
- `ExtensionEntry_ProvidesCompletionAndExport_AndUnloadsCleanly`
（连同既有 7 条：冻结结构/立即 current、快照后改稿与重排仍导出原文原序、审定门与工作稿降级、
requestId 幂等与不同 payload 拒绝、DOCX/EPUB 明确 Unsupported、产物篡改/跨作用域拒绝、
章节顺序不匹配冻结结构即拒绝。）

## 追加修复（Lead 源码审查 2026-10-25 第二轮）

### 1. 文件 IO 绕过 no-follow/owner/identity
- 位置：`NovelExportService.ExportAsync`（发布前 `Directory.CreateDirectory` + `EnsureDirectory`、
  发布后 `File.ReadAllBytesAsync`）与 `OpenArtifactAsync`（`File.Exists` 早退）。
- 缺陷：`File.Exists` 把权限/类型错误报成 false ⇒「无法验证」被伪装成「不存在」；`ReadAllBytes` 绕过
  exact-handle 校验，恢复分支可能读到攻击者替换的字节。
- 修复：目录一律由 `OwnerOnlyPath.EnsureDirectory` 以 0700 创建（不再先按 umask 建）；产物校验统一走
  `OwnerOnlyPath.OpenReadOnlyFile` 的 exact handle；`OpenArtifactAsync` 只有 no-follow 探查确认 entry
  缺席（`LocalPathSecurityFailure.Missing` / `LocalPathProbe.InspectKind = null`）才返回 null，其余
  owner/type/symlink/权限/IO 全部映射为 `novel/corrupt`。记录存在但 JSON 损坏也 fail closed。

### 2. 产物引用缺 scope/branch/request 身份
- 修复前 FileRef 只有 `books/{bookId}/exports/{snapshotId}/{title}.{ext}`：跨分支同 requestId 会踩同一路径，
  换 requestId 也不改路径，导致「换 ID 恢复」建议无效。
- 修复后 `ArtifactRefFor` = `books/{scopeHash}/{book}/{branch}/{snapshot}/{requestHash}.{ext}`；
  回归测试 `Export_ArtifactRefIsScopedPerBranchAndRequest`（分支不同路径不同、requestId 不同路径不同、
  同快照同警告内容 hash 仍相同）。

### 3. 发布前没有持久化导出意图
- 修复前发布用「当前 book.Title + 当前 audit.Warnings」渲染；发布后回执前新增审校/改标题，重试会渲染出
  不同字节，恢复只能报 corrupt。
- 修复后先写 `export.intent` 记录（requestId 幂等，id `{requestId}:intent`）：标题、警告、章节与冻结修订、
  正文字数、内容 hash、产物引用、时间。恢复只重放这份意图，不重新判定另一份结果；意图重放不出记录的
  hash 时 fail closed。并发同 requestId 由意图/回执的 create-only 竞争收敛到赢家。
  回归测试 `Export_ReplaysStoredIntentInsteadOfRecomputingWarnings`、`Export_ConcurrentSameRequest_StoresOneReceipt`。

### 4. 章节顺序按全局 OrderKey 拍平
- 修复前 `DeriveChapterOrder` 只按 Chapter 节点的 OrderKey 全局排序：跨卷重置 order 会交错，且允许
  没有章节、非 manuscript 绑定的「成书」。
- 修复后按冻结父子结构深度优先遍历（同级 `(OrderKey, NodeId)` 稳定排序），环/悬挂父节点/重复绑定/
  无章节/非 manuscript 全部拒绝。回归测试 `Snapshot_OrdersChaptersByStructureTraversalNotGlobalOrderKey`、
  `Export_NoChaptersOrNonManuscriptChapter_IsRejected`。

### 5. 覆盖与发现：第一份匹配报告掩盖后来的重大问题
- 修复前每章只取第一份匹配报告，既不核 readSet/基线，也可能被旧的 clean 报告盖住更晚的重大发现；
  `QueryRecords` 还固定 500 条。
- 修复后：报告必须读的是这份冻结状态（同书同分支、扫描范围内每个文档的修订都等于冻结修订、Canon/Intent
  一致、覆盖完整）；未解决（Open/Acknowledged）Major/Critical 可验证冲突按**全部**覆盖报告取并集阻塞；
  记录按 after 游标分页，坏记录 fail closed 而不是当作不覆盖。未清账 ChangeSet（含 Deferred）也进阻塞项。
  回归测试 `Audit_OutstandingChangeSetBlocksFinalExport`、`AuditAndReceipt_FailClosedOnMalformedRecords`。

### 6. 正文字数口径
- 修复前 `CharacterCount` 数的是渲染后的全文（含标题、导出清单、章节标题行）。修复后只数章节正文的
  非空白字符；浏览器验收脚本改为用 API 读章节正文独立计算（不镜像实现格式）。

### 7. 下载打开的错误降级（第二次审查）
- 修复前 `OpenArtifactAsync` 的通用 catch 会再探查一次路径：先观察到 owner/type/symlink/权限/I/O
  失败后，只要条目随后消失就返回 null（把「无法验证」降级成「不存在」）。
- 修复后：先做一次 no-follow 类别探查（缺席 ⇒ null，元数据故障上抛），随后真正按 exact handle 打开；
  catch 里不再重新探查降级——只有原始打开错误本身是稳定 Missing 类别才 null，其余一律 `novel/corrupt`。
- 回归测试：`OpenArtifact_DistinguishesStableMissingFromUnverifiableFiles` 覆盖删除（null）、同名目录
  （fail closed）、chmod 0000（fail closed，恢复可读后 hash 不符仍 fail closed）、符号链接（fail closed）。

### 8. provider 之间的能力缝
- `Longe.Novel.Export.Local` 修复前引用 `Longe.Novel.Production.Local`（provider 依赖 provider），
  但源码只用 Production 合同；已改为只引用 `Longe.Novel.Production`，测试自行引用需要的真实 provider。

### 9. 豁免
- 已登记的有效豁免（带理由与证据指纹）不再阻塞审定成稿，但豁免条目仍写进导出清单（不伪装无问题）。
- 回归测试：`Audit_WaivedFindingStopsBlockingButStaysInTheExportChecklist`。

### 10. 审定证书：实际检查类别（CheckedKinds）与冻结状态
- 覆盖判定拆成两层：`ReadsFrozenState`（完整覆盖 + `IsCurrentFor`：readSet 全部修订一致 + Canon/Intent
  两个基线指针一致）与 `HasRequiredCheckKinds`（实际完成的 `CheckedKinds` ⊇ rules+semantic+placeholder）。
- 旧报告（没有 CheckedKinds）与 rules-only 报告都不能作为覆盖证据（一律按未审）；但它们的重大发现仍然
  阻塞审定（阻塞项基于 `MentionsFrozenChapter` 的报告取并集，且位于覆盖判定之前）。
- 历史 pin 与 head 区分：审计始终以冻结快照的修订向量/结构/基线为口径，head 前进不改变旧快照的覆盖结论；
  只读了 head 新修订的报告不能覆盖旧冻结快照（回归 `Audit_UsesFrozenPinNotHead_ForHistoricalCoverage`），
  基线指针修订变化（同文档 r1→r2）也会让旧报告失效（`Audit_BaselinePointerRevisionChange_InvalidatesOlderReports`）。
- 旧版 provider 形状（无 CheckedKinds/Baselines）单独用合成记录验证：
  `Audit_LegacyReportWithoutCheckedKinds_IsTreatedAsUnreviewed`（不依赖真实 provider 的旧实现）。
- 真实 core+review 测试改成断言报告**实际**的 `CheckedKinds`，并断言重大发现无条件阻塞：
  `RealReviewRecords_BlockFinalExport_AndCleanReportDoesNotClearIt`。
- Lean（`ExportCompletion.lean` 第 13 节）：`isCurrentFor` / `certifiesKinds` / `coversFrozenState`，定理
  `no_kinds_never_covers`、`rules_only_kinds_not_certified`、`full_kinds_certified`、`empty_kinds_not_certified`、
  `stale_report_never_covers`、`readset_mismatch_invalidates`、`baseline_mismatch_invalidates`、`full_report_covers`。

### 11. 资料附录
- `ExportOptions.Appendix` 非空但本期没有 appendix adapter：改为明确 `novel/unsupported-format`，
  不静默忽略。回归测试 `Export_Appendix_IsExplicitlyUnsupported`。

### Lean 追加定理
- `replay_reproduces_hash` / `replay_ignores_current_audit`：意图重放恒复现记录 hash，当前审校状态不参与。
- `failed_publish_leaves_no_receipt` / `receipt_matches_published` / `recovered_does_not_append`：
  先发布再写回执，失败不留半份回执，恢复不重复写。
- `artifact_ref_separates_branches` / `artifact_ref_separates_requests`：产物引用按分支与请求隔离。
- `blocking_survives_clean_report` / `clean_report_adds_nothing`：clean 报告不能抹掉未解决重大问题。
- `walk_mem_chapter` / `empty_structure_has_no_chapters`：遍历只收真实章节节点，空结构导不出书。

## 备注
- 模型把哈希抽象成 `Nat`（依赖 sha256 抗碰撞性这个前提，不是在这里证明的）；
  文件系统原子 rename、owner-only 权限与 no-follow 由 `Longe.LocalStorage` 的既有门禁覆盖，
  这里只建模「发布/已存在/内容不同」三态。
- 扩展包把 `Longe.Novel.Export.Local.dll` 随包交付（该程序集不在宿主常驻装配里）；
  若 Release/包洁净门禁要求登记引用，需要同步登记（Lead 统一跑门禁）。
