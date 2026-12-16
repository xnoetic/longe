# PR #1282 远征安全与形式化审查整改发现

- 日期：2026-11-19
- 范围：PR #1282（远征模式 Blueprint / Construction / Logbook / Sensors / UpstreamTrust 端到端安全审查与模型重构）
- 模型：
  - `formal/lean/LongeFormal/Expedition/Blueprint.lean`
  - `formal/lean/LongeFormal/Expedition/BlueprintTemplates.lean`
  - `formal/lean/LongeFormal/Expedition/Construction.lean`
  - `formal/lean/LongeFormal/Expedition/BoardCard.lean`
  - `formal/lean/LongeFormal/Expedition/Attribution.lean`
  - `formal/lean/LongeFormal/Expedition/Sensor.lean`
  - `formal/lean/LongeFormal/Expedition/SensorIsolation.lean`
  - `formal/lean/LongeFormal/Expedition/UpstreamTrust.lean`
  - `formal/lean/LongeFormal/Expedition/Logbook.lean`
- 状态：已修复并补齐回归定理与锚点（`anchors/Expedition/*.yaml`）

## 1. 审查捕获的缺陷与反例

1. **`CommandSensorRunner` 沙箱守卫逻辑反转（`SandboxEnforcement.None` 放行无沙箱执行）**：
   - 缺陷：旧实现在 `src/Longe.Expedition.Sensors/CommandSensorRunner.cs` 判断
     `launch.Enforcement != SandboxEnforcement.None && launch.Mode != SandboxPolicy.ReadOnly`，
     导致 `Enforcement == None`（无沙箱）即使在 `Unrestricted` 模式下也不会抛错拒绝，
     而 `PartialIsolation + ReadOnly` 也会放行。同时旧 Lean 模型仅使用布尔标志位且缺少规范 `cwd` 根包含性。
   - 最小反例（`LongeFormal.Expedition.SensorIsolation.command_none_enforcement_bug_counterexample_decide`）：
     在 `readOnlyConfirmed = true` 且路径合法时，旧公式 `commandGuardPreFixBug` 对
     `(enforcement := .none, policy := .unrestricted)` 与 `(enforcement := .partialIsolation, policy := .readOnly)`
     均返回 `true`（放行）；修复后的 `commandGuardAllows` 两者均拒绝，并对逃逸 `allowedRoots` 的目录返回 `false`。

2. **HTTP 跨端口重定向、SSRF pinned IP 与凭据越权（`HttpJsonSensorRunner` / `WebFetchTransport` / `SensorRecipeValidator`）**：
   - 缺陷：重定向守卫未比较端口一致性（同主机跨端口如 `443 -> 8443` 逃逸），且凭据作用域模型未约束
     `expedition-sensor/<recipeId>` 所有权前缀、HTTPS 强制与精确 origin 匹配；pinned DNS 目标与回环显式白名单缺少显式模型。
   - 最小反例（`LongeFormal.Expedition.SensorIsolation.http_egress_security_counterexamples_decide`）：
     `https://api.example.com:443 -> https://api.example.com:8443` 重定向、`ownerPrefix := "llm-provider"` 伪造授权、
     `http://` 非 HTTPS 目标携带 grant、未授权 `loopback` 以及 `linkLocalMetadata`/`privateRfc1918` 均被拒绝。

3. **`SkippedOverlap` 掩盖既有 `Failed` 状态及慢轮询回拨调度（`ExpeditionSensorsService` / `SensorPollTaskDefinition`）**：
   - 缺陷：`ComputeEffectiveState` 仅查看 `lastAttempt`，当先发生 `Failed` 再遇到并发重叠的 `SkippedOverlap`
     时，错误地按“非失败”回退成 `Fresh`/`Stale`；同时 `AlignNextTick` 模型未区分轮询前 `startedAt` 与轮询完成后 `completedAt`。
   - 最小反例（`LongeFormal.Expedition.SensorIsolation.skipped_overlap_counterexample_decide`、
     `LongeFormal.Expedition.Sensor.slow_poll_never_schedules_in_past_decide`）：
     在 `lastSuccessAt = some 100`、`lastAttempt = some .skippedOverlap`、`lastSettledAttempt = some .failed` 下，
     旧布尔判定错误给出 `.fresh`，而 `computeEffectiveStateV2` 保持 `.disconnected`；
     当轮询自 `100` 开始并耗时至 `completedAt = 175`（`interval = 60`）时，轮询前对齐算出 `160 ≤ 175`（落入过去），
     轮询后 `alignNextTickPostPoll` 算出 `220 > 175`。

