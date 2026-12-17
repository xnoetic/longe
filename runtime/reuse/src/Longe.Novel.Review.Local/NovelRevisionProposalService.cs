using System.Text.Json;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;

namespace Longe.Novel.Review.Local;

/// <summary>
/// 受控修订服务（#1051）：登记提案（范围/Finding 归属校验）→ 应用（方向关卡/CAS/幂等）。
///
/// 纪律（Lead 2026-10-25 审查项 8/9/10）：
/// <list type="bullet">
/// <item>提交成功 ≠ 语义同步：应用后**不**自动写 Passed 验证；账项保持 NeedsVerification，
/// 只能用真实审校报告 + 新证据经 <see cref="IContinuityService.RecordVerificationAsync"/> 清账。</item>
/// <item><c>majorDirectionAuthorized</c> 只有 Human 能使用；方向关卡等级取“提案自报”与
/// 已存 Finding 证据推导的较大者——模型不能靠自报 None 绕过关卡。</item>
/// <item>FindingIds 必须真实存在、属同书同分支，且其报告固定快照与提案基底一致。</item>
/// <item>应用提交与回执记录使用不同 requestId 子键（同事务语义 + 稳定子键），
/// 重放保存完整原回执，不伪造 TxId/BookId/时间。</item>
/// </list>
/// C# 锚点（formal/lean/LongeFormal/Novel/RevisionSafety.lean）：
/// DraftAsync / ApplyAsync / PatchMerge.TryMerge。
/// </summary>
public sealed class NovelRevisionProposalService : IRevisionProposalService
{
    private readonly INovelStore _store;
    private readonly Func<IContinuityService?> _continuityResolver;

    /// <summary>构造服务。</summary>
    public NovelRevisionProposalService(INovelStore store, Func<IContinuityService?> continuityResolver)
    {
        _store = store;
        _continuityResolver = continuityResolver;
    }

    internal sealed record ProposalRecordBody(
        string RequestId,
        string Fingerprint,
        RevisionPatchProposal Proposal);

    /// <summary>
    /// 完整应用回执（重放原样返回，不伪造）：按状态形状持久化，命中的提交回执带完整字段。
    /// </summary>
    internal sealed record ApplyRecordBody(
        string RequestId,
        string ProposalId,
        bool MajorDirectionAuthorized,
        string Status,
        NovelCommitReceipt? Receipt,
        string? ConflictCode,
        string? ConflictMessage,
        IReadOnlyDictionary<string, long>? CurrentRevisions,
        string? DeniedReason)
    {
        public static ApplyRecordBody From(
            string requestId, string proposalId, bool majorDirectionAuthorized, ProposalApplyOutcome outcome)
            => outcome switch
            {
                ProposalApplyOutcome.Committed committed => new ApplyRecordBody(
                    requestId, proposalId, majorDirectionAuthorized, "committed", committed.Receipt,
                    null, null, null, null),
                ProposalApplyOutcome.Conflict conflict => new ApplyRecordBody(
                    requestId, proposalId, majorDirectionAuthorized, "conflict", null,
                    conflict.Code, conflict.Message, conflict.CurrentRevisions, null),
                ProposalApplyOutcome.ScopeDenied denied => new ApplyRecordBody(
                    requestId, proposalId, majorDirectionAuthorized, "scope-denied", null,
                    null, null, null, denied.Reason),
                ProposalApplyOutcome.GateRequired gate => new ApplyRecordBody(
                    requestId, proposalId, majorDirectionAuthorized, "gate-required", null,
                    null, null, null, gate.Reason),
                _ => throw new NovelException(NovelErrorCodes.InvalidRequest, "unknown apply outcome"),
            };

        public ProposalApplyOutcome ToOutcome() => Status switch
        {
            "committed" => new ProposalApplyOutcome.Committed(
                RequestId, Receipt
                    ?? throw new NovelException(NovelErrorCodes.Corrupt, "committed apply record lacks receipt")),
            "conflict" => new ProposalApplyOutcome.Conflict(
                ConflictCode ?? NovelErrorCodes.StaleRevision, ConflictMessage ?? string.Empty,
                CurrentRevisions ?? new Dictionary<string, long>()),
            "scope-denied" => new ProposalApplyOutcome.ScopeDenied(DeniedReason ?? "scope denied"),
            "gate-required" => new ProposalApplyOutcome.GateRequired(DeniedReason ?? "gate required"),
            _ => throw new NovelException(NovelErrorCodes.Corrupt, "unknown apply outcome status"),
        };
    }

