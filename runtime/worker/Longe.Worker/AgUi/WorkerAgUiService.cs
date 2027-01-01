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

        // Parse request body first so we can check protocolVersion in header OR forwardedProps.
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
        await StreamRunSseAsync(ctx, authResult, threadId, runId, accepted, preCursor, ct).ConfigureAwait(false);
    }

    private async Task StreamRunSseAsync(
        HttpContext ctx,
        DataAuthResult authResult,
        string threadId,
        string runId,
        SubmitTurnResponse accepted,
        WorkerEventCursor preCursor,
        CancellationToken ct)
    {
        var principal = authResult.Principal!;
        var targetTaskId = accepted.TaskId;
        var messageId = $"msg_{targetTaskId}";

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        ctx.Response.Headers[AgUiProtocolConstants.ProtocolVersionHeader] = AgUiProtocolConstants.SupportedProtocolVersion;

        async Task<bool> MayDeliverFrameAsync()
        {
            if (clock.GetUtcNow() > authResult.ValidUntilUtc)
                return false;
            return await sessions.MayReadAsync(principal, threadId, ct).ConfigureAwait(false);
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
            // Emit RUN_STARTED first (only after authoritative admission/replay verification!).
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

            // Fast path: already settled (e.g. idempotent replay of a completed/stopped/failed run).
            if (accepted.Status is not ("running" or "accepted"))
            {
                await EmitTerminalFromReceiptAsync(threadId, runId, targetTaskId, messageId, accepted.Status, accepted.ResultJson, WriteAgUiEventAsync, NowMs).ConfigureAwait(false);
                return;
            }

            // Subscribe from preCursor to capture all events for targetTaskId without missing fast deltas.
            using var sub = eventBus.Subscribe(
                threadId,
                preCursor,
                new WorkerEventAudience(principal.Principal.TenantId, principal.Principal.ClientAppId, principal.Principal.AccountId));

            var textStarted = false;
            var streamedText = new StringBuilder();
            long lastSentEventSeq = preCursor.Seq;

            async Task<bool> HandleWorkerEventAsync(WorkerSessionEvent evt)
            {
                if (!MatchesTask(evt.DataJson, targetTaskId))
                    return false; // Wait for events belonging to THIS run's taskId

                var frameId = $"{sub.Epoch}:{evt.EventSeq}";
                switch (evt.EventType)
                {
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

                    case "turn.failed":
                    case "turn.reauthRequired":
                    case "turn.confirmationRequired":
                    {
                        if (textStarted)
                        {
                            await WriteAgUiEventAsync(new { type = "TEXT_MESSAGE_END", messageId, timestamp = NowMs() }, frameId).ConfigureAwait(false);
                        }
                        var code = evt.EventType switch
                        {
                            "turn.reauthRequired" => ExtractString(evt.DataJson, "errorCode") ?? "REAUTH_REQUIRED",
                            "turn.confirmationRequired" => "CONFIRMATION_NOT_SUPPORTED_ON_AGUI",
                            _ => ExtractString(evt.DataJson, "errorCode") ?? "TURN_FAILED"
                        };
                        var msg = evt.EventType switch
                        {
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

            foreach (var evt in sub.BackfillEvents)
            {
                lastSentEventSeq = Math.Max(lastSentEventSeq, evt.EventSeq);
                if (await HandleWorkerEventAsync(evt).ConfigureAwait(false))
                    return;
            }

            // Re-check receipt in case the turn settled before Subscribe captured events (e.g., SnapshotResync).
            var currentReceipt = await store.LookupRequestReceiptAsync(threadId, accepted.RequestId, ct).ConfigureAwait(false);
            if (currentReceipt is not null && currentReceipt.Status is not ("running" or "accepted"))
            {
                await EmitTerminalFromReceiptAsync(threadId, runId, targetTaskId, messageId, currentReceipt.Status, currentReceipt.ResultJson, WriteAgUiEventAsync, NowMs).ConfigureAwait(false);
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

    private static async Task EmitTerminalFromReceiptAsync(
        string threadId,
        string runId,
        string taskId,
        string messageId,
        string status,
        string? resultJson,
        Func<object, string?, Task<bool>> writeEvent,
        Func<long> nowMs)
    {
        if (string.Equals(status, "completed", StringComparison.Ordinal))
        {
            var text = ExtractString(resultJson, "text") ?? string.Empty;
            if (!string.IsNullOrEmpty(text))
            {
                if (!await writeEvent(new { type = "TEXT_MESSAGE_START", messageId, role = "assistant", timestamp = nowMs() }, null).ConfigureAwait(false))
                    return;
                if (!await writeEvent(new { type = "TEXT_MESSAGE_CONTENT", messageId, delta = text, timestamp = nowMs() }, null).ConfigureAwait(false))
                    return;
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

        var code = status switch
        {
            "waiting_for_reauth" => ExtractString(resultJson, "errorCode") ?? "REAUTH_REQUIRED",
            "waiting_for_confirmation" => "CONFIRMATION_NOT_SUPPORTED_ON_AGUI",
            "unknown" => "OUTCOME_UNKNOWN",
            _ => ExtractString(resultJson, "errorCode") ?? "TURN_FAILED"
        };
        var msg = ExtractString(resultJson, "errorMessage") ?? ExtractString(resultJson, "message") ?? "回合未完成。";
        await writeEvent(new
        {
            type = "RUN_ERROR",
            threadId,
            runId,
            code,
            message = msg,
            timestamp = nowMs()
        }, null).ConfigureAwait(false);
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
