using System.Text.Json;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Review;

namespace Longe.Novel.Review.Local;

/// <summary>
/// 连续性服务实现（#1050）：ChangeSet 聚合、影响扫描、验证/延期/豁免与失效。
/// 账本读写全部经 core 附属记录事务（scope/actor 传递）；不维护第二份事实副本。
///
/// 账项读改写纪律（#1050）：CAS 一律用**调用方读到该账项时**的记录修订（<c>RequireItemAsync</c> /
/// <c>ReadItemsWithRevisionAsync</c> 把修订带到写入点），写入前不重读；验证/豁免记录与账项更新同一事务原子提交，
/// 冲突时什么都不落盘；revalidate 遇到 StaleRevision 跳过（较新的写入者为准）。
///
/// 清账纪律（Lead 2026-10-25 审查项）：<see cref="ImpactState.Synchronized"/> 只凭“真实审校报告
/// + 非空证据 + 目标新修订 + 报告覆盖该文档且无未解决高影响发现”才成立；
/// 调用方自报 <c>Passed=true</c> 或空证据集一律不清账；豁免不等于验证，证据变化后失效。
///
/// C# 锚点（formal/lean/LongeFormal/Novel/ContinuityLedger.lean）：
/// RecordVerificationAsync / RevalidateAsync / WaiveAsync / TryCloseAsync；
/// 账项读改写的修订 CAS 见同文件 UpdateItemAsync / RequireItemAsync / ItemUpdateChange。
/// </summary>
public sealed class NovelContinuityService : IContinuityService
{
    private readonly INovelStore _store;
    private readonly Func<INovelGenerationModel?> _modelResolver;
    private readonly Func<NovelModelStatus> _statusProbe;

    /// <summary>构造服务。</summary>
    public NovelContinuityService(
        INovelStore store,
        Func<INovelGenerationModel?> modelResolver,
        Func<NovelModelStatus> statusProbe)
    {
        _store = store;
        _modelResolver = modelResolver;
        _statusProbe = statusProbe;
    }

    /// <inheritdoc />
    public NovelModelStatus ModelStatus => _statusProbe();

    internal sealed record ChangeSetBody(
        string BookId,
        string BranchId,
        long BeforeSnapshotRevision,
        long IntentRevision,
        IReadOnlyList<NovelSourceRef> ChangedSources,
        string UserIntent,
        NovelRepairAuthorization? AuthorizedRepairScope,
        string? Supersedes,
        string Status,
        string? LastAppliedProposalId = null,
        DateTimeOffset? LastAppliedAt = null,
        bool Analyzed = false,
        string? SupersededBy = null,
        IReadOnlyList<string>? SupersededChangeSetIds = null,
        bool AuthorEdit = false,
        IReadOnlyList<string>? RepairOf = null);

    internal sealed record ImpactItemBody(
        string ChangeSetId,
        string TargetDocumentId,
        IReadOnlyList<NovelSourceRef> EvidenceSources,
        string DependencyKind,
        long BaselineRevision,
        string State,
        string Reason,
        string? RepairProposalId,
        string? VerificationId);

    internal sealed record VerificationEnvelope(
        string Id,
        string ImpactItemId,
        string TargetDocumentId,
        long TargetRevisionVerified,
        IReadOnlyList<NovelDocumentRef> EvidenceRevisions,
        bool Passed,
        string? Detail,
        string? ReviewReportId);

    /// <summary>
    /// 账的稳定身份按**真实编辑事务**归一：同 book/branch/transactionId ⇒ 同一份 ChangeSet。
    /// 自动聚合与显式分析共用这个 id，因此“同一笔改动”只会有一份账；显式分析是把自动账升级，
    /// 而不是再建一份（#1050 步骤 1「按显式编辑事务聚合」）。
    /// </summary>
    internal static string ChangeSetIdForTransaction(string bookId, string branchId, string transactionId)
        => $"cs-{Hash($"tx\u001f{bookId}\u001f{branchId}\u001f{transactionId}")}";

