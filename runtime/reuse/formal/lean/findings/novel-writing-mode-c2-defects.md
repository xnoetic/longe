状态：fixed（八条缺陷 + 一条验收缺口已修；回归见 `web/packages/longe/client-novel/tests/writing.spec.ts`、`writing-views.spec.tsx`、真机 `tests/Longe.WebHost.Browser.Tests/novel-writing-c2-flow.test.mjs`；Lean `LongeFormal.Novel.WritingMode` 与 `LongeFormal.Novel.ContextPanel`）

# novel-writing-mode-c2-defects —— 写作模式真实浏览器验收（WP-C2）发现并修复的缺陷

## Severity
High（右栏整块消失、固定参照被能力抖动永久抹掉、刷新丢光标；其余为 Honest-UI 级误导：能力缺失没有任何可恢复入口、账本读取失败显示成「没有要同步的改动」、保存后上下文不标过期）

## 源码位置
- `web/packages/longe/client-novel/src/client/WritingViews.tsx`
  - `WritingRightbar`：模式窗口自己声明右栏轨道（缺陷 A）；窄屏抽屉关闭按钮。
  - `WritingRecovery`：四窗口各画可恢复入口（缺陷 D）。
  - `WritingDrawers` / `useNarrowFrame`：窄屏抽屉入口走 `ctx.layout` 公共动作（验收点 6）。
  - `summaryText`：只有真同步才说「已全部同步」。
- `web/packages/longe/client-novel/src/client/writing.ts`
  - `captureAnchor`：块变化立即 `publish`，块内偏移 400ms 合并（缺陷 B）。
  - `restorePin`：先认回 pin 再读块（缺陷 C）。
  - `capabilityMissing` / `loadBooks` / `selectBook` / `ensureDocument` / `openKey`：只有明确 404 判能力缺失（缺陷 D）。
  - `flush` / `syncBranchSnapshot` / `syncedHeads`：保存成功后刷新分支快照（缺陷 G）。
  - `defaultLoadLedger`：账本三读不再吞错（缺陷 F）。
- `web/packages/longe/client-novel/src/client/http.ts`
  - `NovelHttpError`：保留状态码供能力判定。
- `web/packages/longe/client-novel/src/client/writing.css`
  - `.nw-drawers`、窄屏右栏浮层规则。

## 缺陷与反例（Lean 语义）

### A. 右栏轨道没有归属，经典面板卸载把模式右栏关掉
修复前：进入写作模式时由模式入口 `openRightbar(true,false)`，但经典右栏面板卸载时
`syncPresentation({shown:false})` 无条件收起；模式视图没有挂载时的轨道声明，右栏宽度
432 → 0（真机实测 `[data-novel-writing-rightbar]` col 0）。
反例 `legacy_classic_unmount_leaves_zero_track`：事件序列只有 `classicUnmount`，`track = false`。
修复是真实的事件序列而不是「谁有权关」：React 在同一次提交里先跑旧组件的 cleanup、再跑新组件的
effect，于是序列是 `classicUnmount` → `modeMount`，`fixed_mode_mount_after_unmount_keeps_track`
给出 `track = true`；`mode_mount_wins_over_any_prefix` 说明任何前缀里的收起都被挂载声明覆盖，
`unmount_after_mount_closes_track`（离开模式仍会收起）与 `no_mode_mount_keeps_track_zero`
（没有挂载声明就只有 0 宽列）是这条修复的边界。

### B. 光标锚点只改内存、不落盘
视图位置写回只由会话 `subscribe` 驱动；`captureAnchor` 原来只改 `runtime.views`，所以
sessionStorage 里的 `anchor` 永远是 `null`，刷新回到章节开头。
修复后的规则直接建模在 `AnchorStore` 上，不给「是否发布」留自由参数：
换块 → 立即落盘（`block_change_persists_immediately`）；同块偏移 → 只排一个计时器
（`offset_change_waits_for_tick`、`coalesced_offsets_share_one_timer`），计时器触发才落盘
（`offset_move_persists_after_tick`）；`dispose` 清掉挂起计时器且之后不再落盘
（`dispose_cancels_pending`、`disposed_store_has_no_pending`）。
反例 `legacy_capture_never_persists`：`captureAnchorLegacy` 只改内存，`persisted = none`。

### C. 能力缺失（404）抹掉固定参照
`restorePin` 原来先 `ensureDocument` 再写 pin；404 时读文档失败直接 return，pin 从未进视图位置，
离开模式把 `pinnedReference: null` 写回留档 → 重新启用后参照回不来
（真机 `data-writing-pin-mode` fixed → none）。
反例 `legacy_failed_read_drops_pin`：`(restorePinLegacy false).pin = none`。
修复后 `restorePin doc false` 保留 `some doc` 并留下错误（`fixed_failed_read_keeps_pin`、
`restore_pin_identity_stable`、`restore_pin_failure_visible`）。