4. **`Construction` 幂等重放被速率/pending 上限前置拦截及状态前置缺失（`ExpeditionCampStore` / `ConstructionRequest`）**：
   - 缺陷：旧 `Construction.lean` 中 `submitProposal` 先检查 `!rateOk` 再检查 `findProposal st.proposals reqId`，
     违背 `ExpeditionCampStore.SubmitProposalAsync` 先校验 `requestId` 幂等与冲突、再检查速率/容量上限的语义；
     此外 `deferAction` 未建模 `deferredIds` 队列重排，`Action` 也缺少目标存在性前置约束，文档仍残余旧名 `expedition.blueprint.submit`。
   - 最小反例（`LongeFormal.Expedition.Construction.replay_at_five_pending_counterexample_decide`、
     `LongeFormal.Expedition.Construction.defer_ordering_counterexample_decide`、
     `LongeFormal.Expedition.Construction.action_precondition_counterexamples_decide`）：
     在 5 条 pending 占满上限时，旧 `submitProposalLegacyRateFirst` 将已有 `(reqId=1, bpId=10, bpHash=101)` 重试拒绝为 `.rateLimited`，
     而修复后的 `submitProposalWithPendingCap` 幂等返回 `.replayed .pending`。

5. **`Logbook` 跨序列空洞前推 `LastSeq`（`ExpeditionLogbookService`）**：
   - 缺陷：乱序或实时事件在 `ev.seq > lastSeq + 1` 且存在未补齐序列空洞时，无连续守卫的直接前推会把 `LastSeq`
     推越空洞，导致后续到达或漏掉的低序号 `assistant/message` 与 `turn/end` 统计永久丢失。
   - 最小反例（`LongeFormal.Expedition.Logbook.gap_skip_counterexample`）：
     在未补齐 `seq = 0` 时收到 `seq = 1`，旧无守卫折叠直接将 `lastSeq` 推到 `1` 且总灯油停留在 `220`，
     随后拒绝迟到的 `seq = 0`；连续水位守卫拒绝跳号推进，通过 `backfillGapRange` 补齐 `seq = 0` 后收敛至 `370`。

6. **外部模板源故障隔离、静态预设特权字段及蓝图/卡片/归属细节对齐**：
   - `anchors/Expedition/BlueprintTemplates.yaml` 原先锚定不存在的符号 `LoadAndVerifyBuiltinTemplates`（实际为
     `LoadAndVerifyBuiltinTemplatesAsync`），且 `LongeFormal.Expedition.BlueprintTemplates` 缺少外部源异常与错条隔离模型；
   - `LongeFormal.Expedition.UpstreamTrust` 对静态预设新增 `.grantId` / `.writeConfirmed` / `.workingDirectory` /
     非 `GET`/`HEAD` 拒绝，并将 `no_domain_access` / `no_direct_construction_submit` 改为能力校验模型与
     `collectTemplateSources` 故障隔离；
   - `LongeFormal.Expedition.Blueprint` 补齐 `1 ≤ placement.w, h ≤ 32`（修复审查指出的 line 168 遗漏）、
     part 坐标与尺寸范围、`canonicalToolFamilies` 13 族白名单与非空 `component`/`order`；
   - `LongeFormal.Expedition.BoardCard` 强化 `plain_text_only`（非空回退与 HTML/Markdown 字符剥离）与 `staleMinutesText`；
   - `LongeFormal.Expedition.Attribution` 补齐 `filterAttributedToolCalls`、`expedition_blueprint_submit` 下划线命名与 `pwsh` `[exit code: N]` 解析；
   - `LongeFormal.Expedition.SensorIsolation` 补齐 `Longe.Expedition.Sensors` 传递引用闭包不可达证明（`sensors_closure_no_llm_reachability`）
     与诊断脱敏无干扰定理（`diagnostic_redaction_noninterference`）。

7. **静态烘焙 `BakedSceneBundle` 扁平键名触发 5 层上限溢出（`CampSceneCanvas` / `PixelBake`）**：
   - 缺陷：`CampSceneCanvas.tsx` 的 `BakedSceneBundle` 把树冠 3 层拆成扁平属性 `canopy0`/`canopy1`/`canopy2` 与 5 个元数据属性（共 10 个键），使 `assertLayerBudget`（`pixel/bake.ts:130-133`）走入回退分支把对象总键数 10 当作静态层数抛出 `RangeError`，在浏览器端导致 `window.main` 挂载即崩溃。
   - 修复与最小反例（`LongeFormal.Expedition.PixelBake.flat_bundle_metadata_bug_counterexample_decide`、`structured_canopy_bundle_within_budget`）：改为结构化 `canopy: readonly [HTMLCanvasElement, HTMLCanvasElement, HTMLCanvasElement]` 元组后，`assertLayerBudget` 按 `1 + 1 + canopy.length = 5 ≤ maxSceneLayers` 计量，`BakeCache.getOrBake` 稳定放行。

