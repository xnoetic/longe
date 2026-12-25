using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Memory;

// M11 (#211), D-102 (2A), D-90 Q4 Option B, Memory R-1, R-2, R-3, S-4, S-5, A-7, A-8.
// Dual-track write & anti-poisoning provenance gate:
// - Track 1 (`save_memory`): deterministic whitespace-only verbatim verification against committed
//   user-typed messages (`role == "user"` && `IsTypedByUser`), stores original user span, anchors
//   relative dates in explicit user timezone, inherits session watermark, supports physical one-click undo.
// - Track 2 (`propose_memory`): isolated `PendingCandidate` queue (max 3/turn, hard cap 50/partition ->
//   `CANDIDATE_QUEUE_FULL` without evicting older items), anchors at `proposed_at_utc`, tags
//   `source_origin_kind` for external/tool warning, allows explicit user promotion only with monotonic
//   sensitivity floor `confirmed.SensitivityLevel >= candidate.SensitivityLevel`.

public sealed class MemoryProvenanceGate(
    IMemoryStorePort store,
    TimeProvider? timeProvider = null) : IMemoryProvenanceGate
{
    public const string ErrorEmptyContent = "PROVENANCE_EMPTY_CONTENT";
    public const string ErrorSourceNotFound = "PROVENANCE_SOURCE_NOT_FOUND";
    public const string ErrorNonUserSource = "PROVENANCE_NON_USER_SOURCE";
    public const string ErrorVerificationFailed = "PROVENANCE_VERIFICATION_FAILED";
    public const string ErrorAccessDenied = "MEMORY_ACCESS_DENIED";
    public const string ErrorIncognitoDisabled = "INCOGNITO_MEMORY_DISABLED";
    public const string ErrorAutoSaveDisabled = "AUTO_SAVE_MEMORY_DISABLED";
    public const string ErrorTurnProposalLimit = "TURN_PROPOSAL_LIMIT_REACHED";
    public const string ErrorPromoteUserOnly = "PROMOTE_USER_ONLY";
    public const string ErrorCandidateNotFound = "CANDIDATE_NOT_FOUND";
    public const string ErrorMemoryNotFound = "MEMORY_NOT_FOUND";

    private readonly IMemoryStorePort store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// R-2 §1 / D-90 Q4 B: Deterministic whitespace-only verbatim verification against a committed
    /// user-typed message. Returns the exact matched span of the user's ORIGINAL message text.
    /// </summary>
    public static MemoryProvenanceVerificationResult VerifyVerbatim(
        MemorySourceMessageFact? sourceMessage,
        string expectedSessionId,
        string? proposedContent)
    {
        var normalizedProposed = CollapseWhitespace(proposedContent ?? string.Empty, out _);
        if (!normalizedProposed.Any(char.IsLetterOrDigit))
        {
            return new MemoryProvenanceVerificationResult(
                Verified: false,
                ErrorCode: ErrorEmptyContent,
                ErrorMessage: "拟保存的个人记忆正文不能为空（R-2）。");
        }

        if (sourceMessage is null ||
            !string.Equals(sourceMessage.SessionId, expectedSessionId, StringComparison.Ordinal))
        {
            return new MemoryProvenanceVerificationResult(
                Verified: false,
                ErrorCode: ErrorSourceNotFound,
                ErrorMessage: "引用的来源消息序号在当前会话中不存在或尚未落盘（R-2）。");
        }

        if (!string.Equals(sourceMessage.Role, "user", StringComparison.Ordinal) ||
            !sourceMessage.IsTypedByUser ||
            sourceMessage.SourceKind != MemoryWriteSourceKind.UserTyped)
        {
            return new MemoryProvenanceVerificationResult(
                Verified: false,
                ErrorCode: ErrorNonUserSource,
                ErrorMessage: $"轨道一直存只接受用户亲手键入（role=\"user\"）的原话，拒绝来源 \"{sourceMessage.Role}/{sourceMessage.SourceKind}\"（R-2、D-90 Q4）。");
        }

        var original = sourceMessage.Content ?? string.Empty;
        var collapsedUser = CollapseWhitespace(original, out var map);
        var at = collapsedUser.IndexOf(normalizedProposed, StringComparison.Ordinal);
        if (at < 0)
        {
            return new MemoryProvenanceVerificationResult(
                Verified: false,
                ErrorCode: ErrorVerificationFailed,
                ErrorMessage: "拟保存内容未能逐字匹配该条用户发言原文，已确定性拒收（R-2、D-90 Q4）。");
        }

        var originalStart = map[at];
        var originalEnd = map[at + normalizedProposed.Length - 1] + 1;
        return new MemoryProvenanceVerificationResult(
            Verified: true,
            MatchedOriginal: original[originalStart..originalEnd]);
    }

    public MemoryProvenanceVerificationResult VerifyVerbatimUserProvenance(
        MemorySourceMessageFact? sourceMessage,
        string expectedSessionId,
        string? proposedContent) =>
        VerifyVerbatim(sourceMessage, expectedSessionId, proposedContent);

    public async Task<MemoryWriteOutcome> DirectSaveAsync(
        DirectSaveMemoryRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.SessionIncognito)
        {
            return new MemoryWriteOutcome(false, 403, ErrorCode: ErrorIncognitoDisabled,
                ErrorMessage: "无痕会话禁止写入个人记忆（R-1、R-2）。");
        }

        if (!request.AutoSaveEnabled)
        {
            return new MemoryWriteOutcome(false, 403, ErrorCode: ErrorAutoSaveDisabled,
                ErrorMessage: "用户已关闭自动保存个人记忆（R-2）。");
        }

        if (!MemoryPolicyDecisions.CanAccessPartition(
                request.ActorPartition,
                request.TargetPartition,
                MemoryOp.Write,
                incognito: request.SessionIncognito,
                crossClientSessionRead: false,
                allowCrossProjectArchiveSearch: false))
        {
            return new MemoryWriteOutcome(false, 403, ErrorCode: ErrorAccessDenied,
                ErrorMessage: "目标记忆分区或项目作用域无写入权限（R-1）。");
        }

        var verification = VerifyVerbatim(request.CommittedSourceMessage, request.SessionId, request.ProposedContent);
        var sourceKind = request.CommittedSourceMessage?.SourceKind ?? MemoryWriteSourceKind.ToolOutput;

        if (!verification.Verified ||
            !MemoryPolicyDecisions.CanDirectSave(sourceKind, verification.Verified, request.SessionIncognito, request.AutoSaveEnabled))
        {
            return new MemoryWriteOutcome(
                Succeeded: false,
                StatusCode: 422,
                ErrorCode: verification.ErrorCode ?? ErrorVerificationFailed,
                ErrorMessage: verification.ErrorMessage ?? "逐字原文来源校验未通过（R-2）。");
        }

        var now = clock.GetUtcNow();
        var originalSpan = verification.MatchedOriginal!;
        // R-3 §2: Anchor relative dates in explicit user timezone WITHOUT mutating the verbatim user content.
        var anchorMeta = MemoryTimeAnchorParser.Parse(originalSpan, now, request.TimeZoneId);

        var record = new MemoryRecord(
            MemoryId: $"mem_{Guid.NewGuid():N}",
            TenantId: request.TargetPartition.TenantId,
            ClientAppId: request.TargetPartition.ClientAppId,
            AccountId: request.TargetPartition.AccountId,
            ScopeKind: request.TargetPartition.ScopeKind,
            ScopeId: request.TargetPartition.NormalizedScopeId,
            Category: request.Category,
            Content: originalSpan,
            ContentSha256: MemoryContentDigest.ComputeSha256(originalSpan),
            Pinned: request.Pinned,
            PinOrder: 0,
            SourceSessionId: request.SessionId,
            SourceSeq: request.SourceSeq,
            SensitivityLevel: request.SessionWatermark,
            AutoSaved: true,
            TimeZoneId: anchorMeta.TimeZoneId,
            OriginAnchorsJson: anchorMeta.ToJson(),
            Status: MemoryLifecycleStatus.Active,
            SupersededBy: null,
            ConsolidationBatchId: null,
            ArchivedAtUtc: null,
            TokensText: MemoryTokenizer.BuildTokensText(originalSpan),
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        await store.CreateMemoryAsync(record, ct).ConfigureAwait(false);
        return new MemoryWriteOutcome(true, 201, Memory: record);
    }

    public async Task<MemoryWriteOutcome> ProposeAsync(
        ProposeMemoryRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.SessionIncognito)
        {
            return new MemoryWriteOutcome(false, 403, ErrorCode: ErrorIncognitoDisabled,
                ErrorMessage: "无痕会话禁止提交「建议记住」（R-1、R-2）。");
        }

        if (!request.AutoSaveEnabled)
        {
            return new MemoryWriteOutcome(false, 403, ErrorCode: ErrorAutoSaveDisabled,
                ErrorMessage: "用户已关闭自动记忆开关，禁止提交「建议记住」（R-2）。");
        }

        if (!MemoryPolicyDecisions.CanAccessPartition(
                request.ActorPartition,
                request.TargetPartition,
                MemoryOp.Propose,
                incognito: request.SessionIncognito,
                crossClientSessionRead: false,
                allowCrossProjectArchiveSearch: false))
        {
            return new MemoryWriteOutcome(false, 403, ErrorCode: ErrorAccessDenied,
                ErrorMessage: "目标记忆分区或项目作用域无提案权限（R-1）。");
        }

        var trimmed = (request.ProposedContent ?? string.Empty).Trim();
        if (!trimmed.Any(char.IsLetterOrDigit))
        {
            return new MemoryWriteOutcome(false, 400, ErrorCode: ErrorEmptyContent,
                ErrorMessage: "建议记住的正文不能为空（R-2）。");
        }

        if (request.CurrentTurnProposalCount >= MemoryPolicyDecisions.DefaultTurnProposalLimit)
        {
            return new MemoryWriteOutcome(false, 429, ErrorCode: ErrorTurnProposalLimit,
                ErrorMessage: $"单回合最多提交 {MemoryPolicyDecisions.DefaultTurnProposalLimit} 条「建议记住」（R-2）。");
        }

        var queueCount = await store.CountCandidatesAsync(request.TargetPartition, ct).ConfigureAwait(false);
        // R-2 §2 / A-8: Hard cap 50 per partition -> deterministically reject with CANDIDATE_QUEUE_FULL, NEVER evict older items.
        if (queueCount >= MemoryPolicyDecisions.DefaultPartitionCandidateQueueLimit ||
            !MemoryPolicyDecisions.CanProposeCandidate(
                request.SessionIncognito,
                request.AutoSaveEnabled,
                request.CurrentTurnProposalCount,
                MemoryPolicyDecisions.DefaultTurnProposalLimit,
                queueCount,
                MemoryPolicyDecisions.DefaultPartitionCandidateQueueLimit))
        {
            return new MemoryWriteOutcome(
                Succeeded: false,
                StatusCode: 409,
                ErrorCode: MemoryPolicyDecisions.ErrorCandidateQueueFull,
                ErrorMessage: $"待确认队列已达上限（{MemoryPolicyDecisions.DefaultPartitionCandidateQueueLimit} 条），请先清理待确认建议后再提交（R-2）。");
        }

        var now = clock.GetUtcNow();
        // R-2 §2 / R-3 §2 / A-8: Anchor relative dates at proposed_at_utc in explicit user timezone.
        var anchorMeta = MemoryTimeAnchorParser.Parse(trimmed, now, request.TimeZoneId);
        var sourceRefsJson = JsonSerializer.Serialize(new
        {
            sessionId = request.SessionId,
            sourceSeqs = request.SourceSeqs,
            sourceOriginKind = request.SourceOriginKind.ToString(),
            externalOriginWarning = request.SourceOriginKind is MemorySourceOriginKind.ToolOrExternal or MemorySourceOriginKind.Mixed
                ? MemoryPolicyDecisions.ExternalOriginWarningText
                : null
        }, CoreDigest.Json);

        var candidate = new MemoryCandidateRecord(
            CandidateId: $"cand_{Guid.NewGuid():N}",
            TenantId: request.TargetPartition.TenantId,
            ClientAppId: request.TargetPartition.ClientAppId,
            AccountId: request.TargetPartition.AccountId,
            ScopeKind: request.TargetPartition.ScopeKind,
            ScopeId: request.TargetPartition.NormalizedScopeId,
            Category: request.Category,
            Content: trimmed,
            Reason: (request.Reason ?? string.Empty).Trim(),
            SourceOriginKind: request.SourceOriginKind,
            SourceSessionId: request.SessionId,
            SourceRefsJson: sourceRefsJson,
            SensitivityLevel: request.SessionWatermark,
            TimeZoneId: anchorMeta.TimeZoneId,
            OriginAnchorsJson: anchorMeta.ToJson(),
            ProposedAtUtc: now);

        await store.CreateCandidateAsync(candidate, ct).ConfigureAwait(false);
        return new MemoryWriteOutcome(true, 201, Candidate: candidate);
    }

    public async Task<MemoryWriteOutcome> PromoteCandidateAsync(
        PromoteCandidateRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // R-2 §3: Model tools, background routines, and consolidators are unconditionally barred from promoting.
        if (!MemoryPolicyDecisions.CanPromoteCandidate(request.Actor, MemoryLifecycleStatus.PendingCandidate))
        {
            return new MemoryWriteOutcome(false, 403, ErrorCode: ErrorPromoteUserOnly,
                ErrorMessage: "仅允许用户显式确认将待确认建议转为正式记忆（R-2）。");
        }

        var candidate = await store.GetCandidateByIdAsync(request.CandidateId, ct).ConfigureAwait(false);
        if (candidate is null)
        {
            return new MemoryWriteOutcome(false, 404, ErrorCode: ErrorCandidateNotFound,
                ErrorMessage: "待确认建议不存在。");
        }

        var candPartition = candidate.ToPartition(request.ActorPartition.HostKind);
        if (!MemoryPolicyDecisions.CanAccessPartition(
                request.ActorPartition,
                candPartition,
                MemoryOp.Promote,
                incognito: false,
                crossClientSessionRead: false,
                allowCrossProjectArchiveSearch: false))
        {
            return new MemoryWriteOutcome(false, 404, ErrorCode: ErrorCandidateNotFound,
                ErrorMessage: "待确认建议不存在。");
        }

        var finalContent = request.EditedContent is not null
            ? request.EditedContent.Trim()
            : candidate.Content;

        if (!finalContent.Any(char.IsLetterOrDigit))
        {
            return new MemoryWriteOutcome(false, 400, ErrorCode: ErrorEmptyContent,
                ErrorMessage: "确认后的记忆正文不能为空。");
        }

        var now = clock.GetUtcNow();
        // R-3 §2 / A-8: Keep proposed_at_utc anchors unless the user edited the relative time phrase itself.
        string effectiveTz = candidate.TimeZoneId;
        string? effectiveAnchorsJson = candidate.OriginAnchorsJson;
        if (request.EditedContent is not null &&
            MemoryTimeAnchorParser.RelativePhrasesChanged(candidate.Content, finalContent))
        {
            var recomputed = MemoryTimeAnchorParser.Parse(finalContent, now, request.TimeZoneId ?? candidate.TimeZoneId);
            effectiveTz = recomputed.TimeZoneId;
            effectiveAnchorsJson = recomputed.ToJson();
        }

        // R-2 §3: Monotonic sensitivity floor on promotion: confirmed.level = max(requested ?? Public, candidate.level).
        var finalLevel = MemoryPolicyDecisions.PromotedSensitivityLevel(
            candidate.SensitivityLevel,
            request.RequestedSensitivityLevel ?? SensitivityLevel.Public);

        var promoted = new MemoryRecord(
            MemoryId: $"mem_{Guid.NewGuid():N}",
            TenantId: candidate.TenantId,
            ClientAppId: candidate.ClientAppId,
            AccountId: candidate.AccountId,
            ScopeKind: candidate.ScopeKind,
            ScopeId: candidate.ScopeId,
            Category: request.EditedCategory ?? candidate.Category,
            Content: finalContent,
            ContentSha256: MemoryContentDigest.ComputeSha256(finalContent),
            Pinned: request.Pinned ?? false,
            PinOrder: 0,
            SourceSessionId: candidate.SourceSessionId,
            SourceSeq: null,
            SensitivityLevel: finalLevel,
            AutoSaved: false,
            TimeZoneId: effectiveTz,
            OriginAnchorsJson: effectiveAnchorsJson,
            Status: MemoryLifecycleStatus.Active,
            SupersededBy: null,
            ConsolidationBatchId: null,
            ArchivedAtUtc: null,
            TokensText: MemoryTokenizer.BuildTokensText(finalContent),
            CreatedAtUtc: now,
            UpdatedAtUtc: now);

        var saved = await store.PromoteCandidateAtomicallyAsync(candidate.CandidateId, promoted, ct).ConfigureAwait(false);
        return new MemoryWriteOutcome(true, 200, Memory: saved);
    }

    public async Task<MemoryWriteOutcome> IgnoreCandidateAsync(
        MemoryPartition actorPartition,
        string candidateId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actorPartition);
        var candidate = await store.GetCandidateByIdAsync(candidateId, ct).ConfigureAwait(false);
        if (candidate is null)
            return new MemoryWriteOutcome(false, 404, ErrorCode: ErrorCandidateNotFound, ErrorMessage: "待确认建议不存在。");

        var candPartition = candidate.ToPartition(actorPartition.HostKind);
        if (!MemoryPolicyDecisions.CanAccessPartition(
                actorPartition,
                candPartition,
                MemoryOp.Promote,
                incognito: false,
                crossClientSessionRead: false,
                allowCrossProjectArchiveSearch: false))
        {
            return new MemoryWriteOutcome(false, 404, ErrorCode: ErrorCandidateNotFound, ErrorMessage: "待确认建议不存在。");
        }

        // R-2 §3 / A-8: Ignoring physically deletes the pending candidate.
        var deleted = await store.DeleteCandidatePermanentlyAsync(candidateId, ct).ConfigureAwait(false);
        return deleted
            ? new MemoryWriteOutcome(true, 200, Candidate: candidate)
            : new MemoryWriteOutcome(false, 404, ErrorCode: ErrorCandidateNotFound, ErrorMessage: "待确认建议不存在。");
    }

    public async Task<MemoryWriteOutcome> UndoOrDeleteMemoryAsync(
        MemoryPartition actorPartition,
        string memoryId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actorPartition);
        var existing = await store.GetMemoryByIdAsync(memoryId, ct).ConfigureAwait(false);
        if (existing is null)
            return new MemoryWriteOutcome(false, 404, ErrorCode: ErrorMemoryNotFound, ErrorMessage: "个人记忆不存在。");

        var memPartition = existing.ToPartition(actorPartition.HostKind);
        if (!MemoryPolicyDecisions.CanAccessPartition(
                actorPartition,
                memPartition,
                MemoryOp.Write,
                incognito: false,
                crossClientSessionRead: false,
                allowCrossProjectArchiveSearch: false))
        {
            return new MemoryWriteOutcome(false, 404, ErrorCode: ErrorMemoryNotFound, ErrorMessage: "个人记忆不存在。");
        }

        // R-7 §3 / S-9 / A-7: Active delete and one-click undo ALWAYS perform immediate physical deletion.
        var deleted = await store.DeleteMemoryPermanentlyAsync(memoryId, ct).ConfigureAwait(false);
        return deleted
            ? new MemoryWriteOutcome(true, 200, Memory: existing)
            : new MemoryWriteOutcome(false, 404, ErrorCode: ErrorMemoryNotFound, ErrorMessage: "个人记忆不存在。");
    }

    private static string CollapseWhitespace(string text, out List<int> map)
    {
        var sb = new StringBuilder(text.Length);
        map = new List<int>(text.Length);
        var pendingSpaceAt = -1;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 && pendingSpaceAt < 0)
                    pendingSpaceAt = i;
                continue;
            }

            if (pendingSpaceAt >= 0)
            {
                sb.Append(' ');
                map.Add(pendingSpaceAt);
                pendingSpaceAt = -1;
            }

            sb.Append(ch);
            map.Add(i);
        }

        return sb.ToString();
    }
}