### D. 能力缺失时没有任何可恢复入口
宿主 `[data-host-fallback]` 只在窗口视图缺失时出现；禁用 `novel-web` 后四个写作窗口照常渲染，
于是 0 个提示（真机 `[data-writing-unavailable]` count 0）。另外原来 `getNovelJson` 抛裸 `Error`，
无法区分 404 与网络失败。
修复：`NovelHttpError` 保留状态码与领域错误码，只有 **404 且没有领域错误码**才算能力缺失
（`NovelApiError` 缺省码是 `novel/http-404`）；每个挂载窗口各画一个恢复入口。
审查发现的真缺陷：禁用的插件返回 404 且**没有**领域错误体，而被删掉的文档/书返回
404 + `novel/not-found`（`NovelWebRoutes.cs` 的 `Found`/`Error` 路径）。只看状态码会把
「文档已删除」误判成「能力未启用」，于是整块写作界面被一条假的能力横幅顶掉。
反例 `legacy_deleted_document_raises_banner`（旧规则把领域码 404 也判成能力缺失）；
修复后 `deleted_document_never_banners` / `domain_code_404_not_missing`。
非 404 失败保持原值而不是清空标记（`server_error_keeps_previous`），只由真正的
能力缺失 404 置位（`missing_route_sets_unavailable`）。这条规则在三个读取入口都要成立，
`loadBooks` 原来写成 `unavailable: capabilityMissing(failure)`：能力缺失时作者点恢复入口的
「刷新」（它调的就是 `loadBooks`），只要这次撞上 5xx 或断网，已置位的横幅会被清成 false，
界面看起来像恢复了正常。改为 `snapshotValue.unavailable || capabilityMissing(failure)`，
单测「能力缺失后点「刷新」碰到 5xx 或断网不清掉能力标记，成功读一次才恢复」用
404（无领域码）→ 503 → fetch 抛 TypeError → 成功 四段有序状态锁定这条路径。
反例 `legacy_missing_capability_has_no_entry`（0 个入口，因为宿主 `[data-host-fallback]`
只在窗口视图缺失时出现，四个窗口都挂着）；修复后
`fixed_missing_capability_every_view_recovers`（挂几个窗口就有几个入口），
`available_capability_no_banner` / `unknown_capability_no_capability_banner` 约束不得误报。
真机证据：禁用 novel-web 时 `GET /api/novel` → `404` 且 `code === null`；
不存在的文档 → `404` 且 `code === "novel/not-found"`（收据 `capabilityProbe`）。

### E. 窄屏（320px）没有抽屉入口，右栏常驻列放不下参照
写作模式替换了会话 sidebar，`[data-longe-action="sidebar-toggle"]` 与
`[data-sidebar-right-expand]` 都不在；320px 下右栏列被 `computeColumns` 挤成 0 宽，
参照与审批区完全不可达（真机 `[data-writing-pinned]` hidden）。
修复：写作底栏提供 `[data-writing-drawer-sidebar]` / `[data-writing-drawer-rightbar]`，
动作走公共 `layout.toggleSidebar` / `layout.openRightbar`；窄屏右栏按 frame 的
fullscreen 标记以浮层抽屉呈现（`writing.css` 的 `@media (max-width: 1023px)`）。
性质：`drawer_toggle_involution`（左抽屉点两次回原布局）、`narrow_rightbar_is_overlay`
（窄屏必须浮层）、`wide_rightbar_not_overlay`（宽屏仍是常驻列）、`narrow_open_closes_sidebar`
（两侧抽屉不同时抢屏幕）、`close_rightbar_keeps_sidebar`。

### E2. 抽屉开关两处状态不同步（审查发现的交互缺陷）
修复前 `WritingDrawers` 用组件本地 `rightbarOpen`，右栏「收起抽屉」按钮直接调
`layout.closeRightbar()`：浮层已关而底栏按钮仍 `aria-pressed=true`，再点一次只是把本地状态
翻成 false，浮层打不开（真机表现为底栏入口点不动）。
反例 `legacy_close_desyncs_bottom_button`（按下=true 且浮层=false）与
`legacy_press_after_close_does_not_reopen`；模型按代码给修复前的底栏按钮同一条开/关规则
（读自己的本地状态），差别只在右栏收起不更新这份状态，于是
`legacy_reopen_needs_two_presses`：第一次点击只把按下状态翻回去、第二次才真的开浮层。