## 2. 修复与回归定理

- **隔离闭包、脱敏与沙箱/HTTP/`SkippedOverlap`（`LongeFormal.Expedition.SensorIsolation`）**：
  - `sensors_closure_no_llm_reachability`、`sensors_closure_decide`、`reading_not_in_context`：证明 `.expeditionSensors`
    依赖闭包对 `.llmProvider`/`.routines`/`.agentLoop`/`.systemPrompt`/`.sessionCoordinator`/`.webClient` 全部不可达，且轮询状态机不改动上下文/系统提示词/会话事件与 LLM 调用计数。
  - `diagnostic_redaction_noninterference`、`diagnostic_never_carries_payload`、`diagnostic_redaction_decide`：
    `redactDiagnostic` 输出对 `responseBody`/`requestHeaders`/`requestQuery`/`secretToken` 变异严格不变。
  - `command_requires_confirmation_and_sandbox`、`command_none_enforcement_bug_counterexample_decide`：
    强制 `SandboxEnforcement.complete` ∧ `SandboxPolicy.readOnly` ∧ `isWithinAllowedRoot`。
  - `http_guard_rejects_cross_host_and_downgrade`、`grant_never_embeds_secret`、`http_egress_security_counterexamples_decide`：
    同时拒绝跨主机与跨端口重定向、HTTPS 降级、非法 pinned IP（含未显式放行的 `loopback`）以及非 `expedition-sensor/<id>` HTTPS 精确 origin 的凭据绑定。
  - `skipped_overlap_preserves_prior_failure`、`skipped_overlap_counterexample_decide`：重叠跳过继承 `lastSettledAttempt`。
  - `mcp_requires_readonly_provenance`：对齐 `IMcpSensorToolInvoker.InvokeReadOnlyAsync` 原子封印目录检查。
- **轮询后对齐调度（`LongeFormal.Expedition.Sensor`）**：
  - `post_poll_completed_alignment`、`stale_schedule_token_terminates_without_waiting`、`slow_poll_never_schedules_in_past_decide`。
- **施工队列与前置约束（`LongeFormal.Expedition.Construction`）**：
  - `replay_bypasses_rate_limit`、`replay_bypasses_pending_cap`、`replay_at_five_pending_counterexample_decide`；
  - `deferred_keeps_pending`、`visible_queue_ordered_bounded`、`defer_ordering_counterexample_decide`；
  - `action_precondition_enforced`、`action_precondition_counterexamples_decide`。
- **日志空洞守卫（`LongeFormal.Expedition.Logbook`）**：
  - `contiguous_guard_refuses_gap`、`gap_skip_counterexample`。
- **模板源与静态贡献零信任（`LongeFormal.Expedition.BlueprintTemplates`、`LongeFormal.Expedition.UpstreamTrust`）**：
  - `builtin_tampering_still_fails_closed`、`external_source_failure_preserves_builtins`、`external_spoof_builtin_package_rejected`、`external_isolation_counterexamples_decide`；
  - `preset_rejects_privileged_overrides`、`preset_privileged_counterexamples_decide`、`collectTemplateSources_fault_isolated`、`collectTemplateSources_counterexample_decide`。
- **蓝图校验、卡片与归属（`LongeFormal.Expedition.Blueprint`、`LongeFormal.Expedition.BoardCard`、`LongeFormal.Expedition.Attribution`）**：
  - `rejects_invalid_placement_size`、`rejects_invalid_part_bounds`、`rejects_null_component_or_order`、`rejects_unknown_tool_family`、`canonical_tool_families_count`、`placement_size_bounds_counterexamples_decide`、`part_bounds_counterexamples_decide`、`field_and_rule_allowlist_counterexamples_decide`；
  - `plain_text_only`、`stale_minutes_honest_and_monotone`、`board_sanitization_and_stale_decide`；
  - `filterAttributed_sound`、`blueprint_submit_tool_name_matches_underscore`、`pwsh_shell_attribution_and_exit_code`。

## 3. 源码与锚点映射

