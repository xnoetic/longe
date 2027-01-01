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
            if (props.TryGetProperty("layer1BusinessPrompt", out _) ||
                props.TryGetProperty("whiteLabelVariables", out _))
            {
                await WriteJsonErrorAsync(ctx, StatusCodes.Status400BadRequest, "PROFILE_OVERRIDE_FORBIDDEN",
                    "第 1 层提示词与白标变量只能由管理员在配置中发布，提交回合时不可携带（R-5）。", ct).ConfigureAwait(false);
                return;
            }

            if (props.TryGetProperty("expectedSeq", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number && seqEl.TryGetInt64(out var parsedSeq))
                expectedSeq = parsedSeq;
            if (props.TryGetProperty("modelAlias", out var aliasEl) && aliasEl.ValueKind == JsonValueKind.String)
                modelAlias = aliasEl.GetString();
            if (props.TryGetProperty("selectedSkillIds", out var skillsEl) && skillsEl.ValueKind == JsonValueKind.Array)
            {
                selectedSkillIds = [];
                foreach (var item in skillsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        selectedSkillIds.Add(item.GetString()!.Trim());
                }
            }
        }

        if (input.Resume is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined })
        {
            await WriteJsonErrorAsync(ctx, StatusCodes.Status501NotImplemented, "AGUI_RESUME_NOT_ENABLED",
                "访谈中断续答将于 #402 接入。", ct).ConfigureAwait(false);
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
            // Emit RUN_STARTED only after authoritative admission/replay verification!
            if (!await WriteAgUiEventAsync(new
            {
                type = "RUN_STARTED",
                threadId,
                runId,
                taskId = targetTaskId,
                acceptedSeq = accepted.AcceptedSeq,
                wasIdempotentReplay = accepted.WasIdempotentReplay,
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
            var emittedToolSummaries = new List<object>();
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

                    case "turn.delta":
                    {
                        var delta = ExtractString(evt.DataJson, "delta");
                        if (!string.IsNullOrEmpty(delta))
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

                            streamedText.Append(delta);
                            if (!await WriteAgUiEventAsync(new
                            {
                                type = "TEXT_MESSAGE_CONTENT",
                                messageId,
                                delta,
                                timestamp = NowMs()
                            }, frameId).ConfigureAwait(false))
                                return true;
                        }
                        return false;
                    }

                    case "turn.completed":
                    {
                        var finalText = ExtractString(evt.DataJson, "text") ?? string.Empty;
                        var already = streamedText.ToString();
                        // R-16 §1: Deduplicate streamed deltas vs final answer; empty answer emits ZERO TEXT_MESSAGE_* frames!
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

                        await WriteAgUiEventAsync(new
                        {
                            type = "RUN_FINISHED",
                            threadId,
                            runId,
                            outcome = "success",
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
                            outcome = "cancelled",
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
                            threadId,
                            runId,
                            code,
                            message = msg,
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
            var text = ExtractPersistedAssistantText(entries, taskId, status, resultJson) ?? string.Empty;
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

            await writeEvent(new
            {
                type = "RUN_FINISHED",
                threadId,
                runId,
                outcome = "success",
                result = new { taskId, status = "completed", finalSeq = ExtractInt64(resultJson, "finalSeq") },
                timestamp = nowMs()
            }, null).ConfigureAwait(false);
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
                outcome = "cancelled",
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
            threadId,
            runId,
            code = code ?? "TURN_FAILED",
            message = msg ?? "回合未完成。",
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
        var fromReceipt = ExtractString(resultJson, "text");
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