    /// <inheritdoc />
    public async ValueTask<ChangeSet> AnalyzeImpactAsync(
        string requestId, NovelCaller caller, ImpactAnalysisRequest request,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var changeSetId = ChangeSetIdForTransaction(request.BookId, request.BranchId, request.TransactionId);
        var changedSources = ChangedSources(request);

        // 取代只归作者（#1050 步骤 3）：带 supersedes 的非人类请求一律拒绝，且必须在**任何写入之前**拒绝——
        // 否则 Agent 能借“取代”把旧账移出未清清单，绕过验证/修稿计划自行清账。
        var explicitSupersede = string.IsNullOrWhiteSpace(request.Supersedes) ? null : request.Supersedes!.Trim();
        if (explicitSupersede is not null)
        {
            caller.RequireHuman(nameof(AnalyzeImpactAsync));
        }

        // 请求身份 claim 必须**先于任何返回**核对：同 requestId 换载荷一律 request-conflict，
        // 模型不可用/账已存在/已分析过时同样如此（不能靠“账已存在”假装幂等）。
        var payload = CanonicalPayload(request, changedSources);
        var payloadHash = Hash(payload);
        var claimId = $"claim-{Hash(requestId)}";
        var nonce = Guid.NewGuid().ToString("N");
        var priorClaim = await ReadClaimAsync(caller, request, claimId, cancellation).ConfigureAwait(false);
        if (priorClaim is not null)
        {
            if (!string.Equals(priorClaim.PayloadHash, payloadHash, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"requestId '{requestId}' 已绑定不同的影响分析载荷");
            }

            if (string.Equals(priorClaim.Status, ClaimUnknown, StringComparison.Ordinal))
            {
                // 上一次分析已经发起过模型调用但结果没落盘：禁止自动重调。
                throw new NovelException(
                    NovelErrorCodes.OutcomeUnknown,
                    "上一次影响分析已发起模型调用但结果未知，禁止自动重调");
            }

            if (string.Equals(priorClaim.Status, ClaimDone, StringComparison.Ordinal)
                && priorClaim.ChangeSetId is { } doneChangeSet)
            {
                var replay = await _store.GetRecordAsync(
                    request.BookId, request.BranchId, NovelRecordKindsForChangeSet, doneChangeSet,
                    caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
                if (replay is not null)
                {
                    return Materialize(ReadJsonOrThrow<ChangeSetBody>(replay.BodyJson, doneChangeSet), doneChangeSet);
                }
            }

            throw new NovelException(
                NovelErrorCodes.Busy,
                "同一 requestId 的影响分析正在进行中（inflight claim 未释放）");
        }

        // 输入真实性：修订/内容哈希必须对得上存储，事务必须来自 core outbox，且完整 changes
        // 与 outbox 记录一致（任意新 tx 字符串不能凭空造第二份账）。
        await ValidateChangesAgainstStoreAsync(caller, request, cancellation).ConfigureAwait(false);
        var transaction = await LoadTransactionAsync(caller, request, cancellation).ConfigureAwait(false);
        ValidateTransactionMatch(transaction.Changes, request.Changes, request.TransactionId);
        // “谁改的、是不是修稿”以 core outbox 里已验证的事实为凭，不采信调用方自报：Agent 重新分析作者的提交
        // 仍然是作者的编辑（作者意图）；同一事务写了某份改动集的修稿 fence ⇒ 这笔改动是在执行那份账的修稿。
        var facts = new EditFacts(
            IsAuthorCommit(transaction.CommittedBy),
            RepairTargets(transaction.RepairedChangeSetIds, changeSetId));
        // 本请求的 claim 由下方 createOnly 建立，修订恒为 1（之后只有本请求自己会改它）。
        const long claimRevision = 1;

        var snapshot = await _store.GetSnapshotAsync(
            request.BookId, request.BranchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");

        // 该事务是否已有一份账（自动聚合或此前显式分析）？显式分析只升级它，不新建。
        var (existingChangeSet, existingBody) = await ReadChangeSetAsync(caller, request, changeSetId, cancellation)
            .ConfigureAwait(false);
        if (existingBody is not null)
        {
            // 同事务账的来源向量必须与本次请求一致（校验在**所有早返之前**）。
            ValidateSameTransactionSources(existingBody, changedSources, changeSetId);
        }

        // 已被新意图取代：迟到的扫描/分析结果只记历史——不重开欠账、不改动新改动集的账项。
        // 只把 claim 落成 Done（否则同 requestId 会永远停在 inflight/Busy），不写任何账项/状态。
        if (existingBody is not null && IsSuperseded(existingBody))
        {
            await CreateClaimDoneAsync(
                    caller, request, requestId, claimId, payloadHash, payload, nonce, changeSetId, cancellation)
                .ConfigureAwait(false);
            return Materialize(existingBody, changeSetId);
        }

        var existingItems = await ReadExistingItemsAsync(caller, request, changeSetId, existingChangeSet, cancellation)
            .ConfigureAwait(false);

        // 取代判定（作者显式声明 + 同源改动的成对规则）：只读改动集记录，不读账项——
        // 是否仍需写入决定“能不能幂等早返”，真正的取代记录与并入在写入点前按最新账本重建。
        var resolution = await ResolveSupersedeAsync(
            caller, request, changeSetId, changedSources, facts, explicitSupersede, existingBody, cancellation)
            .ConfigureAwait(false);
        if (resolution.Superseder is not null)
        {
            // 本次改动已被更新的同源意图取代（这笔分析落地晚于后来的改动）：结果只能是历史，不调用模型。
            // 账按确定性规则落成历史，它（以及它取代的旧账）未清的目标并入取代者，claim 在同一事务落 Done。
            return await WriteLedgerAsync(analyzed: false, scan: null, claimExists: false).ConfigureAwait(false);
        }

        var model = _modelResolver();
        var modelStatus = _statusProbe();
        var modelAvailable = model is not null && modelStatus.Available;

        // 已分析过的账：只有“存在可重扫的缺口 + 模型现在可用”才允许新一轮扫描（新 requestId 显式入口），
        // 否则幂等返回；绝不静默假装重扫完成。仍有取代要落地时**不能**早返（要按新意图重新分析并并入旧账）。
        var rescanCandidates = existingItems.Count(item => IsRescanCandidate(item.Item));
        var rescan = existingBody is { Analyzed: true } && modelAvailable && rescanCandidates > 0;
        if (existingBody is { Analyzed: true } && !rescan && resolution.Targets.Count == 0)
        {
            await CreateClaimDoneAsync(
                    caller, request, requestId, claimId, payloadHash, payload, nonce, changeSetId, cancellation)
                .ConfigureAwait(false);
            return Materialize(existingBody, changeSetId);
        }

        var semanticTargets = new Dictionary<string, (string Reason, NovelSourceRef Evidence)>(StringComparer.Ordinal);
        // 模型声称影响了某个真实文档、但引用定位不到块的文档：不能当成“查过没命中”。
        var unverifiableTargets = new HashSet<string>(StringComparer.Ordinal);
        string? semanticFailure = modelAvailable ? "semantic-scan-not-run" : "semantic-scan-unavailable";

        // 证据变化的旧 Synchronized/Waived 账项先失效（不与本次账合并）。
        await RevalidateAsync(caller, request.BookId, request.BranchId, cancellation).ConfigureAwait(false);

        var claimBody = new AnalysisClaimBody(requestId, payloadHash, payload, nonce, ClaimInflight, null, null);
        await AppendOrThrowAsync(
            caller, request.BookId, request.BranchId, $"claim:{requestId}",
            NovelReviewRecordKinds.AnalysisClaim, claimId,
            JsonSerializer.Serialize(claimBody, BatchJson2.Options), createOnly: true, cancellation)
            .ConfigureAwait(false);

        if (modelAvailable)
        {
            string? raw = null;
            IReadOnlyList<ExcerptBlock> excerpts = [];
            try
            {
                excerpts = await LoadExcerptsAsync(caller, request, snapshot, cancellation).ConfigureAwait(false);
                raw = await model!.GenerateAsync(BuildSemanticPrompt(request, snapshot, excerpts), cancellation)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 模型可能已经计费：claim 落到 unknown，后续一律不得自动重调。
                await UpdateClaimAsync(
                    caller, request, claimId, claimRevision,
                    claimBody with { Status = ClaimUnknown, Error = ex.Message }, cancellation)
                    .ConfigureAwait(false);
                throw new NovelException(
                    NovelErrorCodes.OutcomeUnknown,
                    $"影响分析模型调用结果未知（可能已计费），禁止自动重调：{ex.Message}");
            }

            var (citations, unverifiable) = ParseSemanticCitations(raw, request, snapshot, excerpts);
            unverifiableTargets.UnionWith(unverifiable);
            if (citations is not null)
            {
                semanticFailure = null;
                foreach (var citation in citations)
                {
                    semanticTargets[citation.DocumentId] = (citation.Reason, citation.Evidence);
                }
            }
            else
            {
                semanticFailure = "semantic-output-unparsed";
            }
        }

        return await WriteLedgerAsync(
                analyzed: true,
                scan: (semanticTargets, semanticFailure, unverifiableTargets),
                claimExists: true)
            .ConfigureAwait(false);

        // 写入点：取代 + 冲突 + 账项在**写入点前**按最新账本重建（模型可能跑了很久），与 ChangeSet/ImpactItem/claim
        // Done 一起在同一个 core 事务里提交：不会留半账，不会“账成功但 Done 写失败 ⇒ 同 requestId 永远 Busy”，
        // 更不会出现“旧改动集已转 Superseded 但未清目标没并进新账”的半成品。并发写入让 CAS 失效时按最新账本
        // 重建再写（有界次数；语义扫描结果留在内存里，绝不重调模型）。
        async ValueTask<ChangeSet> WriteLedgerAsync(
            bool analyzed,
            (Dictionary<string, (string Reason, NovelSourceRef Evidence)> Targets, string? Failure,
                IReadOnlySet<string> Unverifiable)? scan,
            bool claimExists)
        {
            for (var attempt = 1; ; attempt++)
            {
                if (attempt > 1)
                {
                    (existingChangeSet, existingBody) = await ReadChangeSetAsync(
                        caller, request, changeSetId, cancellation).ConfigureAwait(false);
                    if (existingBody is not null)
                    {
                        ValidateSameTransactionSources(existingBody, changedSources, changeSetId);
                        if (IsSuperseded(existingBody))
                        {
                            // 写入前本账已被取代：迟到结果只记历史，不重开欠账、不改动新改动集的账项。
                            if (claimExists)
                            {
                                await TryFinishClaimAsync(
                                    caller, request, requestId, claimId, payloadHash, payload, nonce,
                                    changeSetId, claimRevision, cancellation).ConfigureAwait(false);
                            }
                            else
                            {
                                await CreateClaimDoneAsync(
                                        caller, request, requestId, claimId, payloadHash, payload, nonce,
                                        changeSetId, cancellation)
                                    .ConfigureAwait(false);
                            }

                            return Materialize(existingBody, changeSetId);
                        }
                    }

                    existingItems = await ReadExistingItemsAsync(
                        caller, request, changeSetId, existingChangeSet, cancellation).ConfigureAwait(false);
                    resolution = await ResolveSupersedeAsync(
                            caller, request, changeSetId, changedSources, facts, explicitSupersede, existingBody,
                            cancellation)
                        .ConfigureAwait(false);
                }

                var draft = new ChangeSetBody(
                    request.BookId, request.BranchId, snapshot.Revision,
                    snapshot.IntentRevision?.Revision ?? 0,
                    changedSources, request.UserIntent,
                    // 授权只能来自既有账本（ApproveRepairScopeAsync 写入）——请求体永远不能改它。
                    existingBody?.AuthorizedRepairScope,
                    explicitSupersede ?? existingBody?.Supersedes,
                    existingBody?.Status ?? ChangeSetStatus.Open.ToString(),
                    existingBody?.LastAppliedProposalId,
                    existingBody?.LastAppliedAt,
                    Analyzed: analyzed || (existingBody?.Analyzed ?? false),
                    existingBody?.SupersededBy,
                    existingBody?.SupersededChangeSetIds,
                    facts.AuthorEdit,
                    facts.RepairOf);
                var items = existingItems;
                var plan = await PlanLedgerWriteAsync(
                        caller, request, changeSetId, snapshot, draft, existingChangeSet, resolution,
                        (conflictDocs, carried) => scan is { } semantic
                            ? PlanAnalyzedItems(
                                changeSetId, request, snapshot, changedSources, items,
                                semantic.Targets, semantic.Failure, semantic.Unverifiable, conflictDocs, carried)
                            : existingChangeSet is null
                                ? PlanDeterministicItems(
                                    changeSetId, request, snapshot, changedSources, conflictDocs, carried)
                                : PlanExistingItems(items),
                        cancellation)
                    .ConfigureAwait(false);
                var done = JsonSerializer.Serialize(
                    new AnalysisClaimBody(requestId, payloadHash, payload, nonce, ClaimDone, changeSetId, null),
                    BatchJson2.Options);
                plan.Records.Add(claimExists
                    ? new NovelRecordChange(
                        NovelReviewRecordKinds.AnalysisClaim, claimId, done,
                        ExpectedRevision: claimRevision, CreateOnly: false)
                    : new NovelRecordChange(NovelReviewRecordKinds.AnalysisClaim, claimId, done, CreateOnly: true));

                try
                {
                    await AppendManyOrThrowAsync(
                        caller, request.BookId, request.BranchId,
                        AttemptRequestId($"impact:{requestId}:{changeSetId}", attempt), plan.Records, cancellation)
                        .ConfigureAwait(false);
                }
                catch (NovelException failure) when (IsWriteRace(failure))
                {
                    if (attempt < MaxLedgerWriteAttempts)
                    {
                        continue;
                    }

                    if (claimExists)
                    {
                        // 重建仍赶不上并发写入：模型已调用、结果没落盘——claim 记 unknown（不得自动重调），
                        // 不让同 requestId 永远停在 inflight/Busy。
                        await TryMarkClaimUnknownAsync(
                                caller, request, requestId, claimId, payloadHash, payload, nonce, claimRevision,
                                failure.Message, cancellation)
                            .ConfigureAwait(false);
                    }

                    throw;
                }

                await TryCloseAsync(caller, request.BookId, request.BranchId, plan.LiveChangeSetId, cancellation)
                    .ConfigureAwait(false);
                return Materialize(plan.Body, changeSetId);
            }
        }
    }

    /// <summary>同源冲突标记的原因前缀：<c>conflict-source:&lt;documentId&gt;</c>（解除时据此还原）。</summary>
    private const string ConflictReasonPrefix = "conflict-source:";

    private static bool IsSuperseded(ChangeSetBody? body)
        => body is not null
            && string.Equals(body.Status, nameof(ChangeSetStatus.Superseded), StringComparison.Ordinal);

    private static bool IsOpen(ChangeSetBody body)
        => string.Equals(body.Status, nameof(ChangeSetStatus.Open), StringComparison.Ordinal);

    /// <summary>账项是否带“同源冲突”标记（只有本服务写这种原因前缀）。</summary>
    private static bool IsConflictMarked(ImpactItem item)
        => item.State == ImpactState.Conflict
            && item.Reason.StartsWith(ConflictReasonPrefix, StringComparison.Ordinal);

    /// <summary>
    /// core outbox 里该事务的已验证提交者是否**全部**是人类作者。
    /// 取代只归作者，而“谁改的”以 core 记录的提交者为凭，不采信调用方自报。
    /// </summary>
    private static bool IsAuthorCommit(IReadOnlyList<string> committers)
        => committers.Count > 0
            && committers.All(committer => committer.StartsWith("human:", StringComparison.Ordinal));

    private static IReadOnlyList<string> MergeIds(IReadOnlyList<string>? first, IReadOnlyList<string> second)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<string>();
        foreach (var id in (first ?? []).Concat(second))
        {
            if (seen.Add(id))
            {
                merged.Add(id);
            }
        }

        return merged;
    }

    /// <summary>账项引用的冲突来源文档（目标本身就是冲突来源时优先），没有则 null。</summary>
    private static string? FirstReferenced(
        IReadOnlySet<string> documents, string targetDocumentId, IReadOnlyList<NovelSourceRef> evidence)
        => documents.Contains(targetDocumentId)
            ? targetDocumentId
            : evidence.Select(source => source.DocumentId)
                .Where(documents.Contains)
                .OrderBy(id => id, StringComparer.Ordinal)
                .FirstOrDefault();

    /// <summary>
    /// 账项引用到的冲突来源文档（没有则 null）。**未扫描的语义占位账项不算引用**：它的“证据”只是
    /// 本次改动的来源集合，不是真读过该来源得出的依赖，据它把整张账都标成冲突没有意义。
    /// 目标文档本身就是冲突来源时一律算引用。
    /// </summary>
    private static string? ConflictDocumentFor(
        IReadOnlySet<string>? documents, string targetDocumentId,
        IReadOnlyList<NovelSourceRef> evidence, ImpactState state)
    {
        if (documents is not { Count: > 0 })
        {
            return null;
        }

        if (documents.Contains(targetDocumentId))
        {
            return targetDocumentId;
        }

        return state == ImpactState.Unscanned
            ? null
            : FirstReferenced(documents, targetDocumentId, evidence);
    }

    /// <summary>引用同源冲突来源的账项标为 <see cref="ImpactState.Conflict"/>（写入点与读取点用同一规则）。</summary>
    private static ImpactItemBody MarkConflict(ImpactItemBody itemBody, IReadOnlySet<string>? documents)
    {
        var document = ConflictDocumentFor(
            documents,
            itemBody.TargetDocumentId,
            itemBody.EvidenceSources,
            Enum.TryParse<ImpactState>(itemBody.State, out var state) ? state : ImpactState.Unscanned);
        return document is null
            ? itemBody
            : itemBody with
            {
                State = nameof(ImpactState.Conflict),
                Reason = $"{ConflictReasonPrefix}{document}",
            };
    }

    private static HashSet<string> DocumentIds(ChangeSetBody body)
        => [.. body.ChangedSources.Select(source => source.DocumentId)];

    private static bool HasSupersedeRelation(
        ChangeSetBody left, ChangeSetBody right, string leftId, string rightId)
        => (left.SupersededChangeSetIds?.Contains(rightId, StringComparer.Ordinal) ?? false)
            || (right.SupersededChangeSetIds?.Contains(leftId, StringComparer.Ordinal) ?? false)
            || string.Equals(left.SupersededBy, rightId, StringComparison.Ordinal)
            || string.Equals(right.SupersededBy, leftId, StringComparison.Ordinal);

    /// <summary>
    /// 修稿关系：一方的事务是在执行另一方已批准的修稿（core outbox 里同一事务写了那份账的修稿 fence）。
    /// 修稿是那份账自己的执行，不是新意图：两者之间既不自动取代，也不构成同源冲突。
    /// </summary>
    private static bool HasRepairRelation(
        ChangeSetBody left, ChangeSetBody right, string leftId, string rightId)
        => (left.RepairOf?.Contains(rightId, StringComparer.Ordinal) ?? false)
            || (right.RepairOf?.Contains(leftId, StringComparer.Ordinal) ?? false);

    /// <summary>一笔编辑的已验证事实：提交者是否全是作者；它在执行哪些改动集已批准的修稿。</summary>
    private sealed record EditFacts(bool AuthorEdit, IReadOnlyList<string> RepairOf);

    /// <summary>修稿目标去重并排除自己（同一事务的账不可能是自己的修稿对象）。</summary>
    private static IReadOnlyList<string> RepairTargets(IReadOnlyList<string> repaired, string changeSetId)
        => [.. repaired
            .Where(id => !string.Equals(id, changeSetId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)];

    /// <summary>两份改动集在共同来源文档上的先后。</summary>
    private enum SourceOrder
    {
        /// <summary>没有共同来源文档：互不相干。</summary>
        Disjoint,

        /// <summary>本方在每个共同来源上都更新。</summary>
        Newer,

        /// <summary>本方在每个共同来源上都更旧。</summary>
        Older,

        /// <summary>各有新旧（交叉修改同一组来源）：谁也不能自动取代谁。</summary>
        Mixed,
    }

    /// <summary>按共同来源文档的修订比较两份改动集（修订由 core 单调分配，与哪次分析先落地无关）。</summary>
    private static SourceOrder CompareSources(
        IReadOnlyList<NovelSourceRef> mine, IReadOnlyList<NovelSourceRef> theirs)
    {
        var left = LatestRevisions(mine);
        var right = LatestRevisions(theirs);
        var shared = left.Keys.Where(right.ContainsKey).ToList();
        if (shared.Count == 0)
        {
            return SourceOrder.Disjoint;
        }

        if (shared.All(id => left[id] > right[id]))
        {
            return SourceOrder.Newer;
        }

        return shared.All(id => left[id] < right[id]) ? SourceOrder.Older : SourceOrder.Mixed;
    }

    private static Dictionary<string, long> LatestRevisions(IReadOnlyList<NovelSourceRef> sources)
        => sources
            .GroupBy(source => source.DocumentId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Max(source => source.Revision), StringComparer.Ordinal);

    /// <summary>
    /// 自动取代的成对规则：同源上**更新**的一方取代更旧的一方，当且仅当新方是作者编辑，或两方都不是作者编辑
    /// （非作者的连续编辑合并成最新那份账，不需要作者逐次裁决）。非作者的更新编辑**永远不会**自动取代作者的
    /// 意图——那是同源冲突，只能由作者裁决。
    /// </summary>
    private static bool AutoSupersedes(bool newerIsAuthor, bool olderIsAuthor)
        => newerIsAuthor || !olderIsAuthor;

    /// <summary>一个与本次改动有取代关系的改动集（记录修订用于 CAS）。</summary>
    private sealed record SupersedeTarget(string Id, ChangeSetBody Body, long Revision);

    /// <summary>取代判定：本次改动取代哪些旧改动集；本次改动本身是否已被更新的同源意图取代。</summary>
    private sealed record SupersedeResolution(IReadOnlyList<SupersedeTarget> Targets, SupersedeTarget? Superseder);

    /// <summary>
    /// 取代判定（顺序无关）：作者显式声明的那一个 + 与本次改动共享来源文档的每份未取代改动集（含已关闭的）按成对规则
    /// （<see cref="CompareSources"/> + <see cref="AutoSupersedes"/>）定方向——本方更新则取代对方，对方更新则本方一建账
    /// 就被对方取代。修稿关系的一对不参与。规则只看来源修订与已验证的提交者，不看哪次分析先落地，
    /// 所以同一段历史无论按什么顺序分析，得到的取代与冲突结论都相同（不按“最后一次 LLM 返回时间”决定）。
    /// 只读改动集记录，不读账项；真正的取代与并入在写入点前由 <see cref="PlanLedgerWriteAsync"/> 按最新账本重建。
    /// </summary>
    private async ValueTask<SupersedeResolution> ResolveSupersedeAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string changeSetId,
        IReadOnlyList<NovelSourceRef> changedSources, EditFacts facts, string? explicitSupersede,
        ChangeSetBody? existingBody, CancellationToken cancellation)
    {
        var targets = new Dictionary<string, SupersedeTarget>(StringComparer.Ordinal);
        if (explicitSupersede is { } explicitId)
        {
            if (string.Equals(explicitId, changeSetId, StringComparison.Ordinal))
            {
                throw new NovelException(NovelErrorCodes.InvalidRequest, "改动集不能取代自己");
            }

            var record = await _store.GetRecordAsync(
                request.BookId, request.BranchId, NovelReviewRecordKinds.ChangeSet, explicitId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
                ?? throw new NovelException(
                    NovelErrorCodes.NotFound, $"superseded change set {explicitId} not found");
            var body = ReadJsonOrThrow<ChangeSetBody>(record.BodyJson, explicitId);
            var alreadyApplied = string.Equals(body.SupersededBy, changeSetId, StringComparison.Ordinal)
                || (existingBody?.SupersededChangeSetIds ?? []).Contains(explicitId, StringComparer.Ordinal);
            if (!alreadyApplied)
            {
                // 只有仍未清的旧意图可以被显式取代：已关闭/已被别的意图取代的账不能被静默改写。
                if (!IsOpen(body))
                {
                    throw new NovelException(
                        NovelProductionErrorCodes.InvalidState,
                        $"change set {explicitId} is {body.Status}; only an open change set can be superseded");
                }

                targets[explicitId] = new SupersedeTarget(explicitId, body, record.Revision);
            }
        }

        SupersedeTarget? superseder = null;
        foreach (var record in await QueryKindAsync(
            caller, request.BookId, request.BranchId, NovelReviewRecordKinds.ChangeSet, cancellation)
            .ConfigureAwait(false))
        {
            if (string.Equals(record.RecordId, changeSetId, StringComparison.Ordinal)
                || targets.ContainsKey(record.RecordId))
            {
                continue;
            }

            var body = ReadJsonOrThrow<ChangeSetBody>(record.BodyJson, record.RecordId);
            if (IsSuperseded(body)
                || facts.RepairOf.Contains(record.RecordId, StringComparer.Ordinal)
                || (body.RepairOf?.Contains(changeSetId, StringComparer.Ordinal) ?? false)
                || (existingBody?.SupersededChangeSetIds?.Contains(record.RecordId, StringComparer.Ordinal) ?? false))
            {
                continue;
            }

            switch (CompareSources(changedSources, body.ChangedSources))
            {
                case SourceOrder.Newer when AutoSupersedes(facts.AuthorEdit, body.AuthorEdit):
                    targets[record.RecordId] = new SupersedeTarget(record.RecordId, body, record.Revision);
                    break;
                case SourceOrder.Older when AutoSupersedes(body.AuthorEdit, facts.AuthorEdit):
                    // 多份更新的意图都能取代本次改动时取 id 最小的那份（确定性）；本次改动转为历史后，
                    // 与其余几份也就不再构成冲突。
                    if (superseder is null || string.CompareOrdinal(record.RecordId, superseder.Id) < 0)
                    {
                        superseder = new SupersedeTarget(record.RecordId, body, record.Revision);
                    }

                    break;
            }
        }

        return new SupersedeResolution(
            [.. targets.Values.OrderBy(target => target.Id, StringComparer.Ordinal)], superseder);
    }

    /// <summary>
    /// 取代落地：旧改动集转 <see cref="ChangeSetStatus.Superseded"/>（历史保留），
    /// 其中未清（非 Synchronized、非 Waived）的目标并入新账——“取代不丢账”。
    /// </summary>
    private sealed record SupersedePlan(
        IReadOnlyList<NovelRecordChange> Changes,
        IReadOnlyList<(string Id, ChangeSetBody Body)> SupersededBodies,
        IReadOnlyList<string> SupersededIds,
        IReadOnlyList<ImpactItem> CarryOver);

    private async ValueTask<SupersedePlan> BuildSupersedeAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string changeSetId,
        IReadOnlyList<SupersedeTarget> targets, CancellationToken cancellation)
    {
        if (targets.Count == 0)
        {
            return new SupersedePlan([], [], [], []);
        }

        var items = await QueryKindAsync(
            caller, request.BookId, request.BranchId, NovelReviewRecordKinds.ImpactItem, cancellation)
            .ConfigureAwait(false);
        var changes = new List<NovelRecordChange>();
        var supersededBodies = new List<(string Id, ChangeSetBody Body)>();
        var supersededIds = new List<string>();
        var carryOver = new List<ImpactItem>();
        foreach (var target in targets)
        {
            // 读到写入之间可能已被别人取代：按写入点前的最新记录判定。已被取代的那份，欠账已经并入它的取代者。
            var record = await _store.GetRecordAsync(
                request.BookId, request.BranchId, NovelReviewRecordKinds.ChangeSet, target.Id,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (record is null)
            {
                continue;
            }

            var body = ReadJsonOrThrow<ChangeSetBody>(record.BodyJson, target.Id);
            if (IsSuperseded(body))
            {
                continue;
            }

            var updated = body with
            {
                Status = nameof(ChangeSetStatus.Superseded),
                SupersededBy = changeSetId,
            };
            changes.Add(new NovelRecordChange(
                NovelReviewRecordKinds.ChangeSet, target.Id,
                JsonSerializer.Serialize(updated, BatchJson2.Options),
                ExpectedRevision: record.Revision, CreateOnly: false));
            supersededBodies.Add((target.Id, updated));
            supersededIds.Add(target.Id);

            carryOver.AddRange(items
                .Select(entry => MaterializeItem(
                    ReadJsonOrThrow<ImpactItemBody>(entry.BodyJson, entry.RecordId), entry.RecordId))
                .Where(item => string.Equals(item.ChangeSetId, target.Id, StringComparison.Ordinal)
                    && item.State is not (ImpactState.Synchronized or ImpactState.Waived)));
        }

        return new SupersedePlan(changes, supersededBodies, supersededIds, carryOver);
    }

    /// <summary>取代并入的原因前缀：被取代账里的未清目标带过来时记明来自哪条账。</summary>
    private const string CarryOverReasonPrefix = "superseded-carryover:";

    /// <summary>
    /// 被取代账里**已确认**的未清目标（按目标文档去重，同一文档只并入一次）。
    /// </summary>
    /// <remarks>
    /// 只并“旧账已经认定这条欠账”的目标：<see cref="ImpactState.Unscanned"/> 是“还没分析过”的占位，
    /// 不是欠账——把占位当欠账带过来会把“未扫描”升格成“待修”，凭空造出精确度。
    /// <see cref="ImpactState.Synchronized"/>/<see cref="ImpactState.Waived"/> 已由作者决策，不并。
    /// </remarks>
    private static Dictionary<string, ImpactItem> CarriedTargets(IReadOnlyList<ImpactItem> carryOver)
    {
        var carried = new Dictionary<string, ImpactItem>(StringComparer.Ordinal);
        foreach (var item in carryOver)
        {
            if (item.State is ImpactState.Synchronized or ImpactState.Waived or ImpactState.Unscanned)
            {
                continue;
            }

            carried.TryAdd(item.TargetDocumentId, item);
        }

        return carried;
    }

    /// <summary>
    /// 旧意图已确认的目标写成新账的账项：保留它的证据与状态，基线换成新账的版本，原因记明来自哪条被取代账。
    /// 取代因此既不丢欠账（待修目标留待复核，仍在修稿计划里），也不把“未覆盖”夸大成“必须改”。
    /// </summary>
    private static ImpactItemBody CarriedBody(
        string changeSetId, string documentId, long baselineRevision, ImpactItem carried)
        => new(
            changeSetId,
            documentId,
            carried.EvidenceSources,
            carried.DependencyKind.ToString(),
            baselineRevision,
            (carried.State switch
            {
                // 冲突随取代关系一起消解：债务回到“待修”，不再挂着已经不存在的那场冲突。
                ImpactState.Conflict => ImpactState.NeedsEdit,
                // PatchReady 的含义是“已登记提案”，提案留在旧账里，新账只能记待修。
                ImpactState.PatchReady => ImpactState.NeedsEdit,
                var state => state,
            }).ToString(),
            $"{CarryOverReasonPrefix}{carried.ChangeSetId}",
            null,
            null);

    /// <summary>
    /// 被取代账里本账快照覆盖不到的未清目标（例如已删除文档上的欠账）：显式带进本账（NeedsEdit +
    /// <c>superseded-carryover:</c> 原因），不因取代而消失；快照里有的目标已由账项规划经 <see cref="CarriedBody"/> 接管。
    /// </summary>
    private static List<PlannedItem> PlanCarryOverItems(
        string changeSetId, IReadOnlyList<ImpactItem> carryOver, IEnumerable<string> covered)
    {
        var taken = covered.ToHashSet(StringComparer.Ordinal);
        var planned = new List<PlannedItem>();
        foreach (var item in CarriedTargets(carryOver).Values)
        {
            if (!taken.Add(item.TargetDocumentId))
            {
                continue;
            }

            var body = new ImpactItemBody(
                changeSetId,
                item.TargetDocumentId,
                item.EvidenceSources,
                item.DependencyKind.ToString(),
                item.BaselineRevision,
                ImpactState.NeedsEdit.ToString(),
                $"{CarryOverReasonPrefix}{item.ChangeSetId}",
                null,
                null);
            planned.Add(new PlannedItem(
                item.TargetDocumentId, body, NewItemChange(changeSetId, item.TargetDocumentId, body)));
        }

        return planned;
    }

    /// <summary>
    /// 被取代方未清的目标并入取代者（取代不丢账）：取代者对该目标只有“未扫描/未覆盖”占位、或根本没有账项时，
    /// 由被取代方已确认的待修状态接管；取代者自己已分析到的目标仍按取代者的意图等待复核，不重复登记。
    /// </summary>
    private async ValueTask<List<NovelRecordChange>> CarryIntoWinnerAsync(
        NovelCaller caller, string bookId, string branchId, string winnerId,
        IReadOnlyList<ImpactItem> loserOutstanding, IReadOnlySet<string>? winnerConflicts,
        CancellationToken cancellation)
    {
        var winnerItems = await ReadItemsWithRevisionAsync(caller, bookId, branchId, winnerId, cancellation)
            .ConfigureAwait(false);
        var winnerByDocument = winnerItems
            .GroupBy(entry => entry.Item.TargetDocumentId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var changes = new List<NovelRecordChange>();
        foreach (var carried in CarriedTargets(loserOutstanding).Values)
        {
            if (winnerByDocument.TryGetValue(carried.TargetDocumentId, out var existing))
            {
                if (existing.Item.State is not (ImpactState.Unscanned or ImpactState.Uncovered))
                {
                    continue;
                }

                changes.Add(ItemUpdateChange(
                    MaterializeItem(
                        MarkConflict(
                            CarriedBody(winnerId, carried.TargetDocumentId, existing.Item.BaselineRevision, carried),
                            winnerConflicts),
                        existing.Item.Id),
                    existing.Revision));
                continue;
            }

            changes.Add(NewItemChange(
                winnerId,
                carried.TargetDocumentId,
                MarkConflict(
                    CarriedBody(winnerId, carried.TargetDocumentId, carried.BaselineRevision, carried),
                    winnerConflicts)));
        }

        return changes;
    }

    /// <summary>本账的一条计划账项：最终内容（本账被取代时据此并入取代者）+ 要写的变更（null = 保持现状）。</summary>
    private sealed record PlannedItem(string DocumentId, ImpactItemBody Body, NovelRecordChange? Change);

    /// <summary>一次建账/分析的完整写入：同一个 append 的全部记录、本账最终 body、承接未清欠账的生效改动集。</summary>
    private sealed record LedgerWritePlan(List<NovelRecordChange> Records, ChangeSetBody Body, string LiveChangeSetId);

    /// <summary>一次 append 的记录集合：同一条记录（kind + id）只写第一次出现的那条变更。</summary>
    private sealed class RecordBatch
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

        public List<NovelRecordChange> Changes { get; } = [];

        public void Add(NovelRecordChange change)
        {
            if (_keys.Add($"{change.RecordKind}\u001f{change.RecordId}"))
            {
                Changes.Add(change);
            }
        }

        public void AddRange(IEnumerable<NovelRecordChange> changes)
        {
            foreach (var change in changes)
            {
                Add(change);
            }
        }
    }

    /// <summary>
    /// 组装一次建账/分析的写入（自动聚合与显式分析共用同一套规则）：
    /// 被本账取代的旧账转历史、未清目标并入本账；本账若已被更新的同源意图取代（迟到的分析），
    /// 本账落成历史，它与它取代的旧账未清的目标一起并入取代者；其余未清改动集的冲突标记随新账本重算。
    /// 同一条记录在一次 append 里只写一次，先写的为准（本账 → 被取代者 → 取代者 → 冲突标记）。
    /// </summary>
    private async ValueTask<LedgerWritePlan> PlanLedgerWriteAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string changeSetId, NovelSnapshot snapshot,
        ChangeSetBody draft, NovelRecordView? existingRecord, SupersedeResolution resolution,
        Func<IReadOnlySet<string>?, IReadOnlyDictionary<string, ImpactItem>, List<PlannedItem>> planItems,
        CancellationToken cancellation)
    {
        var supersede = await BuildSupersedeAsync(caller, request, changeSetId, resolution.Targets, cancellation)
            .ConfigureAwait(false);

        // 取代者在写入点前重读：它若已不是生效的意图（又被别的意图取代），交给外层按最新账本重建。
        SupersedeTarget? winner = null;
        if (resolution.Superseder is { } candidate)
        {
            var winnerRecord = await _store.GetRecordAsync(
                request.BookId, request.BranchId, NovelReviewRecordKinds.ChangeSet, candidate.Id,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            var current = winnerRecord is null
                ? null
                : ReadJsonOrThrow<ChangeSetBody>(winnerRecord.BodyJson, candidate.Id);
            if (winnerRecord is null || current is null || IsSuperseded(current))
            {
                throw new NovelException(
                    NovelErrorCodes.StaleRevision,
                    $"superseding change set {candidate.Id} is no longer live; rebuild against the current ledger");
            }

            winner = new SupersedeTarget(candidate.Id, current, winnerRecord.Revision);
        }

        var body = draft with
        {
            Status = winner is null ? draft.Status : nameof(ChangeSetStatus.Superseded),
            SupersededBy = winner?.Id ?? draft.SupersededBy,
            SupersededChangeSetIds = MergeIds(draft.SupersededChangeSetIds, supersede.SupersededIds),
        };

        // 冲突投影：把本次要写的状态也算进去（本账、被取代者、取代者），再据此判定“引用冲突来源的未清账项”。
        // 顺序无关：同样的账本状态无论哪一次分析先落地，得到的集合相同。
        var projected = new Dictionary<string, ChangeSetBody>(StringComparer.Ordinal)
        {
            [changeSetId] = body,
        };
        foreach (var replaced in supersede.SupersededBodies)
        {
            projected[replaced.Id] = replaced.Body;
        }

        ChangeSetBody? winnerBody = null;
        if (winner is not null)
        {
            winnerBody = winner.Body with
            {
                SupersededChangeSetIds = MergeIds(winner.Body.SupersededChangeSetIds, [changeSetId]),
            };
            projected[winner.Id] = winnerBody;
        }

        var ledger = await ReadLedgerAsync(caller, request.BookId, request.BranchId, projected, cancellation)
            .ConfigureAwait(false);
        var planned = planItems(
            ledger.ConflictDocsByChangeSet.GetValueOrDefault(changeSetId), CarriedTargets(supersede.CarryOver));
        planned.AddRange(PlanCarryOverItems(
            changeSetId,
            supersede.CarryOver,
            [.. snapshot.DocumentRevisions.Keys, .. planned.Select(item => item.DocumentId)]));

        var records = new RecordBatch();
        var bodyJson = JsonSerializer.Serialize(body, BatchJson2.Options);
        records.Add(existingRecord is null
            ? new NovelRecordChange(NovelReviewRecordKinds.ChangeSet, changeSetId, bodyJson, CreateOnly: true)
            : new NovelRecordChange(
                NovelReviewRecordKinds.ChangeSet, changeSetId, bodyJson,
                ExpectedRevision: existingRecord.Revision, CreateOnly: false));
        records.AddRange(planned.Select(item => item.Change).OfType<NovelRecordChange>());
        records.AddRange(supersede.Changes);
        if (winner is not null)
        {
            records.Add(new NovelRecordChange(
                NovelReviewRecordKinds.ChangeSet, winner.Id,
                JsonSerializer.Serialize(winnerBody!, BatchJson2.Options),
                ExpectedRevision: winner.Revision, CreateOnly: false));
            var outstanding = planned
                .Select(item => MaterializeItem(item.Body, ItemRecordId(changeSetId, item.DocumentId)))
                .ToList();
            records.AddRange(await CarryIntoWinnerAsync(
                    caller, request.BookId, request.BranchId, winner.Id, outstanding,
                    ledger.ConflictDocsByChangeSet.GetValueOrDefault(winner.Id), cancellation)
                .ConfigureAwait(false));
        }

        var skipped = new HashSet<string>(supersede.SupersededIds, StringComparer.Ordinal) { changeSetId };
        records.AddRange(ConflictItemChanges(ledger, skipped));
        return new LedgerWritePlan(records.Changes, body, winner?.Id ?? changeSetId);
    }

    /// <summary>账项 body（账项读改写与并入用的持久形状）。</summary>
    private static ImpactItemBody BodyOf(ImpactItem item)
        => new(
            item.ChangeSetId, item.TargetDocumentId, item.EvidenceSources,
            item.DependencyKind.ToString(), item.BaselineRevision, item.State.ToString(),
            item.Reason, item.RepairProposalId, item.VerificationId);

    /// <summary>
    /// 确定性账项（自动聚合、以及一建账就被取代的迟到分析）：改动文档 Exact 待修；其余文档由被取代旧账已确认的
    /// 目标接管，否则是“未扫描”占位——语义扫描必须由显式 Analyze 或受预算任务发起，这里不隐式消耗模型调用。
    /// </summary>
    private static List<PlannedItem> PlanDeterministicItems(
        string changeSetId, ImpactAnalysisRequest request, NovelSnapshot snapshot,
        IReadOnlyList<NovelSourceRef> changedSources, IReadOnlySet<string>? conflictDocs,
        IReadOnlyDictionary<string, ImpactItem> carried)
    {
        var planned = new List<PlannedItem>();
        foreach (var change in request.Changes)
        {
            var body = MarkConflict(new ImpactItemBody(
                changeSetId,
                change.DocumentId,
                [.. changedSources.Where(source => source.DocumentId == change.DocumentId)],
                DependencyKind.Exact.ToString(),
                change.Revision,
                ImpactState.NeedsEdit.ToString(),
                "changed-source-exact",
                null,
                null), conflictDocs);
            planned.Add(new PlannedItem(change.DocumentId, body, NewItemChange(changeSetId, change.DocumentId, body)));
        }

        foreach (var entry in snapshot.DocumentRevisions)
        {
            if (request.Changes.Any(change => change.DocumentId == entry.Key))
            {
                continue;
            }

            var body = MarkConflict(
                carried.TryGetValue(entry.Key, out var inherited)
                    // 旧意图已确认这个目标待修：并入它的证据与原因，不降级成“未扫描”占位。
                    ? CarriedBody(changeSetId, entry.Key, entry.Value, inherited)
                    : new ImpactItemBody(
                        changeSetId,
                        entry.Key,
                        [.. changedSources],
                        DependencyKind.SemanticCandidate.ToString(),
                        entry.Value,
                        ImpactState.Unscanned.ToString(),
                        "auto-aggregate-semantic-pending",
                        null,
                        null),
                conflictDocs);
            planned.Add(new PlannedItem(entry.Key, body, NewItemChange(changeSetId, entry.Key, body)));
        }

        return planned;
    }

    /// <summary>本账已有的账项原样保留（一建账就被取代的迟到分析不重写账项，只据此并入取代者）。</summary>
    private static List<PlannedItem> PlanExistingItems(
        IReadOnlyList<(string RecordId, NovelRecordView Record, ImpactItem Item)> existingItems)
        => [.. existingItems.Select(entry => new PlannedItem(entry.Item.TargetDocumentId, BodyOf(entry.Item), null))];

    /// <summary>
    /// 显式分析的账项：改动文档 Exact 待修；其余文档语义扫描命中 → 待修，被取代旧账已确认的目标 → 接管，
    /// 否则如实 Uncovered（不冒充“已查无问题”）。已有账项里作者已决策/已修订/已同步的保持不动，
    /// 只有可重扫的缺口与冲突标记会被改写。
    /// </summary>
    private static List<PlannedItem> PlanAnalyzedItems(
        string changeSetId, ImpactAnalysisRequest request, NovelSnapshot snapshot,
        IReadOnlyList<NovelSourceRef> changedSources,
        IReadOnlyList<(string RecordId, NovelRecordView Record, ImpactItem Item)> existingItems,
        IReadOnlyDictionary<string, (string Reason, NovelSourceRef Evidence)> semanticTargets,
        string? semanticFailure, IReadOnlySet<string> unverifiableTargets,
        IReadOnlySet<string>? conflictDocs,
        IReadOnlyDictionary<string, ImpactItem> carried)
    {
        var existingById = existingItems.ToDictionary(item => item.RecordId, item => item, StringComparer.Ordinal);
        var planned = new List<PlannedItem>();

        void Plan(string documentId, ImpactItemBody itemBody)
        {
            var recordId = ItemRecordId(changeSetId, documentId);
            if (!existingById.Remove(recordId, out var existing))
            {
                planned.Add(new PlannedItem(documentId, itemBody, NewItemChange(changeSetId, documentId, itemBody)));
                return;
            }

            var keep = new PlannedItem(documentId, BodyOf(existing.Item), null);
            var conflictMarked = IsConflictMarked(existing.Item);
            if (!IsRescanCandidate(existing.Item) && !conflictMarked)
            {
                // 作者已决策 / 已修订 / 已同步的账项保持不动。
                planned.Add(keep);
                return;
            }

            if (conflictMarked
                && string.Equals(itemBody.State, nameof(ImpactState.Conflict), StringComparison.Ordinal))
            {
                // 仍然同源冲突：保留原标记（不做无进展重写）。
                planned.Add(keep);
                return;
            }

            if (existing.Item.State == ImpactState.Uncovered
                && string.Equals(existing.Item.Reason, itemBody.Reason, StringComparison.Ordinal)
                && existing.Item.DependencyKind == DependencyKind.SemanticCandidate
                && string.Equals(itemBody.State, nameof(ImpactState.Uncovered), StringComparison.Ordinal))
            {
                // 同样的“未覆盖”结论不做无谓重写（避免无进展提交）。
                planned.Add(keep);
                return;
            }

            var updated = itemBody with
            {
                RepairProposalId = existing.Item.RepairProposalId,
                VerificationId = existing.Item.VerificationId,
            };
            planned.Add(new PlannedItem(
                documentId,
                updated,
                new NovelRecordChange(
                    NovelReviewRecordKinds.ImpactItem, recordId,
                    JsonSerializer.Serialize(updated, BatchJson2.Options),
                    ExpectedRevision: existing.Record.Revision, CreateOnly: false)));
        }

        foreach (var change in request.Changes)
        {
            Plan(change.DocumentId, MarkConflict(new ImpactItemBody(
                changeSetId,
                change.DocumentId,
                [.. changedSources.Where(source => source.DocumentId == change.DocumentId)],
                DependencyKind.Exact.ToString(),
                change.Revision,
                ImpactState.NeedsEdit.ToString(),
                "changed-source-exact",
                null,
                null), conflictDocs));
        }

        foreach (var entry in snapshot.DocumentRevisions)
        {
            if (request.Changes.Any(change => change.DocumentId == entry.Key))
            {
                continue;
            }

            ImpactItemBody itemBody;
            if (semanticTargets.TryGetValue(entry.Key, out var target))
            {
                itemBody = new ImpactItemBody(
                    changeSetId,
                    entry.Key,
                    [target.Evidence],
                    DependencyKind.SemanticCandidate.ToString(),
                    entry.Value,
                    ImpactState.NeedsEdit.ToString(),
                    target.Reason,
                    null,
                    null);
            }
            else if (carried.TryGetValue(entry.Key, out var inherited))
            {
                // 旧意图已确认这个目标待修：并入它的证据与原因，不降级成新账的“未覆盖”占位。
                itemBody = CarriedBody(changeSetId, entry.Key, entry.Value, inherited);
            }
            else
            {
                // 语义扫描缺席/不可解析/无命中：显式 Uncovered，不冒充“已查无问题”。
                // 模型声称有影响但引用定位不到块的（unverifiable）单独一个原因：那是覆盖缺口，不是“查过没命中”。
                itemBody = new ImpactItemBody(
                    changeSetId,
                    entry.Key,
                    [.. changedSources],
                    DependencyKind.SemanticCandidate.ToString(),
                    entry.Value,
                    ImpactState.Uncovered.ToString(),
                    semanticFailure
                        ?? (unverifiableTargets.Contains(entry.Key)
                            ? "semantic-candidate-unverifiable"
                            : "semantic-scan-no-match"),
                    null,
                    null);
            }

            Plan(entry.Key, MarkConflict(itemBody, conflictDocs));
        }

        // 不在本次快照里的既有账项（例如文档已删除）原样保留：本账被取代时同样并入取代者。
        planned.AddRange(existingById.Values.Select(entry =>
            new PlannedItem(entry.Item.TargetDocumentId, BodyOf(entry.Item), null)));
        return planned;
    }

    /// <summary>该事务的账（记录 + body）；还没有账时两者都是 null。</summary>
    private async ValueTask<(NovelRecordView? Record, ChangeSetBody? Body)> ReadChangeSetAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string changeSetId, CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            request.BookId, request.BranchId, NovelRecordKindsForChangeSet, changeSetId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        return (record, record is null ? null : ReadJsonOrThrow<ChangeSetBody>(record.BodyJson, changeSetId));
    }

    /// <summary>本账已有的账项（按存下的原始状态，带记录修订作 CAS 依据）。</summary>
    private async ValueTask<List<(string RecordId, NovelRecordView Record, ImpactItem Item)>> ReadExistingItemsAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string changeSetId, NovelRecordView? existingChangeSet,
        CancellationToken cancellation)
        => existingChangeSet is null
            ? []
            : [.. (await QueryKindAsync(
                        caller, request.BookId, request.BranchId, NovelReviewRecordKinds.ImpactItem, cancellation)
                    .ConfigureAwait(false))
                .Where(record => record.RecordId.StartsWith($"{changeSetId}--", StringComparison.Ordinal))
                .Select(record => (
                    record.RecordId,
                    record,
                    MaterializeItem(ReadJsonOrThrow<ImpactItemBody>(record.BodyJson, record.RecordId), record.RecordId)))];