**后续（#1116）**：中间修复把开关搬进 `NovelWritingSnapshot.rightbarDrawerOpen`，两个按钮读写
同一份会话状态——这条修复本身是对的，但那一份仍是**模式自己记的**：别的模式或宿主自己收起
右栏时不碰它，同一类错位会重现，而且窄屏重新进入写作模式时会按残留状态自己弹出浮层。
#1116 起写作视图不再持有任何开关，`sidebarDrawerOpen` / `rightbarShown` /
`rightbarFullscreen` 直接读宿主 `ctx.layout.presentation`；宿主权威的建模、修复前反例
（`legacy_pressed_desyncs_after_external_close`、`legacy_click_after_external_close_does_not_open`、
`legacy_narrow_remount_auto_pops_overlay`）与修复后回归
（`one_press_always_enough`、`click_opens_as_overlay`、`narrow_effect_never_opens`、
`wide_mount_declares_docked_column`、`narrow_mount_declares_nothing`）见
`formal/lean/findings/webui-drawer-presentation-single-authority.md` 与
`formal/lean/LongeFormal/WebUi/DrawerPresentation.lean`。

### F. 账本读取失败被吞成空账本
`defaultLoadLedger` 原来把 `/records`、`/changes`、`/review` 与每份 `impact-items` 的失败都
`.catch` 成空集合：「读不到」显示成「没有要同步的改动」，摘要还可能落到「已全部同步」。
修复：三读与每份 `impact-items` 都不再吞错，失败走 `refreshLedger` 的显式错误
（真机 `[data-writing-ledger-error]`），恢复后回到当前计数。单测 RED 原文见下。

### G. 保存成功不刷新分支快照，上下文不标「已过期」（WP-H 遗留）
`flush()` 保存成功后只重读文档，不刷新 `branchSnapshot`；右栏「上下文」拿到的 `revision`
仍是旧值，`contextIsStale` 判成当前，必须手动刷新才显示过期。修复前判据还有个量纲错误：
拿文档 `headRevision`（3）与分支 `revision`（21）比。
反例 `legacy_save_keeps_context_current`：保存后右栏仍 `¬ Stale`。
修复后 `fixed_save_marks_context_stale`、`fixed_save_snapshot_follows_branch`、
`no_change_no_snapshot_move`；失败/冲突早退不推进快照：
`flush (ok := false) s = s`（`failed_save_moves_nothing`）与 `successful_save_advances`。
「同一文档必须有自己的基线」是设计约束而不是 main 上的缺陷：`cross_unit_criterion_misreads`
只示范把文档修订与分支修订直接比较会误判（`crossUnitCriterion` 是反例构造，不在生产代码里）。

## 验收点 3（刷新恢复）无缺陷
`normalizeWritingViewState` 已逐字段校验、`resolveWritingRestore` 只降级不发明 id：无效文档
锚点降到最近可见文档并给 `writing.notice.restoreDocument` 提示；旧 schema / 怪形状只迁移或丢弃
（单测「旧 schema 与怪形状的视图位置只迁移或丢弃，不白屏也不发明 id」事实即锁定该行为，
无需反例）。

## 验证
- 单测 RED 原文（修复前，`writing.spec.ts` / `writing-views.spec.tsx`）：
  `AssertionError: expected '' not to be ''`（账本读取失败静默）、
  `AssertionError: expected 20 to be 21`（分支快照不推进）、`AssertionError: 光标锚点必须随视图位置写回：null`、
  `AssertionError: expected undefined to be 'doc-2'`（能力缺失丢参照）、
  `TestingLibraryElementError: Unable to find an accessible element with the role "alert"`（无可恢复入口）。
- 本轮审查修复的 RED（把 `capabilityMissing` 退回只看状态码、把抽屉开关退回组件本地状态后）：
  `expected true to be false`（已删除文档被误判成能力缺失）、
  `expected "vi.fn()" to be called 1 times, but got 0 times`（窄屏入口不走会话状态）、
  `expected true to be false`（从右栏收起后底栏按钮仍按下）。
- 真机 lane：`tests/Longe.WebHost.Browser.Tests/novel-writing-c2-flow.test.mjs`（收据
  `AcceptanceReceipt.json`，18 条断言含 `capability-probe-matches-host-shape`，
  `LONGE_NOVEL_EVIDENCE_DIR` 下保留截图与 trace）；回归 lane
  `novel-writing-mode-flow.test.mjs` 同样通过。
- Lean：`cd formal/lean && lake build`（CheckAxioms 通过）；严格锚点门 2601/2601。