- `src/Longe.Expedition.Sensors/CommandSensorRunner.cs`：`ExecuteAsync`（`SandboxEnforcement.Complete` + `SandboxPolicy.ReadOnly` + 规范目录根检查）
- `src/Longe.Expedition.Sensors/HttpJsonSensorRunner.cs`、`src/Longe.Http/WebFetchTransport.cs`、`src/Longe.Expedition.Sensors/SensorRecipeValidator.cs`：`ExecuteAsync`、`PinnedEgressTransport.IsAdmittedDestination`、`TryParseSensorCredentialKey`、`ValidatePreset`
- `src/Longe.Expedition.Sensors/ExpeditionSensorsService.cs`、`src/Longe.Expedition.Sensors/SensorPollTaskDefinition.cs`、`src/Longe.Expedition.Sensors/McpToolSensorRunner.cs`、`src/Longe.Expedition.Sensors/ISensorRunners.cs`：`ComputeEffectiveState`、`EmitDiagnostic`、`RunAsync`、`AlignNextTick`、`IMcpSensorToolInvoker.InvokeReadOnlyAsync`、`RegistryMcpSensorToolInvoker.InvokeReadOnlyAsync`
- `src/Longe.Expedition.Logbook/ExpeditionCampStore.cs`、`src/Longe.Expedition.Logbook/BlueprintValidator.cs`、`src/Longe.Expedition.Logbook/BuiltinTemplateCatalog.cs`、`src/Longe.Expedition.Logbook/ExpeditionLogbookPlugin.cs`、`src/Longe.Expedition.Logbook/SessionEventIngestor.cs`、`src/Longe.Expedition.Logbook/ExpeditionLogbookService.cs`：`SubmitProposalAsync`、`AcceptProposalAsync`、`Validate`、`ListVerifiedTemplatesAsync`、`LoadAndVerifyBuiltinTemplatesAsync`、`ValidateExternalEntry`、`CollectTemplateSources`、`BackfillGapRangeAsync`
- `src/Longe.PluginPackages/PluginExpeditionCatalog.cs`：`ValidateBlueprintTemplateJson`、`ValidateSensorPresetJson`
- `web/packages/longe/client-expedition/src/client/`：`blueprints/validate.ts`、`blueprints/attribution.ts`、`camp/BoardCard.tsx`、`camp/ConstructionRequest.tsx`、`mapping.ts`、`moments.ts`

## 4. 关联测试

- `tests/Longe.Expedition.Sensors.Tests/CommandSensorRunnerTests.cs`：`CommandRunner_RejectsIncompleteSandboxEnforcement`、`CommandRunner_FailsClosed_WhenNoRootResolved_AndRejectsTraversalOrSymlinkEscape`
- `tests/Longe.Expedition.Sensors.Tests/HttpJsonSensorRunnerTests.cs`：`HttpRunner_RejectsCrossPortRedirect_ForbiddenMethods_AndTransportHeaders`、`HttpRunner_EnforcesHttpsAndOriginBinding_ForGrants`、`HttpRunner_BlocksSsrfPrivateAndLoopback_AllowsConfiguredLoopback_AndEnforces256KiBStreamBound`
- `tests/Longe.Expedition.Sensors.Tests/McpToolSensorRunnerTests.cs`、`SensorsIsolationClosureTests.cs`：`McpRunner_VerifiesOwnershipViaCompositionManagementFiberAncestry_AndEnforcesTimeoutAndDenial`、`CsprojTransitiveProjectReferences_MustNeverReferenceLlmRoutinesAgentOrWebClient`、`RuntimeAssemblyClosure_MustNeverReferenceLlmRoutinesAgentOrWebClient`
- `tests/Longe.Expedition.Sensors.Tests/SensorSchedulingAndPresetsTests.cs`：`OverlapGuard_WritesSkippedOverlap_AndPreservesLastSuccess`、`RecreateSameId_MintsDistinctScheduleToken_AndStalePollExitsCleanly`、`OfflineMissedPeriods_AlignForwardWithoutCatchUpBursts_AndExecute10RoundsWithZeroLlmCalls`
- `tests/Longe.Expedition.Logbook.Tests/ExpeditionCampAndBlueprintTests.cs`、`ExpeditionLogbookAndIngestorTests.cs`：`BlueprintValidator_EnforcesSizeRuleCaps_FieldRequirements_AndToolFamilyWhitelist`、`CampStore_EnforcesAcceptPreconditions_CrashRecoveryIdempotency_ZonesLayout_AndTemplateSourceIsolation`、`ConstructionProposals_ValidateBeforeStorage_RateLimit3Per60s_Idempotent_AcceptUpdateHistory10_AndPruneRejectedAfter30Days`、`OfficialTemplates_LoadAndValidate6Builtins_RejectTamperedDigest_AndMergeTemplateSources`、`IngestorAndService_FilterChunksAndNonMilestones_HandleShellText_AttentionLifecycle_RebuildMedals_AndWorkCap`
