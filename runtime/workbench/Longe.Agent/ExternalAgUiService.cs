using System.Collections.Concurrent;
using System.Text.Json;
using Longe.Agent.Core.AgUi;
using Longe.Agent.Core.Ports;

namespace Longe.Agent;

// M17 (#404) — Workbench R-69, S-103, T-128 (aligned with #208, #231, R-50, R-51, R-59).
// Controlled Workbench consumer for explicitly registered external AG-UI 1.0 agents:
// - Explicit endpoint registration with capability manifest (streaming, interview, cancel, recovery)
// - Per-turn trusted owner confirmation bound to destination + selected text digest ONLY
//   (zero auto-inclusion of session history, memories, project files, attachments, or prior grants)
// - Read-only display consumption with structurally ZERO local side effects (file writes, commands,
//   installs, approvals, or ledger/memory mutations) verified via AgUiProtocolDecisions
// - Explicit separation of `local_reception_stopped` vs `remote_confirmed_stopped`
// - Zero automatic retry on timeout/disconnect/malformed event; zero automatic resend on reopen.

public sealed record ExternalAgUiCapabilityManifest(
    string ProtocolVersion = AgUiProtocolConstants.SupportedProtocolVersion,
    bool Streaming = true,
    bool Interview = false,
    bool Cancel = false,
    bool Recovery = false,
    string? StopEndpointPath = null);

public sealed record ExternalAgUiEndpoint(
    string Id,
    string Name,
    string EndpointUrl,
    ExternalAgUiCapabilityManifest Capabilities,
    bool TrustedLongeSource = false,
    bool Enabled = true,
    bool Revoked = false,
    string? BearerTokenHeader = null);

public sealed record ExternalAgUiHandoffConfirmation(
    bool FromTrustedSurface,
    bool OwnerConfirmed,
    string ConfirmedEndpointId,
    string ConfirmedEndpointUrl,
    string ConfirmedTextSha256);

public sealed record ExternalAgUiSendRequest(
    string SessionId,
    string EndpointId,
    string RunId,
    string SelectedText,
    ExternalAgUiHandoffConfirmation Confirmation,
    bool IncludesExtraUnconfirmedMaterial = false,
    string? RemoteThreadId = null,
    TimeSpan? Timeout = null);

public sealed record ExternalAgUiDisplayRecord(
    string SessionId,
    string RunId,
    string EndpointId,
    string SourceName,
    string SourceUrl,
    bool IsExternal,
    bool TrustedLongeSource,
    string Outcome,
    string StopStatus,
    bool RemoteStopConfirmed,
    string TextContent,
    IReadOnlyList<AgUiClientActivity> Activities,
    IReadOnlyList<string> IgnoredUnsafeEvents,
    AgUiLocalSideEffects LocalSideEffects,
    int OutboundAttempts,
    bool AutoRetried,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CompletedAtUtc);

public sealed record ExternalAgUiStopOutcome(
    string SessionId,
    string RunId,
    string StopStatus,
    bool LocalStopped,
    bool RemoteStopConfirmed,
    string Message);

