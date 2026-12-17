状态：fixed（回归测试 `Longe.Meeting.Tests.MeetingToolsTests.Reopen_after_minutes_returns_phase_to_deliberating` 与 `Longe.Web.Client.Tests.SessionWritersRemoteFaceTests.Writers_maps_request_paths_to_writing_sessions_and_filters_outsiders`）

# meeting-reopen-stale-minutes-and-writer-lineage —— 会议重开后 `meeting_revise` / `meeting_handoff` 误用重开前旧纪要跳相，以及 `longeSessions/writers` 子会话谱系耗尽 `depth` 后未复核顶层身份（#900 / #903）

## Severity
Medium（协议阶段围栏与顶层会话推荐边界漏洞：会议重开后允许跳过新纪要直接基于过期纪要写修订稿/续改提示词并将阶段拉回 `outputs`；谱系深度异常或自环时把子会话漏进顶层推荐列表）

## C# location
- `extensions/longe-plugin-meeting/MeetingToolsPlugin.cs`
  - `MeetingFunctionBase.RequireCurrentMinutes`
  - `MeetingReviseFunction.InvokeCoreAsync`
  - `MeetingHandoffFunction.InvokeCoreAsync`
- `src/Longe.Web.Client/SessionWritersRemoteFace.cs`
  - `TopLevelSummaryAsync`

## Defect
1. **会议重开后旧纪要穿透 `meeting_revise` / `meeting_handoff`**：
   - `MeetingProjectionFold` 在 `meeting_minutes` 落盘后将 `view.Phase` 推进到 `"minutes"`；随后若主持人调用 `meeting_agenda` 提交新议程修订（`view.Phase = "agenda"`）或调用 `meeting_vote` 重开议题表决（§4.3 规则 4，`view.Phase = "deliberating"` 且议题 `Resolution` 清空），会议已明确退回议程或审议阶段。
   - 然而 `view.Outputs` 作为会话累计产出列表仍保留重开前的 `minutes` 条目。修复前 `MeetingReviseFunction` 与 `MeetingHandoffFunction` 仅检查 `view.Outputs.LastOrDefault(o => o.Kind == "minutes")`，未检查 `view.Phase is "minutes" or "outputs"`。
   - 结果：在重开后的 `"agenda"` 或 `"deliberating"` 阶段（尚未重新执行 `meeting_minutes` 生成新纪要），调用 `meeting_revise` 或 `meeting_handoff` 会直接引用重开前的过期 `minutes.md` 成功落盘，且追加的 `revised` / `handoff` 事件会将 `view.Phase` 直接从 `"deliberating"` / `"agenda"` 翻转到 `"outputs"`，绕过重开后的纪要环节。
2. **`SessionWritersRemoteFace.TopLevelSummaryAsync` 未复核最终节点是否为顶层会话**：
   - `longeSessions/writers` 契约要求子会话写入沿 `SubagentOrigin.ParentSessionId` 归并到顶层祖先会话（`SubagentOrigin is null`），只推荐顶层会话。
   - 修复前 `TopLevelSummaryAsync` 按初始 `summary.Header.SubagentOrigin?.Depth ?? 0` 循环上溯，循环因 `depth` 递减至 `0` 结束时直接 `return summary;`。若子会话 `Depth` 记录偏小或 `ParentSessionId` 存在自环，循环结束时 `summary.Header.SubagentOrigin` 仍非 `null`，该子会话会被直接当作顶层会话返回。

## Lean model / counterexample
`LongeFormal/Meeting/Protocol.lean`：
- `counterexample_old_allows_revise_after_reopen`（RED）：在 `reopenedAfterMinutesTrace`（议程通过 → 议题决议 → 写出 `minutes.md` → 再次 `meeting_vote` 重开议题）下，折叠视图 `v.phase = .deliberating`，旧守卫 `canWriteDerivedOutputOld v = true` 误放行，新守卫 `canWriteDerivedOutputNew v = false` 拒绝（`decide`）。
- `derivedOutput_rejected_when_reopened`（GREEN，∀ view）：当 `view.phase ∈ {.studying, .agenda, .deliberating}` 时，`canWriteDerivedOutputNew view = false` 恒成立。
- `derivedOutput_allowed_after_fresh_minutes`（GREEN）：重开后一旦重新执行 `meeting_minutes`（`applyOutput ... .minutes`），`canWriteDerivedOutputNew` 恢复为 `true`，且后续连续产出 `revised` / `handoff`（`phase = .outputs`）保持 `true`。
- `counterexample_old_topLevel_leaks_subagent`（RED）：对双节点环 / 深度失真子会话 `s-cycle-a -> s-cycle-b`（`origin = some ("s-cycle-b", 1)`），`topLevelSummaryOld` 返回仍带 `origin.isSome` 的子会话，而 `topLevelSummaryNew` 返回 `none`（`decide`）。
- `topLevelSummaryNew_always_root`（GREEN，∀ lookup sessionId root）：凡 `topLevelSummaryNew lookup sessionId = some root`，必有 `root.origin = none`。

## Reproduction
- `Longe.Meeting.Tests.MeetingToolsTests.Reopen_after_minutes_returns_phase_to_deliberating`：在 `meeting_minutes` 后执行 `meeting_vote` 重开议题，断言 `Phase == "deliberating"`，且此时调用 `meeting_revise` 与 `meeting_handoff` 均返回错误、不会把 `Phase` 改写为 `"outputs"`。
- `Longe.Web.Client.Tests.SessionWritersRemoteFaceTests.Writers_maps_request_paths_to_writing_sessions_and_filters_outsiders`：注入未达顶层的子会话链 `s-cycle-a -> s-cycle-b` 的写入命中，断言其被过滤、不进入顶层会话推荐结果。

## Fix
1. 在 `MeetingFunctionBase` 新增 `RequireCurrentMinutes(view, toolName)`，同时要求 `view.Phase is "minutes" or "outputs"` 且存在 `minutes` 产出；`MeetingReviseFunction` 与 `MeetingHandoffFunction` 统一经该守卫获取当前纪要。
2. `SessionWritersRemoteFace.TopLevelSummaryAsync` 在上溯循环结束后返回 `summary.Header.SubagentOrigin is null ? summary : null`。