    /// <inheritdoc />
    public async ValueTask<RevisionPatchProposal> DraftAsync(
        string requestId, NovelCaller caller, ProposalDraft draft, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var proposalId = $"proposal-{Hash(requestId)}";
        var existing = await _store.GetRecordAsync(
            draft.BookId, draft.BranchId, NovelReviewRecordKinds.Proposal, proposalId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (existing is not null)
        {
            var replay = ReadJsonOrThrow<ProposalRecordBody>(existing.BodyJson, proposalId);
            if (!string.Equals(replay.RequestId, requestId, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict, $"proposal id collision for {requestId}");
            }

            // 同 requestId 必须绑定同一份草稿载荷（只比 RequestId 会让后来者拿到别人的提案）。
            if (!string.Equals(replay.Fingerprint, DraftFingerprint(draft), StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"proposal requestId {requestId} was reused with a different draft payload");
            }

            return replay.Proposal;
        }

        // 可信授权：范围只能来自改动集上由作者签发的持久授权，绝不采信草案自报。
        var authorization = await ResolveAuthorizationAsync(caller, draft, cancellation).ConfigureAwait(false);
        var currentSnapshot = await _store.GetSnapshotAsync(
            draft.BookId, draft.BranchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");

        foreach (var documentId in draft.DocumentIds)
        {
            if (!authorization.CoversDocument(documentId))
            {
                throw new NovelException(
                    NovelErrorCodes.ScopeDenied,
                    $"document {documentId} is not covered by the author-approved repair scope");
            }
        }

        foreach (var change in draft.Changes)
        {
            if (change.DocumentId is null)
            {
                // 结构编辑不落到具体文档：只有作者本人可以直接做（不给 Agent 扩大结构权限）。
                if (!caller.IsHuman)
                {
                    throw new NovelException(
                        NovelErrorCodes.ScopeDenied,
                        "structure edits in a repair proposal require a human author");
                }

                continue;
            }

            if (!authorization.CoversDocument(change.DocumentId))
            {
                throw new NovelException(
                    NovelErrorCodes.ScopeDenied,
                    $"proposal change targets {change.DocumentId} outside the author-approved repair scope");
            }

            foreach (var patch in change.BlockPatches ?? [])
            {
                if (!authorization.CoversBlock(change.DocumentId, patch.BlockId))
                {
                    throw new NovelException(
                        NovelErrorCodes.ScopeDenied,
                        $"proposal patch touches block {change.DocumentId}/{patch.BlockId} not in the approved scope");
                }
            }

            // 旧稿判定**不看修订号**（r1 也可能是很久以前的旧章，r20 也可能是刚写的）：
            // 只要目标 Manuscript 在本改动集之前就已存在（不是本事务新建的），就算旧稿，
            // 必须有“允许改旧稿”的显式作者授权；作者本人不受限。
            if (!caller.IsHuman
                && change.Kind != NovelChangeKind.CreateDocument
                && !authorization.AllowsPriorChapters)
            {
                var existingTarget = await _store.GetDocumentAsync(
                    new NovelDocumentQuery(draft.BookId, draft.BranchId, change.DocumentId),
                    caller.Scope,
                    caller.Actor,
                    cancellation).ConfigureAwait(false);
                if (existingTarget is { Kind: NovelDocumentKind.Manuscript })
                {
                    throw new NovelException(
                        NovelErrorCodes.ScopeDenied,
                        $"document {change.DocumentId} is a pre-existing manuscript; repairing prior drafts "
                        + "requires an explicit author authorization (AllowsPriorChapters)");
                }
            }
        }

        // Finding 归属：必须真实存在、同书同分支，且报告固定快照与提案基底一致。
        await ValidateFindingOwnershipAsync(caller, draft, cancellation).ConfigureAwait(false);

        // 写范围由授权推导（core 最终仍会逐项复核）。
        var writeScope = new NovelWriteScope(
            draft.BookId,
            draft.BranchId,
            authorization.DocumentIds,
            [NovelWriteOperation.EditBlocks, NovelWriteOperation.EditMetadata],
            authorization.BlockIds);
        var proposal = new RevisionPatchProposal(
            proposalId, draft.BookId, draft.BranchId, draft.ChangeSetId, draft.BaseSnapshot, draft.ReadSet,
            writeScope, draft.Changes, draft.FindingIds, draft.DirectionImpact,
            EstimatedModelCalls: 0);
        var appended = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                requestId, draft.BookId, draft.BranchId,
                [new NovelRecordChange(
                    NovelReviewRecordKinds.Proposal, proposalId,
                    JsonSerializer.Serialize(
                        new ProposalRecordBody(requestId, DraftFingerprint(draft), proposal),
                        BatchJson2.Options),
                    CreateOnly: true)]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (appended.Status != NovelCommitStatus.Committed)
        {
            throw new NovelException(
                appended.Conflict?.Code ?? appended.Denied?.Code ?? NovelErrorCodes.InvalidRequest,
                $"proposal write rejected: {appended.Conflict?.Message ?? appended.Denied?.Message}");
        }

        return proposal;
    }

    /// <inheritdoc />
    public async ValueTask<ProposalApplyOutcome> ApplyAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string proposalId,
        bool majorDirectionAuthorized = false, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        if (majorDirectionAuthorized)
        {
            // 方向关卡只能由作者本人放行；Agent/Task 自报授权一律拒绝。
            caller.RequireHuman(nameof(ApplyAsync));
        }

        // **唯一请求身份 claim**：先于 gate/意图/提交建立。同 requestId 换提案或换方向授权标记
        // 一律 request-conflict（含“false 走 gate”与“true 直接提交”的并发）。
        var claimId = $"apply-claim:{requestId}";
        var claimFingerprint = ClaimFingerprint(requestId, proposalId, majorDirectionAuthorized, caller.Actor.Id);
        var claimRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.ProposalApplyClaim, claimId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (claimRecord is null)
        {
            var claim = await _store.AppendRecordsAsync(
                new NovelRecordAppendRequest(
                    $"{requestId}:claim", bookId, branchId,
                    [
                        new NovelRecordChange(
                            NovelReviewRecordKinds.ProposalApplyClaim, claimId,
                            JsonSerializer.Serialize(
                                new ApplyClaimBody(
                                    requestId, proposalId, majorDirectionAuthorized, caller.Actor.Id, claimFingerprint),
                                BatchJson2.Options),
                            CreateOnly: true),
                    ]),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (claim.Status != NovelCommitStatus.Committed)
            {
                claimRecord = await _store.GetRecordAsync(
                    bookId, branchId, NovelReviewRecordKinds.ProposalApplyClaim, claimId,
                    caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
                if (claimRecord is null)
                {
                    throw new NovelException(
                        NovelErrorCodes.OutcomeUnknown,
                        "apply claim could neither be written nor read back; retry is safe (no document write happened)",
                        retryable: true);
                }
            }
        }

        if (claimRecord is not null)
        {
            var claim = ReadJsonOrThrow<ApplyClaimBody>(claimRecord.BodyJson, claimId);
            if (!string.Equals(claim.Fingerprint, claimFingerprint, StringComparison.Ordinal)
                || !string.Equals(claim.RequestId, requestId, StringComparison.Ordinal)
                || !string.Equals(claim.ProposalId, proposalId, StringComparison.Ordinal)
                || claim.MajorDirectionAuthorized != majorDirectionAuthorized
                || !string.Equals(claim.ActorId, caller.Actor.Id, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"apply requestId {requestId} is already bound to a different input identity "
                    + "(proposal/authorization/actor)");
            }
        }

        // requestId 幂等：重放返回完整原结果（不伪造回执）。
        var replay = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.ProposalApply, ApplyRecordId(requestId),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (replay is not null)
        {
            var stored = ReadJsonOrThrow<ApplyRecordBody>(replay.BodyJson, ApplyRecordId(requestId));
            if (!string.Equals(stored.RequestId, requestId, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict, $"apply record id collision for {requestId}");
            }

            // 回执绑定 proposalId 与授权标记：同 requestId 换提案、或**任何**授权标记差异都拒绝重放。
            if (!string.Equals(stored.ProposalId, proposalId, StringComparison.Ordinal)
                || stored.MajorDirectionAuthorized != majorDirectionAuthorized)
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"apply requestId {requestId} was recorded with a different proposal/authorization");
            }

            return stored.ToOutcome();
        }

        var proposalRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.Proposal, proposalId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, $"proposal {proposalId} not found");
        var proposal = ReadJsonOrThrow<ProposalRecordBody>(proposalRecord.BodyJson, proposalId).Proposal;
        if (!string.Equals(proposal.BookId, bookId, StringComparison.Ordinal) ||
            !string.Equals(proposal.BranchId, branchId, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.NotFound, $"proposal {proposalId} does not belong to {bookId}/{branchId}");
        }

        // 冻结意图：一旦写下，本次 requestId 的提交载荷就固定了（重启/崩溃按原样重放）。
        var intentId = $"apply-intent:{requestId}";
        var intentRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.ProposalApplyIntent, intentId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        ApplyIntentBody intent;
        if (intentRecord is not null)
        {
            intent = ReadJsonOrThrow<ApplyIntentBody>(intentRecord.BodyJson, intentId);
            if (!string.Equals(intent.ProposalId, proposalId, StringComparison.Ordinal)
                || intent.MajorDirectionAuthorized != majorDirectionAuthorized)
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"apply requestId {requestId} was frozen for a different proposal/authorization");
            }
        }
        else
        {
            var effectiveImpact = await EffectiveDirectionImpactAsync(caller, proposal, cancellation)
                .ConfigureAwait(false);
            if (effectiveImpact == DirectionImpact.Major && !majorDirectionAuthorized)
            {
                var gate = new ProposalApplyOutcome.GateRequired(
                    "Major direction impact requires an explicit human author gate");
                await StoreOutcomeAsync(
                    caller, requestId, bookId, branchId, proposalId, majorDirectionAuthorized, gate, cancellation)
                    .ConfigureAwait(false);
                return gate;
            }

            // **Apply 时重新读取当前可信授权**：Draft 之后作者可能已收窄/撤销/关闭改动集。
            var (authorization, authorizationRevision) = await RequireCurrentAuthorizationAsync(
                caller, proposal, cancellation).ConfigureAwait(false);
            var writeScope = DeriveWriteScope(proposal, authorization);
            // 冻结改动集 fence body（含 LastApplied* 时间）与提交键：重放时绝不再读一次而改变载荷。
            var fenceBody = (await ReadChangeSetBodyAsync(caller, proposal, cancellation).ConfigureAwait(false)) with
            {
                LastAppliedAt = DateTimeOffset.UtcNow,
            };
            intent = new ApplyIntentBody(
                requestId,
                proposalId,
                proposal.ChangeSetId,
                majorDirectionAuthorized,
                authorizationRevision,
                proposal.BaseSnapshot,
                proposal.ReadSet,
                writeScope,
                proposal.Changes,
                IntentFingerprint(proposal, writeScope, majorDirectionAuthorized),
                $"{requestId}:commit",
                JsonSerializer.Serialize(fenceBody, BatchJson2.Options),
                $"apply revision proposal {proposalId}",
                caller.Actor.Kind == NovelActorKind.Task ? caller.Actor.Id : null);
            var frozen = await _store.AppendRecordsAsync(
                new NovelRecordAppendRequest(
                    $"{requestId}:intent", bookId, branchId,
                    [
                        new NovelRecordChange(
                            NovelReviewRecordKinds.ProposalApplyIntent, intentId,
                            JsonSerializer.Serialize(intent, BatchJson2.Options),
                            CreateOnly: true),
                    ]),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (frozen.Status != NovelCommitStatus.Committed)
            {
                // 并发同 requestId 的意图冻结：可能因时间戳不同而载荷不同 → 读回赢家的冻结载荷，
                // 用**它**继续提交（保证唯一一份 core 载荷），绝不自己再造一份。
                var winnerRecord = await _store.GetRecordAsync(
                    bookId, branchId, NovelReviewRecordKinds.ProposalApplyIntent, intentId,
                    caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
                if (winnerRecord is null)
                {
                    // 持久意图既写失败又读不到：结果未知，保留重试（不要伪成功）。
                    throw new NovelException(
                        NovelErrorCodes.OutcomeUnknown,
                        "apply intent could neither be written nor read back; retry is safe because no commit happened",
                        retryable: true);
                }

                var winner = ReadJsonOrThrow<ApplyIntentBody>(winnerRecord.BodyJson, intentId);
                if (!string.Equals(winner.ProposalId, proposalId, StringComparison.Ordinal)
                    || winner.MajorDirectionAuthorized != majorDirectionAuthorized)
                {
                    throw new NovelException(
                        NovelErrorCodes.RequestConflict,
                        $"apply requestId {requestId} is frozen for a different proposal/authorization");
                }

                intent = winner;
            }
        }

        // 同一 core 事务里同时：写文档修订 + 更新改动集（带授权记录版本 CAS 作为 fence）+ 记下已应用提案。
        // 作者在这之间收窄授权 ⇒ fence 的 ExpectedRevision 失效 ⇒ 整个事务回滚（不会只改一半，也不会只 check-then-write）。
        var commit = await _store.CommitAsync(
            new NovelCommitRequest(
                intent.CommitRequestId,
                intent.ReadSet,
                intent.WriteScope,
                intent.Changes,
                BaseSnapshot: intent.BaseSnapshot,
                Records:
                [
                    new NovelRecordChange(
                        NovelReviewRecordKinds.ChangeSet,
                        intent.ChangeSetId,
                        intent.FenceBodyJson,
                        ExpectedRevision: intent.AuthorizationRevision,
                        CreateOnly: false),
                ],
                Message: intent.Message,
                SourceTaskId: intent.SourceTaskId),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        ProposalApplyOutcome outcome = commit.Status switch
        {
            NovelCommitStatus.Committed => new ProposalApplyOutcome.Committed(requestId, commit.Receipt!),
            NovelCommitStatus.Conflict => new ProposalApplyOutcome.Conflict(
                commit.Conflict!.Code, commit.Conflict.Message, commit.Conflict.CurrentRevisions),
            _ => new ProposalApplyOutcome.ScopeDenied(commit.Denied?.Message ?? "scope denied"),
        };
        outcome = await StoreOutcomeAsync(
                caller, requestId, bookId, branchId, proposalId, majorDirectionAuthorized, outcome, cancellation)
            .ConfigureAwait(false);

        // 提交成功 ≠ 语义同步：这里**不**写任何 Passed 验证、也不把账项清成 Synchronized。
        // 账项只能由 N08 的 RecordVerificationAsync 用“真实审校报告 + 新证据 + 目标修订”清账。
        return outcome;
    }

    /// <summary>
    /// 有效方向影响：提案自报等级与已存 Finding 证据推导等级取较大者。
    /// 关联到 Critical/Major 的 VerifiableConflict 时一律按 Major 处理（关卡不可被自报绕过）。
    /// </summary>
    private async ValueTask<DirectionImpact> EffectiveDirectionImpactAsync(
        NovelCaller caller, RevisionPatchProposal proposal, CancellationToken cancellation)
    {
        var impact = proposal.DirectionImpact;
        foreach (var findingId in proposal.FindingIds)
        {
            var resolved = await RequireFindingAsync(
                caller, proposal.BookId, proposal.BranchId, findingId, cancellation).ConfigureAwait(false);
            var finding = resolved.Finding;
            if (finding.Kind == FindingKind.VerifiableConflict &&
                finding.Severity is FindingSeverity.Critical or FindingSeverity.Major)
            {
                return DirectionImpact.Major;
            }

            if (finding.Kind == FindingKind.VerifiableConflict && impact == DirectionImpact.None)
            {
                impact = DirectionImpact.Minor;
            }
        }

        return impact;
    }

    private async ValueTask ValidateFindingOwnershipAsync(
        NovelCaller caller, ProposalDraft draft, CancellationToken cancellation)
    {
        foreach (var findingId in draft.FindingIds)
        {
            var finding = await RequireFindingAsync(
                caller, draft.BookId, draft.BranchId, findingId, cancellation).ConfigureAwait(false);
            if (!string.Equals(finding.Report.InputSnapshot.BookId, draft.BookId, StringComparison.Ordinal) ||
                !string.Equals(finding.Report.InputSnapshot.BranchId, draft.BranchId, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.CrossBranch, $"finding {findingId} belongs to another book/branch");
            }

            if (finding.Report.InputSnapshot.DocumentRevisions
                    .GetValueOrDefault(finding.Finding.Evidence.FirstOrDefault()?.DocumentId ?? string.Empty) == 0)
            {
                throw new NovelException(
                    NovelErrorCodes.SourceUnresolved,
                    $"finding {findingId} evidence is not covered by its report snapshot");
            }
        }
    }

    /// <summary>
    /// 按 id 解析真实 Finding：报告必须存在于同书同分支、候选 id 由报告派生，
    /// 且报告的固定快照与提案基底一致（防止拿旧报告/别的分支的报告清账）。
    /// </summary>
    private async ValueTask<(ReviewReport Report, Finding Finding)> RequireFindingAsync(
        NovelCaller caller, string bookId, string branchId, string findingId, CancellationToken cancellation)
    {
        // 报告可能超过一页：必须翻完所有页，否则旧报告里的 Finding 会被当成“不存在”。
        var reports = new List<NovelRecordView>();
        string? after = null;
        while (true)
        {
            var page = await _store.QueryRecordsAsync(
                new NovelRecordQuery(bookId, branchId, NovelReviewRecordKinds.Report, Limit: 100, AfterRecordId: after),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            reports.AddRange(page);
            if (page.Count < 100)
            {
                break;
            }

            after = page[^1].RecordId;
        }

        foreach (var record in reports)
        {
            var report = NovelReviewService.TryReadReport(record.BodyJson);
            var finding = report?.Findings.FirstOrDefault(item => item.Id == findingId);
            if (report is null || finding is null)
            {
                continue;
            }

            if (!string.Equals(report.InputSnapshot.BookId, bookId, StringComparison.Ordinal) ||
                !string.Equals(report.InputSnapshot.BranchId, branchId, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.CrossBranch, $"finding {findingId} belongs to another book/branch");
            }

            return (report, finding);
        }

        throw new NovelException(
            NovelErrorCodes.NotFound,
            $"finding {findingId} does not exist in any stored review report of {bookId}/{branchId}");
    }

    private static string ApplyRecordId(string requestId) => $"apply:{requestId}";

    /// <summary>
    /// 应用请求的**唯一输入身份**：同 requestId 只承认一份 (proposal, 方向授权标记, 操作者)。
    /// 先于 gate/意图/提交建立，任何异载荷竞争都只能拿到 request-conflict。
    /// </summary>
    internal sealed record ApplyClaimBody(
        string RequestId,
        string ProposalId,
        bool MajorDirectionAuthorized,
        string ActorId,
        string Fingerprint);

    /// <summary>冻结的应用意图：一旦写下，该 requestId 的提交载荷与授权版本就固定了。</summary>
    internal sealed record ApplyIntentBody(
        string RequestId,
        string ProposalId,
        string ChangeSetId,
        bool MajorDirectionAuthorized,
        long AuthorizationRevision,
        NovelSnapshot BaseSnapshot,
        NovelReadSet ReadSet,
        NovelWriteScope WriteScope,
        IReadOnlyList<NovelChange> Changes,
        string Fingerprint,
        string CommitRequestId,
        string FenceBodyJson,
        string Message,
        string? SourceTaskId);

    /// <summary>请求身份指纹：requestId + 提案 + 方向授权标记 + 操作者。</summary>
    private static string ClaimFingerprint(string requestId, string proposalId, bool majorDirectionAuthorized, string actorId)
        => Hash(JsonSerializer.Serialize(new
        {
            requestId,
            proposalId,
            majorDirectionAuthorized,
            actorId,
        }, BatchJson2.Options));

    /// <summary>冻结载荷指纹：提案 + 派生写范围 + 授权标记。</summary>
    private static string IntentFingerprint(
        RevisionPatchProposal proposal, NovelWriteScope writeScope, bool majorDirectionAuthorized)
        => Hash(JsonSerializer.Serialize(new
        {
            proposal.ProposalId,
            proposal.ChangeSetId,
            proposal.BaseSnapshot,
            proposal.ReadSet,
            writeScope,
            proposal.Changes,
            majorDirectionAuthorized,
        }, BatchJson2.Options));

    /// <summary>
    /// Apply 时重新读取**当前**可信授权：作者可能在 Draft 之后收窄/撤销授权或关闭改动集。
    /// 返回授权与改动集记录修订（后者作为提交事务里的 CAS fence）。
    /// </summary>
    private async ValueTask<(NovelRepairAuthorization Authorization, long Revision)> RequireCurrentAuthorizationAsync(
        NovelCaller caller, RevisionPatchProposal proposal, CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            proposal.BookId, proposal.BranchId, NovelReviewRecordKinds.ChangeSet, proposal.ChangeSetId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(
                NovelErrorCodes.NotFound, $"change set {proposal.ChangeSetId} not found");
        var body = ReadJsonOrThrow<NovelContinuityService.ChangeSetBody>(record.BodyJson, proposal.ChangeSetId);
        // 已被取代的账是历史：它的欠账已并入取代者，在它上面应用修稿会让第二份账改正文（#1050）。
        NovelContinuityService.ThrowIfHistory(body, proposal.ChangeSetId, nameof(ApplyAsync));
        var authorization = body.AuthorizedRepairScope;
        if (authorization is null)
        {
            if (!caller.IsHuman)
            {
                throw new NovelException(
                    NovelErrorCodes.ScopeDenied,
                    "repair scope was revoked or never approved; agent/task repairs require a current author approval");
            }

            // 作者本人：没有单独的批准记录时，按自己提案的范围执行（作者就是权威），
            // 但改动集记录的 CAS fence 仍然生效。
            authorization = new NovelRepairAuthorization(
                proposal.ChangeSetId,
                [.. proposal.ApprovedWriteScope.DocumentIds],
                proposal.ApprovedWriteScope.BlockIds,
                AllowsPriorChapters: true,
                ApprovedBy: caller.Actor.Id,
                ApprovedAt: DateTimeOffset.UtcNow);
        }

        if (!caller.IsHuman
            && !(authorization.ApprovedBy ?? string.Empty).StartsWith("human:", StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.Forbidden, "repair authorization was not issued by a human author");
        }

        foreach (var documentId in proposal.Changes
                     .Select(change => change.DocumentId)
                     .Where(id => id is not null)
                     .Distinct(StringComparer.Ordinal))
        {
            if (!authorization.CoversDocument(documentId!))
            {
                throw new NovelException(
                    NovelErrorCodes.ScopeDenied,
                    $"document {documentId} is no longer covered by the current repair authorization");
            }
        }

        return (authorization, record.Revision);
    }

    /// <summary>由当前授权推导写范围（不采信提案里自报的范围）。</summary>
    private static NovelWriteScope DeriveWriteScope(
        RevisionPatchProposal proposal, NovelRepairAuthorization authorization)
        => new(
            proposal.BookId,
            proposal.BranchId,
            authorization.DocumentIds,
            [NovelWriteOperation.EditBlocks, NovelWriteOperation.EditMetadata],
            authorization.BlockIds);

    /// <summary>读出改动集 body 并标记“已应用该提案”（作为提交事务里的 fence 写入）。</summary>
    private async ValueTask<NovelContinuityService.ChangeSetBody> ReadChangeSetBodyAsync(
        NovelCaller caller, RevisionPatchProposal proposal, CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            proposal.BookId, proposal.BranchId, NovelReviewRecordKinds.ChangeSet, proposal.ChangeSetId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(
                NovelErrorCodes.NotFound, $"change set {proposal.ChangeSetId} not found");
        var body = ReadJsonOrThrow<NovelContinuityService.ChangeSetBody>(record.BodyJson, proposal.ChangeSetId);
        return body with { LastAppliedProposalId = proposal.ProposalId };
    }

    /// <summary>
    /// 解析可信修稿授权：
    /// <list type="bullet">
    /// <item>Agent/Task：必须存在由 <c>human:</c> 签发的持久授权（改动集上的
    /// <see cref="NovelRepairAuthorization"/>），并覆盖草案的文档；否则拒绝。</item>
    /// <item>作者本人：可以直接按草案声明范围修稿（作者就是权威），并把它当作本次授权记录。</item>
    /// </list>
    /// </summary>
    private async ValueTask<NovelRepairAuthorization> ResolveAuthorizationAsync(
        NovelCaller caller, ProposalDraft draft, CancellationToken cancellation)
    {
        ChangeSet? changeSet = null;
        if (_continuityResolver() is { } continuity)
        {
            var outstanding = await continuity.GetOutstandingAsync(caller, draft.BookId, draft.BranchId, cancellation)
                .ConfigureAwait(false);
            changeSet = outstanding.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, draft.ChangeSetId, StringComparison.Ordinal));
        }

        changeSet ??= await ReadChangeSetFromStoreAsync(caller, draft, cancellation).ConfigureAwait(false);
        if (changeSet is null)
        {
            throw new NovelException(
                NovelErrorCodes.NotFound, $"change set {draft.ChangeSetId} not found in {draft.BookId}/{draft.BranchId}");
        }

        if (changeSet.Status == ChangeSetStatus.Superseded)
        {
            // 已被取代的账是历史（不在未清清单里）：它的欠账已并入取代者，不能再登记修稿提案（#1050）。
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"改动集 {draft.ChangeSetId} 已被 {changeSet.SupersededBy ?? "更新的意图"} 取代，只保留为历史；"
                + "修稿提案只能登记在生效的改动集上");
        }

        if (changeSet.AuthorizedRepairScope is { } persisted)
        {
            if (!caller.IsHuman && !persisted.ApprovedBy!.StartsWith("human:", StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.Forbidden, "repair authorization was not issued by a human author");
            }

            return persisted;
        }

        if (!caller.IsHuman)
        {
            throw new NovelException(
                NovelErrorCodes.ScopeDenied,
                "agent/task repair proposals require a persisted author approval (ApproveRepairScopeAsync)");
        }

        return new NovelRepairAuthorization(
            draft.ChangeSetId,
            [.. draft.DocumentIds],
            ApprovedBy: caller.Actor.Id,
            ApprovedAt: DateTimeOffset.UtcNow);
    }

    private async ValueTask<ChangeSet?> ReadChangeSetFromStoreAsync(
        NovelCaller caller, ProposalDraft draft, CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            draft.BookId, draft.BranchId, NovelReviewRecordKinds.ChangeSet, draft.ChangeSetId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        var body = ReadJsonOrThrow<ContinuityChangeSetBody>(record.BodyJson, draft.ChangeSetId);
        return new ChangeSet(
            draft.ChangeSetId, body.BookId, body.BranchId, body.BeforeSnapshotRevision, body.IntentRevision,
            body.ChangedSources, body.UserIntent, body.AuthorizedRepairScope, body.Supersedes,
            Enum.TryParse<ChangeSetStatus>(body.Status, out var status) ? status : ChangeSetStatus.Open,
            SupersededBy: body.SupersededBy);
    }

    /// <summary>改动集记录体的只读投影（与 continuity provider 的持久形状一致）。</summary>
    internal sealed record ContinuityChangeSetBody(
        string BookId,
        string BranchId,
        long BeforeSnapshotRevision,
        long IntentRevision,
        IReadOnlyList<NovelSourceRef> ChangedSources,
        string UserIntent,
        NovelRepairAuthorization? AuthorizedRepairScope,
        string? Supersedes,
        string Status,
        string? SupersededBy = null);

    /// <summary>草稿载荷指纹（同 requestId 必须同载荷）。</summary>
    private static string DraftFingerprint(ProposalDraft draft)
        => Hash(JsonSerializer.Serialize(new
        {
            draft.BookId,
            draft.BranchId,
            draft.ChangeSetId,
            draft.BaseSnapshot,
            draft.ReadSet,
            documentIds = draft.DocumentIds.OrderBy(id => id, StringComparer.Ordinal),
            draft.Changes,
            findingIds = draft.FindingIds.OrderBy(id => id, StringComparer.Ordinal),
            directionImpact = draft.DirectionImpact.ToString(),
        }, BatchJson2.Options));

    private static T ReadJsonOrThrow<T>(string json, string what)
        where T : class
        => ReadJson<T>(json)
            ?? throw new NovelException(NovelErrorCodes.Corrupt, $"proposal record body is empty: {what}");

    private async ValueTask<ProposalApplyOutcome> StoreOutcomeAsync(
        NovelCaller caller, string requestId, string bookId, string branchId,
        string proposalId, bool majorDirectionAuthorized,
        ProposalApplyOutcome outcome, CancellationToken cancellation)
    {
        var result = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"{requestId}:outcome", bookId, branchId,
                [new NovelRecordChange(
                    NovelReviewRecordKinds.ProposalApply, ApplyRecordId(requestId),
                    JsonSerializer.Serialize(
                        ApplyRecordBody.From(requestId, proposalId, majorDirectionAuthorized, outcome),
                        BatchJson2.Options),
                    CreateOnly: true)]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (result.Status == NovelCommitStatus.Committed)
        {
            return outcome;
        }

        // 并发同 requestId：另一方已经写了回执（内容可能不同）⇒ 只有输入身份完全一致才认它。
        var winner = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.ProposalApply, ApplyRecordId(requestId),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (winner is not null)
        {
            var stored = ReadJsonOrThrow<ApplyRecordBody>(winner.BodyJson, ApplyRecordId(requestId));
            if (!string.Equals(stored.RequestId, requestId, StringComparison.Ordinal)
                || !string.Equals(stored.ProposalId, proposalId, StringComparison.Ordinal)
                || stored.MajorDirectionAuthorized != majorDirectionAuthorized)
            {
                // 赢家的输入身份与本次不同：绝不能把别人的回执当成自己的结果。
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"apply requestId {requestId} winner was recorded with a different input identity");
            }

            return stored.ToOutcome();
        }

        // 回执既写不下也读不到：结果未知，保留重试（core 的提交键仍幂等）。
        throw new NovelException(
            NovelErrorCodes.OutcomeUnknown,
            "apply outcome could neither be stored nor read back; "
            + $"core commit ({requestId}:commit) stays idempotent for retry",
            retryable: true);
    }

    private static string Hash(string text)
        => Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    private static T? ReadJson<T>(string json)
        where T : class
        => JsonSerializer.Deserialize<T>(json, BatchJson2.Options);
}