public sealed class ExternalAgUiConsumer(
    HttpClient? httpClient = null,
    TimeProvider? timeProvider = null)
{
    private readonly HttpClient http = httpClient ?? CreateDefaultHttpClient();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, ExternalAgUiEndpoint> endpoints = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<ExternalAgUiDisplayRecord>> transcriptsBySession = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, InFlightExternalRun> activeRuns = new(StringComparer.Ordinal);

    internal static SocketsHttpHandler CreateDefaultHttpHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    };

    private static HttpClient CreateDefaultHttpClient() => new(CreateDefaultHttpHandler())
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private sealed record InFlightExternalRun(
        ExternalAgUiEndpoint Endpoint,
        string RemoteThreadId,
        CancellationTokenSource Cts);

    public static string DigestSelectedText(string selectedText) =>
        CoreDigest.Sha256Hex(selectedText ?? string.Empty);

    public static bool IsAllowedEndpointUrl(string? url, out Uri? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(url))
            return false;
        var trimmed = url.Trim();
        if (trimmed.Any(char.IsControl) || trimmed.Contains('\\') || HasAuthorityUserInfoSeparator(trimmed))
            return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;
        if (!IsAllowedEndpointUri(uri))
            return false;
        parsed = uri;
        return true;
    }

    public static bool TryResolveAllowedStopUri(
        string? endpointUrl,
        string? stopEndpointPath,
        out Uri? resolved,
        string? threadId = null,
        string? runId = null)
    {
        resolved = null;
        if (!IsAllowedEndpointUrl(endpointUrl, out var baseUri) || baseUri is null)
            return false;
        if (string.IsNullOrWhiteSpace(stopEndpointPath))
            return false;

        if (threadId is null && runId is null)
        {
            // Validate with two distinct placeholders so {threadId}/{runId} cannot occupy scheme, host, port, or userinfo.
            if (!TryResolveSingleStopUri(baseUri, stopEndpointPath, "longe-thread-a", "longe-run-a", out var probeA) ||
                !TryResolveSingleStopUri(baseUri, stopEndpointPath, "longe-thread-b", "longe-run-b", out _))
                return false;
            resolved = probeA;
            return true;
        }

        return TryResolveSingleStopUri(
            baseUri,
            stopEndpointPath,
            threadId ?? "longe-thread-a",
            runId ?? "longe-run-a",
            out resolved);
    }

    private static bool TryResolveSingleStopUri(
        Uri baseUri,
        string stopTemplate,
        string threadId,
        string runId,
        out Uri? resolved)
    {
        resolved = null;
        if (string.IsNullOrWhiteSpace(stopTemplate))
            return false;
        var trimmed = stopTemplate.Trim();
        if (trimmed.Any(char.IsControl) || trimmed.Contains('\\'))
            return false;

        var expanded = trimmed
            .Replace("{threadId}", Uri.EscapeDataString(threadId), StringComparison.Ordinal)
            .Replace("{runId}", Uri.EscapeDataString(runId), StringComparison.Ordinal);

        if (expanded.Any(char.IsControl) || expanded.Contains('\\') || HasAuthorityUserInfoSeparator(expanded))
            return false;

        Uri candidate;
        if (expanded.StartsWith('/'))
        {
            if (expanded.StartsWith("//", StringComparison.Ordinal))
                return false;
            if (!Uri.TryCreate(expanded, UriKind.Relative, out var relRoot) ||
                !Uri.TryCreate(baseUri, relRoot, out var combinedRoot))
                return false;
            candidate = combinedRoot;
        }
        else if (Uri.TryCreate(expanded, UriKind.Absolute, out var absUri))
        {
            candidate = absUri;
        }
        else
        {
            if (HasColonInFirstRelativeSegment(expanded))
                return false;
            if (!Uri.TryCreate(expanded, UriKind.Relative, out var relUri) ||
                !Uri.TryCreate(baseUri, relUri, out var combined))
                return false;
            candidate = combined;
        }

        if (!IsAllowedEndpointUri(candidate) || !IsSameOrigin(baseUri, candidate))
            return false;

        resolved = candidate;
        return true;
    }

    private static bool IsAllowedEndpointUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private static bool IsSameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        a.Port == b.Port &&
        string.IsNullOrEmpty(a.UserInfo) &&
        string.IsNullOrEmpty(b.UserInfo);

    private static bool HasAuthorityUserInfoSeparator(string rawUri)
    {
        var schemeEnd = rawUri.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
            return false;
        var firstDelimiter = rawUri.IndexOfAny(['/', '?', '#']);
        if (firstDelimiter >= 0 && firstDelimiter < schemeEnd)
            return false;
        var authorityStart = schemeEnd + 3;
        var authorityEnd = rawUri.IndexOfAny(['/', '?', '#'], authorityStart);
        var authority = authorityEnd < 0
            ? rawUri.AsSpan(authorityStart)
            : rawUri.AsSpan(authorityStart, authorityEnd - authorityStart);
        return authority.Contains('@');
    }

    private static bool HasColonInFirstRelativeSegment(string rawRelative)
    {
        var firstDelimiter = rawRelative.IndexOfAny(['/', '?', '#']);
        var firstSegment = firstDelimiter < 0 ? rawRelative.AsSpan() : rawRelative.AsSpan(0, firstDelimiter);
        return firstSegment.Contains(':');
    }

    public ExternalAgUiEndpoint RegisterEndpoint(ExternalAgUiEndpoint endpoint, bool fromTrustedSurface)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!fromTrustedSurface)
            throw new DeskError("DENIED");
        if (string.IsNullOrWhiteSpace(endpoint.Id) || string.IsNullOrWhiteSpace(endpoint.Name))
            throw new DeskError("BAD_INPUT");
        if (!IsAllowedEndpointUrl(endpoint.EndpointUrl, out _))
            throw new DeskError("UNSAFE_ENDPOINT_URL");
        if (!string.IsNullOrWhiteSpace(endpoint.Capabilities.StopEndpointPath) &&
            !TryResolveAllowedStopUri(endpoint.EndpointUrl, endpoint.Capabilities.StopEndpointPath, out _))
            throw new DeskError("UNSAFE_ENDPOINT_URL");
        if (!string.Equals(endpoint.Capabilities.ProtocolVersion, AgUiProtocolConstants.SupportedProtocolVersion, StringComparison.Ordinal))
            throw new DeskError("UNSUPPORTED_AGUI_VERSION");

        endpoints[endpoint.Id] = endpoint;
        if (endpoint.Revoked || !endpoint.Enabled)
            CancelActiveForEndpoint(endpoint.Id);
        return endpoint;
    }

    public bool RevokeEndpoint(string endpointId, bool fromTrustedSurface)
    {
        if (!fromTrustedSurface)
            throw new DeskError("DENIED");
        if (!endpoints.TryGetValue(endpointId, out var existing))
            return false;
        endpoints[endpointId] = existing with { Revoked = true, Enabled = false };
        CancelActiveForEndpoint(endpointId);
        return true;
    }

    public IReadOnlyList<ExternalAgUiEndpoint> ListEndpoints() =>
        endpoints.Values.OrderBy(e => e.Id, StringComparer.Ordinal).ToArray();

    /// <summary>Reopening or listing transcripts is strictly read-only and NEVER triggers outbound resends (R-69).</summary>
    public IReadOnlyList<ExternalAgUiDisplayRecord> ListTranscripts(string sessionId)
    {
        if (!transcriptsBySession.TryGetValue(sessionId, out var list))
            return [];
        lock (list)
            return [.. list];
    }

    /// <summary>
    /// Workbench R-69: Evaluates strict per-turn confirmation gate via Lean-verified
    /// <see cref="AgUiProtocolDecisions.EvaluateExternalHandoff"/> before sending ONLY selectedText.
    /// Zero auto-retries, zero history/memory/file leakage, structurally zero local side effects.
    /// </summary>
    public async Task<ExternalAgUiDisplayRecord> SendAsync(
        ExternalAgUiSendRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var hasEndpoint = endpoints.TryGetValue(request.EndpointId ?? string.Empty, out var endpoint);
        var registered = hasEndpoint && endpoint is not null && endpoint.Enabled;
        var revoked = !hasEndpoint || endpoint is null || endpoint.Revoked;
        var ownerConfirmed = request.Confirmation.FromTrustedSurface && request.Confirmation.OwnerConfirmed;
        var targetChanged = !hasEndpoint || endpoint is null ||
            !string.Equals(request.Confirmation.ConfirmedEndpointId, endpoint.Id, StringComparison.Ordinal) ||
            !string.Equals(request.Confirmation.ConfirmedEndpointUrl, endpoint.EndpointUrl, StringComparison.Ordinal);
        var actualDigest = DigestSelectedText(request.SelectedText);
        var materialChanged = !string.Equals(request.Confirmation.ConfirmedTextSha256, actualDigest, StringComparison.Ordinal);

        var verdict = AgUiProtocolDecisions.EvaluateExternalHandoff(
            registered: registered,
            ownerConfirmed: ownerConfirmed,
            revoked: revoked,
            targetChanged: targetChanged,
            materialChanged: materialChanged,
            includesExtraUnconfirmedMaterial: request.IncludesExtraUnconfirmedMaterial);

        if (AgUiProtocolDecisions.HandoffOutboundCount(verdict) == 0)
        {
            var (code, msg) = verdict switch
            {
                AgUiExternalHandoffVerdict.DenyNotRegistered => ("EXTERNAL_AGENT_NOT_REGISTERED", "目标外部 AG-UI 服务未登记或未启用（R-69）。"),
                AgUiExternalHandoffVerdict.DenyUnconfirmedOrRevoked => ("EXTERNAL_HANDOFF_DENIED", "缺少受信界面的逐次确认或服务已被撤回，已发送 0 次请求（R-69）。"),
                AgUiExternalHandoffVerdict.DenyChangedNeedsReconfirm => ("EXTERNAL_HANDOFF_RECONFIRM_REQUIRED", "目标地址或选中文本已变化，必须重新确认（R-69）。"),
                AgUiExternalHandoffVerdict.DenyUnconfirmedExtraMaterial => ("EXTERNAL_HANDOFF_EXTRA_MATERIAL_DENIED", "禁止自动附带未确认的历史、记忆、项目文件或附件（R-69）。"),
                _ => ("EXTERNAL_HANDOFF_DENIED", "外部交接未获准（R-69）。")
            };
            return new ExternalAgUiDisplayRecord(
                SessionId: request.SessionId,
                RunId: request.RunId,
                EndpointId: request.EndpointId ?? string.Empty,
                SourceName: endpoint?.Name ?? string.Empty,
                SourceUrl: endpoint?.EndpointUrl ?? string.Empty,
                IsExternal: true,
                TrustedLongeSource: endpoint?.TrustedLongeSource ?? false,
                Outcome: "denied",
                StopStatus: "not_started",
                RemoteStopConfirmed: false,
                TextContent: string.Empty,
                Activities: [],
                IgnoredUnsafeEvents: [],
                LocalSideEffects: new AgUiLocalSideEffects(0, 0, 0, 0),
                OutboundAttempts: 0,
                AutoRetried: false,
                ErrorCode: code,
                ErrorMessage: msg,
                CompletedAtUtc: clock.GetUtcNow());
        }

        if (string.IsNullOrWhiteSpace(request.SelectedText))
        {
            return new ExternalAgUiDisplayRecord(
                SessionId: request.SessionId,
                RunId: request.RunId,
                EndpointId: endpoint!.Id,
                SourceName: endpoint.Name,
                SourceUrl: endpoint.EndpointUrl,
                IsExternal: true,
                TrustedLongeSource: endpoint.TrustedLongeSource,
                Outcome: "denied",
                StopStatus: "not_started",
                RemoteStopConfirmed: false,
                TextContent: string.Empty,
                Activities: [],
                IgnoredUnsafeEvents: [],
                LocalSideEffects: new AgUiLocalSideEffects(0, 0, 0, 0),
                OutboundAttempts: 0,
                AutoRetried: false,
                ErrorCode: "EMPTY_SELECTED_TEXT",
                ErrorMessage: "请先选择要交给外部 AG-UI 服务的文本内容。",
                CompletedAtUtc: clock.GetUtcNow());
        }

        var remoteThreadId = string.IsNullOrWhiteSpace(request.RemoteThreadId)
            ? $"ext_{request.SessionId}_{request.RunId}"
            : request.RemoteThreadId.Trim();
        var runKey = $"{request.SessionId}:{request.RunId}";
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (request.Timeout.HasValue)
            linkedCts.CancelAfter(request.Timeout.Value);
        var inFlight = new InFlightExternalRun(endpoint!, remoteThreadId, linkedCts);
        activeRuns[runKey] = inFlight;

        // Strictly ONE message containing ONLY SelectedText — ZERO history, ZERO memories, ZERO local files!
        var textElement = JsonDocument.Parse(JsonSerializer.Serialize(request.SelectedText)).RootElement.Clone();
        var agUiReq = new AgUiClientRunRequest(
            ThreadId: remoteThreadId,
            RunId: request.RunId,
            Messages: [new AgUiMessage($"sel_{request.RunId}", "user", textElement)],
            ProtocolVersion: endpoint!.Capabilities.ProtocolVersion);

        var client = new AgUiHttpSseClient(http, endpoint.EndpointUrl);
        var ignoredUnsafe = new List<string>();
        var totalEffects = new AgUiLocalSideEffects(0, 0, 0, 0);

        void ClassifyIncomingFrame(AgUiSseFrame frame)
        {
            var kind = MapToExternalEventKind(frame.EventType);
            var eff = AgUiProtocolDecisions.ApplyExternalEvent(kind);
            totalEffects = new AgUiLocalSideEffects(
                totalEffects.LocalFileWrites + eff.LocalFileWrites,
                totalEffects.LocalCommandRuns + eff.LocalCommandRuns,
                totalEffects.LocalApprovalsCreated + eff.LocalApprovalsCreated,
                totalEffects.LocalLedgerOrMemoryWrites + eff.LocalLedgerOrMemoryWrites);

            if (kind is not (AgUiExternalEventKind.TextDelta or AgUiExternalEventKind.ActivityDisplay))
            {
                // Keep RUN_STARTED / RUN_FINISHED / RUN_ERROR as lifecycle markers; flag all unsafe/unknown events!
                if (frame.EventType is not ("RUN_STARTED" or "RUN_FINISHED" or "RUN_ERROR" or "TEXT_MESSAGE_START" or "TEXT_MESSAGE_END"))
                    ignoredUnsafe.Add(frame.EventType ?? "MALFORMED_FRAME");
            }
        }

        ExternalAgUiDisplayRecord record;
        try
        {
            // Strictly 1 attempt, ZERO auto-retry on timeout/disconnect/malformed frame (R-69)!
            var result = await client.RunAsync(agUiReq, endpoint.BearerTokenHeader, ClassifyIncomingFrame, linkedCts.Token).ConfigureAwait(false);
            if (result.HttpStatusCode != 200)
            {
                record = new ExternalAgUiDisplayRecord(
                    SessionId: request.SessionId,
                    RunId: request.RunId,
                    EndpointId: endpoint.Id,
                    SourceName: endpoint.Name,
                    SourceUrl: endpoint.EndpointUrl,
                    IsExternal: true,
                    TrustedLongeSource: endpoint.TrustedLongeSource,
                    Outcome: "error",
                    StopStatus: "completed_error",
                    RemoteStopConfirmed: false,
                    TextContent: string.Empty,
                    Activities: [],
                    IgnoredUnsafeEvents: ignoredUnsafe,
                    LocalSideEffects: totalEffects,
                    OutboundAttempts: 1,
                    AutoRetried: false,
                    ErrorCode: result.HttpErrorCode ?? $"HTTP_{result.HttpStatusCode}",
                    ErrorMessage: result.HttpErrorMessage ?? "外部 AG-UI 服务返回非成功状态。",
                    CompletedAtUtc: clock.GetUtcNow());
            }
            else if (result.IsRunError)
            {
                record = new ExternalAgUiDisplayRecord(
                    SessionId: request.SessionId,
                    RunId: request.RunId,
                    EndpointId: endpoint.Id,
                    SourceName: endpoint.Name,
                    SourceUrl: endpoint.EndpointUrl,
                    IsExternal: true,
                    TrustedLongeSource: endpoint.TrustedLongeSource,
                    Outcome: "error",
                    StopStatus: "completed_error",
                    RemoteStopConfirmed: false,
                    TextContent: result.TextContent,
                    Activities: result.Activities,
                    IgnoredUnsafeEvents: ignoredUnsafe,
                    LocalSideEffects: totalEffects,
                    OutboundAttempts: 1,
                    AutoRetried: false,
                    ErrorCode: result.ErrorCode,
                    ErrorMessage: result.ErrorMessage,
                    CompletedAtUtc: clock.GetUtcNow());
            }
            else
            {
                var outcome = result.IsCancelled ? "cancelled" : result.IsInterrupt ? "interrupt" : "completed";
                record = new ExternalAgUiDisplayRecord(
                    SessionId: request.SessionId,
                    RunId: request.RunId,
                    EndpointId: endpoint.Id,
                    SourceName: endpoint.Name,
                    SourceUrl: endpoint.EndpointUrl,
                    IsExternal: true,
                    TrustedLongeSource: endpoint.TrustedLongeSource,
                    Outcome: outcome,
                    StopStatus: result.IsCancelled ? "remote_confirmed_stopped" : "completed",
                    RemoteStopConfirmed: result.IsCancelled,
                    TextContent: result.TextContent,
                    Activities: result.Activities,
                    IgnoredUnsafeEvents: ignoredUnsafe,
                    LocalSideEffects: totalEffects,
                    OutboundAttempts: 1,
                    AutoRetried: false,
                    ErrorCode: null,
                    ErrorMessage: null,
                    CompletedAtUtc: clock.GetUtcNow());
            }
        }
        catch (OperationCanceledException)
        {
            var timedOut = request.Timeout.HasValue && !ct.IsCancellationRequested && linkedCts.IsCancellationRequested;
            record = new ExternalAgUiDisplayRecord(
                SessionId: request.SessionId,
                RunId: request.RunId,
                EndpointId: endpoint.Id,
                SourceName: endpoint.Name,
                SourceUrl: endpoint.EndpointUrl,
                IsExternal: true,
                TrustedLongeSource: endpoint.TrustedLongeSource,
                Outcome: timedOut ? "timeout" : "stopped_local",
                StopStatus: timedOut ? "timeout_local_stopped" : "local_reception_stopped",
                RemoteStopConfirmed: false,
                TextContent: string.Empty,
                Activities: [],
                IgnoredUnsafeEvents: ignoredUnsafe,
                LocalSideEffects: totalEffects,
                OutboundAttempts: 1,
                AutoRetried: false,
                ErrorCode: timedOut ? "EXTERNAL_TIMEOUT" : "LOCAL_RECEPTION_STOPPED",
                ErrorMessage: timedOut
                    ? "外部 AG-UI 服务超时，已停止本机接收，未自动重试（R-69）。"
                    : "已停止本机接收；未收到外部服务确认停止回执（R-69）。",
                CompletedAtUtc: clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            record = new ExternalAgUiDisplayRecord(
                SessionId: request.SessionId,
                RunId: request.RunId,
                EndpointId: endpoint.Id,
                SourceName: endpoint.Name,
                SourceUrl: endpoint.EndpointUrl,
                IsExternal: true,
                TrustedLongeSource: endpoint.TrustedLongeSource,
                Outcome: "disconnected",
                StopStatus: "local_reception_stopped",
                RemoteStopConfirmed: false,
                TextContent: string.Empty,
                Activities: [],
                IgnoredUnsafeEvents: ignoredUnsafe,
                LocalSideEffects: totalEffects,
                OutboundAttempts: 1,
                AutoRetried: false,
                ErrorCode: "EXTERNAL_DISCONNECTED",
                ErrorMessage: $"外部 AG-UI 连接中断（未自动重试）：{ex.Message}",
                CompletedAtUtc: clock.GetUtcNow());
        }
        finally
        {
            activeRuns.TryRemove(runKey, out _);
        }

        var list = transcriptsBySession.GetOrAdd(request.SessionId, _ => []);
        lock (list)
            list.Add(record);
        return record;
    }

    /// <summary>
    /// R-69 §3: Explicitly distinguishes stopping local stream reception (`local_reception_stopped`)
    /// from receiving a confirmed stop acknowledgement from the remote service (`remote_confirmed_stopped`).
    /// </summary>
    public async Task<ExternalAgUiStopOutcome> StopRunAsync(
        string sessionId,
        string runId,
        bool fromTrustedSurface,
        CancellationToken ct = default)
    {
        if (!fromTrustedSurface)
            throw new DeskError("DENIED");

        var runKey = $"{sessionId}:{runId}";
        if (!activeRuns.TryGetValue(runKey, out var inFlight))
        {
            return new ExternalAgUiStopOutcome(
                sessionId, runId, "idle", LocalStopped: false, RemoteStopConfirmed: false, "当前无进行中的外部 AG-UI 接收。");
        }

        await inFlight.Cts.CancelAsync().ConfigureAwait(false);

        if (inFlight.Endpoint.Capabilities.Cancel &&
            !string.IsNullOrWhiteSpace(inFlight.Endpoint.Capabilities.StopEndpointPath) &&
            IsAllowedEndpointUrl(inFlight.Endpoint.EndpointUrl, out var endpointUri) &&
            endpointUri is not null &&
            TryResolveAllowedStopUri(
                inFlight.Endpoint.EndpointUrl,
                inFlight.Endpoint.Capabilities.StopEndpointPath,
                out var stopUri,
                inFlight.RemoteThreadId,
                runId) &&
            stopUri is not null)
        {
            try
            {
                using var stopReq = new HttpRequestMessage(HttpMethod.Post, stopUri);
                if (!string.IsNullOrWhiteSpace(inFlight.Endpoint.BearerTokenHeader))
                    stopReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", inFlight.Endpoint.BearerTokenHeader);
                using var resp = await http.SendAsync(stopReq, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode &&
                    (resp.RequestMessage?.RequestUri is not { } finalUri ||
                     (IsAllowedEndpointUri(finalUri) && IsSameOrigin(endpointUri, finalUri))))
                {
                    return new ExternalAgUiStopOutcome(
                        sessionId, runId, "remote_confirmed_stopped", LocalStopped: true, RemoteStopConfirmed: true,
                        "已停止本机接收，且外部 AG-UI 服务确认已停止。");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                // Fall through cleanly to local_reception_stopped — never claim remote confirmed!
            }
        }

        return new ExternalAgUiStopOutcome(
            sessionId, runId, "local_reception_stopped", LocalStopped: true, RemoteStopConfirmed: false,
            "已停止本机接收；外部服务未支持或未确认远端停止（R-69）。");
    }

    private void CancelActiveForEndpoint(string endpointId)
    {
        foreach (var kv in activeRuns)
        {
            if (string.Equals(kv.Value.Endpoint.Id, endpointId, StringComparison.Ordinal))
            {
                try { kv.Value.Cts.Cancel(); } catch { }
            }
        }
    }

    private static AgUiExternalEventKind MapToExternalEventKind(string? eventType) => eventType switch
    {
        "TEXT_MESSAGE_CONTENT" or "TEXT_MESSAGE_START" or "TEXT_MESSAGE_END" or "RUN_STARTED" or "RUN_FINISHED" or "RUN_ERROR" =>
            AgUiExternalEventKind.TextDelta,
        "ACTIVITY_SNAPSHOT" or "ACTIVITY_DELTA" => AgUiExternalEventKind.ActivityDisplay,
        "TOOL_CALL_START" or "TOOL_CALL_ARGS" or "TOOL_CALL_END" or "TOOL_CALL_RESULT" => AgUiExternalEventKind.ToolCallRequest,
        "STATE_SNAPSHOT" or "STATE_DELTA" => AgUiExternalEventKind.StatePatch,
        "RAW" => AgUiExternalEventKind.RawEvent,
        "CUSTOM" => AgUiExternalEventKind.CustomEvent,
        "CONFIRMATION_REQUIRED" or "APPROVAL_REQUEST" => AgUiExternalEventKind.ForgedConfirmation,
        _ => AgUiExternalEventKind.UnknownEvent
    };
}
