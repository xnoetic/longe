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

    // R-15/R-16: all three routes must refer to the same exact run, without trimming
    // a malformed id into a different one or treating it as an unbound session stop.
    private static bool IsRunId(string? id) =>
        id is { Length: > 0 and <= 128 } && id != "." && id != ".." && id.Trim() == id &&
        !id.Any(ch => char.IsControl(ch) || ch is '/' or '\\' or '?' or '#');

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
                new JsonSerializerOptions(CoreDigest.Json) { PropertyNameCaseInsensitive = false, AllowDuplicateProperties = false },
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

        // R-15 §1. The body is the protocol envelope, including on a retry or resume.
        if (input.ProtocolVersion != AgUiProtocolConstants.SupportedProtocolVersion ||
            (ctx.Request.Headers.TryGetValue(AgUiProtocolConstants.ProtocolVersionHeader, out var header) &&
             header.ToString() != AgUiProtocolConstants.SupportedProtocolVersion))
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "UNSUPPORTED_PROTOCOL_VERSION",
                "请求须声明 AG-UI 协议版本 1.0。", ct).ConfigureAwait(false);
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

        if (input.Messages is null || input.Messages.Any(m => m is null || string.IsNullOrWhiteSpace(m.Role)) ||
            input.ForwardedProps is { ValueKind: not JsonValueKind.Object })
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "AGUI_INVALID_INPUT",
                "请提供消息列表并检查接入参数。", ct).ConfigureAwait(false);
            return;
        }

        if (!IsRunId(input.RunId))
        {
            await WriteJsonErrorAsync(ctx, 400, "AGUI_INVALID_RUN_ID", "请提供可用于查询回执的运行标识。", ct).ConfigureAwait(false);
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

        var acceptBaici = false;
        long? expectedSeq = null;
        string? modelAlias = null;
        if (input.ForwardedProps is { } props)
        {
            var hasNested = props.TryGetProperty("longe", out var nested);
            var bag = hasNested ? nested : props;
            if (bag.ValueKind != JsonValueKind.Object ||
                (hasNested && (props.TryGetProperty("expectedSeq", out _) || props.TryGetProperty("modelAlias", out _))))
            {
                await WriteJsonErrorAsync(ctx, 400, "AGUI_INVALID_INPUT", "请只在一处指定接入参数。", ct).ConfigureAwait(false);
                return;
            }
            if (props.TryGetProperty("layer1BusinessPrompt", out _) || props.TryGetProperty("whiteLabelVariables", out _) ||
                bag.TryGetProperty("layer1BusinessPrompt", out _) || bag.TryGetProperty("whiteLabelVariables", out _))
            {
                await WriteJsonErrorAsync(ctx, 400, "PROFILE_OVERRIDE_FORBIDDEN", "当前会话不接受配置覆盖。", ct).ConfigureAwait(false);
                return;
            }
            // Neither advertised capabilities nor activity payloads can establish trust.
            acceptBaici = options.AllowBaiciActivity && hasNested &&
                bag.TryGetProperty("clientCapabilities", out var caps) && caps.ValueKind == JsonValueKind.Object &&
                caps.TryGetProperty("baici", out var commit) && commit.ValueKind == JsonValueKind.String &&
                commit.GetString() == AgUiBaiciContract.PinnedCatalogCommit;
            if (bag.TryGetProperty("expectedSeq", out var seq))
            {
                if (seq.ValueKind != JsonValueKind.Number || !seq.TryGetInt64(out var value) || value < 0)
                {
                    await WriteJsonErrorAsync(ctx, 400, "AGUI_INVALID_INPUT", "请核对会话记录序号。", ct).ConfigureAwait(false);
                    return;
                }
                expectedSeq = value;
            }
            if (bag.TryGetProperty("modelAlias", out var alias))
            {
                if (alias.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(alias.GetString()))
                {
                    await WriteJsonErrorAsync(ctx, 400, "AGUI_INVALID_INPUT", "请核对模型名称。", ct).ConfigureAwait(false);
                    return;
                }
                modelAlias = alias.GetString()!.Trim();
            }
            if ((bag.TryGetProperty("selectedSkillIds", out var skills) && HasNonEmptyArray(skills)) ||
                (props.TryGetProperty("selectedSkillIds", out skills) && HasNonEmptyArray(skills)))
            {
                await WriteJsonErrorAsync(ctx, 400, "AGUI_UNSUPPORTED_SKILLS", "此入口不接受客户端指定技能。", ct).ConfigureAwait(false);
                return;
            }
        }

        if (input.Resume is { } resumeEl)
        {
            await HandleResumeAsync(ctx, authResult, threadId, runId, input.Messages, resumeEl, modelAlias, expectedSeq, acceptBaici, ct).ConfigureAwait(false);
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
            selectedSkillIds: null,
            protocolVersion: input.ProtocolVersion!,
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

        await StreamRunSseAsync(ctx, authResult, threadId, runId, accepted, streamCursor, acceptBaici, ct).ConfigureAwait(false);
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

        if (!IsRunId(runId))
        {
            await WriteJsonErrorAsync(ctx, 400, "AGUI_INVALID_RUN_ID", "请核对运行标识。", ct).ConfigureAwait(false);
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

        // R-15: the general cross-client read switch does not expose another client's run receipts.
        if (!sessionDetail.Value.Session.AgUiReadOnly || sessionDetail.Value.Session.ReadOnlyCrossClient)
        {
            await WriteJsonErrorAsync(ctx, 404, "NOT_FOUND", "会话不存在。", ct).ConfigureAwait(false);
            return;
        }
        var requestId = AgUiCanonicalFingerprint.ToTurnRequestId(runId);
        var receipt = await store.LookupRequestReceiptAsync(threadId, requestId, ct).ConfigureAwait(false);
        // A completion can commit between reading the snapshot and looking up the receipt.
        // Never combine a new receipt with an older set of messages or an older sequence number.
        if (receipt is not null && (receipt.AcceptedSeq > sessionDetail.Value.HeadSeq ||
            ExtractInt64(receipt.ResultJson, "finalSeq") > sessionDetail.Value.HeadSeq ||
            (sessionDetail.Value.TurnRunning && receipt.Status is not ("running" or "accepted"))))
        {
            sessionDetail = await sessions.GetSessionAsync(authResult.Principal, threadId, ct).ConfigureAwait(false);
            if (sessionDetail.Value is null || !sessionDetail.Succeeded || sessionDetail.Value.Session.ReadOnlyCrossClient)
            {
                await WriteJsonErrorAsync(ctx, 404, "NOT_FOUND", "会话不存在。", ct).ConfigureAwait(false);
                return;
            }
        }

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
        var finalSeq = receipt.Status is "running" or "accepted" ? (long?)null : ExtractInt64(receipt.ResultJson, "finalSeq")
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

        if (!IsRunId(runId))
        {
            await WriteJsonErrorAsync(ctx, 400, "AGUI_INVALID_RUN_ID", "请核对运行标识。", ct).ConfigureAwait(false);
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
        bool acceptBaici,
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
            var tokenNotExpired = clock.GetUtcNow() < authResult.ValidUntilUtc;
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
                    accepted.Status, accepted.ResultJson, WriteAgUiEventAsync, NowMs, acceptBaici, ct).ConfigureAwait(false);
                return;
            }

            using var sub = eventBus.Subscribe(
                threadId,
                attachCursor,
                new WorkerEventAudience(principal.Principal.TenantId, principal.Principal.ClientAppId, principal.Principal.AccountId));

            var textStarted = false;
            var streamedText = new StringBuilder();
            // After a cursor gap the next delta may start mid-sentence. Only the committed answer is complete.
            var waitForFullText = sub.Mode == WorkerCursorMode.SnapshotResync;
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
                            CallerAuthorizedForSubthread: ExtractBool(evt.DataJson, "callerAuthorized") ?? false,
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
                        if (waitForFullText) return false;
                        var delta = ExtractString(evt.DataJson, "delta");
                        if (string.IsNullOrEmpty(delta)) return false;
                        if (!textStarted)
                        {
                            if (!await WriteAgUiEventAsync(new
                                { type = "TEXT_MESSAGE_START", messageId, role = "assistant", timestamp = NowMs() }, frameId).ConfigureAwait(false))
                                return true;
                            textStarted = true;
                        }
                        streamedText.Append(delta);
                        return !await WriteAgUiEventAsync(new
                            { type = "TEXT_MESSAGE_CONTENT", messageId, delta, timestamp = NowMs() }, frameId).ConfigureAwait(false);
                    }
                    case "turn.completed":
                    case "turn.interviewRequired":
                    case "turn.stopped":
                    case "turn.phishingBlocked":
                    case "turn.reauthRequired":
                    case "turn.confirmationRequired":
                    case "turn.failed":
                        // The event only wakes the reader. The committed receipt determines the outcome
                        // on a live stream, a late subscription and a replay alike (R-16).
                        return await FinishIfSettledAsync().ConfigureAwait(false);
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

            async Task<bool> FinishIfSettledAsync()
            {
                var receipt = await store.LookupRequestReceiptAsync(threadId, accepted.RequestId, ct).ConfigureAwait(false);
                if (receipt is null || receipt.Status is "running" or "accepted") return false;
                await EmitTerminalFromReceiptAsync(threadId, runId, targetTaskId, messageId, toolActivityId,
                    receipt.Status, receipt.ResultJson, WriteAgUiEventAsync, NowMs, acceptBaici, ct,
                    sentToolCount: emittedToolSummaries.Count, alreadyStreamedText: streamedText.ToString(),
                    textAlreadyStarted: textStarted).ConfigureAwait(false);
                return true;
            }

            if (await FinishIfSettledAsync().ConfigureAwait(false)) return;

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
                    if (!await MayDeliverFrameAsync().ConfigureAwait(false) || await FinishIfSettledAsync().ConfigureAwait(false))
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
        bool acceptBaici,
        CancellationToken ct,
        int sentToolCount = 0,
        string alreadyStreamedText = "",
        bool textAlreadyStarted = false)
    {
        var entries = await store.GetEntriesAsync(threadId, afterSeq: 0, ct).ConfigureAwait(false);
        var persistedTools = ExtractPersistedToolSummaries(entries, taskId);
        if (persistedTools.Count > sentToolCount)
        {
            if (!await writeEvent(new
            {
                type = "ACTIVITY_SNAPSHOT",
                messageId = toolActivityId,
                activityType = AgUiProtocolConstants.ToolSummaryActivityType,
                content = new { taskId, items = persistedTools },
                replace = true,
                timestamp = nowMs()
            }, null).ConfigureAwait(false)) return;
        }
        if (status == "completed")
        {
            var text = ExtractPersistedAssistantText(entries, taskId, status, resultJson) ?? string.Empty;
            if (!text.StartsWith(alreadyStreamedText, StringComparison.Ordinal))
            {
                if (textAlreadyStarted && !await writeEvent(new { type = "TEXT_MESSAGE_END", messageId, timestamp = nowMs() }, null).ConfigureAwait(false)) return;
                await writeEvent(new
                {
                    type = "RUN_ERROR", code = "AGUI_TEXT_RESYNC_REQUIRED",
                    message = "显示的内容与已保存的回答不同，请核对原回执。", timestamp = nowMs()
                }, null).ConfigureAwait(false);
                return;
            }
            if (text.Length > alreadyStreamedText.Length)
            {
                if (!textAlreadyStarted && !await writeEvent(new { type = "TEXT_MESSAGE_START", messageId, role = "assistant", timestamp = nowMs() }, null).ConfigureAwait(false)) return;
                if (!await writeEvent(new { type = "TEXT_MESSAGE_CONTENT", messageId, delta = text[alreadyStreamedText.Length..], timestamp = nowMs() }, null).ConfigureAwait(false)) return;
            }
            if ((text.Length > 0 || textAlreadyStarted) && !await writeEvent(new { type = "TEXT_MESSAGE_END", messageId, timestamp = nowMs() }, null).ConfigureAwait(false)) return;

            // R-18. A card travels separately from text. Source identity comes from the configured
            // Worker, never from a marker in a model answer, a tool result, or a client activity.
            if (acceptBaici && options.AllowBaiciActivity && !string.IsNullOrWhiteSpace(text) &&
                ExtractString(resultJson, "baici") is { } baici && AgUiBaiciContract.ValidateCard(true, true, baici).Valid)
            {
                using var card = JsonDocument.Parse(baici);
                if (!await writeEvent(new
                {
                    type = "ACTIVITY_SNAPSHOT",
                    messageId = $"act_baici_{taskId}",
                    activityType = AgUiBaiciContract.ActivityType,
                    content = new
                    {
                        catalogId = AgUiBaiciContract.UpstreamCatalogId,
                        catalogCommit = AgUiBaiciContract.PinnedCatalogCommit,
                        surface = card.RootElement,
                        fallbackText = text
                    },
                    replace = true,
                    metadata = new { longe = new { trustedSource = options.TrustedBaiciSourceId } },
                    timestamp = nowMs()
                }, null).ConfigureAwait(false)) return;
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

        if (status is "stopped" or "cancelled")
        {
            if (textAlreadyStarted)
                await writeEvent(new { type = "TEXT_MESSAGE_END", messageId, timestamp = nowMs() }, null).ConfigureAwait(false);
            await writeEvent(new
            {
                type = "RUN_FINISHED",
                threadId,
                runId,
                outcome = new { type = "cancelled" },
                result = new { taskId, status, reason = ExtractString(resultJson, "reason") ?? "explicit_stop", finalSeq = ExtractInt64(resultJson, "finalSeq") },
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
            "stopped" or "cancelled" => ("cancelled", null, null),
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
        long? expectedSeq,
        bool acceptBaici,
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
            ct: ct,
            expectedSeq: expectedSeq).ConfigureAwait(false);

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
                protocolVersion = AgUiProtocolConstants.SupportedProtocolVersion,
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
        await StreamRunSseAsync(ctx, authResult, threadId, runId, turn, streamCursor, acceptBaici, ct).ConfigureAwait(false);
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

        if (resumeEl.ValueKind != JsonValueKind.Array || resumeEl.GetArrayLength() != 1)
        {
            errorCode = resumeEl.ValueKind == JsonValueKind.Array && resumeEl.GetArrayLength() > 1
                ? "MULTI_INTERRUPT_UNSUPPORTED" : "AGUI_INVALID_RESUME";
            errorMessage = "请提交一个待答问题的回答。";
            return false;
        }
        var item = resumeEl[0];
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("interruptId", out var id) || id.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(id.GetString()) || !item.TryGetProperty("status", out var st) ||
            st.ValueKind != JsonValueKind.String || st.GetString() is not ("resolved" or "cancelled"))
        {
            errorCode = "AGUI_INVALID_RESUME";
            errorMessage = "请核对待答问题和回答状态。";
            return false;
        }
        interruptId = id.GetString()!;
        status = st.GetString()!;
        if (status == "cancelled")
        {
            if (!item.TryGetProperty("payload", out _)) return true;
            errorCode = "AGUI_INVALID_RESUME";
            errorMessage = "取消时不能同时提交回答。";
            return false;
        }
        if (!item.TryGetProperty("payload", out var payloadObj) || payloadObj.ValueKind != JsonValueKind.Object ||
            (payloadObj.TryGetProperty("selectedOptions", out var choices) &&
                (choices.ValueKind != JsonValueKind.Array || choices.EnumerateArray().Any(o => o.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(o.GetString())))) ||
            (payloadObj.TryGetProperty("freeText", out var supplement) && supplement.ValueKind != JsonValueKind.String))
        {
            errorCode = "AGUI_INVALID_RESUME";
            errorMessage = "请检查所选选项或手动填写的内容。";
            return false;
        }
        if (choices.ValueKind == JsonValueKind.Array)
            selectedOptions = choices.EnumerateArray().Select(o => o.GetString()!.Trim()).ToList();
        if (supplement.ValueKind == JsonValueKind.String) freeText = supplement.GetString()!;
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

    private static bool HasNonEmptyArray(JsonElement? el) =>
        el is { } value && (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 0);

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
