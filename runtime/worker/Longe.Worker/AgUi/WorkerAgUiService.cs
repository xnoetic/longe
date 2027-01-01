using System.Text;
using System.Text.Json;
using Longe.Agent.Core;
using Longe.Agent.Core.AgUi;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.AgUi;

// M17 (#400, #401, #402) — Worker R-15..R-17.
// AG-UI 1.0 HTTP + SSE entry adapter on top of WorkerSessionService.
// Reuses the exact same auth, session isolation, request receipt idempotency, per-session lock,
// taint watermark, model pool, and read-only enterprise MCP gateway as native Worker endpoints.
public sealed class WorkerAgUiService(
    WorkerAgUiOptions options,
    IWorkerStore store,
    WorkerSessionService sessions,
    WorkerEventBus eventBus,
    WorkerAccessChangeSignal accessChanges,
    WorkerEventBusOptions busOptions,
    TimeProvider? timeProvider = null)
{
    private readonly WorkerAgUiOptions options = options ?? throw new ArgumentNullException(nameof(options));
    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly WorkerSessionService sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
    private readonly WorkerEventBus eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
    private readonly WorkerAccessChangeSignal accessChanges = accessChanges ?? throw new ArgumentNullException(nameof(accessChanges));
    private readonly WorkerEventBusOptions busOptions = busOptions ?? throw new ArgumentNullException(nameof(busOptions));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task HandleRunAsync(
        HttpContext ctx,
        WorkerTokenAuthenticator auth,
        CancellationToken ct)
    {
        // R-15 §1: Disabled entry refuses immediately before auth/session lookup or execution.
        if (!options.Enabled)
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "AGUI_DISABLED",
                "AG-UI 1.0 入口未开启（R-15）。", ct).ConfigureAwait(false);
            return;
        }

        AgUiRunAgentInput? input;
        try
        {
            input = await JsonSerializer.DeserializeAsync<AgUiRunAgentInput>(
                ctx.Request.Body,
                new JsonSerializerOptions(CoreDigest.Json) { PropertyNameCaseInsensitive = true },
                ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "INVALID_JSON",
                "AG-UI 请求体不是合法 JSON。", ct).ConfigureAwait(false);
            return;
        }

        if (input is null)
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "INVALID_JSON",
                "AG-UI 请求体不能为空。", ct).ConfigureAwait(false);
            return;
        }

        // R-15 §1: Verify protocol version 1.0 (header takes precedence over forwardedProps.protocolVersion).
        var versionRaw = ctx.Request.Headers[AgUiProtocolConstants.ProtocolVersionHeader].ToString().Trim();
        if (string.IsNullOrEmpty(versionRaw) &&
            input.ForwardedProps is { ValueKind: JsonValueKind.Object } fp &&
            fp.TryGetProperty("protocolVersion", out var fpVer) &&
            fpVer.ValueKind == JsonValueKind.String)
        {
            versionRaw = fpVer.GetString()?.Trim() ?? string.Empty;
        }

        if (!string.IsNullOrEmpty(versionRaw) &&
            !string.Equals(versionRaw, AgUiProtocolConstants.SupportedProtocolVersion, StringComparison.Ordinal))
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "UNSUPPORTED_AGUI_VERSION",
                $"不支持的 AG-UI 协议版本 `{versionRaw}`，当前仅支持 `{AgUiProtocolConstants.SupportedProtocolVersion}`（R-15）。", ct).ConfigureAwait(false);
            return;
        }

        // R-15 §2, R-1, R-9: Authenticate caller and verify live account/generation BEFORE any session lookup or replay!
        var authResult = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionSubmitTurn, ct).ConfigureAwait(false);
        if (!authResult.Succeeded || authResult.Principal is null)
        {
            var f = authResult.Failure!;
            await WriteJsonErrorAsync(ctx, f.StatusCode, f.ErrorCode, f.Message, ct).ConfigureAwait(false);
            return;
        }

        var principal = authResult.Principal;
        var threadId = (input.ThreadId ?? string.Empty).Trim();
        var runId = (input.RunId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(threadId) || string.IsNullOrEmpty(runId))
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "AGUI_MISSING_IDS",
                "AG-UI 请求必须提供非空 threadId 与 runId（R-15）。", ct).ConfigureAwait(false);
            return;
        }

        // R-15 §4: Reject unsupported client-supplied tools, untrusted context, shared state, or profile overrides BEFORE admission.
        if (HasNonEmptyArray(input.Tools))
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "AGUI_FRONTEND_TOOLS_FORBIDDEN",
                "AG-UI 入口不接受客户端声明的前端工具（R-15）。", ct).ConfigureAwait(false);
            return;
        }

        if (HasNonEmptyArray(input.Context))
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "AGUI_UNTRUSTED_CONTEXT_FORBIDDEN",
                "AG-UI 入口不接受未核验的客户端 context 注入（R-15）。", ct).ConfigureAwait(false);
            return;
        }

        if (HasNonEmptyState(input.State))
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "AGUI_UNTRUSTED_STATE_FORBIDDEN",
                "AG-UI 入口不接受客户端共享 state 载荷（R-15、R-18）。", ct).ConfigureAwait(false);
            return;
        }

        long? expectedSeq = null;
        string? modelAlias = null;
        List<string>? selectedSkillIds = null;
        if (input.ForwardedProps is { ValueKind: JsonValueKind.Object } props)
        {
            var longeBag = props.TryGetProperty("longe", out var lEl) && lEl.ValueKind == JsonValueKind.Object ? lEl : props;
            if (props.TryGetProperty("layer1BusinessPrompt", out _) ||
                props.TryGetProperty("whiteLabelVariables", out _) ||
                longeBag.TryGetProperty("layer1BusinessPrompt", out _) ||
                longeBag.TryGetProperty("whiteLabelVariables", out _))
            {
                await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "PROFILE_OVERRIDE_FORBIDDEN",
                    "第 1 层提示词与白标变量只能由管理员在配置中发布，提交回合时不可携带（R-5）。", ct).ConfigureAwait(false);
                return;
            }

            if (TryGetInt64Prop(props, "expectedSeq", out var s1) || TryGetInt64Prop(longeBag, "expectedSeq", out s1))
                expectedSeq = s1;
            if (TryGetStringProp(props, "modelAlias", out var a1) || TryGetStringProp(longeBag, "modelAlias", out a1))
                modelAlias = a1;
            JsonElement skillsEl;
            if ((props.TryGetProperty("selectedSkillIds", out skillsEl) && skillsEl.ValueKind == JsonValueKind.Array) ||
                (longeBag.TryGetProperty("selectedSkillIds", out skillsEl) && skillsEl.ValueKind == JsonValueKind.Array))
            {
                selectedSkillIds = [];
                foreach (var item in skillsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        selectedSkillIds.Add(item.GetString()!.Trim());
                }
            }
        }

        if (input.Resume is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } resumeEl)
        {
            await HandleResumeAsync(ctx, authResult, threadId, runId, input.Messages, resumeEl, modelAlias, ct).ConfigureAwait(false);
            return;
        }

        // Capture current event cursor BEFORE submitting so we never lose early deltas or fast completions!
        var preCursor = new WorkerEventCursor(eventBus.Epoch, eventBus.GetCurrentHeadSeq(threadId));

        var submitOutcome = await sessions.SubmitAgUiTurnAsync(
            principal: principal,
            sessionId: threadId,
            runId: runId,
            clientMessages: input.Messages,
            expectedSeq: expectedSeq,
            modelAlias: modelAlias,
            selectedSkillIds: selectedSkillIds,
            ct: ct).ConfigureAwait(false);

        if (!submitOutcome.Succeeded || submitOutcome.Value is null)
        {
            await WriteJsonErrorAsync(
                ctx,
                submitOutcome.StatusCode,
                submitOutcome.ErrorCode ?? "AGUI_REJECTED",
                submitOutcome.ErrorMessage ?? "AG-UI 请求未获受理。",
                ct).ConfigureAwait(false);
            return;
        }

        var accepted = submitOutcome.Value;
        // R-16 §4: When replaying an in-flight run (after lost receipt / SSE disconnect), attach from epoch start (0)
        // so buffered events for targetTaskId are recovered without duplicating execution.
        var streamCursor = accepted.WasIdempotentReplay && accepted.Status is "running" or "accepted"
            ? new WorkerEventCursor(eventBus.Epoch, 0)
            : preCursor;

        await StreamRunSseAsync(ctx, authResult, threadId, runId, accepted, streamCursor, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// R-16 §4 (#401): Authoritative receipt lookup separating persisted `finalSeq`/`sessionHeadSeq`
    /// (for `expectedSeq`) from ephemeral `eventEpoch`/`headEventSeq` (for SSE cursor recovery).
    /// Allows clients to inspect outcome after lost responses, disconnects, expired cursors, or restarts
    /// without ever re-executing a run.
    /// </summary>
    public async Task HandleGetRunReceiptAsync(
        HttpContext ctx,
        string threadId,
        string runId,
        WorkerTokenAuthenticator auth,
        CancellationToken ct)
    {
        if (!options.Enabled)
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "AGUI_DISABLED",
                "AG-UI 1.0 入口未开启（R-15）。", ct).ConfigureAwait(false);
            return;
        }

        var authResult = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionRead, ct).ConfigureAwait(false);
        if (!authResult.Succeeded || authResult.Principal is null)
        {
            var f = authResult.Failure!;
            await WriteJsonErrorAsync(ctx, f.StatusCode, f.ErrorCode, f.Message, ct).ConfigureAwait(false);
            return;
        }

        var sessionDetail = await sessions.GetSessionAsync(authResult.Principal, threadId, ct).ConfigureAwait(false);
        if (!sessionDetail.Succeeded || sessionDetail.Value is null)
        {
            await WriteJsonErrorAsync(
                ctx,
                sessionDetail.StatusCode,
                sessionDetail.ErrorCode ?? "NOT_FOUND",
                sessionDetail.ErrorMessage ?? "会话不存在。",
                ct).ConfigureAwait(false);
            return;
        }

        var turnReqId = AgUiCanonicalFingerprint.ToTurnRequestId(runId);
        var resumeReqId = AgUiCanonicalFingerprint.ToResumeRequestId(runId);
        var receipt = await store.LookupRequestReceiptAsync(threadId, turnReqId, ct).ConfigureAwait(false)
            ?? await store.LookupRequestReceiptAsync(threadId, resumeReqId, ct).ConfigureAwait(false);

        if (receipt is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            var missingJson = JsonSerializer.Serialize(new
            {
                threadId,
                runId,
                found = false,
                status = "not_found",
                agUiOutcome = "not_found",
                sessionHeadSeq = sessionDetail.Value.HeadSeq,
                eventEpoch = sessionDetail.Value.EventEpoch,
                headEventSeq = sessionDetail.Value.HeadEventSeq,
                turnRunning = sessionDetail.Value.TurnRunning
            }, CoreDigest.Json);
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(missingJson), ct).ConfigureAwait(false);
            return;
        }

        var (agUiOutcome, errorCode, errorMessage) = ClassifyReceiptOutcome(receipt.Status, receipt.ResultJson);
        var toolSummaries = ExtractPersistedToolSummaries(sessionDetail.Value.Entries, receipt.TaskId);
        var assistantText = ExtractPersistedAssistantText(sessionDetail.Value.Entries, receipt.TaskId, receipt.Status, receipt.ResultJson);
        var finalSeq = ExtractInt64(receipt.ResultJson, "finalSeq")
            ?? sessionDetail.Value.Entries.Where(e => string.Equals(e.TaskId, receipt.TaskId, StringComparison.Ordinal)).Select(e => (long?)e.Seq).LastOrDefault();

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var payloadJson = JsonSerializer.Serialize(new
        {
            threadId,
            runId,
            requestId = receipt.RequestId,
            found = true,
            taskId = receipt.TaskId,
            status = receipt.Status,
            agUiOutcome,
            errorCode,
            errorMessage,
            acceptedSeq = receipt.AcceptedSeq,
            finalSeq,
            sessionHeadSeq = sessionDetail.Value.HeadSeq,
            eventEpoch = sessionDetail.Value.EventEpoch,
            headEventSeq = sessionDetail.Value.HeadEventSeq,
            turnRunning = sessionDetail.Value.TurnRunning,
            assistantText,
            toolSummaries
        }, CoreDigest.Json);
        await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(payloadJson), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// R-16 §4 (#401): Explicit stop strictly bound to `(threadId, runId)`.
    /// A stale stop targeting run A NEVER cancels an active run B.
    /// </summary>
    public async Task HandleStopRunAsync(
        HttpContext ctx,
        string threadId,
        string runId,
        WorkerTokenAuthenticator auth,
        CancellationToken ct)
    {
        if (!options.Enabled)
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "AGUI_DISABLED",
                "AG-UI 1.0 入口未开启（R-15）。", ct).ConfigureAwait(false);
            return;
        }

        var authResult = await auth.AuthenticateDataPlaneAsync(ctx, AgentOperationKind.SessionStop, ct).ConfigureAwait(false);
        if (!authResult.Succeeded || authResult.Principal is null)
        {
            var f = authResult.Failure!;
            await WriteJsonErrorAsync(ctx, f.StatusCode, f.ErrorCode, f.Message, ct).ConfigureAwait(false);
            return;
        }

        var outcome = await sessions.StopTurnAsync(authResult.Principal, threadId, expectedTaskId: null, expectedRunId: runId, ct).ConfigureAwait(false);
        if (!outcome.Succeeded)
        {
            await WriteJsonErrorAsync(ctx, outcome.StatusCode, outcome.ErrorCode ?? "STOP_FAILED", outcome.ErrorMessage ?? "停止失败。", ct).ConfigureAwait(false);
            return;
        }

        ctx.Response.StatusCode = outcome.StatusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var json = JsonSerializer.Serialize(outcome.Value, CoreDigest.Json);
        await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
    }

    private async Task StreamRunSseAsync(
        HttpContext ctx,
        DataAuthResult authResult,
        string threadId,
        string runId,
        SubmitTurnResponse accepted,
        WorkerEventCursor attachCursor,
        CancellationToken ct)
    {
        var principal = authResult.Principal!;
        var targetTaskId = accepted.TaskId;
        var messageId = $"msg_{targetTaskId}";
        var toolActivityId = $"act_tools_{targetTaskId}";

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        ctx.Response.Headers[AgUiProtocolConstants.ProtocolVersionHeader] = AgUiProtocolConstants.SupportedProtocolVersion;

        async Task<bool> MayDeliverFrameAsync()
        {
            var tokenNotExpired = clock.GetUtcNow() <= authResult.ValidUntilUtc;
            var mayRead = tokenNotExpired && await sessions.MayReadAsync(principal, threadId, ct).ConfigureAwait(false);
            return AgUiProtocolDecisions.CanDeliverStreamFrame(
                accountActive: mayRead,
                genMatches: mayRead,
                tokenNotExpired: tokenNotExpired,
                mayReadSession: mayRead);
        }

        async Task<bool> WriteAgUiEventAsync(object payload, string? eventId = null)
        {
            if (!await MayDeliverFrameAsync().ConfigureAwait(false))
                return false;
            var json = JsonSerializer.Serialize(payload, CoreDigest.Json);
            var frame = AgUiSseParser.FormatEvent(json, eventId: eventId);
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(frame), ct).ConfigureAwait(false);
            await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }

        long NowMs() => clock.GetUtcNow().ToUnixTimeMilliseconds();

        try
        {
            // Emit RUN_STARTED only after authoritative admission/replay verification (strict AG-UI 1.0 schema)!
            if (!await WriteAgUiEventAsync(new
            {
                type = "RUN_STARTED",
                threadId,
                runId,
                protocolVersion = AgUiProtocolConstants.SupportedProtocolVersion,
                metadata = new
                {
                    longe = new
                    {
                        taskId = targetTaskId,
                        acceptedSeq = accepted.AcceptedSeq,
                        wasIdempotentReplay = accepted.WasIdempotentReplay
                    }
                },
                timestamp = NowMs()
            }).ConfigureAwait(false))
            {
                return;
            }

            // Fast path: already settled (e.g. idempotent replay of a completed/stopped/blocked/failed/restart-interrupted run).
            if (accepted.Status is not ("running" or "accepted"))
            {
                await EmitTerminalFromReceiptAsync(
                    threadId, runId, targetTaskId, messageId, toolActivityId,
                    accepted.Status, accepted.ResultJson, WriteAgUiEventAsync, NowMs, ct).ConfigureAwait(false);
                return;
            }

            using var sub = eventBus.Subscribe(
                threadId,
                attachCursor,
                new WorkerEventAudience(principal.Principal.TenantId, principal.Principal.ClientAppId, principal.Principal.AccountId));

            var textStarted = false;
            var streamedText = new StringBuilder();
            var pendingDelta = new StringBuilder();
            var inInlineBaiciBlock = false;
            var emittedToolSummaries = new List<object>();
            var subagentTracker = new AgUiSubagentProgressTracker();
            subagentTracker.RegisterRun(threadId, runId);
            var toolSnapshotEmitted = false;
            var seenToolCallIds = new HashSet<string>(StringComparer.Ordinal);
            long lastSentEventSeq = attachCursor.Seq;

            async Task<bool> EmitToolSummaryEventAsync(object summaryItem, string toolCallId, string? frameId)
            {
                if (!seenToolCallIds.Add(toolCallId))
                    return true;
                emittedToolSummaries.Add(summaryItem);

                if (!toolSnapshotEmitted)
                {
                    toolSnapshotEmitted = true;
                    return await WriteAgUiEventAsync(new
                    {
                        type = "ACTIVITY_SNAPSHOT",
                        messageId = toolActivityId,
                        activityType = AgUiProtocolConstants.ToolSummaryActivityType,
                        content = new
                        {
                            taskId = targetTaskId,
                            items = emittedToolSummaries.ToArray()
                        },
                        replace = true,
                        timestamp = NowMs()
                    }, frameId).ConfigureAwait(false);
                }

                return await WriteAgUiEventAsync(new
                {
                    type = "ACTIVITY_DELTA",
                    messageId = toolActivityId,
                    activityType = AgUiProtocolConstants.ToolSummaryActivityType,
                    patch = new object[]
                    {
                        new { op = "add", path = "/items/-", value = summaryItem }
                    },
                    timestamp = NowMs()
                }, frameId).ConfigureAwait(false);
            }

            async Task<bool> HandleWorkerEventAsync(WorkerSessionEvent evt)
            {
                if (!MatchesTask(evt.DataJson, targetTaskId))
                    return false;

                var frameId = $"{sub.Epoch}:{evt.EventSeq}";
                switch (evt.EventType)
                {
                    case "turn.tool":
                    {
                        // R-16 §2: Persisted tool summary ONLY — never fabricate TOOL_CALL_* or leak raw args/secrets!
                        var toolCallId = ExtractString(evt.DataJson, "toolCallId") ?? $"tool_{evt.EventSeq}";
                        var item = new
                        {
                            step = ExtractInt64(evt.DataJson, "step") ?? 0,
                            toolCallId,
                            toolName = ExtractString(evt.DataJson, "toolName") ?? string.Empty,
                            succeeded = ExtractBool(evt.DataJson, "succeeded") ?? false,
                            errorCode = ExtractString(evt.DataJson, "errorCode"),
                            sensitivity = ExtractString(evt.DataJson, "sensitivity") ?? "Public"
                        };
                        if (!await EmitToolSummaryEventAsync(item, toolCallId, frameId).ConfigureAwait(false))
                            return true;
                        return false;
                    }

                    case "turn.subagent":
                    {
                        // R-19 (#406): Sanitized multi-agent attribution by (threadId, runId, subagentRunId);
                        // strips unauthorized prose/tool outputs and clamps summary to <= 600 Unicode scalars.
                        var subId = ExtractString(evt.DataJson, "subagentRunId");
                        var statusRaw = ExtractString(evt.DataJson, "status");
                        var parsedStatus = Enum.TryParse<AgUiSubagentStatus>(statusRaw, ignoreCase: true, out var st)
                            ? st
                            : AgUiSubagentStatus.Running;
                        var outcome = subagentTracker.Apply(new AgUiSubagentEvent(
                            ThreadId: threadId,
                            RunId: runId,
                            SubagentRunId: subId,
                            Status: parsedStatus,
                            EventSeq: evt.EventSeq,
                            AgentName: ExtractString(evt.DataJson, "agentName"),
                            ParentRunId: ExtractString(evt.DataJson, "parentRunId"),
                            ParentSubagentRunId: ExtractString(evt.DataJson, "parentSubagentRunId"),
                            CallerAuthorizedForSubthread: ExtractBool(evt.DataJson, "callerAuthorized") ?? true,
                            ServerSupportsSubagents: true,
                            PointerUri: ExtractString(evt.DataJson, "pointerUri"),
                            ApprovedSummary: ExtractString(evt.DataJson, "summary"),
                            ApprovalId: ExtractString(evt.DataJson, "approvalId"),
                            ReceiptId: ExtractString(evt.DataJson, "receiptId"),
                            ReceiptSummary: ExtractString(evt.DataJson, "receiptSummary")));
                        if (outcome.Accepted && !outcome.DuplicateReplay && !outcome.FallbackPlainText)
                        {
                            using var snapDoc = JsonDocument.Parse(subagentTracker.BuildActivitySnapshotJson(threadId, runId));
                            if (!await WriteAgUiEventAsync(new
                            {
                                type = "ACTIVITY_SNAPSHOT",
                                messageId = $"act_sub_{targetTaskId}",
                                activityType = AgUiProtocolConstants.SubagentProgressActivityType,
                                content = snapDoc.RootElement.Clone(),
                                replace = true,
                                timestamp = NowMs()
                            }, frameId).ConfigureAwait(false))
                                return true;
                        }
                        return false;
                    }

                    case "turn.delta":
                    {
                        var delta = ExtractString(evt.DataJson, "delta");
                        if (!string.IsNullOrEmpty(delta) && !inInlineBaiciBlock)
                        {
                            pendingDelta.Append(delta);
                            var buf = pendingDelta.ToString();
                            var markerIdx = buf.IndexOf(AgUiBaiciContract.InlineBlockOpen, StringComparison.Ordinal);
                            string toEmit;
                            if (markerIdx >= 0)
                            {
                                toEmit = buf[..markerIdx];
                                pendingDelta.Clear();
                                inInlineBaiciBlock = true;
                            }
                            else
                            {
                                var hold = LongestPrefixOverlap(buf, AgUiBaiciContract.InlineBlockOpen);
                                toEmit = hold == 0 ? buf : buf[..^hold];
                                pendingDelta.Clear();
                                if (hold > 0)
                                    pendingDelta.Append(buf[^hold..]);
                            }

                            if (!string.IsNullOrEmpty(toEmit))
                            {
                                if (!textStarted)
                                {
                                    textStarted = true;
                                    if (!await WriteAgUiEventAsync(new
                                    {
                                        type = "TEXT_MESSAGE_START",
                                        messageId,
                                        role = "assistant",
                                        timestamp = NowMs()
                                    }, frameId).ConfigureAwait(false))
                                        return true;
                                }

                                streamedText.Append(toEmit);
                                if (!await WriteAgUiEventAsync(new
                                {
                                    type = "TEXT_MESSAGE_CONTENT",
                                    messageId,
                                    delta = toEmit,
                                    timestamp = NowMs()
                                }, frameId).ConfigureAwait(false))
                                    return true;
                            }
                        }
                        return false;
                    }

                    case "turn.completed":
                    {
                        var rawFinalText = ExtractString(evt.DataJson, "assistantText")
                            ?? ExtractString(evt.DataJson, "text")
                            ?? string.Empty;
                        var (finalText, inlineBaiciJson) = AgUiBaiciContract.SplitInlineCard(rawFinalText);
                        var already = streamedText.ToString();
                        // R-16 §1 & R-18: Deduplicate streamed deltas vs final plain text; empty answer emits ZERO TEXT_MESSAGE_* frames!
                        if (!string.IsNullOrEmpty(finalText))
                        {
                            if (!textStarted)
                            {
                                textStarted = true;
                                if (!await WriteAgUiEventAsync(new
                                {
                                    type = "TEXT_MESSAGE_START",
                                    messageId,
                                    role = "assistant",
                                    timestamp = NowMs()
                                }, frameId).ConfigureAwait(false))
                                    return true;
                                if (!await WriteAgUiEventAsync(new
                                {
                                    type = "TEXT_MESSAGE_CONTENT",
                                    messageId,
                                    delta = finalText,
                                    timestamp = NowMs()
                                }, frameId).ConfigureAwait(false))
                                    return true;
                            }
                            else if (finalText.Length > already.Length && finalText.StartsWith(already, StringComparison.Ordinal))
                            {
                                var suffix = finalText[already.Length..];
                                if (!await WriteAgUiEventAsync(new
                                {
                                    type = "TEXT_MESSAGE_CONTENT",
                                    messageId,
                                    delta = suffix,
                                    timestamp = NowMs()
                                }, frameId).ConfigureAwait(false))
                                    return true;
                            }
                        }

                        if (textStarted)
                        {
                            if (!await WriteAgUiEventAsync(new
                            {
                                type = "TEXT_MESSAGE_END",
                                messageId,
                                timestamp = NowMs()
                            }, frameId).ConfigureAwait(false))
                                return true;
                        }

                        // R-18 (#405): Emit complete validated Baici ACTIVITY_SNAPSHOT ONLY when enabled and card validates cleanly!
                        if (options.AllowBaiciActivity && inlineBaiciJson is { Length: > 0 } baiciJson && !string.IsNullOrWhiteSpace(baiciJson))
                        {
                            var validation = AgUiBaiciContract.ValidateCard(
                                sourceTrusted: true,
                                isCompletedTurn: true,
                                cardJson: baiciJson,
                                isDelta: false,
                                declaredCommit: AgUiBaiciContract.PinnedCatalogCommit);
                            if (validation.Valid)
                            {
                                using var cardDoc = JsonDocument.Parse(baiciJson);
                                if (!await WriteAgUiEventAsync(new
                                {
                                    type = "ACTIVITY_SNAPSHOT",
                                    messageId = $"act_baici_{targetTaskId}",
                                    activityType = AgUiBaiciContract.ActivityType,
                                    content = cardDoc.RootElement.Clone(),
                                    replace = true,
                                    metadata = new
                                    {
                                        longe = new
                                        {
                                            trustedSource = options.TrustedBaiciSourceId,
                                            catalogCommit = AgUiBaiciContract.PinnedCatalogCommit,
                                            catalogId = validation.CatalogId
                                        }
                                    },
                                    timestamp = NowMs()
                                }, frameId).ConfigureAwait(false))
                                    return true;
                            }
                        }

                        await WriteAgUiEventAsync(new
                        {
                            type = "RUN_FINISHED",
                            threadId,
                            runId,
                            outcome = new { type = "success" },
                            result = new
                            {
                                taskId = targetTaskId,
                                status = "completed",
                                finalSeq = ExtractInt64(evt.DataJson, "finalSeq")
                            },
                            timestamp = NowMs()
                        }, frameId).ConfigureAwait(false);
                        return true;
                    }

                    case "turn.interviewRequired":
                    {
                        if (textStarted)
                        {
                            await WriteAgUiEventAsync(new { type = "TEXT_MESSAGE_END", messageId, timestamp = NowMs() }, frameId).ConfigureAwait(false);
                        }
                        await EmitInterviewInterruptAsync(threadId, runId, targetTaskId, evt.DataJson, frameId, WriteAgUiEventAsync, NowMs).ConfigureAwait(false);
                        return true;
                    }

                    case "turn.stopped":
                    {
                        if (textStarted)
                        {
                            await WriteAgUiEventAsync(new { type = "TEXT_MESSAGE_END", messageId, timestamp = NowMs() }, frameId).ConfigureAwait(false);
                        }
                        await WriteAgUiEventAsync(new
                        {
                            type = "RUN_FINISHED",
                            threadId,
                            runId,
                            outcome = new { type = "cancelled" },
                            result = new
                            {
                                taskId = targetTaskId,
                                status = "stopped",
                                reason = ExtractString(evt.DataJson, "reason") ?? "explicit_stop",
                                finalSeq = ExtractInt64(evt.DataJson, "finalSeq")
                            },
                            timestamp = NowMs()
                        }, frameId).ConfigureAwait(false);
                        return true;
                    }

                    case "turn.phishingBlocked":
                    case "turn.reauthRequired":
                    case "turn.confirmationRequired":
                    case "turn.failed":
                    {
                        if (textStarted)
                        {
                            await WriteAgUiEventAsync(new { type = "TEXT_MESSAGE_END", messageId, timestamp = NowMs() }, frameId).ConfigureAwait(false);
                        }

                        var rawCode = ExtractString(evt.DataJson, "code") ?? ExtractString(evt.DataJson, "errorCode");
                        var code = evt.EventType switch
                        {
                            "turn.phishingBlocked" => "POLICY_BLOCKED",
                            "turn.reauthRequired" => rawCode ?? "REAUTH_REQUIRED",
                            "turn.confirmationRequired" => "CONFIRMATION_NOT_SUPPORTED_ON_AGUI",
                            _ when string.Equals(rawCode, "TURN_INTERRUPTED", StringComparison.Ordinal) => "OUTCOME_UNKNOWN",
                            _ => rawCode ?? "TURN_FAILED"
                        };
                        var msg = evt.EventType switch
                        {
                            "turn.phishingBlocked" => "回答触发安全策略已被拦截（R-14、R-16）。",
                            "turn.confirmationRequired" => "AG-UI 入口不支持业务写确认卡（R-15、R-17）。",
                            _ => ExtractString(evt.DataJson, "errorMessage") ?? ExtractString(evt.DataJson, "message") ?? "回合执行失败。"
                        };
                        await WriteAgUiEventAsync(new
                        {
                            type = "RUN_ERROR",
                            code,
                            message = msg,
                            metadata = new { longe = new { threadId, runId, taskId = targetTaskId } },
                            timestamp = NowMs()
                        }, frameId).ConfigureAwait(false);
                        return true;
                    }

                    default:
                        return false;
                }
            }

            // If buffer evicted earlier events (SnapshotResync), replay any already-persisted tool summaries for this task first.
            if (sub.Mode == WorkerCursorMode.SnapshotResync)
            {
                var persistedEntries = await store.GetEntriesAsync(threadId, afterSeq: 0, ct).ConfigureAwait(false);
                foreach (var ts in ExtractPersistedToolSummaries(persistedEntries, targetTaskId))
                {
                    if (!await EmitToolSummaryEventAsync(ts, ts.ToolCallId, null).ConfigureAwait(false))
                        return;
                }
            }

            foreach (var evt in sub.BackfillEvents)
            {
                lastSentEventSeq = Math.Max(lastSentEventSeq, evt.EventSeq);
                if (await HandleWorkerEventAsync(evt).ConfigureAwait(false))
                    return;
            }

            // Re-check persisted receipt in case the turn already settled before Subscribe captured live events.
            var currentReceipt = await store.LookupRequestReceiptAsync(threadId, accepted.RequestId, ct).ConfigureAwait(false);
            if (currentReceipt is not null && currentReceipt.Status is not ("running" or "accepted"))
            {
                await EmitTerminalFromReceiptAsync(
                    threadId, runId, targetTaskId, messageId, toolActivityId,
                    currentReceipt.Status, currentReceipt.ResultJson, WriteAgUiEventAsync, NowMs, ct,
                    skipToolSnapshot: toolSnapshotEmitted,
                    alreadyStreamedText: streamedText.ToString(),
                    textAlreadyStarted: textStarted).ConfigureAwait(false);
                return;
            }

            while (true)
            {
                var accessChanged = accessChanges.Next;
                while (sub.LiveEvents.TryRead(out var evt))
                {
                    if (evt.EventSeq <= lastSentEventSeq)
                        continue;
                    lastSentEventSeq = evt.EventSeq;
                    if (await HandleWorkerEventAsync(evt).ConfigureAwait(false))
                        return;
                }

                var remaining = authResult.ValidUntilUtc - clock.GetUtcNow();
                if (remaining < TimeSpan.Zero || !await sessions.MayReadAsync(principal, threadId, ct).ConfigureAwait(false))
                    return;

                var heartbeat = busOptions.StreamHeartbeatInterval;
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var hasEvent = sub.LiveEvents.WaitToReadAsync(wait.Token).AsTask();
                var timer = Task.Delay(remaining < heartbeat ? remaining + TimeSpan.FromMilliseconds(10) : heartbeat, wait.Token);
                var woken = await Task.WhenAny(hasEvent, accessChanged, timer).ConfigureAwait(false);
                var ended = woken == hasEvent && !await hasEvent.ConfigureAwait(false);
                await wait.CancelAsync().ConfigureAwait(false);
                if (ended)
                    return;
                if (woken == timer)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!await MayDeliverFrameAsync().ConfigureAwait(false))
                        return;
                    await ctx.Response.Body.WriteAsync(": ping\n\n"u8.ToArray(), ct).ConfigureAwait(false);
                    await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // R-16 §4: Client HTTP/SSE disconnect cleanly closes ONLY this stream; background turn keeps running.
        }
    }

    private async Task EmitTerminalFromReceiptAsync(
        string threadId,
        string runId,
        string taskId,
        string messageId,
        string toolActivityId,
        string status,
        string? resultJson,
        Func<object, string?, Task<bool>> writeEvent,
        Func<long> nowMs,
        CancellationToken ct,
        bool skipToolSnapshot = false,
        string alreadyStreamedText = "",
        bool textAlreadyStarted = false)
    {
        var entries = await store.GetEntriesAsync(threadId, afterSeq: 0, ct).ConfigureAwait(false);
        if (!skipToolSnapshot)
        {
            var persistedTools = ExtractPersistedToolSummaries(entries, taskId);
            if (persistedTools.Count > 0)
            {
                if (!await writeEvent(new
                {
                    type = "ACTIVITY_SNAPSHOT",
                    messageId = toolActivityId,
                    activityType = AgUiProtocolConstants.ToolSummaryActivityType,
                    content = new { taskId, items = persistedTools },
                    replace = true,
                    timestamp = nowMs()
                }, null).ConfigureAwait(false))
                    return;
            }
        }

        if (string.Equals(status, "completed", StringComparison.Ordinal))
        {
            var rawText = ExtractPersistedAssistantText(entries, taskId, status, resultJson) ?? string.Empty;
            var (text, inlineBaiciJson) = AgUiBaiciContract.SplitInlineCard(rawText);
            if (!string.IsNullOrEmpty(text))
            {
                if (!textAlreadyStarted)
                {
                    if (!await writeEvent(new { type = "TEXT_MESSAGE_START", messageId, role = "assistant", timestamp = nowMs() }, null).ConfigureAwait(false))
                        return;
                    if (!await writeEvent(new { type = "TEXT_MESSAGE_CONTENT", messageId, delta = text, timestamp = nowMs() }, null).ConfigureAwait(false))
                        return;
                    if (!await writeEvent(new { type = "TEXT_MESSAGE_END", messageId, timestamp = nowMs() }, null).ConfigureAwait(false))
                        return;
                }
                else
                {
                    if (text.Length > alreadyStreamedText.Length && text.StartsWith(alreadyStreamedText, StringComparison.Ordinal))
                    {
                        if (!await writeEvent(new { type = "TEXT_MESSAGE_CONTENT", messageId, delta = text[alreadyStreamedText.Length..], timestamp = nowMs() }, null).ConfigureAwait(false))
                            return;
                    }
                    if (!await writeEvent(new { type = "TEXT_MESSAGE_END", messageId, timestamp = nowMs() }, null).ConfigureAwait(false))
                        return;
                }
            }
            else if (textAlreadyStarted)
            {
                if (!await writeEvent(new { type = "TEXT_MESSAGE_END", messageId, timestamp = nowMs() }, null).ConfigureAwait(false))
                    return;
            }

            if (options.AllowBaiciActivity && inlineBaiciJson is { Length: > 0 } baiciJson && !string.IsNullOrWhiteSpace(baiciJson))
            {
                var validation = AgUiBaiciContract.ValidateCard(
                    sourceTrusted: true,
                    isCompletedTurn: true,
                    cardJson: baiciJson,
                    isDelta: false,
                    declaredCommit: AgUiBaiciContract.PinnedCatalogCommit);
                if (validation.Valid)
                {
                    using var cardDoc = JsonDocument.Parse(baiciJson);
                    if (!await writeEvent(new
                    {
                        type = "ACTIVITY_SNAPSHOT",
                        messageId = $"act_baici_{taskId}",
                        activityType = AgUiBaiciContract.ActivityType,
                        content = cardDoc.RootElement.Clone(),
                        replace = true,
                        metadata = new
                        {
                            longe = new
                            {
                                trustedSource = options.TrustedBaiciSourceId,
                                catalogCommit = AgUiBaiciContract.PinnedCatalogCommit,
                                catalogId = validation.CatalogId
                            }
                        },
                        timestamp = nowMs()
                    }, null).ConfigureAwait(false))
                        return;
                }
            }

            await writeEvent(new
            {
                type = "RUN_FINISHED",
                threadId,
                runId,
                outcome = new { type = "success" },
                result = new { taskId, status = "completed", finalSeq = ExtractInt64(resultJson, "finalSeq") },
                timestamp = nowMs()
            }, null).ConfigureAwait(false);
            return;
        }

        if (string.Equals(status, "waiting_for_interview", StringComparison.Ordinal))
        {
            if (textAlreadyStarted)
                await writeEvent(new { type = "TEXT_MESSAGE_END", messageId, timestamp = nowMs() }, null).ConfigureAwait(false);
            await EmitInterviewInterruptAsync(threadId, runId, taskId, resultJson, null, writeEvent, nowMs).ConfigureAwait(false);
            return;
        }

        if (string.Equals(status, "stopped", StringComparison.Ordinal))
        {
            if (textAlreadyStarted)
                await writeEvent(new { type = "TEXT_MESSAGE_END", messageId, timestamp = nowMs() }, null).ConfigureAwait(false);
            await writeEvent(new
            {
                type = "RUN_FINISHED",
                threadId,
                runId,
                outcome = new { type = "cancelled" },
                result = new { taskId, status = "stopped", reason = ExtractString(resultJson, "reason") ?? "explicit_stop", finalSeq = ExtractInt64(resultJson, "finalSeq") },
                timestamp = nowMs()
            }, null).ConfigureAwait(false);
            return;
        }

        if (textAlreadyStarted)
            await writeEvent(new { type = "TEXT_MESSAGE_END", messageId, timestamp = nowMs() }, null).ConfigureAwait(false);

        var (_, code, msg) = ClassifyReceiptOutcome(status, resultJson);
        await writeEvent(new
        {
            type = "RUN_ERROR",
            code = code ?? "TURN_FAILED",
            message = msg ?? "回合未完成。",
            metadata = new { longe = new { threadId, runId, taskId } },
            timestamp = nowMs()
        }, null).ConfigureAwait(false);
    }

    private sealed record PersistedToolSummary(
        long Step,
        string ToolCallId,
        string ToolName,
        bool Succeeded,
        string? ErrorCode,
        string Sensitivity);

    private static IReadOnlyList<PersistedToolSummary> ExtractPersistedToolSummaries(
        IReadOnlyList<WorkerSessionEntryRecord> entries,
        string taskId)
    {
        var list = new List<PersistedToolSummary>();
        foreach (var e in entries)
        {
            if (!string.Equals(e.TaskId, taskId, StringComparison.Ordinal) ||
                !string.Equals(e.Kind, "tool_result", StringComparison.Ordinal))
            {
                continue;
            }

            var meta = e.MetadataJson ?? e.PayloadJson;
            list.Add(new PersistedToolSummary(
                Step: ExtractInt64(meta, "step") ?? 0,
                ToolCallId: ExtractString(meta, "toolCallId") ?? $"tool_{e.Seq}",
                ToolName: ExtractString(meta, "toolName") ?? string.Empty,
                Succeeded: ExtractBool(meta, "succeeded") ?? false,
                ErrorCode: ExtractString(meta, "errorCode"),
                Sensitivity: ExtractString(meta, "sensitivity") ?? "Public"));
        }
        return list;
    }

    private static string? ExtractPersistedAssistantText(
        IReadOnlyList<WorkerSessionEntryRecord> entries,
        string taskId,
        string status,
        string? resultJson)
    {
        if (!string.Equals(status, "completed", StringComparison.Ordinal))
            return null;
        var fromReceipt = ExtractString(resultJson, "assistantText") ?? ExtractString(resultJson, "text");
        if (fromReceipt is not null)
            return fromReceipt;
        return entries
            .Where(e => string.Equals(e.TaskId, taskId, StringComparison.Ordinal) &&
                        string.Equals(e.Kind, "assistant_message", StringComparison.Ordinal))
            .Select(e => e.Content)
            .LastOrDefault();
    }

    private static (string AgUiOutcome, string? ErrorCode, string? ErrorMessage) ClassifyReceiptOutcome(
        string status,
        string? resultJson)
    {
        var rawCode = ExtractString(resultJson, "code") ?? ExtractString(resultJson, "errorCode");
        var rawMsg = ExtractString(resultJson, "errorMessage") ?? ExtractString(resultJson, "message");
        return status switch
        {
            "running" or "accepted" => ("running", null, null),
            "completed" => ("completed", null, null),
            "stopped" => ("cancelled", null, null),
            "waiting_for_interview" => ("waiting_interview", null, null),
            "blocked" => ("blocked", "POLICY_BLOCKED", rawMsg ?? "回答触发安全策略已被拦截（R-14、R-16）。"),
            "waiting_for_reauth" or "reauth_required" => ("reauth_required", rawCode ?? "REAUTH_REQUIRED", rawMsg ?? "需重新授权后继续。"),
            "waiting_for_confirmation" => ("failed", "CONFIRMATION_NOT_SUPPORTED_ON_AGUI", "AG-UI 入口不支持业务写确认卡（R-15、R-17）。"),
            "unknown" => ("unknown_after_restart", "OUTCOME_UNKNOWN", rawMsg ?? "服务重启后原回合结果未知，请核对后决定是否新发起。"),
            "failed" when string.Equals(rawCode, "TURN_INTERRUPTED", StringComparison.Ordinal) =>
                ("unknown_after_restart", "OUTCOME_UNKNOWN", rawMsg ?? "服务重启，原回合结果未知，不会自动重试。"),
            _ => ("failed", rawCode ?? "TURN_FAILED", rawMsg ?? "回合执行失败。")
        };
    }

    private async Task HandleResumeAsync(
        HttpContext ctx,
        DataAuthResult authResult,
        string threadId,
        string runId,
        IReadOnlyList<AgUiMessage>? clientMessages,
        JsonElement resumeEl,
        string? modelAlias,
        CancellationToken ct)
    {
        if (!TryParseSingleResume(resumeEl, out var interruptId, out var status, out var selectedOptions, out var freeText, out var errCode, out var errMsg))
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, errCode!, errMsg!, ct).ConfigureAwait(false);
            return;
        }

        var preCursor = new WorkerEventCursor(eventBus.Epoch, eventBus.GetCurrentHeadSeq(threadId));
        var outcome = await sessions.SubmitAgUiInterviewResumeAsync(
            principal: authResult.Principal!,
            sessionId: threadId,
            runId: runId,
            interruptId: interruptId,
            statusRaw: status,
            selectedOptions: selectedOptions,
            freeText: freeText,
            clientMessages: clientMessages,
            modelAlias: modelAlias,
            ct: ct).ConfigureAwait(false);

        if (!outcome.Succeeded || outcome.Value is null)
        {
            await WriteJsonErrorAsync(
                ctx,
                outcome.StatusCode,
                outcome.ErrorCode ?? "AGUI_RESUME_REJECTED",
                outcome.ErrorMessage ?? "访谈续答未获受理。",
                ct).ConfigureAwait(false);
            return;
        }

        if (outcome.Value.CancelledWithoutRun)
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            ctx.Response.Headers[AgUiProtocolConstants.ProtocolVersionHeader] = AgUiProtocolConstants.SupportedProtocolVersion;

            var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var startedFrame = AgUiSseParser.FormatEvent(JsonSerializer.Serialize(new
            {
                type = "RUN_STARTED",
                threadId,
                runId,
                timestamp = nowMs
            }, CoreDigest.Json));
            var finishedFrame = AgUiSseParser.FormatEvent(JsonSerializer.Serialize(new
            {
                type = "RUN_FINISHED",
                threadId,
                runId,
                outcome = new { type = "cancelled" },
                result = new { status = "interview_cancelled", interruptId = outcome.Value.InterruptId },
                timestamp = nowMs
            }, CoreDigest.Json));
            await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(startedFrame + finishedFrame), ct).ConfigureAwait(false);
            await ctx.Response.Body.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        var turn = outcome.Value.Turn!;
        var streamCursor = turn.WasIdempotentReplay && turn.Status is "running" or "accepted"
            ? new WorkerEventCursor(eventBus.Epoch, 0)
            : preCursor;
        await StreamRunSseAsync(ctx, authResult, threadId, runId, turn, streamCursor, ct).ConfigureAwait(false);
    }

    private static bool TryParseSingleResume(
        JsonElement resumeEl,
        out string interruptId,
        out string status,
        out List<string> selectedOptions,
        out string freeText,
        out string? errorCode,
        out string? errorMessage)
    {
        interruptId = string.Empty;
        status = "resolved";
        selectedOptions = [];
        freeText = string.Empty;
        errorCode = null;
        errorMessage = null;

        JsonElement item;
        if (resumeEl.ValueKind == JsonValueKind.Array)
        {
            if (resumeEl.GetArrayLength() != 1)
            {
                errorCode = "AGUI_MULTI_INTERRUPT_FORBIDDEN";
                errorMessage = "第一批 AG-UI 访谈续答仅允许单次单中断（R-17）。";
                return false;
            }
            item = resumeEl[0];
        }
        else if (resumeEl.ValueKind == JsonValueKind.Object)
        {
            item = resumeEl;
        }
        else
        {
            errorCode = "AGUI_INVALID_RESUME";
            errorMessage = "resume 字段格式非法（R-17）。";
            return false;
        }

        if (item.ValueKind != JsonValueKind.Object)
        {
            errorCode = "AGUI_INVALID_RESUME";
            errorMessage = "resume 项必须为 JSON 对象（R-17）。";
            return false;
        }

        if (item.TryGetProperty("interruptId", out var idEl) && idEl.ValueKind == JsonValueKind.String)
            interruptId = idEl.GetString()?.Trim() ?? string.Empty;
        else if (item.TryGetProperty("id", out var altIdEl) && altIdEl.ValueKind == JsonValueKind.String)
            interruptId = altIdEl.GetString()?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(interruptId))
        {
            errorCode = "AGUI_MISSING_INTERRUPT_ID";
            errorMessage = "访谈续答缺少 interruptId（R-17）。";
            return false;
        }

        var payloadObj = item.TryGetProperty("payload", out var pEl) && pEl.ValueKind == JsonValueKind.Object ? pEl : item;

        if (item.TryGetProperty("status", out var stEl) && stEl.ValueKind == JsonValueKind.String)
            status = stEl.GetString()!.Trim();
        else if (payloadObj.TryGetProperty("status", out var pStEl) && pStEl.ValueKind == JsonValueKind.String)
            status = pStEl.GetString()!.Trim();

        var opts = new List<string>();
        var ft = string.Empty;
        void ReadOptions(JsonElement source)
        {
            if (source.TryGetProperty("selectedOptions", out var optsEl) && optsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var o in optsEl.EnumerateArray())
                {
                    if (o.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(o.GetString()))
                        opts.Add(o.GetString()!.Trim());
                }
            }
            else if (source.TryGetProperty("selectedOption", out var singleEl) && singleEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(singleEl.GetString()))
            {
                opts.Add(singleEl.GetString()!.Trim());
            }

            if (source.TryGetProperty("freeText", out var ftEl) && ftEl.ValueKind == JsonValueKind.String)
                ft = ftEl.GetString() ?? string.Empty;
        }

        ReadOptions(payloadObj);
        if (opts.Count == 0 && string.IsNullOrEmpty(ft) && payloadObj.GetRawText() != item.GetRawText())
            ReadOptions(item);

        selectedOptions = opts;
        freeText = ft;
        return true;
    }

    private static Task<bool> EmitInterviewInterruptAsync(
        string threadId,
        string runId,
        string taskId,
        string? interviewJson,
        string? frameId,
        Func<object, string?, Task<bool>> writeEvent,
        Func<long> nowMs)
    {
        var interviewId = ExtractString(interviewJson, "interviewId") ?? string.Empty;
        var question = ExtractString(interviewJson, "question") ?? string.Empty;
        var multiSelect = ExtractBool(interviewJson, "multiSelect") ?? false;
        var allowFreeText = ExtractBool(interviewJson, "allowFreeText") ?? true;
        var expiresAtUtc = ExtractString(interviewJson, "expiresAtUtc");
        var options = ExtractStringArray(interviewJson, "options");

        var interruptObj = new
        {
            id = interviewId,
            reason = "ask_user",
            message = question,
            expiresAt = expiresAtUtc,
            metadata = new
            {
                question,
                options,
                multiSelect,
                allowFreeText,
                expiresAtUtc
            }
        };

        return writeEvent(new
        {
            type = "RUN_FINISHED",
            threadId,
            runId,
            outcome = new
            {
                type = "interrupt",
                interrupts = new[] { interruptObj }
            },
            result = new
            {
                taskId,
                status = "waiting_for_interview",
                interviewId,
                finalSeq = ExtractInt64(interviewJson, "finalSeq")
            },
            timestamp = nowMs()
        }, frameId);
    }

    private static string[] ExtractStringArray(string? json, string prop)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(prop, out var el) &&
                el.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                        list.Add(item.GetString()!);
                }
                return [.. list];
            }
        }
        catch (JsonException) { }
        return [];
    }

    private static bool MatchesTask(string dataJson, string taskId) =>
        string.Equals(ExtractString(dataJson, "taskId"), taskId, StringComparison.Ordinal);

    private static string? ExtractString(string? json, string prop)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(prop, out var el) &&
                el.ValueKind == JsonValueKind.String)
            {
                return el.GetString();
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static long? ExtractInt64(string? json, string prop)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(prop, out var el) &&
                el.ValueKind == JsonValueKind.Number &&
                el.TryGetInt64(out var val))
            {
                return val;
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static bool? ExtractBool(string? json, string prop)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty(prop, out var el) &&
                (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False))
            {
                return el.GetBoolean();
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static bool TryGetInt64Prop(JsonElement obj, string name, out long value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value))
            return true;
        value = 0;
        return false;
    }

    private static bool TryGetStringProp(JsonElement obj, string name, out string? value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString();
            return true;
        }
        value = null;
        return false;
    }

    private static bool HasNonEmptyArray(JsonElement? el) =>
        el is { ValueKind: JsonValueKind.Array } arr && arr.GetArrayLength() > 0;

    private static bool HasNonEmptyState(JsonElement? el)
    {
        if (el is null) return false;
        return el.Value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => false,
            JsonValueKind.Object => el.Value.EnumerateObject().Any(),
            JsonValueKind.Array => el.Value.GetArrayLength() > 0,
            JsonValueKind.String => !string.IsNullOrEmpty(el.Value.GetString()),
            _ => true
        };
    }

    private static int LongestPrefixOverlap(string text, string marker)
    {
        var max = Math.Min(text.Length, marker.Length - 1);
        for (var len = max; len > 0; len--)
        {
            if (text.AsSpan(text.Length - len, len).SequenceEqual(marker.AsSpan(0, len)))
                return len;
        }
        return 0;
    }

    private static async Task WriteJsonErrorAsync(
        HttpContext ctx,
        int statusCode,
        string errorCode,
        string message,
        CancellationToken ct)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var json = JsonSerializer.Serialize(new { errorCode, message }, CoreDigest.Json);
        await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(json), ct).ConfigureAwait(false);
    }
}