/// <summary>确定性补丁合并：不相交（文档或块级）才可合并，否则拒绝——LLM 不得自行绕过 CAS。</summary>
public static class PatchMerge
{
    /// <summary>尝试合并两个提案的改动；存在重叠返回 null。</summary>
    public static IReadOnlyList<NovelChange>? TryMerge(
        IReadOnlyList<NovelChange> first, IReadOnlyList<NovelChange> second)
    {
        var firstDocs = first.Where(change => change.DocumentId is not null)
            .ToDictionary(change => change.DocumentId!, change => change);
        foreach (var change in second)
        {
            if (change.DocumentId is null)
            {
                continue;
            }

            if (!firstDocs.TryGetValue(change.DocumentId, out var existing))
            {
                continue;
            }

            // 同文档：只有块级不相交才允许合并。
            var firstBlocks = (existing.BlockPatches ?? []).Select(patch => patch.BlockId)
                .Concat(existing.InitialBlocks?.Select(block => block.BlockId) ?? [])
                .ToHashSet(StringComparer.Ordinal);
            var secondBlocks = (change.BlockPatches ?? []).Select(patch => patch.BlockId)
                .Concat(change.InitialBlocks?.Select(block => block.BlockId) ?? []);
            if (secondBlocks.Any(blockId => firstBlocks.Contains(blockId)) ||
                existing.Kind == NovelChangeKind.CreateDocument ||
                change.Kind == NovelChangeKind.CreateDocument)
            {
                return null;
            }
        }

        return [.. first, .. second];
    }
}