    /// <summary>一次建账/分析写入的最多尝试次数：并发写入让 CAS 失效时按最新账本重建再写。</summary>
    private const int MaxLedgerWriteAttempts = 3;

    /// <summary>重建后的写入用新的 core 请求键（失败的尝试不留回执，重建后的载荷与首次不同）。</summary>
    private static string AttemptRequestId(string requestId, int attempt)
        => attempt == 1 ? requestId : $"{requestId}:retry{attempt}";

    /// <summary>写入竞争：读到的修订已过期，或要新建的记录已被并发写入建好——都可以按最新账本重建。</summary>
    private static bool IsWriteRace(NovelException failure)
        => failure.Failure.Code is NovelErrorCodes.StaleRevision or NovelErrorCodes.AlreadyExists;

    /// <summary>账本投影（读全部分支改动集与账项）+ 同源冲突对。</summary>
    private sealed record LedgerView(
        IReadOnlyDictionary<string, ChangeSetBody> Bodies,
        IReadOnlyList<(ImpactItem Item, NovelRecordView Record)> Items,
        IReadOnlyDictionary<string, HashSet<string>> ConflictDocsByChangeSet,
        IReadOnlyDictionary<string, IReadOnlyList<string>> ConflictPeers);

    /// <summary>
    /// 读一次账本并算出同源冲突：两个**未清**（Open）改动集改了同一来源文档、又没有作者取代关系时，
    /// 该来源文档对双方都是冲突来源。这是**纯函数式的重算**：同样的账本状态无论哪一次分析/取代先落地，
    /// 得到的冲突集相同（不按“最后一次 LLM 返回时间”决定）。
    /// Closed 改动集已全部清账，其账项因证据变化只降级待复核，不构成竞争意图，因此不参与冲突判定。
    /// </summary>
    private async ValueTask<LedgerView> ReadLedgerAsync(
        NovelCaller caller, string bookId, string branchId,
        IReadOnlyDictionary<string, ChangeSetBody> projected, CancellationToken cancellation)
    {
        var bodies = new Dictionary<string, ChangeSetBody>(StringComparer.Ordinal);
        foreach (var record in await QueryKindAsync(
            caller, bookId, branchId, NovelReviewRecordKinds.ChangeSet, cancellation).ConfigureAwait(false))
        {
            bodies[record.RecordId] = projected.TryGetValue(record.RecordId, out var over)
                ? over
                : ReadJsonOrThrow<ChangeSetBody>(record.BodyJson, record.RecordId);
        }

        foreach (var pair in projected)
        {
            bodies.TryAdd(pair.Key, pair.Value);
        }

        var rawItems = new List<(ImpactItemBody Body, NovelRecordView Record)>();
        var unresolved = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var record in await QueryKindAsync(
            caller, bookId, branchId, NovelReviewRecordKinds.ImpactItem, cancellation).ConfigureAwait(false))
        {
            var body = ReadJsonOrThrow<ImpactItemBody>(record.BodyJson, record.RecordId);
            rawItems.Add((body, record));
            if (!bodies.ContainsKey(body.ChangeSetId))
            {
                unresolved.Add(body.ChangeSetId);
            }
        }

        // 改动集与账项是两次独立读取：账项可能来自那次改动集列表之后追加的事务。缺失的改动集再按
        // 单条记录读一次，只有确实读不到才算孤儿账项（账本损坏）——不把读取时间差当成损坏，也不静默
        // 把孤儿账项当合法账。
        foreach (var changeSetId in unresolved)
        {
            var record = await _store.GetRecordAsync(
                bookId, branchId, NovelReviewRecordKinds.ChangeSet, changeSetId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (record is not null && !bodies.ContainsKey(changeSetId))
            {
                bodies[changeSetId] = ReadJsonOrThrow<ChangeSetBody>(record.BodyJson, changeSetId);
            }
        }

        var items = new List<(ImpactItem Item, NovelRecordView Record)>();
        foreach (var (body, record) in rawItems)
        {
            if (!bodies.ContainsKey(body.ChangeSetId))
            {
                // 改动集记录缺失的孤儿账项：账本损坏，不参与冲突判定（不静默当合法账）。
                throw new NovelException(
                    NovelErrorCodes.Corrupt,
                    $"impact item {record.RecordId} references missing change set {body.ChangeSetId}");
            }

            items.Add((MaterializeItem(body, record.RecordId), record));
        }

        var open = bodies.Where(pair => IsOpen(pair.Value))
            .Select(pair => pair.Key)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        var documents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var peers = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        for (var i = 0; i < open.Count; i++)
        {
            for (var j = i + 1; j < open.Count; j++)
            {
                var left = open[i];
                var right = open[j];
                if (HasSupersedeRelation(bodies[left], bodies[right], left, right)
                    || HasRepairRelation(bodies[left], bodies[right], left, right))
                {
                    continue;
                }

                var rightDocuments = DocumentIds(bodies[right]);
                var shared = DocumentIds(bodies[left]).Where(rightDocuments.Contains).ToList();
                if (shared.Count == 0)
                {
                    continue;
                }

                foreach (var documentId in shared)
                {
                    AddConflictDocument(documents, left, documentId);
                    AddConflictDocument(documents, right, documentId);
                }

                AddPeer(peers, left, right);
                AddPeer(peers, right, left);
            }
        }

        return new LedgerView(
            bodies,
            items,
            documents,
            peers.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)[.. pair.Value],
                StringComparer.Ordinal));
    }

    private static void AddConflictDocument(
        Dictionary<string, HashSet<string>> documents, string changeSetId, string documentId)
    {
        if (!documents.TryGetValue(changeSetId, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            documents[changeSetId] = set;
        }

        set.Add(documentId);
    }

    private static void AddPeer(
        Dictionary<string, SortedSet<string>> peers, string changeSetId, string peerId)
    {
        if (!peers.TryGetValue(changeSetId, out var set))
        {
            set = new SortedSet<string>(StringComparer.Ordinal);
            peers[changeSetId] = set;
        }

        set.Add(peerId);
    }

    /// <summary>
    /// 其它改动集的冲突标记与解除（本账与被取代账由调用方负责）：引用冲突来源的未清账项转
    /// <see cref="ImpactState.Conflict"/>；来源不再冲突时还原为 <see cref="ImpactState.NeedsEdit"/>。
    /// 作者已决策（Synchronized/Waived/Deferred）的账项一律不动。
    /// </summary>
    private static List<NovelRecordChange> ConflictItemChanges(LedgerView ledger, IReadOnlySet<string> skip)
    {
        var changes = new List<NovelRecordChange>();
        foreach (var (item, record) in ledger.Items)
        {
            if (skip.Contains(item.ChangeSetId)
                || !ledger.Bodies.TryGetValue(item.ChangeSetId, out var body)
                || !IsOpen(body))
            {
                continue;
            }

            var conflicted = ledger.ConflictDocsByChangeSet.TryGetValue(item.ChangeSetId, out var documents)
                ? ConflictDocumentFor(documents, item.TargetDocumentId, item.EvidenceSources, item.State)
                : null;
            if (conflicted is not null)
            {
                if (item.State is ImpactState.Conflict or ImpactState.Synchronized
                    or ImpactState.Waived or ImpactState.Deferred)
                {
                    continue;
                }

                changes.Add(ItemUpdateChange(
                    item with
                    {
                        State = ImpactState.Conflict,
                        Reason = $"{ConflictReasonPrefix}{conflicted}",
                        VerificationId = null,
                    },
                    record.Revision));
                continue;
            }

            if (IsConflictMarked(item))
            {
                // 冲突已由作者取代/豁免解决：回“需要修订”等待复核（不直接当成已同步）。
                var document = item.Reason[ConflictReasonPrefix.Length..];
                changes.Add(ItemUpdateChange(
                    item with
                    {
                        State = ImpactState.NeedsEdit,
                        Reason = $"conflict-cleared:{document}",
                    },
                    record.Revision));
            }
        }

        return changes;
    }

    /// <summary>取代竞态下把 inflight claim 收成 Done，让同 requestId 不再永远 Busy；冲突则忽略。</summary>
    private async ValueTask TryFinishClaimAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string requestId, string claimId,
        string payloadHash, string payload, string nonce, string changeSetId, long claimRevision,
        CancellationToken cancellation)
    {
        try
        {
            await AppendOrThrowAsync(
                caller, request.BookId, request.BranchId, $"claim-superseded:{claimId}",
                NovelReviewRecordKinds.AnalysisClaim, claimId,
                JsonSerializer.Serialize(
                    new AnalysisClaimBody(requestId, payloadHash, payload, nonce, ClaimDone, changeSetId, null),
                    BatchJson2.Options),
                createOnly: false, cancellation, expectedRevision: claimRevision).ConfigureAwait(false);
        }
        catch (NovelException)
        {
            // claim 已被别的写入者改过：不影响“迟到结果不重开欠账”的结论。
        }
    }

    /// <summary>
    /// 模型已调用、结果却写不进账本（重建次数用尽）：claim 落 unknown——同 requestId 不再自动重调模型，
    /// 也不会永远停在 inflight/Busy；作者可以换新 requestId 显式重来。写失败则保持原状（不掩盖原始错误）。
    /// </summary>
    private async ValueTask TryMarkClaimUnknownAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string requestId, string claimId,
        string payloadHash, string payload, string nonce, long claimRevision, string error,
        CancellationToken cancellation)
    {
        try
        {
            await UpdateClaimAsync(
                    caller, request, claimId, claimRevision,
                    new AnalysisClaimBody(
                        requestId, payloadHash, payload, nonce, ClaimUnknown, null,
                        $"ledger-write-race-exhausted: {error}"),
                    cancellation)
                .ConfigureAwait(false);
        }
        catch (NovelException)
        {
            // claim 已被别的写入者改过：调用方照样拿到原始的写入竞争错误。
        }
    }

    /// <summary>可被新一轮扫描升级的账项：未扫描，或上次扫描因为“没扫成/没命中”而 Uncovered。</summary>
    private static bool IsRescanCandidate(ImpactItem item)
        => item.State == ImpactState.Unscanned
            || (item.State == ImpactState.Uncovered && IsScanGapReason(item.Reason));

    /// <summary>
    /// “语义覆盖缺口”原因：扫描没跑成（模型缺席/未运行/输出不可解析）、只有待聚合占位、
    /// 或模型给的候选在快照里定位不到（伪造/失效引用）。这些都不是“查过没问题”，不能被当成已覆盖。
    /// </summary>
    private static bool IsCoverageGapReason(string? reason)
        => reason is "semantic-scan-unavailable"
            or "semantic-scan-not-run"
            or "semantic-output-unparsed"
            or "auto-aggregate-semantic-pending"
            or "semantic-candidate-unverifiable";

    /// <summary>
    /// 可重扫的原因：覆盖缺口 + <c>semantic-scan-no-match</c>（扫描确实跑完了、只是没命中，
    /// 再扫一次可能有新证据）；后者不算覆盖缺口——账项仍要由验证或豁免清掉。
    /// </summary>
    private static bool IsScanGapReason(string? reason)
        => IsCoverageGapReason(reason) || reason is "semantic-scan-no-match";

    /// <summary>outbox 单页读取上限（游标推进到短页即为读完）。</summary>
    private const int OutboxPageSize = 512;

    /// <summary>
    /// core outbox 里一条事务的已验证事实：完整文档变化 + 提交者（人类/Agent）+ 同一事务里写过修稿 fence 的改动集
    /// （只有应用已批准修稿的提交会在文档事务里写改动集记录；模型工具不接受附属记录参数，无法伪造）。
    /// </summary>
    internal sealed record TransactionFacts(
        IReadOnlyList<NovelChangedDocument> Changes,
        IReadOnlyList<string> CommittedBy,
        IReadOnlyList<string> RepairedChangeSetIds);

    /// <summary>
    /// 事务必须真实存在于该分支的 core outbox，且其完整文档变化与请求一致
    /// （document/revision/previousRevision/contentHash/changedBlockIds 全部相等）。
    /// </summary>
    private async ValueTask<TransactionFacts> LoadTransactionAsync(
        NovelCaller caller, ImpactAnalysisRequest request, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(request.TransactionId))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "影响分析缺少 transactionId");
        }

        var matches = new List<NovelChangedDocument>();
        var committers = new List<string>();
        var repaired = new List<string>();
        var sequence = 0L;
        // 一条事务的文档事件可以跨页（大提交、或前面已有大量记录事件）：必须按单调游标读到
        // 短页/空页为止，既不能在“本页已命中”时提前收工（会只剩部分 changes），
        // 也不能给页数设上限（会把较早的事务误判成不存在）。
        while (true)
        {
            var events = await _store.ReadOutboxAsync(
                new NovelOutboxQuery(request.BookId, request.BranchId, sequence, Max: OutboxPageSize),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (events.Count == 0)
            {
                break;
            }

            foreach (var evt in events)
            {
                if (string.Equals(evt.TransactionId, request.TransactionId, StringComparison.Ordinal)
                    && evt.Kind == NovelOutboxEventKind.DocumentCommitted
                    && evt.Document is { } document)
                {
                    matches.Add(new NovelChangedDocument(
                        document.DocumentId,
                        document.PreviousRevision,
                        document.Revision,
                        document.ContentHash,
                        document.ChangedBlockIds));
                    if (!string.IsNullOrWhiteSpace(document.CommittedBy))
                    {
                        committers.Add(document.CommittedBy!);
                    }
                }
                else if (string.Equals(evt.TransactionId, request.TransactionId, StringComparison.Ordinal)
                    && evt.Kind == NovelOutboxEventKind.RecordAppended
                    && evt.Record is { } appended
                    && string.Equals(appended.RecordKind, NovelReviewRecordKinds.ChangeSet, StringComparison.Ordinal))
                {
                    repaired.Add(appended.RecordId);
                }
            }

            sequence = events[^1].Sequence;
            if (events.Count < OutboxPageSize)
            {
                break;
            }
        }

        if (matches.Count == 0)
        {
            throw new NovelException(
                NovelErrorCodes.NotFound,
                $"transaction {request.TransactionId} 不在该分支的 core outbox 里；影响分析只能针对真实提交建账");
        }

        return new TransactionFacts(
            matches,
            [.. committers.Distinct(StringComparer.Ordinal)],
            [.. repaired.Distinct(StringComparer.Ordinal)]);
    }

    /// <summary>请求携带的 changes 必须与 outbox 里该事务的完整文档变化一致。</summary>
    private static void ValidateTransactionMatch(
        IReadOnlyList<NovelChangedDocument> fromOutbox,
        IReadOnlyList<NovelChangedDocument> requested,
        string transactionId)
    {
        static string Key(NovelChangedDocument change)
            => string.Join(
                '\u001f',
                change.DocumentId,
                change.PreviousRevision?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-",
                change.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                change.ContentHash,
                string.Join(',', change.ChangedBlockIds.OrderBy(id => id, StringComparer.Ordinal)));

        var expected = fromOutbox.Select(Key).OrderBy(key => key, StringComparer.Ordinal).ToList();
        var actual = requested.Select(Key).OrderBy(key => key, StringComparer.Ordinal).ToList();
        if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.RequestConflict,
                $"transaction {transactionId} 的 changes 与 core outbox 记录不一致；不能拿别的改动复用这份账");
        }
    }

    /// <summary>
    /// 确定性建账（自动聚合）：一笔真实编辑事务建一份账，改动文档 Exact 待修、其余文档未扫描占位，不消耗模型调用。
    /// 取代与冲突按与显式分析相同的成对规则判定，结果与各笔事务的建账先后无关。
    /// </summary>
    /// <param name="requestId">幂等键。</param>
    /// <param name="caller">调用者。</param>
    /// <param name="request">聚合请求。</param>
    /// <param name="consumedOutboxSequence">本次消费到的 outbox 游标（推进水位）。</param>
    /// <param name="committedBy">core outbox 里该事务的已验证提交者：作者编辑才可能自动取代作者的旧意图，
    /// Agent 的修改不会取代作者。未提供时回退到调用方是否人类（生产路径总是提供）。</param>
    /// <param name="repairedChangeSetIds">core outbox 里同一事务写过修稿 fence 的改动集：这笔改动是在执行它们
    /// 已批准的修稿，与它们之间不取代、不冲突。</param>
    /// <param name="cancellation">取消。</param>
    public async ValueTask<ChangeSet> AggregateDeterministicAsync(
        string requestId, NovelCaller caller, ImpactAnalysisRequest request,
        long? consumedOutboxSequence = null, IReadOnlyList<string>? committedBy = null,
        IReadOnlyList<string>? repairedChangeSetIds = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var changeSetId = ChangeSetIdForTransaction(request.BookId, request.BranchId, request.TransactionId);
        var changedSources = ChangedSources(request);
        // 取代只归作者（#1050 步骤 3）：显式 supersedes 必须人类，在任何读写之前拒绝。
        var explicitSupersede = string.IsNullOrWhiteSpace(request.Supersedes) ? null : request.Supersedes!.Trim();
        if (explicitSupersede is not null)
        {
            caller.RequireHuman(nameof(AggregateDeterministicAsync));
        }

        var facts = new EditFacts(
            committedBy is null ? caller.IsHuman : IsAuthorCommit(committedBy),
            RepairTargets(repairedChangeSetIds ?? [], changeSetId));
        for (var attempt = 1; ; attempt++)
        {
            var existing = await _store.GetRecordAsync(
                request.BookId, request.BranchId, NovelReviewRecordKinds.ChangeSet, changeSetId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (existing is not null)
            {
                // 同事务已有账（自动或已显式分析）：不新建，只把水位推进（单独一条记录写）。
                if (consumedOutboxSequence is { } covered)
                {
                    await AdvanceWatermarkAsync(
                        _store, caller, request.BookId, request.BranchId, covered, cancellation).ConfigureAwait(false);
                }

                return Materialize(ReadJsonOrThrow<ChangeSetBody>(existing.BodyJson, changeSetId), changeSetId);
            }

            var snapshot = await _store.GetSnapshotAsync(
                request.BookId, request.BranchId, caller.Scope, caller.Actor, cancellation)
                .ConfigureAwait(false)
                ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");
            var resolution = await ResolveSupersedeAsync(
                caller, request, changeSetId, changedSources, facts, explicitSupersede, null, cancellation)
                .ConfigureAwait(false);
            var draft = new ChangeSetBody(
                request.BookId, request.BranchId, snapshot.Revision,
                snapshot.IntentRevision?.Revision ?? 0,
                changedSources, request.UserIntent, null, explicitSupersede,
                ChangeSetStatus.Open.ToString(),
                null,
                null,
                Analyzed: false,
                null,
                null,
                facts.AuthorEdit,
                facts.RepairOf);
            var plan = await PlanLedgerWriteAsync(
                    caller, request, changeSetId, snapshot, draft, null, resolution,
                    (conflictDocs, carried) => PlanDeterministicItems(
                        changeSetId, request, snapshot, changedSources, conflictDocs, carried),
                    cancellation)
                .ConfigureAwait(false);
            if (consumedOutboxSequence is { } sequence)
            {
                plan.Records.Add(new NovelRecordChange(
                    NovelReviewRecordKinds.Watermark,
                    WatermarkRecordId(request.BookId, request.BranchId),
                    JsonSerializer.Serialize(
                        new WatermarkBody(request.BookId, request.BranchId, sequence, DateTimeOffset.UtcNow),
                        BatchJson2.Options),
                    CreateOnly: false));
            }

            try
            {
                await AppendManyOrThrowAsync(
                    caller, request.BookId, request.BranchId,
                    AttemptRequestId($"auto:{requestId}:{changeSetId}", attempt), plan.Records, cancellation)
                    .ConfigureAwait(false);
            }
            catch (NovelException failure) when (IsWriteRace(failure))
            {
                // 并发聚合（订阅回调与补课同时跑）或同源写入让 CAS 失效：下一轮先看同事务账是否已由另一方建好，
                // 否则按最新账本重建再写。
                if (attempt < MaxLedgerWriteAttempts)
                {
                    continue;
                }

                var winner = await _store.GetRecordAsync(
                    request.BookId, request.BranchId, NovelReviewRecordKinds.ChangeSet, changeSetId,
                    caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
                if (winner is not null)
                {
                    return Materialize(ReadJsonOrThrow<ChangeSetBody>(winner.BodyJson, changeSetId), changeSetId);
                }

                throw;
            }

            if (!string.Equals(plan.LiveChangeSetId, changeSetId, StringComparison.Ordinal))
            {
                // 本账一建账就被更新的意图取代：未清欠账并入了取代者，取代者若已关闭要按并入后的账项重开。
                await TryCloseAsync(caller, request.BookId, request.BranchId, plan.LiveChangeSetId, cancellation)
                    .ConfigureAwait(false);
            }

            return Materialize(plan.Body, changeSetId);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ImpactItem>> GetItemsAsync(
        NovelCaller caller, string bookId, string branchId, string changeSetId,
        CancellationToken cancellation = default)
        => [.. (await ReadItemsWithRevisionAsync(caller, bookId, branchId, changeSetId, cancellation)
            .ConfigureAwait(false)).Select(entry => entry.Item)];

    /// <summary>
    /// 读取一份账的全部账项，并带上**读到该账项时的记录修订**（#1050）：读改写调用方必须拿这个修订作
    /// <c>ExpectedRevision</c>，CAS 才覆盖“读 → 改 → 写”的整个窗口。账项内容与 <see cref="GetItemsAsync"/>
    /// 一致（读取即如实呈现：证据/报告/豁免已失效的账项不显示为已同步），修订永远是存下的原始记录修订。
    /// </summary>
    private async ValueTask<List<(ImpactItem Item, long Revision)>> ReadItemsWithRevisionAsync(
        NovelCaller caller, string bookId, string branchId, string changeSetId,
        CancellationToken cancellation)
    {
        var records = await QueryKindAsync(
            caller, bookId, branchId, NovelReviewRecordKinds.ImpactItem, cancellation).ConfigureAwait(false);
        var snapshot = await _store.GetSnapshotAsync(
            bookId, branchId, caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        var items = new List<(ImpactItem Item, long Revision)>();
        foreach (var record in records.Where(record =>
            record.RecordId.StartsWith($"{changeSetId}--", StringComparison.Ordinal)))
        {
            var item = MaterializeItem(ReadJson<ImpactItemBody>(record.BodyJson)!, record.RecordId);
            // 读取即如实呈现：证据/报告/豁免已失效的账项不显示为已同步（无需等下一次分析）。
            if (snapshot is not null && !await IsLiveAsync(caller, bookId, branchId, snapshot, item, cancellation)
                    .ConfigureAwait(false))
            {
                item = item with
                {
                    State = ImpactState.NeedsVerification,
                    VerificationId = null,
                    Reason = "evidence-changed-recheck-required",
                };
            }

            items.Add((item, record.Revision));
        }

        return items;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ChangeSet>> GetOutstandingAsync(
        NovelCaller caller, string bookId, string branchId, CancellationToken cancellation = default)
    {
        // 与写入点同一份账本投影（含同源冲突）：已关闭/已取代与冲突情况都能一次算准。
        var ledger = await ReadLedgerAsync(
            caller, bookId, branchId, new Dictionary<string, ChangeSetBody>(StringComparer.Ordinal), cancellation)
            .ConfigureAwait(false);
        var outstanding = new List<ChangeSet>();
        foreach (var (changeSetId, body) in ledger.Bodies.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            // 已被作者新意图取代的旧账是**历史**，不再出现在未清清单（也不因为“关过”就复活）。
            if (IsSuperseded(body))
            {
                continue;
            }

            var conflicts = ledger.ConflictDocsByChangeSet.TryGetValue(changeSetId, out var documents)
                ? (IReadOnlyList<string>)[.. documents.OrderBy(id => id, StringComparer.Ordinal)]
                : [];
            var peers = ledger.ConflictPeers.TryGetValue(changeSetId, out var conflicting) ? conflicting : [];
            var view = Materialize(body, changeSetId) with
            {
                ConflictingChangeSetIds = peers,
            };
            if (IsOpen(body))
            {
                // 未清的改动集（含同源冲突未裁决的）一律算未清。
                outstanding.Add(view);
                continue;
            }

            // 已关闭的改动集不能因为“关过”就从简报里消失：证据一失效，它必须重新算作未清账
            // （GetItemsAsync 已经把失效账项如实降级）。
            var items = await GetItemsAsync(caller, bookId, branchId, changeSetId, cancellation)
                .ConfigureAwait(false);
            if (conflicts.Count > 0
                || items.Any(item => item.State is not (ImpactState.Synchronized or ImpactState.Waived)))
            {
                outstanding.Add(view with { Status = ChangeSetStatus.Open });
            }
        }

        return outstanding;
    }

    /// <inheritdoc />
    public async ValueTask<RepairPlan> PlanRepairAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string changeSetId,
        CancellationToken cancellation = default)
    {
        // 已被取代的账是历史：它的欠账已并入取代者，再给它出计划会产生第二份修稿指令。
        await RequireLiveChangeSetAsync(caller, bookId, branchId, changeSetId, nameof(PlanRepairAsync), cancellation)
            .ConfigureAwait(false);
        // 同源冲突未由作者裁决前不出修稿计划：否则会给两边同时发修稿指令，把两边的话都改进去。
        await ThrowIfConflictedAsync(caller, bookId, branchId, changeSetId, cancellation).ConfigureAwait(false);

        // 带上读到账项时的修订：PatchReady 提升的 CAS 用它（#1050），不在写入前重读。
        var itemsWithRevision = await ReadItemsWithRevisionAsync(caller, bookId, branchId, changeSetId, cancellation)
            .ConfigureAwait(false);
        var items = itemsWithRevision.Select(entry => entry.Item).ToList();
        var revisions = itemsWithRevision.ToDictionary(entry => entry.Item.Id, entry => entry.Revision, StringComparer.Ordinal);

        // 只有**真实登记过的提案**才能让账项进入 PatchReady：计划阶段不生成 proposalId，
        // 更不把 NeedsEdit 直接改成 PatchReady（那是假完成）。
        var registered = await QueryKindAsync(
            caller, bookId, branchId, NovelReviewRecordKinds.Proposal, cancellation).ConfigureAwait(false);
        var registeredIds = registered
            .Select(record => record.RecordId)
            .ToHashSet(StringComparer.Ordinal);

        var patchReady = new List<ImpactItem>();
        var needsEdit = new List<ImpactItem>();
        foreach (var item in items.Where(item =>
                     item.State is ImpactState.NeedsEdit or ImpactState.PatchReady or ImpactState.Uncovered))
        {
            if (item.RepairProposalId is { } proposalId && registeredIds.Contains(proposalId))
            {
                if (item.State != ImpactState.PatchReady)
                {
                    var updated = item with { State = ImpactState.PatchReady };
                    // 读到之后若有人先提交了该账项：StaleRevision，不覆盖他人的修改。
                    await UpdateItemAsync(
                            caller, bookId, branchId, $"{requestId}:{item.Id}", updated, revisions[item.Id], cancellation)
                        .ConfigureAwait(false);
                    patchReady.Add(updated);
                }
                else
                {
                    patchReady.Add(item);
                }

                continue;
            }

            needsEdit.Add(item with
            {
                State = item.State == ImpactState.Uncovered ? ImpactState.Uncovered : ImpactState.NeedsEdit,
                RepairProposalId = null,
            });
        }

        var modelStatus = _statusProbe();
        return new RepairPlan(
            changeSetId,
            patchReady,
            needsEdit,
            [.. items.Where(item => item.State == ImpactState.Uncovered)],
            SemanticCoverageComplete: items.All(item =>
                // Exact 依赖是确定性的；语义侧则要求“扫过了、而且不是靠扫描缺口顶着”。
                // 之前只看 Unscanned，模型缺席/输出不可解析时全部 Uncovered 也报“覆盖完整”，等于把没扫说成扫完。
                item.DependencyKind == DependencyKind.Exact
                || (item.State != ImpactState.Unscanned
                    && !(item.State == ImpactState.Uncovered && IsCoverageGapReason(item.Reason)))),
            Model: modelStatus);
    }

    /// <inheritdoc />
    public async ValueTask<ImpactItem> RecordVerificationAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        VerificationRecord record, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        return await ApplyVerificationAsync(
            requestId, caller, bookId, branchId, record, intent: null, cancellation).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ImpactItem> VerifyFromReviewAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        string impactItemId, string reviewReportId, CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(impactItemId) || string.IsNullOrWhiteSpace(reviewReportId))
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest,
                "verification requires both impactItemId and reviewReportId");
        }

        // requestId 幂等按规范载荷指纹判定（与 supersede/approval 同一条纪律）：
        // 同 requestId 换载荷 ⇒ request-conflict；同请求重放原样返回当初写入的账项视图。
        var intentId = $"verification-intent:{requestId}";
        var fingerprint = VerificationFingerprint(impactItemId, reviewReportId, caller.Actor.Id);
        var intentRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.VerificationIntent, intentId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (intentRecord is not null)
        {
            var intent = ReadJsonOrThrow<VerificationIntentBody>(intentRecord.BodyJson, intentId);
            if (!string.Equals(intent.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"verification requestId {requestId} was reused with a different payload");
            }

            return MaterializeItem(
                ReadJsonOrThrow<ImpactItemBody>(intent.ResultBodyJson, intentId), intent.ImpactItemId);
        }

        var (item, _) = await RequireItemAsync(caller, bookId, branchId, impactItemId, cancellation)
            .ConfigureAwait(false);

        // 报告必须是**持久化**的审校报告：调用方自报的 passed/目标修订/证据一律不采信。
        var reportRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.Report, reviewReportId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        var report = NovelReviewService.TryReadReport(reportRecord?.BodyJson)
            ?? throw new NovelException(
                NovelErrorCodes.NotFound,
                $"review report {reviewReportId} not found "
                + "(clearing only accepts a persisted review report, never a caller claim)");

        if (!report.InputSnapshot.DocumentRevisions.TryGetValue(item.TargetDocumentId, out var targetRevision))
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest,
                $"review report {reviewReportId} does not contain ledger target {item.TargetDocumentId}");
        }

        // 证据面取自报告的 ReadSet（按文档去重、取最高修订、按 id 排序以获得确定性载荷）。
        IReadOnlyList<NovelDocumentRef> evidence =
        [
            .. report.ReadSet
                .GroupBy(reference => reference.DocumentId, StringComparer.Ordinal)
                .Select(group => group.MaxBy(reference => reference.Revision)!)
                .OrderBy(reference => reference.DocumentId, StringComparer.Ordinal),
        ];

        // 验证 id 由 (requestId, 账项, 报告) 确定性导出：同一次请求重放得到同一条验证记录。
        var verificationId = $"verification-{Hash($"{requestId}\u001f{item.Id}\u001f{reviewReportId}")[..32]}";
        // Passed 只表示“有资格被评估”：是否真的清账由 EvaluateVerificationAsync 按账项 + 报告裁定。
        var record = new VerificationRecord(
            verificationId, item.Id, item.TargetDocumentId, targetRevision, evidence,
            Passed: true, Detail: $"derived-from-report:{reviewReportId}", ReviewReportId: reviewReportId);

        return await ApplyVerificationAsync(
            requestId, caller, bookId, branchId, record,
            new VerificationIntent(requestId, intentId, fingerprint, reviewReportId), cancellation)
            .ConfigureAwait(false);
    }

    /// <summary>requestId 回执意图（按审校报告清账时才有）。</summary>
    private sealed record VerificationIntent(
        string RequestId, string IntentId, string Fingerprint, string ReviewReportId);

    /// <summary>批准的规范载荷指纹（含账项、报告与操作者）。</summary>
    private static string VerificationFingerprint(string impactItemId, string reviewReportId, string actorId)
        => Hash($"{impactItemId}\u001f{reviewReportId}\u001f{actorId}");

    /// <summary>
    /// 验证落盘：评估 → 账项更新（CAS = 读到账项时的修订）+ 验证记录（createOnly）
    /// [+ requestId 回执意图] 在同一事务，冲突时什么都不落盘。
    /// </summary>
    private async ValueTask<ImpactItem> ApplyVerificationAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        VerificationRecord record, VerificationIntent? intent, CancellationToken cancellation)
    {
        var (item, itemRevision) = await RequireItemAsync(caller, bookId, branchId, record.ImpactItemId, cancellation)
            .ConfigureAwait(false);
        await RequireLiveChangeSetAsync(
                caller, bookId, branchId, item.ChangeSetId, nameof(RecordVerificationAsync), cancellation)
            .ConfigureAwait(false);

        // 同源冲突未由作者裁决前不能靠验证清账：再好看的审校报告也不能替作者选赢家。
        await ThrowIfConflictedAsync(caller, bookId, branchId, item.ChangeSetId, cancellation)
            .ConfigureAwait(false);
        var snapshot = await _store.GetSnapshotAsync(bookId, branchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");

        var envelope = new VerificationEnvelope(
            record.Id, record.ImpactItemId, record.TargetDocumentId, record.TargetRevisionVerified,
            record.EvidenceRevisions, record.Passed, record.Detail, record.ReviewReportId);

        // 先评估再提交：评估只用内存里的 record 与当前快照/报告，不依赖已存的验证记录，
        // 所以验证记录可以和账项更新放进同一次提交。
        var (cleared, failure) = await EvaluateVerificationAsync(
            caller, bookId, branchId, item, record, snapshot, cancellation).ConfigureAwait(false);
        var updated = item with
        {
            State = cleared ? ImpactState.Synchronized : ImpactState.NeedsVerification,
            // 清账把账项钉在**已验证的修订**上（#1050“账本按 revision 清项”）：基线不推进的话，
            // 读过账项时的 live 判定（`TargetRevisionVerified == item.BaselineRevision`）永远不成立——
            // 修稿推进过目标修订的账项即使清账也会立刻显示“待复核”，改动集永远关不掉。
            BaselineRevision = cleared ? record.TargetRevisionVerified : item.BaselineRevision,
            VerificationId = cleared ? record.Id : null,
            Reason = cleared ? $"verified:{record.Id}" : $"verification-rejected:{failure}",
        };

        // 验证记录（createOnly）+ 账项更新（CAS = 读到账项时的修订）同一事务：
        // 读到之后账项被别人改过（如作者先豁免）⇒ StaleRevision，且不留孤儿验证记录（#1050）。
        List<NovelRecordChange> changes =
        [
            new NovelRecordChange(
                NovelReviewRecordKinds.Verification, record.Id,
                JsonSerializer.Serialize(envelope, BatchJson2.Options), CreateOnly: true),
            ItemUpdateChange(updated, itemRevision),
        ];
        if (intent is not null)
        {
            changes.Add(new NovelRecordChange(
                NovelReviewRecordKinds.VerificationIntent, intent.IntentId,
                JsonSerializer.Serialize(
                    new VerificationIntentBody(
                        intent.RequestId, updated.Id, intent.ReviewReportId, intent.Fingerprint,
                        JsonSerializer.Serialize(BodyOf(updated), BatchJson2.Options)),
                    BatchJson2.Options),
                CreateOnly: true));
        }

        await AppendManyOrThrowAsync(caller, bookId, branchId, requestId, changes, cancellation)
            .ConfigureAwait(false);
        await TryCloseAsync(caller, bookId, branchId, item.ChangeSetId, cancellation).ConfigureAwait(false);
        return updated;
    }

    /// <inheritdoc />
    public async ValueTask<ChangeSet> ApproveRepairScopeAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        NovelRepairScopeApproval approval, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        // 修稿授权是作者决策：模型/Agent 只能读取批准结果。
        caller.RequireHuman(nameof(ApproveRepairScopeAsync));
        if (approval.DocumentIds.Count == 0)
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "批准范围必须至少覆盖一个文档");
        }

        // 没有 CAS 就不允许覆盖授权（敏感写）。ExpectedRevision 是必填 long：JSON 里传 null 会落到 0，
        // 同样在这里显式拒绝。
        if (approval.ExpectedRevision <= 0)
        {
            throw new NovelException(
                NovelErrorCodes.InvalidRequest,
                "approval must carry the change set revision (expectedRevision) it was formed against");
        }

        // requestId 幂等按**规范载荷指纹**判定（不看“当前 scope 是否恰好相同”）：
        // 同 requestId 换载荷 → request-conflict；同请求 → 原样返回当初写入的改动集视图。
        var intentId = $"approval-intent:{requestId}";
        var fingerprint = ApprovalFingerprint(approval, caller.Actor.Id);
        var intentRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.RepairApprovalIntent, intentId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (intentRecord is not null)
        {
            var intent = ReadJsonOrThrow<ApprovalIntentBody>(intentRecord.BodyJson, intentId);
            if (!string.Equals(intent.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"approval requestId {requestId} was reused with a different payload");
            }

            return Materialize(ReadJsonOrThrow<ChangeSetBody>(intent.ResultBodyJson, intentId), intent.ChangeSetId);
        }

        var record = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.ChangeSet, approval.ChangeSetId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(
                NovelErrorCodes.NotFound, $"change set {approval.ChangeSetId} not found");
        var body = ReadJsonOrThrow<ChangeSetBody>(record.BodyJson, approval.ChangeSetId);
        // 已被取代的账是历史：在它上面签发修稿授权会让第二份账绕开取代者执行修稿。
        ThrowIfHistory(body, approval.ChangeSetId, nameof(ApproveRepairScopeAsync));
        if (approval.ExpectedRevision != record.Revision)
        {
            throw new NovelException(
                NovelErrorCodes.StaleRevision,
                $"change set {approval.ChangeSetId} is at r{record.Revision}, approval expected r{approval.ExpectedRevision}");
        }

        var snapshot = await _store.GetSnapshotAsync(bookId, branchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");
        foreach (var documentId in approval.DocumentIds)
        {
            if (!snapshot.DocumentRevisions.ContainsKey(documentId))
            {
                throw new NovelException(
                    NovelErrorCodes.NotFound, $"approved document {documentId} is not in the current branch");
            }
        }

        var authorization = new NovelRepairAuthorization(
            approval.ChangeSetId,
            [.. approval.DocumentIds],
            approval.BlockIds,
            approval.AllowsPriorChapters,
            caller.Actor.Id,
            DateTimeOffset.UtcNow);
        var updated = body with { AuthorizedRepairScope = authorization };
        var updatedJson = JsonSerializer.Serialize(updated, BatchJson2.Options);
        // 授权写入与回执意图在**同一个 core 事务**里：崩溃不会留下“写了授权却没有回执”（或反之）。
        try
        {
            await AppendManyOrThrowAsync(
                caller, bookId, branchId, $"{requestId}:approve",
                [
                    new NovelRecordChange(
                    NovelReviewRecordKinds.ChangeSet, approval.ChangeSetId, updatedJson,
                    ExpectedRevision: record.Revision, CreateOnly: false),
                new NovelRecordChange(
                    NovelReviewRecordKinds.RepairApprovalIntent, intentId,
                    JsonSerializer.Serialize(
                        new ApprovalIntentBody(
                            requestId, approval.ChangeSetId, fingerprint, updatedJson, caller.Actor.Id),
                        BatchJson2.Options),
                    CreateOnly: true),
                ],
                cancellation).ConfigureAwait(false);
        }
        catch (NovelException)
        {
            // 并发同 requestId 可能以 AlreadyExists/Conflict（ApprovedAt 不同导致载荷不同）等形式失败：
            // 一律先读持久回执意图，按**指纹**认赢家，不按“当前 scope 是否相同”猜。
            var winner = await _store.GetRecordAsync(
                bookId, branchId, NovelReviewRecordKinds.RepairApprovalIntent, intentId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (winner is not null)
            {
                var stored = ReadJsonOrThrow<ApprovalIntentBody>(winner.BodyJson, intentId);
                if (!string.Equals(stored.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    throw;
                }

                return Materialize(ReadJsonOrThrow<ChangeSetBody>(stored.ResultBodyJson, intentId), stored.ChangeSetId);
            }

            throw;
        }

        return Materialize(updated, approval.ChangeSetId);
    }

    /// <inheritdoc />
    public async ValueTask<ImpactItem> DeferAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string impactItemId,
        string reason, CancellationToken cancellation = default)
    {
        var (item, itemRevision) = await RequireItemAsync(caller, bookId, branchId, impactItemId, cancellation)
            .ConfigureAwait(false);
        await RequireLiveChangeSetAsync(caller, bookId, branchId, item.ChangeSetId, nameof(DeferAsync), cancellation)
            .ConfigureAwait(false);
        var updated = item with
        {
            State = ImpactState.Deferred,
            Reason = reason,
            VerificationId = null,
        };
        // CAS 用读到账项时的修订（#1050）：读到之后被别人改过 ⇒ StaleRevision，不覆盖。
        await UpdateItemAsync(caller, bookId, branchId, requestId, updated, itemRevision, cancellation)
            .ConfigureAwait(false);
        return updated;
    }

    /// <inheritdoc />
    public async ValueTask<ImpactItem> WaiveAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string impactItemId,
        string reason, long expectedTargetRevision, CancellationToken cancellation = default)
    {
        caller.RequireHuman(nameof(WaiveAsync));
        var (item, itemRevision) = await RequireItemAsync(caller, bookId, branchId, impactItemId, cancellation)
            .ConfigureAwait(false);
        await RequireLiveChangeSetAsync(caller, bookId, branchId, item.ChangeSetId, nameof(WaiveAsync), cancellation)
            .ConfigureAwait(false);

        // 豁免也按 revision 钉住（与清账同一类）：基线停在建账修订的话，作者对一条“修稿已推进过目标”的
        // 账项豁免后，读路径的 Waived 判定（当前目标修订 == 账项基线）会立刻把它降级成待复核，
        // 改动集也就永远关不掉。钉住不等于永久屏蔽：目标再前进一次，豁免立刻失效。
        //
        // 钉的必须是**作者看到的那一版**：账项 CAS 只护账项本身，护不住目标文档。作者看着冲突项时
        // 后台批次或别的会话把目标推到新修订，若只钉“写豁免那一刻”的修订，作者没看过的改动会被一并豁免。
        // 所以 `expectedTargetRevision` 必填，与当前快照不一致 → StaleRevision（409），不写豁免、不改账项。
        var snapshot = await _store.GetSnapshotAsync(bookId, branchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);
        var currentRevision = snapshot?.DocumentRevisions.TryGetValue(item.TargetDocumentId, out var revision) == true
            ? revision
            : 0;
        if (currentRevision != expectedTargetRevision)
        {
            throw new NovelException(
                NovelErrorCodes.StaleRevision,
                $"{item.TargetDocumentId} 已被改到 r{currentRevision}，豁免请求针对的是 r{expectedTargetRevision}；"
                    + "请刷新核对后再豁免");
        }

        var pinnedRevision = expectedTargetRevision;
        var updated = item with
        {
            State = ImpactState.Waived,
            Reason = reason,
            VerificationId = null,
            BaselineRevision = pinnedRevision,
        };

        // 豁免记录（createOnly，指纹按**豁免实际钉住的**账项计算，含基线）+ 账项更新（CAS = 读到账项时的修订）
        // 同一事务（#1050）：读到之后账项被别人改过（如重扫写入了新证据）⇒ StaleRevision，且不留孤儿豁免记录——
        // 否则固定 id `{impactItemId}:waive` 会让作者再也豁免不了，旧指纹的豁免也可能盖住没看过的新证据。
        var fingerprint = EvidenceFingerprint(updated);
        await AppendManyOrThrowAsync(
            caller, bookId, branchId, requestId,
            [
                new NovelRecordChange(
                    NovelReviewRecordKinds.Waiver, $"{impactItemId}:waive",
                    JsonSerializer.Serialize(
                        new EvidenceWaiver(impactItemId, reason, "item", fingerprint, true, DateTimeOffset.UtcNow),
                        BatchJson2.Options),
                    CreateOnly: true),
                ItemUpdateChange(updated, itemRevision),
            ],
            cancellation).ConfigureAwait(false);
        await TryCloseAsync(caller, bookId, branchId, item.ChangeSetId, cancellation).ConfigureAwait(false);
        return updated;
    }

    /// <inheritdoc />
    public async ValueTask<ChangeSet> SupersedeAsync(
        string requestId, NovelCaller caller, string bookId, string branchId,
        string winningChangeSetId, string supersededChangeSetId, string reason,
        CancellationToken cancellation = default)
    {
        // 取代是作者的裁决：Agent/Task 一律拒绝（它们改了同一来源时只能由作者来选）。
        caller.RequireHuman(nameof(SupersedeAsync));
        if (string.IsNullOrWhiteSpace(winningChangeSetId) || string.IsNullOrWhiteSpace(supersededChangeSetId))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "取代必须同时指定胜出与被取代的改动集");
        }

        if (string.Equals(winningChangeSetId, supersededChangeSetId, StringComparison.Ordinal))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "胜出改动集与被取代改动集不能相同");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new NovelException(NovelErrorCodes.InvalidRequest, "取代必须填写理由（审计用）");
        }

        // requestId 幂等按规范载荷指纹：同 requestId 换载荷 ⇒ request-conflict；同请求重放原样返回。
        var intentId = $"supersede-intent:{requestId}";
        var fingerprint = SupersedeFingerprint(winningChangeSetId, supersededChangeSetId, reason, caller.Actor.Id);
        var intentRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.SupersedeIntent, intentId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (intentRecord is not null)
        {
            var intent = ReadJsonOrThrow<SupersedeIntentBody>(intentRecord.BodyJson, intentId);
            if (!string.Equals(intent.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"supersede requestId {requestId} was reused with a different payload");
            }

            return Materialize(
                ReadJsonOrThrow<ChangeSetBody>(intent.ResultBodyJson, intentId), intent.WinningChangeSetId);
        }

        var winnerRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.ChangeSet, winningChangeSetId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, $"change set {winningChangeSetId} not found");
        var winnerBody = ReadJsonOrThrow<ChangeSetBody>(winnerRecord.BodyJson, winningChangeSetId);
        var loserRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.ChangeSet, supersededChangeSetId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, $"change set {supersededChangeSetId} not found");
        var loserBody = ReadJsonOrThrow<ChangeSetBody>(loserRecord.BodyJson, supersededChangeSetId);

        // 只有“两个都仍未清”才有可裁决的意图之争：胜出方不能是被取代的历史，也不能已关闭。
        if (!IsOpen(winnerBody) || !IsOpen(loserBody))
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"supersede 只对两个未清（open）改动集成立："
                + $"{winningChangeSetId}={winnerBody.Status}, {supersededChangeSetId}={loserBody.Status}");
        }

        var updatedWinner = winnerBody with
        {
            SupersededChangeSetIds = MergeIds(winnerBody.SupersededChangeSetIds, [supersededChangeSetId]),
        };
        var updatedWinnerJson = JsonSerializer.Serialize(updatedWinner, BatchJson2.Options);
        var updatedLoser = loserBody with
        {
            Status = nameof(ChangeSetStatus.Superseded),
            SupersededBy = winningChangeSetId,
            SupersededChangeSetIds = MergeIds(loserBody.SupersededChangeSetIds, []),
        };

        // 并入欠账：被取代账里未清（非 Synchronized、非 Waived）的目标并入胜出账。
        // 胜出账自己**分析到**的目标仍按胜出方意图等待复核（re-analyzed under the new intent）；
        // 只给了“未扫描/未覆盖”占位、或根本没有账项的目标由旧账已确认的待修状态接管。
        var loserOutstanding = (await ReadItemsWithRevisionAsync(caller, bookId, branchId, supersededChangeSetId, cancellation)
                .ConfigureAwait(false))
            .Select(entry => entry.Item)
            .Where(item => item.State is not (ImpactState.Synchronized or ImpactState.Waived))
            .ToList();

        var projected = new Dictionary<string, ChangeSetBody>(StringComparer.Ordinal)
        {
            [winningChangeSetId] = updatedWinner,
            [supersededChangeSetId] = updatedLoser,
        };
        var ledger = await ReadLedgerAsync(caller, bookId, branchId, projected, cancellation).ConfigureAwait(false);
        // 胜出方**不跳过**：冲突随取代关系解除，它的冲突标记必须在同一次 append 里被清回待复核。
        // 被取代方只留历史，它的账项不再参与判定。
        var skipped = new HashSet<string>(StringComparer.Ordinal) { supersededChangeSetId };
        var carriedChanges = await CarryIntoWinnerAsync(
                caller, bookId, branchId, winningChangeSetId, loserOutstanding,
                ledger.ConflictDocsByChangeSet.GetValueOrDefault(winningChangeSetId), cancellation)
            .ConfigureAwait(false);

        // 胜出账、被取代账、并入的欠账、冲突标记的解除、回执意图：**同一个 core 事务**。
        // 崩溃不会留下“旧账已转 Superseded 但欠账没并进来”的丢账，也不会留下没有回执的裁决。
        try
        {
            // 并入的欠账先于冲突标记：同一条胜出账项只写一次，并入时已按胜出方剩余的冲突来源标好。
            var records = new RecordBatch();
            records.Add(new NovelRecordChange(
                NovelReviewRecordKinds.ChangeSet, winningChangeSetId, updatedWinnerJson,
                ExpectedRevision: winnerRecord.Revision, CreateOnly: false));
            records.Add(new NovelRecordChange(
                NovelReviewRecordKinds.ChangeSet, supersededChangeSetId,
                JsonSerializer.Serialize(updatedLoser, BatchJson2.Options),
                ExpectedRevision: loserRecord.Revision, CreateOnly: false));
            records.AddRange(carriedChanges);
            records.AddRange(ConflictItemChanges(ledger, skipped));
            records.Add(new NovelRecordChange(
                NovelReviewRecordKinds.SupersedeIntent, intentId,
                JsonSerializer.Serialize(
                    new SupersedeIntentBody(
                        requestId, winningChangeSetId, supersededChangeSetId,
                        fingerprint, updatedWinnerJson, caller.Actor.Id, reason),
                    BatchJson2.Options),
                CreateOnly: true));
            await AppendManyOrThrowAsync(
                caller, bookId, branchId, $"{requestId}:supersede", records.Changes, cancellation)
                .ConfigureAwait(false);
        }
        catch (NovelException)
        {
            // 并发同 requestId：按持久回执意图的**指纹**认赢家，不拿“当前账本长什么样”猜。
            var winner = await _store.GetRecordAsync(
                bookId, branchId, NovelReviewRecordKinds.SupersedeIntent, intentId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (winner is null)
            {
                throw;
            }

            var stored = ReadJsonOrThrow<SupersedeIntentBody>(winner.BodyJson, intentId);
            if (!string.Equals(stored.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw;
            }

            return Materialize(
                ReadJsonOrThrow<ChangeSetBody>(stored.ResultBodyJson, intentId), stored.WinningChangeSetId);
        }

        await TryCloseAsync(caller, bookId, branchId, winningChangeSetId, cancellation).ConfigureAwait(false);
        return Materialize(updatedWinner, winningChangeSetId);
    }

    /// <summary>取代回执意图：规范载荷指纹 + 当初写入的胜出方 body（重放原样返回）。</summary>
    internal sealed record SupersedeIntentBody(
        string RequestId,
        string WinningChangeSetId,
        string SupersededChangeSetId,
        string Fingerprint,
        string ResultBodyJson,
        string ActorId,
        string Reason);

    /// <summary>取代的规范载荷指纹（含双方改动集、理由与操作者）。</summary>
    private static string SupersedeFingerprint(
        string winningChangeSetId, string supersededChangeSetId, string reason, string actorId)
        => Hash(JsonSerializer.Serialize(new
        {
            winningChangeSetId,
            supersededChangeSetId,
            reason,
            actorId,
        }));

    /// <summary>批准回执意图：规范载荷指纹 + 当初写入的改动集 body（重放原样返回）。</summary>
    internal sealed record ApprovalIntentBody(
        string RequestId,
        string ChangeSetId,
        string Fingerprint,
        string ResultBodyJson,
        string ActorId);

    /// <summary>按审校报告清账的回执意图：规范载荷指纹 + 当初写入的账项 body（重放原样返回）。</summary>
    internal sealed record VerificationIntentBody(
        string RequestId,
        string ImpactItemId,
        string ReviewReportId,
        string Fingerprint,
        string ResultBodyJson);

    /// <summary>批准的规范载荷指纹（含 CAS 修订、范围、理由与操作者）。</summary>
    private static string ApprovalFingerprint(NovelRepairScopeApproval approval, string actorId)
        => Hash(JsonSerializer.Serialize(new
        {
            approval.ChangeSetId,
            documents = approval.DocumentIds.OrderBy(id => id, StringComparer.Ordinal),
            blocks = approval.BlockIds?
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new
                {
                    documentId = pair.Key,
                    blockIds = pair.Value.OrderBy(id => id, StringComparer.Ordinal),
                }),
            approval.AllowsPriorChapters,
            approval.ExpectedRevision,
            approval.Reason,
            actorId,
        }, BatchJson2.Options));

    private static bool SameBlockScope(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? left,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var other)
                || other.Count != pair.Value.Count
                || !other.All(block => pair.Value.Contains(block, StringComparer.Ordinal)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>证据指纹：证据修订向量 + 目标文档 + 基线修订（证据一变指纹即失效）。</summary>
    internal static string EvidenceFingerprint(ImpactItem item)
        => Hash(JsonSerializer.Serialize(new
        {
            item.TargetDocumentId,
            item.BaselineRevision,
            evidence = item.EvidenceSources
                .OrderBy(source => source.DocumentId, StringComparer.Ordinal)
                .ThenBy(source => source.BlockId, StringComparer.Ordinal)
                .Select(source => new { source.DocumentId, source.BlockId, source.Revision }),
        }, BatchJson2.Options));

    /// <summary>
    /// 清账判定：报告必须真实存在、来自同一固定快照、覆盖目标文档且无未解决高影响发现；
    /// 证据修订非空且与当前快照一致；目标文档当前修订等于被验证修订。
    /// </summary>
    private async ValueTask<(bool Cleared, string Failure)> EvaluateVerificationAsync(
        NovelCaller caller, string bookId, string branchId, ImpactItem item,
        VerificationRecord record, NovelSnapshot snapshot, CancellationToken cancellation)
    {
        if (!record.Passed)
        {
            return (false, "reported-not-passed");
        }

        if (record.EvidenceRevisions.Count == 0)
        {
            // 全称空集会绕过核对：没有证据不清账。
            return (false, "evidence-empty");
        }

        if (!string.Equals(record.TargetDocumentId, item.TargetDocumentId, StringComparison.Ordinal))
        {
            return (false, "target-mismatch");
        }

        var currentTarget = snapshot.DocumentRevisions.GetValueOrDefault(record.TargetDocumentId);
        if (currentTarget == 0 || currentTarget != record.TargetRevisionVerified)
        {
            return (false, $"stale-target:current-r{currentTarget}");
        }

        foreach (var evidence in record.EvidenceRevisions)
        {
            if (snapshot.DocumentRevisions.GetValueOrDefault(evidence.DocumentId) != evidence.Revision)
            {
                return (false, $"stale-evidence:{evidence.DocumentId}@r{evidence.Revision}");
            }
        }

        if (string.IsNullOrWhiteSpace(record.ReviewReportId))
        {
            return (false, "review-report-missing");
        }

        var reportRecord = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.Report, record.ReviewReportId!,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        var report = NovelReviewService.TryReadReport(reportRecord?.BodyJson);
        if (report is null)
        {
            return (false, "review-report-not-found");
        }

        if (!report.ScannedDocumentIds.Contains(record.TargetDocumentId, StringComparer.Ordinal))
        {
            return (false, "review-report-does-not-cover-target");
        }

        if (report.UnscannedDocumentIds.Contains(record.TargetDocumentId, StringComparer.Ordinal))
        {
            return (false, "review-report-marked-target-unscanned");
        }

        if (report.InputSnapshot.DocumentRevisions.GetValueOrDefault(record.TargetDocumentId) !=
            record.TargetRevisionVerified)
        {
            return (false, "review-report-snapshot-mismatch");
        }

        // 证据必须**真的被读过**：账项的每个证据来源文档要么在报告的扫描范围里、要么进了报告的 ReadSet，
        // 且报告快照里该文档的修订等于当前快照修订。只看目标文档的“干净报告”不能替账项作证——
        // “第 1 章受设定改动影响”这类语义账项，需要报告真的读过那份设定（否则等于无证据清账）。
        foreach (var evidenceDocumentId in item.EvidenceSources
                     .Select(source => source.DocumentId)
                     .Distinct(StringComparer.Ordinal))
        {
            var readByReport = report.ScannedDocumentIds.Contains(evidenceDocumentId, StringComparer.Ordinal)
                || report.ReadSet.Any(reference =>
                    string.Equals(reference.DocumentId, evidenceDocumentId, StringComparison.Ordinal));
            var currentEvidenceRevision = snapshot.DocumentRevisions.GetValueOrDefault(evidenceDocumentId);
            var reportEvidenceRevision = report.InputSnapshot.DocumentRevisions.GetValueOrDefault(evidenceDocumentId);
            if (!readByReport || currentEvidenceRevision == 0 || reportEvidenceRevision != currentEvidenceRevision)
            {
                return (false, $"review-report-missing-evidence:{evidenceDocumentId}");
            }
        }

        var blocking = report.Findings.FirstOrDefault(finding =>
            finding.Kind == FindingKind.VerifiableConflict &&
            finding.Severity is FindingSeverity.Critical or FindingSeverity.Major &&
            finding.Evidence.Any(evidence => evidence.DocumentId == record.TargetDocumentId) &&
            finding.Status == FindingStatus.Open);
        if (blocking is not null)
        {
            return (false, $"review-report-open-finding:{blocking.Id}");
        }

        if (!report.CoverageComplete && report.UnknownAreas.Count > 0)
        {
            // 报告自己声明了未覆盖区域：不能拿它清账。
            return (false, "review-report-coverage-incomplete");
        }

        if (report.InputSnapshot.Revision > snapshot.Revision)
        {
            return (false, "review-report-from-newer-snapshot");
        }

        return (true, string.Empty);
    }

    /// <summary>读取账项并带回读到它时的记录修订（读改写调用方的 CAS 依据，#1050）。</summary>
    private async ValueTask<(ImpactItem Item, long Revision)> RequireItemAsync(
        NovelCaller caller, string bookId, string branchId, string impactItemId,
        CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.ImpactItem, impactItemId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, $"impact item {impactItemId} not found");
        return (
            MaterializeItem(ReadJsonOrThrow<ImpactItemBody>(record.BodyJson, impactItemId), impactItemId),
            record.Revision);
    }

    private async ValueTask UpsertItemAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string changeSetId, string documentId,
        IReadOnlyList<NovelSourceRef> evidence, DependencyKind kind, long baselineRevision,
        ImpactState state, string reason, CancellationToken cancellation)
    {
        var item = new ImpactItemBody(
            changeSetId, documentId, evidence, kind.ToString(), baselineRevision, state.ToString(),
            reason, null, null);
        await AppendOrThrowAsync(
            caller, request.BookId, request.BranchId,
            $"item:{request.TransactionId}:{changeSetId}:{documentId}:{reason}",
            NovelReviewRecordKinds.ImpactItem, $"{changeSetId}--{documentId}",
            JsonSerializer.Serialize(item, BatchJson2.Options), createOnly: true, cancellation)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 账项更新变更（非 createOnly）：<paramref name="expectedRevision"/> 必须是调用方**读到该账项时**的记录修订，
    /// 而不是写入前重读的修订——否则 CAS 只覆盖“重读 → 写入”一瞬，读与写之间别人提交的修改会被旧内容静默覆盖（#1050）。
    /// </summary>
    private static NovelRecordChange ItemUpdateChange(ImpactItem item, long expectedRevision)
        => new(
            NovelReviewRecordKinds.ImpactItem, item.Id,
            JsonSerializer.Serialize(BodyOf(item), BatchJson2.Options),
            ExpectedRevision: expectedRevision, CreateOnly: false);

    /// <summary>
    /// 单独更新账项（无附带记录）：CAS 用调用方读到账项时的修订，不在内部重读；
    /// 冲突抛出 <see cref="NovelException"/>（store 的冲突码，通常是 StaleRevision）且不写入任何内容。
    /// </summary>
    private ValueTask UpdateItemAsync(
        NovelCaller caller, string bookId, string branchId, string requestId, ImpactItem item,
        long expectedRevision, CancellationToken cancellation)
        => AppendManyOrThrowAsync(
            caller, bookId, branchId, requestId, [ItemUpdateChange(item, expectedRevision)], cancellation);

    /// <summary>
    /// 只读活性判定：Synchronized 必须仍能凭存下的验证记录（+ 真实报告 + 当前修订）成立；
    /// Waived 必须仍与证据指纹一致。既有终态 JSON 不变，只是读路径如实降级。
    /// </summary>
    private async ValueTask<bool> IsLiveAsync(
        NovelCaller caller, string bookId, string branchId, NovelSnapshot snapshot, ImpactItem item,
        CancellationToken cancellation)
    {
        if (item.State == ImpactState.Synchronized)
        {
            if (item.VerificationId is not { } verificationId)
            {
                return false;
            }

            var verificationRecord = await _store.GetRecordAsync(
                bookId, branchId, NovelReviewRecordKinds.Verification, verificationId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            var verification = verificationRecord is null
                ? null
                : ReadJson<VerificationEnvelope>(verificationRecord.BodyJson);
            return verification is not null &&
                verification.TargetRevisionVerified ==
                    snapshot.DocumentRevisions.GetValueOrDefault(verification.TargetDocumentId) &&
                verification.TargetRevisionVerified == item.BaselineRevision &&
                verification.EvidenceRevisions.Count > 0 &&
                verification.EvidenceRevisions.All(evidence =>
                    snapshot.DocumentRevisions.GetValueOrDefault(evidence.DocumentId) == evidence.Revision);
        }

        if (item.State == ImpactState.Waived)
        {
            var waiverRecord = await _store.GetRecordAsync(
                bookId, branchId, NovelReviewRecordKinds.Waiver, $"{item.Id}:waive",
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            var waiver = waiverRecord is null ? null : ReadJson<EvidenceWaiver>(waiverRecord.BodyJson);
            return waiver is not null && waiver.EvidenceFingerprint == EvidenceFingerprint(item) &&
                snapshot.DocumentRevisions.GetValueOrDefault(item.TargetDocumentId) == item.BaselineRevision;
        }

        return true;
    }

    /// <summary>
    /// 证据失效重验：已清账/已豁免账项的验证证据、目标修订或豁免指纹与当前状态不一致
    /// → 回 <see cref="ImpactState.NeedsVerification"/>（旧“通过”不能复用，豁免不是永久屏蔽）。
    /// </summary>
    private async ValueTask RevalidateAsync(
        NovelCaller caller, string bookId, string branchId, CancellationToken cancellation)
    {
        var snapshot = await _store.GetSnapshotAsync(bookId, branchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);
        if (snapshot is null)
        {
            return;
        }

        var records = await QueryKindAsync(
            caller, bookId, branchId, NovelReviewRecordKinds.ImpactItem, cancellation).ConfigureAwait(false);
        foreach (var record in records)
        {
            var body = ReadJson<ImpactItemBody>(record.BodyJson);
            if (body is null ||
                (body.State != nameof(ImpactState.Synchronized) &&
                    body.State != nameof(ImpactState.Waived)))
            {
                continue;
            }

            var item = MaterializeItem(body, record.RecordId);
            // 本次读到该账项时的修订：降级写入的 CAS 依据（#1050），不在写入前重读。
            var itemRevision = record.Revision;
            var current = snapshot.DocumentRevisions.GetValueOrDefault(item.TargetDocumentId);
            var invalid = current == 0 || current != item.BaselineRevision;

            if (!invalid && item.State == ImpactState.Synchronized && item.VerificationId is { } verificationId)
            {
                var verificationRecord = await _store.GetRecordAsync(
                    bookId, branchId, NovelReviewRecordKinds.Verification, verificationId,
                    caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
                var verification = verificationRecord is null
                    ? null
                    : ReadJson<VerificationEnvelope>(verificationRecord.BodyJson);
                invalid = verification is null ||
                    verification.TargetRevisionVerified != current ||
                    verification.EvidenceRevisions.Any(evidence =>
                        snapshot.DocumentRevisions.GetValueOrDefault(evidence.DocumentId) != evidence.Revision);
            }

            if (!invalid && item.State == ImpactState.Waived)
            {
                var waiverRecord = await _store.GetRecordAsync(
                    bookId, branchId, NovelReviewRecordKinds.Waiver, $"{item.Id}:waive",
                    caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
                var waiver = waiverRecord is null
                    ? null
                    : ReadJson<EvidenceWaiver>(waiverRecord.BodyJson);
                invalid = waiver is null || waiver.EvidenceFingerprint != EvidenceFingerprint(item);
            }

            if (invalid)
            {
                try
                {
                    await UpdateItemAsync(
                        caller, bookId, branchId, $"revalidate:{item.Id}:{current}",
                        item with { State = ImpactState.NeedsVerification, VerificationId = null },
                        itemRevision, cancellation).ConfigureAwait(false);
                }
                catch (NovelException conflict) when (conflict.Failure.Code == NovelErrorCodes.StaleRevision)
                {
                    // 读到之后该账项已被别的写入者提交：较新的写入者状态为准，跳过、不覆盖也不让整次分析失败；
                    // 下一次 revalidate 会按新状态重新核对（仍失效则再降级）。其他错误照常抛出。
                }
            }
        }
    }

    private async ValueTask TryCloseAsync(
        NovelCaller caller, string bookId, string branchId, string changeSetId,
        CancellationToken cancellation)
    {
        var items = await GetItemsAsync(caller, bookId, branchId, changeSetId, cancellation)
            .ConfigureAwait(false);
        var open = items.Any(item => item.State is not (ImpactState.Synchronized or ImpactState.Waived));
        var record = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.ChangeSet, changeSetId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (record is null)
        {
            return;
        }

        var body = ReadJson<ChangeSetBody>(record.BodyJson)!;
        if (IsSuperseded(body))
        {
            // 被作者取代的旧账是历史：既不再变回 Open，也不抢着关掉。
            return;
        }

        var targetStatus = open ? ChangeSetStatus.Open : ChangeSetStatus.Closed;
        if (body.Status == targetStatus.ToString())
        {
            return;
        }

        await AppendOrThrowAsync(
            caller, bookId, branchId, $"close:{changeSetId}:{targetStatus}",
            NovelReviewRecordKinds.ChangeSet, changeSetId,
            JsonSerializer.Serialize(body with { Status = targetStatus.ToString() }, BatchJson2.Options),
            createOnly: false, cancellation, expectedRevision: record.Revision).ConfigureAwait(false);
    }

    /// <summary>
    /// 已被取代的改动集是只读历史：它未清的欠账已并入取代者，在它上面批准修稿、出计划、验证、延期或豁免都会
    /// 制造第二份账，一律拒绝（<c>novel/invalid-state</c>）。改动集不存在时交给各入口自己的规则处理。
    /// </summary>
    private async ValueTask RequireLiveChangeSetAsync(
        NovelCaller caller, string bookId, string branchId, string changeSetId, string operation,
        CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.ChangeSet, changeSetId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (record is not null)
        {
            ThrowIfHistory(ReadJsonOrThrow<ChangeSetBody>(record.BodyJson, changeSetId), changeSetId, operation);
        }
    }

    /// <summary>改动集已被取代则以 <c>novel/invalid-state</c> 拒绝（修稿提案的登记与应用也走这条规则）。</summary>
    internal static void ThrowIfHistory(ChangeSetBody body, string changeSetId, string operation)
    {
        if (IsSuperseded(body))
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"改动集 {changeSetId} 已被 {body.SupersededBy ?? "更新的意图"} 取代，只保留为历史；"
                + $"{operation} 只能在生效的改动集上进行（它未清的欠账已并入取代者）");
        }
    }

    /// <summary>
    /// 本账仍有被同源冲突挡住的账项则拒绝（错误码 <c>novel/continuity-conflict</c>）。
    /// 作者的出路有两条：选定以哪个改动集为准（取代），或豁免这些账项——豁免后本账不再被挡住
    /// （对端仍算未清，导出照旧阻塞，不会被当成“全书无矛盾”）。
    /// </summary>
    private async ValueTask ThrowIfConflictedAsync(
        NovelCaller caller, string bookId, string branchId, string changeSetId, CancellationToken cancellation)
    {
        var items = await GetItemsAsync(caller, bookId, branchId, changeSetId, cancellation).ConfigureAwait(false);
        if (!items.Any(item => item.State == ImpactState.Conflict))
        {
            return;
        }

        var ledger = await ReadLedgerAsync(
            caller, bookId, branchId, new Dictionary<string, ChangeSetBody>(StringComparer.Ordinal), cancellation)
            .ConfigureAwait(false);
        var peers = ledger.ConflictPeers.TryGetValue(changeSetId, out var conflicting)
            ? conflicting
            : [];
        throw new NovelException(
            NovelProductionErrorCodes.ContinuityConflict,
            $"改动集 {changeSetId} 与 {string.Join(", ", peers)} 改了同一来源文档且没有作者取代关系；"
            + "需先由作者选定以哪个改动集为准（取代）或豁免这些账项，冲突解除前不能计划修稿/验证清账/导出");
    }

    /// <summary>
    /// 一次 core 事务写入多条记录（ChangeSet + 全部 ImpactItem + 水位）：不允许逐条写，
    /// 否则崩溃会留下永久半账。
    /// </summary>
    private async ValueTask AppendManyOrThrowAsync(
        NovelCaller caller, string bookId, string branchId, string requestId,
        IReadOnlyList<NovelRecordChange> changes, CancellationToken cancellation)
    {
        if (changes.Count == 0)
        {
            return;
        }

        var result = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(requestId, bookId, branchId, changes),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (result.Status == NovelCommitStatus.Committed)
        {
            return;
        }

        throw new NovelException(
            result.Conflict?.Code ?? result.Denied?.Code ?? NovelErrorCodes.InvalidRequest,
            "continuity records rejected: " + (result.Conflict?.Message ?? result.Denied?.Message));
    }

    private async ValueTask AppendOrThrowAsync(
        NovelCaller caller, string bookId, string branchId, string requestId,
        string kind, string recordId, string bodyJson, bool createOnly, CancellationToken cancellation,
        long? expectedRevision = null)
    {
        var result = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                requestId, bookId, branchId,
                [new NovelRecordChange(kind, recordId, bodyJson, expectedRevision, createOnly)]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (result.Status == NovelCommitStatus.Committed)
        {
            return;
        }

        throw new NovelException(
            result.Conflict?.Code ?? result.Denied?.Code ?? NovelErrorCodes.InvalidRequest,
            $"continuity record rejected: {kind}/{recordId}: " +
            $"{result.Conflict?.Message ?? result.Denied?.Message}");
    }

    private async ValueTask<List<NovelRecordView>> QueryKindAsync(
        NovelCaller caller, string bookId, string branchId, string kind, CancellationToken cancellation)
    {
        var results = new List<NovelRecordView>();
        string? after = null;
        while (true)
        {
            var page = await _store.QueryRecordsAsync(
                new NovelRecordQuery(bookId, branchId, kind, Limit: 100, AfterRecordId: after),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            results.AddRange(page);
            if (page.Count < 100)
            {
                return results;
            }

            after = page[^1].RecordId;
        }
    }

    private const string ClaimInflight = "inflight";

    private const string ClaimDone = "done";

    private const string ClaimUnknown = "unknown";

    internal sealed record AnalysisClaimBody(
        string RequestId,
        string PayloadHash,
        string PayloadJson,
        string Nonce,
        string Status,
        string? ChangeSetId,
        string? Error);

    internal sealed record WatermarkBody(
        string BookId,
        string BranchId,
        long Sequence,
        DateTimeOffset At);

    internal sealed record SemanticCitation(string DocumentId, string Reason, NovelSourceRef Evidence);

    /// <summary>送进语义扫描提示的一块真实正文（JSON 形状固定，便于回放核对）。</summary>
    internal sealed record ExcerptBlock(string DocumentId, string BlockId, long Revision, string Text);

    /// <summary>水位记录 id（按书/分支）。</summary>
    internal static string WatermarkRecordId(string bookId, string branchId) => $"{bookId}--{branchId}";

    /// <summary>只推进水位（没有正文变化的事务用；仍走 core 记录的 CAS）。</summary>
    internal static async ValueTask AdvanceWatermarkAsync(
        INovelStore store, NovelCaller caller, string bookId, string branchId, long sequence,
        CancellationToken cancellation)
    {
        var watermarkId = WatermarkRecordId(bookId, branchId);
        var existing = await store.GetRecordAsync(
            bookId, branchId, NovelReviewRecordKinds.Watermark, watermarkId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        var result = await store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"watermark:{bookId}:{branchId}:{sequence}",
                bookId,
                branchId,
                [
                    new NovelRecordChange(
                        NovelReviewRecordKinds.Watermark,
                        watermarkId,
                        JsonSerializer.Serialize(
                            new WatermarkBody(bookId, branchId, sequence, DateTimeOffset.UtcNow),
                            BatchJson2.Options),
                        ExpectedRevision: existing?.Revision,
                        CreateOnly: existing is null),
                ]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (result.Status != NovelCommitStatus.Committed
            && result.Conflict?.Code is not (NovelErrorCodes.StaleRevision or NovelErrorCodes.AlreadyExists))
        {
            throw new NovelException(
                result.Conflict?.Code ?? result.Denied?.Code ?? NovelErrorCodes.InvalidRequest,
                "continuity watermark rejected");
        }
    }

    private static IReadOnlyList<NovelSourceRef> ChangedSources(ImpactAnalysisRequest request)
        => [.. request.Changes
            .SelectMany(change => change.ChangedBlockIds.Select(blockId => new NovelSourceRef(
                change.DocumentId, blockId, change.Revision)))];

    /// <summary>账项记录 id（同一事务账 + 同一文档 = 同一条账项）。</summary>
    internal static string ItemRecordId(string changeSetId, string documentId)
        => $"{changeSetId}--{documentId}";

    private static NovelRecordChange NewItemChange(string changeSetId, string documentId, ImpactItemBody body)
        => new(
            NovelReviewRecordKinds.ImpactItem,
            ItemRecordId(changeSetId, documentId),
            JsonSerializer.Serialize(body, BatchJson2.Options),
            CreateOnly: true);

    /// <summary>把“该 requestId 已由既有账满足”写成 done claim（供后续异载荷检测与重放）。</summary>
    private async ValueTask CreateClaimDoneAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string requestId, string claimId,
        string payloadHash, string payload, string nonce, string changeSetId, CancellationToken cancellation)
    {
        var done = new AnalysisClaimBody(
            requestId, payloadHash, payload, nonce, ClaimDone, changeSetId, null);
        var result = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                // core 幂等键按**请求**绑定（与 claim 准入一致）：不同 requestId 访问同一份账
                // 各自是合法的独立请求，不能共用一个 core 键而互相 request-conflict。
                $"claim:{requestId}", request.BookId, request.BranchId,
                [
                    new NovelRecordChange(
                        NovelReviewRecordKinds.AnalysisClaim, claimId,
                        JsonSerializer.Serialize(done, BatchJson2.Options), CreateOnly: true),
                ]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (result.Status == NovelCommitStatus.Committed)
        {
            return;
        }

        // 并发同 requestId：以持久 claim 为准，身份不一致就是冲突。
        var winner = await ReadClaimAsync(caller, request, claimId, cancellation).ConfigureAwait(false);
        if (winner is null || !string.Equals(winner.PayloadHash, payloadHash, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.RequestConflict,
                "impact analysis request identity could not be persisted consistently");
        }
    }

    /// <summary>同事务账的来源向量必须与请求一致（文档/块/修订全都相同），否则拒绝复用。</summary>
    private static void ValidateSameTransactionSources(
        ChangeSetBody existing, IReadOnlyList<NovelSourceRef> requested, string changeSetId)
    {
        static string Key(NovelSourceRef source)
            => $"{source.DocumentId}#{source.BlockId}@{source.Revision}";

        var expected = existing.ChangedSources.Select(Key).OrderBy(key => key, StringComparer.Ordinal).ToList();
        var actual = requested.Select(Key).OrderBy(key => key, StringComparer.Ordinal).ToList();
        if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.RequestConflict,
                $"transaction {changeSetId} 的改动来源与账本记录不一致；不能拿别的改动复用这份账");
        }
    }

    /// <summary>
    /// 每个 change 的 (documentId, revision, contentHash) 必须是**真实**的：文档该修订存在，
    /// 且不可变内容哈希与声明一致。恶意构造的假修订/假哈希不允许参与建账。
    /// </summary>
    private async ValueTask ValidateChangesAgainstStoreAsync(
        NovelCaller caller, ImpactAnalysisRequest request, CancellationToken cancellation)
    {
        foreach (var change in request.Changes)
        {
            if (change.Revision <= 0)
            {
                throw new NovelException(
                    NovelErrorCodes.InvalidRequest, $"change {change.DocumentId} 缺少有效修订号");
            }

            var document = await _store.GetDocumentAsync(
                new NovelDocumentQuery(request.BookId, request.BranchId, change.DocumentId, change.Revision),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (document is null)
            {
                throw new NovelException(
                    NovelErrorCodes.SourceUnresolved,
                    $"change {change.DocumentId}@r{change.Revision} 在分支上不存在");
            }

            if (!string.IsNullOrEmpty(change.ContentHash)
                && !string.Equals(document.ContentHash, change.ContentHash, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.SourceUnresolved,
                    $"change {change.DocumentId}@r{change.Revision} 的内容哈希与真实修订不符");
            }
        }
    }

    /// <summary>claim 载荷规范形态：同一 requestId 的任何输入差异都必须体现出来。</summary>
    private static string CanonicalPayload(ImpactAnalysisRequest request, IReadOnlyList<NovelSourceRef> sources)
        => JsonSerializer.Serialize(new
        {
            request.BookId,
            request.BranchId,
            request.TransactionId,
            request.UserIntent,
            request.Supersedes,
            changes = request.Changes.Select(change => new
            {
                change.DocumentId,
                change.Revision,
                change.PreviousRevision,
                change.ContentHash,
                blocks = change.ChangedBlockIds.OrderBy(id => id, StringComparer.Ordinal),
            }),
            sources,
        }, BatchJson2.Options);

    private async ValueTask<AnalysisClaimBody?> ReadClaimAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string claimId, CancellationToken cancellation)
    {
        var record = await _store.GetRecordAsync(
            request.BookId, request.BranchId, NovelReviewRecordKinds.AnalysisClaim, claimId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        return record is null ? null : ReadJsonOrThrow<AnalysisClaimBody>(record.BodyJson, claimId);
    }

    private async ValueTask UpdateClaimAsync(
        NovelCaller caller, ImpactAnalysisRequest request, string claimId, long expectedRevision,
        AnalysisClaimBody body, CancellationToken cancellation)
    {
        await AppendOrThrowAsync(
            caller, request.BookId, request.BranchId, $"claim-update:{claimId}:{body.Status}",
            NovelReviewRecordKinds.AnalysisClaim, claimId,
            JsonSerializer.Serialize(body, BatchJson2.Options),
            createOnly: false, cancellation, expectedRevision: expectedRevision).ConfigureAwait(false);
    }

    /// <summary>
    /// 语义扫描提示：带上**固定快照里的真实正文**（改动块全给，其它文档限量取样），
    /// 要求模型逐条引用 <c>doc#block@rev</c>；引用不存在的块一律丢弃（不伪造证据）。
    /// </summary>
    private NovelGenerationRequest BuildSemanticPrompt(
        ImpactAnalysisRequest request, NovelSnapshot snapshot, IReadOnlyList<ExcerptBlock> excerpts)
        => new(
            $"impact:{request.TransactionId}",
            "你是连续性编辑。判断哪些文档受本次改动影响，输出 JSON 数组 "
            + "[{documentId,blockId,reason}]。blockId 必须是给定正文里出现过的块；"
            + "只报有依据的，不猜；没有影响就返回空数组。",
            JsonSerializer.Serialize(
                new
                {
                    intent = request.UserIntent,
                    changed = request.Changes,
                    documents = snapshot.DocumentRevisions,
                    excerpts,
                },
                BatchJson2.Options));

    /// <summary>固定快照的实际正文窗口：改动文档全块（限长），其它文档取样，避免“只给 id 让模型猜”。</summary>
    private async ValueTask<List<ExcerptBlock>> LoadExcerptsAsync(
        NovelCaller caller, ImpactAnalysisRequest request, NovelSnapshot snapshot, CancellationToken cancellation)
    {
        var excerpts = new List<ExcerptBlock>();
        foreach (var entry in snapshot.DocumentRevisions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var isChanged = request.Changes.Any(change => change.DocumentId == entry.Key);
            var document = await _store.GetDocumentAsync(
                new NovelDocumentQuery(request.BookId, request.BranchId, entry.Key, entry.Value),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (document is null)
            {
                continue;
            }

            var limit = isChanged ? 24 : 4;
            excerpts.AddRange(document.Blocks
                .Take(limit)
                .Select(block => new ExcerptBlock(
                    entry.Key,
                    block.BlockId,
                    document.Revision,
                    block.Text.Length > 400 ? block.Text[..400] : block.Text)));
        }

        return excerpts;
    }

    /// <summary>
    /// 解析语义候选：引用必须是固定快照里真实存在的块；伪造/不存在的引用一律丢弃
    /// （整批不可解析则返回 <c>null</c>，由调用方标记 Uncovered），
    /// 同时回报“声称影响了某个真实文档、但引用定位不到块”的文档集：
    /// 它们的账项原因为 <c>semantic-candidate-unverifiable</c>（覆盖缺口），
    /// 不能摆在 <c>semantic-scan-no-match</c>（“查过，没命中”）。
    /// </summary>
    private static (List<SemanticCitation>? Citations, HashSet<string> Unverifiable) ParseSemanticCitations(
        string? raw,
        ImpactAnalysisRequest request,
        NovelSnapshot snapshot,
        IReadOnlyList<ExcerptBlock> excerpts)
    {
        var unverifiable = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, unverifiable);
        }

        var parsed = NovelEnvelopeJson.TryParseArray<NovelContinuityService.SemanticCitationEnvelope>(raw);
        if (parsed is null)
        {
            return (null, unverifiable);
        }

        var citations = new List<SemanticCitation>();
        foreach (var candidate in parsed)
        {
            if (string.IsNullOrWhiteSpace(candidate.DocumentId)
                || !snapshot.DocumentRevisions.TryGetValue(candidate.DocumentId, out var revision))
            {
                // 指向快照里不存在的文档：既不是账项目标，也不能当证据（纯伪造，不记账）。
                continue;
            }

            if (candidate.BlockId is not { } blockId
                || !excerpts.Any(block =>
                    string.Equals(block.DocumentId, candidate.DocumentId, StringComparison.Ordinal)
                    && string.Equals(block.BlockId, blockId, StringComparison.Ordinal)))
            {
                // 伪造来源：不接受（也不能用它当 Exact 证据），并把该文档记成“候选无法核实”。
                unverifiable.Add(candidate.DocumentId!);
                continue;
            }

            citations.Add(new SemanticCitation(
                candidate.DocumentId,
                string.IsNullOrWhiteSpace(candidate.Reason) ? "semantic-candidate" : candidate.Reason!,
                new NovelSourceRef(candidate.DocumentId, blockId, revision)));
        }

        return (citations, unverifiable);
    }

    private const string NovelRecordKindsForChangeSet = NovelReviewRecordKinds.ChangeSet;

    private static ChangeSet Materialize(ChangeSetBody body, string changeSetId) => new(
        changeSetId, body.BookId, body.BranchId, body.BeforeSnapshotRevision, body.IntentRevision,
        body.ChangedSources, body.UserIntent, body.AuthorizedRepairScope, body.Supersedes,
        Enum.TryParse<ChangeSetStatus>(body.Status, out var status) ? status : ChangeSetStatus.Open,
        body.SupersededBy,
        body.SupersededChangeSetIds ?? []);

    private static ImpactItem MaterializeItem(ImpactItemBody body, string itemId) => new(
        itemId, body.ChangeSetId, body.TargetDocumentId, body.EvidenceSources,
        Enum.TryParse<DependencyKind>(body.DependencyKind, out var kind) ? kind : DependencyKind.Exact,
        body.BaselineRevision,
        Enum.TryParse<ImpactState>(body.State, out var state) ? state : ImpactState.Unscanned,
        body.Reason, body.RepairProposalId, body.VerificationId);

    private static string Hash(string text)
        => Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    private static T? ReadJson<T>(string json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, BatchJson2.Options);
        }
        catch (JsonException)
        {
            // 记录损坏不能静默当空/完整。
            throw new NovelException(NovelErrorCodes.Corrupt, $"continuity record body is corrupt: {typeof(T).Name}");
        }
    }

    private static T ReadJsonOrThrow<T>(string json, string what)
        where T : class
        => ReadJson<T>(json)
            ?? throw new NovelException(NovelErrorCodes.Corrupt, $"continuity record body is empty: {what}");

    internal sealed record SemanticCitationEnvelope(string DocumentId, string? BlockId, string? Reason);
}
