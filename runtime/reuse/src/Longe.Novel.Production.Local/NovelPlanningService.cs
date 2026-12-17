using System.Text.Json;
using Longe.Novel.Core;
using Longe.Novel.Production;

namespace Longe.Novel.Production.Local;

/// <summary>
/// 开书规划服务（#1048）：候选概念、方向合成、创作契约、非正史大纲分支。
///
/// 纪律（Lead 2026-10-25 审查项）：
/// <list type="bullet">
/// <item>每个操作显式携带可信 <see cref="NovelCaller"/>；候选/变体/选向以 core 附属记录持久（审计），
/// 成为方向/计划的落盘一律经 <see cref="INovelStore.CommitAsync"/>（scope/actor 传递）。</item>
/// <item>requestId 幂等：同载荷重放原结果，不同载荷 <see cref="NovelErrorCodes.RequestConflict"/>；
/// 参与判定的载荷指纹（brief/options/scope/actor）不含任何“现在才采样”的时间戳。</item>
/// <item>外部模型调用前先持久 in-flight 意图（CreateOnly 即执行权），只有赢得持久执行权的调用才发模型；
/// 重启/并发再入一律 outcome-unknown，禁止静默重调或把 receipt 重放当第二次调用权。</item>
/// <item>选向/选中变体仅限 Human；不产生「用户已批准」伪造记录。</item>
/// </list>
/// </summary>
public sealed class NovelPlanningService : INovelPlanningService
{
    private readonly INovelStore _store;
    private readonly Func<INovelGenerationModel?> _modelResolver;
    private readonly Func<NovelModelStatus> _statusProbe;

    /// <summary>构造服务（resolver 逐调用求值）。</summary>
    public NovelPlanningService(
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

    /// <summary>
    /// 开书概念生成的概念步系统提示。**每个字段都写明类型**：真实模型（DeepSeek 一类）
    /// 不会猜，不写类型它就会把字符串数组给成单个字符串、把「三章」给成对象数组。
    /// </summary>
    /// <param name="count">本次要几个候选（<see cref="ConceptGenerationOptions.Count"/>，已校验夹取到 1–8）。
    /// 提示里的候选数必须与用户载荷里的 <c>options.count</c> 一致，不能写死——写死会让模型
    /// 在要 5 个时仍按 3 个回答，或在要 1 个时硬凑 3 个。</param>
    /// <remarks>
    /// 「<c>firstThreeChapters</c> 是 3 个字符串的数组」中的 3 是**字段语义**（前三章），
    /// 与候选数无关，任何 <paramref name="count"/> 下都不变。
    /// </remarks>
    public static string ConceptSystemPrompt(int count) =>
        $"你是网文开书策划。根据开书简报生成 {count} 个可比较的候选概念。"
        + "只输出一个 JSON 数组（外层是数组，不要包成对象），不要输出任何解释、标题或注释。"
        + "数组每一项是一个对象，字段与类型如下："
        + "title/storyPromise/protagonist/desireGap/coreConflict/sustainMechanism/"
        + "openingSample/rationale 是字符串；"
        + "minimalWorldRules/longTermRisks 是字符串数组；"
        + "firstThreeChapters 是 3 个字符串的数组（每个字符串概述一章，不要写成对象）。"
        + "作者排除的元素（brief.excluded）不要出现在 storyPromise、coreConflict、"
        + "sustainMechanism、minimalWorldRules 里，否定句也不要写；"
        + "排除项会单独写进创作契约。";

    internal sealed record InflightBody(
        string RequestId,
        string Fingerprint,
        string Operation,
        string? Provider,
        string? Model);

    internal sealed record ConceptRecordBody(
        string RequestId,
        string Fingerprint,
        ConceptGenerationResult? Result,
        string? InvalidReason,
        OpeningBrief? SourceBrief = null);

    /// <summary>变体记录体：公共合同 + 完整基底快照 + 逐项后果（对比用）。</summary>
    internal sealed record VariantRecordBody(
        string Fingerprint,
        OutlineVariant Variant,
        NovelSnapshot BaseSnapshot,
        IReadOnlyList<string> ImmediateConsequences,
        IReadOnlyList<string> LongTermConsequences,
        IReadOnlyList<string> CharacterMotivations,
        IReadOnlyList<string> ManuscriptChanges);

    internal sealed record SelectionRecordBody(
        string RequestId,
        string Fingerprint,
        string VariantId,
        long BaseBranchRevision,
        bool Conflict);

    /// <summary>概念生成请求的规范指纹（brief/options/scope/actor；不含任何时间戳）。</summary>
    /// <param name="brief">开书简报。</param>
    /// <param name="options">已归一化的生成选项。</param>
    /// <param name="caller">可信调用者。</param>
    public static string ConceptRequestFingerprint(
        OpeningBrief brief, ConceptGenerationOptions options, NovelCaller caller)
        => Fingerprint(new
        {
            operation = "generate-concepts",
            brief,
            options,
            caller.Scope,
            caller.Actor,
        });

    internal sealed record DirectionRecordBody(
        string RequestId,
        string Fingerprint,
        string ContractDocumentId,
        long ContractRevision,
        long? IntentRevision,
        IReadOnlyList<string> ConceptIds,
        IReadOnlyList<string> SeedDocumentIds,
        string TrialChapterPlanDocumentId,
        IReadOnlyList<string> ConceptSetIds,
        IReadOnlyList<string> BriefIds,
        IReadOnlyList<string> EffectiveExcluded);

    /// <inheritdoc />
    public async ValueTask<ConceptGenerationResult> GenerateConceptsAsync(
        string requestId, NovelCaller caller, OpeningBrief brief,
        ConceptGenerationOptions? options = null, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(brief);
        var normalized = (options ?? new ConceptGenerationOptions()).Validated();
        var recordId = ConceptRecordId(requestId);
        var fingerprint = ConceptRequestFingerprint(brief, normalized, caller);

        // 1) 已有确定结果（成功或确定的无效输出）→ 原样重放；不同载荷拒绝。
        var existing = await GetRecordAsync(
            caller, brief.BookId, "main", NovelRecordKinds.ConceptResult, recordId, cancellation)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            return ReplayConcept(existing.BodyJson, fingerprint);
        }

        // 2) 已有 in-flight 意图：未经人工处置不得再调用。
        var inflight = await GetRecordAsync(
            caller, brief.BookId, "main", NovelRecordKinds.PlanningInflight, recordId, cancellation)
            .ConfigureAwait(false);
        if (inflight is not null)
        {
            var body = BatchJson.FromJson<InflightBody>(inflight.BodyJson);
            if (body is not null && !string.Equals(body.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"requestId {requestId} was already used with a different opening brief");
            }

            throw new NovelException(
                NovelErrorCodes.OutcomeUnknown,
                $"concept generation {requestId} already has an unresolved in-flight call; " +
                "adopt the provider result or use a new requestId",
                retryable: true);
        }

        // 只有仍需要真正执行时才要求模型在场：成功结果的重放与未决 in-flight 的判定
        // 都先查原回执（模型路由下线/重启不影响重放，也不产生任何调用）。
        RequireModel(out var model);

        // 3) 只有赢得持久执行权的那次调用可以发模型。claim 记录 id 稳定、CreateOnly 作 CAS，
        //    但每次尝试用独立 nonce 的 append requestId：否则 core 会按“同 requestId 同载荷”
        //    把第二次 append 幂等回放成 Committed，让两个并发都以为自己赢了。
        await ClaimOrThrowUnknownAsync(
            caller, brief.BookId, "main", "concepts", recordId,
            new InflightBody(requestId, fingerprint, "generate-concepts",
                ModelStatus.Provider, ModelStatus.Model),
            requestId, cancellation).ConfigureAwait(false);

        var promptPayload = new
        {
            brief,
            options = normalized,
        };
        var raw = await model.GenerateAsync(
            new NovelGenerationRequest(
                $"concepts:{requestId}",
                ConceptSystemPrompt(normalized.Count),
                JsonSerializer.Serialize(promptPayload, BatchJson.Options),
                normalized.MaxOutputTokensPerCall),
            cancellation).ConfigureAwait(false);

        var envelopes = NovelEnvelopeJson.TryParseArray<ConceptEnvelope>(raw);
        var usable = envelopes?
            .Where(item => !string.IsNullOrWhiteSpace(item.Title) &&
                !string.IsNullOrWhiteSpace(item.StoryPromise) &&
                !string.IsNullOrWhiteSpace(item.CoreConflict))
            .ToArray() ?? [];
        var invalidReason = usable.Length == 0
            ? "model output is not a parseable concept array with required fields"
            : null;

        // 候选 id 全局唯一且跨生成稳定：同一 requestId 重放得到同一组 id，
        // 不同轮生成永不共用 id（作者从旧页面选向时不会静默采用另一轮方案）。
        var conceptSetId = $"set-{ShortHash(requestId)}";
        ConceptGenerationResult? result = invalidReason is null
            ? new ConceptGenerationResult(
                brief.BriefId,
                usable.Select((envelope, index) => new BookConcept(
                    $"{conceptSetId}-concept-{index + 1}",
                    envelope.Title, envelope.StoryPromise, envelope.Protagonist, envelope.DesireGap,
                    envelope.CoreConflict, envelope.SustainMechanism,
                    envelope.MinimalWorldRules ?? [], envelope.FirstThreeChapters ?? [],
                    envelope.OpeningSample ?? string.Empty, envelope.LongTermRisks ?? [],
                    envelope.Rationale ?? string.Empty)).ToArray(),
                ModelStatus,
                ModelCalls: 1,
                ConceptSetId: conceptSetId,
                SourceBrief: brief)
            : null;

        // 结果（含确定的无效输出）写一条稳定记录：同一 requestId 再次重放得到同一结果/同一失败，
        // 而不是永远 blocked。
        await AppendOrThrowAsync(
            caller, brief.BookId, "main",
            $"{requestId}:concept-result", NovelRecordKinds.ConceptResult, recordId,
            BatchJson.ToJson(new ConceptRecordBody(requestId, fingerprint, result, invalidReason, brief)),
            createOnly: true,
            conflictCode: NovelErrorCodes.RequestConflict,
            conflictMessage: $"concept result for {requestId} already exists",
            cancellation).ConfigureAwait(false);

        return result ?? throw new NovelException(
            NovelProductionErrorCodes.InvalidModelOutput,
            invalidReason ?? "model returned no usable concepts; refusing to fake output");
    }

    /// <inheritdoc />
    public async ValueTask<DirectionDecision> DecideDirectionAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, DirectionChoice choice,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(choice);
        caller.RequireHuman(nameof(DecideDirectionAsync));

        var fingerprint = Fingerprint(new
        {
            operation = "decide-direction",
            bookId,
            branchId,
            choice,
            caller.Scope,
            caller.Actor,
        });
        var prior = await GetRecordAsync(
            caller, bookId, branchId, NovelRecordKinds.DirectionDecision, requestId, cancellation)
            .ConfigureAwait(false);
        if (prior is not null)
        {
            var body = BatchJson.FromJson<DirectionRecordBody>(prior.BodyJson)
                ?? throw new NovelException(NovelErrorCodes.Corrupt, "malformed direction decision record");
            if (!string.Equals(body.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"requestId {requestId} was already used with a different direction choice");
            }

            return new DirectionDecision.Adopted(
                body.ContractDocumentId, body.ContractRevision,
                body.SeedDocumentIds, body.TrialChapterPlanDocumentId);
        }

        // 选向严格解析：每个被选 id 必须对应一条真实存放的候选记录（旧页面的 id 仍解析到
        // 它当时看到的那一轮），未知/跨书 id 直接拒绝——绝不回退到“当前轮”或“主角待定”。
        var baseResolution = await RequireConceptAsync(caller, bookId, choice.BaseConceptId, cancellation)
            .ConfigureAwait(false);
        var baseConcept = baseResolution?.Concept;
        var candidates = new List<(BookConcept Concept, OpeningBrief? Brief)>();
        if (baseResolution is { } basePicked)
        {
            candidates.Add((basePicked.Concept, basePicked.Brief));
        }

        var protagonistResolution = await RequireConceptAsync(
            caller, bookId, choice.ProtagonistFrom.FirstOrDefault(), cancellation).ConfigureAwait(false);
        var backgroundResolution = await RequireConceptAsync(
            caller, bookId, choice.BackgroundFrom.FirstOrDefault(), cancellation).ConfigureAwait(false);
        foreach (var resolution in new[] { protagonistResolution, backgroundResolution })
        {
            if (resolution is { } picked &&
                candidates.All(item => item.Concept.ConceptId != picked.Concept.ConceptId))
            {
                candidates.Add((picked.Concept, picked.Brief));
            }
        }

        // 作者原 brief 的排除项与本次选择的排除项合并（原话约束不会因为新页面没重填就丢失）。
        var effectiveExcluded = choice.Excluded
            .Concat(candidates.SelectMany(item => item.Brief?.Excluded ?? []))
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var briefIds = candidates
            .Select(item => item.Brief?.BriefId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        // 确定性互斥检查：排除项以“正向形式”出现才算冲突 → NeedsDecision（不静默忽略）。
        // 明确否定表达（“没有超能力/禁止系统流/不使用金手指”）只是遵守排除，不是违反；
        // 否定与正向并存或双重否定仍按冲突处理（保守，交作者拍板）。
        var contradictions = new List<Contradiction>();

        foreach (var excluded in effectiveExcluded)
        {
            foreach (var concept in candidates.Select(item => item.Concept))
            {
                var text = string.Join('\n',
                [
                    concept.StoryPromise, concept.CoreConflict, concept.SustainMechanism,
                    .. concept.MinimalWorldRules,
                ]);
                if (NovelExclusionMatcher.Violates(text, excluded))
                {
                    contradictions.Add(new Contradiction(
                        $"排除「{excluded}」", $"不使用：{excluded}",
                        $"{concept.Title} 的核心承诺包含该要素", concept.ConceptId));
                }
            }
        }

        if (contradictions.Count > 0)
        {
            return new DirectionDecision.NeedsDecision(contradictions);
        }

        var snapshot = await _store.GetSnapshotAsync(bookId, branchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");

        var protagonistConcept = protagonistResolution?.Concept ?? baseConcept;
        var protagonist = protagonistConcept?.Protagonist
            ?? throw new NovelException(
                NovelErrorCodes.InvalidRequest,
                "direction choice must name a real protagonist concept (or a base concept)");
        var backgroundConcept = backgroundResolution?.Concept ?? baseConcept;
        IReadOnlyList<string> backgroundRules = backgroundConcept?.MinimalWorldRules ?? [];

        // 混搭选向（#1119）：种子卷纲仍来自 base 候选的前三章，那里写的是 base 主角的身份。
        // 选向不调用模型，只做确定性姓名替换，并把来源与“做了/没做哪些替换”写成待决项。
        var isMixedProtagonist =
            protagonistConcept is not null && baseConcept is not null &&
            !string.Equals(protagonistConcept.ConceptId, baseConcept.ConceptId, StringComparison.Ordinal);

        // 欲望/缺口跟随**被采用的主角**：混搭时它来自人物候选，不是 base 候选那个主角的动机。
        // 非混搭（含没有 base 候选的兜底路径）保持原来的表达式，输出与修复前逐字节一致。
        var desireGap = isMixedProtagonist
            ? protagonistConcept?.DesireGap ?? "待补"
            : baseConcept?.DesireGap ?? "待补";
        var sourceBrief = baseResolution?.Brief ?? protagonistResolution?.Brief;
        // 空数组（解析器对缺字段同样给 []）与“没有 base 候选”走同一个单条兜底：
        // 否则会渲染出一个只有标题、没有任何条目的种子（#1125 复审）。
        IReadOnlyList<string> trialChapters =
            baseConcept?.FirstThreeChapters is { Count: > 0 } conceptChapters
                ? conceptChapters
                : [NovelTrialSeed.FallbackChapter];
        // 契约的硬约束「故事承诺」也写着 base 候选的主角姓名；非混搭时逐字不变。
        var corePromise = baseConcept?.StoryPromise ?? string.Empty;
        var mixSeedNote = string.Empty;
        if (isMixedProtagonist)
        {
            var hasBaseName = NovelProtagonistName.TryExtract(baseConcept!.Protagonist, out var baseName);
            var hasAdoptedName = NovelProtagonistName.TryExtract(protagonistConcept!.Protagonist, out var adoptedName);
            if (hasBaseName && hasAdoptedName)
            {
                var sameName = string.Equals(baseName, adoptedName, StringComparison.Ordinal);
                // #1125：只换种子会让硬约束仍写 base 主角（“故事承诺：省城修表师林默……”），
                // 与人物小传/种子各写一个主角，各章取舍不一致（第 1、3、4 章林默、第 2 章周启）。
                // 替换前提沿用种子判据：base 候选自己的章纲确实把这个片段当姓名用过——
                // 否则它可能只是“修表师”这类职业词，改硬约束反而把契约改坏。
                var seedUsesName = !sameName &&
                    trialChapters.Any(chapter => chapter.Contains(baseName, StringComparison.Ordinal));
                trialChapters = NovelProtagonistName.ReplaceInChapters(trialChapters, baseName, adoptedName);

                var promiseNote = string.Empty;
                if (!sameName)
                {
                    if (!corePromise.Contains(baseName, StringComparison.Ordinal))
                    {
                        // 真实回放素材就是这种形态：故事承诺里根本没写姓名，没什么可替换的。
                        promiseNote = $"契约的核心承诺（clause-core-promise）文本里没有「{baseName}」，无需替换。";
                    }
                    else if (!seedUsesName)
                    {
                        promiseNote = $"契约的核心承诺（clause-core-promise）未做替换：base 候选的章纲没有把「{baseName}」当主角姓名用过，"
                            + "无法确认它是姓名，硬约束里的主角需作者核对。";
                    }
                    else
                    {
                        var renamedPromise = corePromise.Replace(baseName, adoptedName, StringComparison.Ordinal);
                        if (renamedPromise.Contains(baseName, StringComparison.Ordinal))
                        {
                            // 被采用姓名包含 base 姓名时替换会残留旧名，宁可保留原文交作者改写。
                            promiseNote = $"契约的核心承诺（clause-core-promise）未做替换：替换后仍会残留「{baseName}」，需作者改写硬约束。";
                        }
                        else
                        {
                            corePromise = renamedPromise;
                            promiseNote = "契约的核心承诺（clause-core-promise）也做了同一姓名替换。";
                        }
                    }
                }

                // 种子这一句同样要如实：只有 base 候选的章纲真的出现过这个名字才是“已替换”，
                // 否则与核心承诺那句“无需替换/未做替换”会自相矛盾（#1125 复审）。
                var seedSentence = seedUsesName
                    ? $"种子里的主角姓名已从「{baseName}」替换为「{adoptedName}」，"
                    : $"种子里没有出现「{baseName}」，未做替换，";

                mixSeedNote = sameName
                    ? $"卷纲种子取自 base 候选《{baseConcept.Title}》（{baseConcept.ConceptId}）的前三章，"
                      + $"人物取自已选主角候选《{protagonistConcept.Title}》（{protagonistConcept.ConceptId}）："
                      + $"两个候选的主角同名（「{baseName}」），种子未改动，仍需作者确认章节事件是否成立。"
                    : $"卷纲种子取自 base 候选《{baseConcept.Title}》（{baseConcept.ConceptId}）的前三章，"
                      + $"人物取自已选主角候选《{protagonistConcept.Title}》（{protagonistConcept.ConceptId}）："
                      + seedSentence
                      + "章节事件本身未改写，需作者确认这些事件在新主角身上仍成立。"
                      + promiseNote;
            }
            else
            {
                mixSeedNote = $"卷纲种子取自 base 候选《{baseConcept.Title}》（{baseConcept.ConceptId}）的前三章，"
                    + $"人物取自已选主角候选《{protagonistConcept.Title}》（{protagonistConcept.ConceptId}）："
                    + $"无法从候选文本中可靠提取主角姓名（种子：{DescribeNameProbe(baseConcept.Protagonist)}；"
                    + $"人物：{DescribeNameProbe(protagonistConcept.Protagonist)}），种子未替换，需作者改写种子主角。";
            }

            mixSeedNote += backgroundConcept is { } backgroundSource
                ? $"背景取自《{backgroundSource.Title}》（{backgroundSource.ConceptId}）；"
                : "背景沿用 base 候选；";
            mixSeedNote += "主角小传的欲望/缺口同样取自人物候选，不是 base 候选那个主角的动机。";
        }

        // 契约：区分用户原话（user-verbatim）与 AI 推断；没有排除项就不写"不使用："空条款。
        var clauses = new List<CreativeContractClause>();
        if (effectiveExcluded.Length > 0)
        {
            clauses.Add(new CreativeContractClause(
                "clause-hard-exclusions", ContractClauseKind.HardConstraint,
                "不使用：" + string.Join("、", effectiveExcluded), UserVerbatim: true,
                Origin: "opening-brief:" + string.Join('+', briefIds.Length > 0 ? briefIds : ["user-choice"])));
        }

        if (sourceBrief is { RawDirection.Length: > 0 } brief)
        {
            // 作者原话带真实来源进入契约（不是 AI 推断，也不因页面换一版而丢失）。
            clauses.Add(new CreativeContractClause(
                "clause-opening-direction", ContractClauseKind.HardConstraint,
                brief.RawDirection, UserVerbatim: true, Origin: $"opening-brief:{brief.BriefId}"));
            foreach (var genre in brief.PreferredGenres.Where(item => !string.IsNullOrWhiteSpace(item)))
            {
                clauses.Add(new CreativeContractClause(
                    $"clause-pref-genre-{ShortHash(genre)}", ContractClauseKind.SoftPreference,
                    "偏好题材：" + genre, UserVerbatim: false, Origin: $"opening-brief:{brief.BriefId}"));
            }
        }

        if (baseConcept is not null)
        {
            clauses.Add(new CreativeContractClause(
                "clause-core-promise", ContractClauseKind.HardConstraint,
                $"故事承诺：{corePromise}", UserVerbatim: false, Origin: baseConcept.ConceptId));
        }

        if (choice.Freeform is { Length: > 0 } freeform)
        {
            clauses.Add(new CreativeContractClause(
                "clause-user-freeform", ContractClauseKind.SoftPreference,
                freeform, UserVerbatim: true, Origin: "user-freeform"));
        }

        clauses.Add(new CreativeContractClause(
            "clause-direction-gate", ContractClauseKind.DirectionGate,
            "核心身份/命运/关系逆转、世界规则边界、主线或契约冲突需作者拍板",
            UserVerbatim: false, Origin: "system-default"));

        if (isMixedProtagonist)
        {
            // 来源一次写清（种子/人物/背景 + 替换情况），章纲不必逐章重新发现冲突。
            clauses.Add(new CreativeContractClause(
                "clause-mix-seed-provenance", ContractClauseKind.PendingDecision, mixSeedNote,
                UserVerbatim: false,
                Origin: baseConcept!.ConceptId + "+" + protagonistConcept!.ConceptId + "+"
                    + (backgroundConcept?.ConceptId ?? baseConcept.ConceptId)));
        }

        // #1121：开书简报的「风格口味」必须真的进契约，否则作者的文风偏好只留在简报里，
        // 创作与上下文都看不见。只写作者原话（不推断、不改写），作为软偏好。
        var styleNote = sourceBrief?.StyleNote;
        if (!string.IsNullOrWhiteSpace(styleNote))
        {
            clauses.Add(new CreativeContractClause(
                "clause-style-note", ContractClauseKind.SoftPreference,
                "风格口味：" + styleNote, UserVerbatim: true,
                Origin: $"opening-brief:{sourceBrief!.BriefId}"));
        }

        var contract = new CreativeContract(
            $"contract-{bookId}", bookId, 1, clauses);
        var changes = new List<NovelChange>
        {
            new(
                NovelChangeKind.CreateDocument,
                DocumentId: NovelIds.ContractDocumentId,
                DocumentKind: NovelDocumentKind.Custom,
                Title: "创作契约",
                ExpectedRevision: 0,
                InitialBlocks:
                [
                    // 文档正文用可读 Markdown（原句逐字保留），不要把 memo 用的规范 JSON
                    // 塞进正文——默认 encoder 会把中文写成 \uXXXX，经典阅读与 Context 都会读到转义串。
                    new NovelBlock("contract-body", NovelContractDocument.Render(contract),
                        NovelBlockOwnership.AiManaged),
                ]),
            new(
                NovelChangeKind.CreateDocument,
                DocumentId: NovelIds.ProtagonistDocumentId,
                DocumentKind: NovelDocumentKind.Character,
                Title: "主角小传",
                ExpectedRevision: 0,
                InitialBlocks:
                [
                    new NovelBlock(
                        "profile",
                        $"# 主角：{protagonist}\n\n欲望/缺口：{desireGap}",
                        NovelBlockOwnership.AiManaged),
                ]),
            new(
                NovelChangeKind.CreateDocument,
                DocumentId: NovelIds.WorldDocumentId,
                DocumentKind: NovelDocumentKind.World,
                Title: "世界规则",
                ExpectedRevision: 0,
                InitialBlocks:
                [
                    new NovelBlock(
                        "rules",
                        "# 世界规则（最小集）\n\n" + string.Join("\n- ", backgroundRules),
                        NovelBlockOwnership.AiManaged),
                ]),
            new(
                NovelChangeKind.CreateDocument,
                DocumentId: NovelIds.OutlineDocumentId,
                DocumentKind: NovelDocumentKind.Outline,
                Title: "总纲",
                ExpectedRevision: 0,
                InitialBlocks:
                [
                    new NovelBlock(
                        "trial-ch1",
                        NovelTrialSeed.Render(trialChapters),
                        NovelBlockOwnership.AiManaged),
                ]),
            new(
                NovelChangeKind.EditStructure,
                // 与 N07 写稿使用同一稳定节点 id/顺序键：试写章只会有一个章节节点，
                // 不会在成书导出里被算成两章。
                Structure: new NovelStructureEdit(
                    $"chapter-node-0001",
                    NovelStructureEditKind.Upsert,
                    NovelStructureNodeKind.Chapter,
                    ParentId: null,
                    OrderKey: "000001",
                    Title: "第一章（试写）",
                    DocumentId: NovelIds.TrialChapterDocumentId)),
            new(
                NovelChangeKind.CreateDocument,
                DocumentId: NovelIds.TrialChapterDocumentId,
                DocumentKind: NovelDocumentKind.Manuscript,
                Title: "第一章（试写）",
                ExpectedRevision: 0,
                InitialBlocks:
                [
                    new NovelBlock("scene-1", string.Empty, NovelBlockOwnership.AiManaged),
                ]),
        };

        // 作者选择形成 AuthorIntent 基线：与契约文档写入同事务，Intent 取该文档新修订。
        // ExpectedIntent 是当前基线的 exact CAS（null = 预期当前不存在），晚到的旧选择不能覆盖新基线。
        var commit = await _store.CommitAsync(
            new NovelCommitRequest(
                $"decide:{requestId}",
                new NovelReadSet([]),
                new NovelWriteScope(
                    bookId, branchId,
                    [
                        NovelIds.ContractDocumentId, NovelIds.ProtagonistDocumentId,
                        NovelIds.WorldDocumentId, NovelIds.OutlineDocumentId,
                        NovelIds.TrialChapterDocumentId,
                    ],
                    [NovelWriteOperation.CreateDocument, NovelWriteOperation.ChangeStructure,
                        NovelWriteOperation.UpdateAuthorIntent]),
                changes,
                BaseSnapshot: snapshot,
                Message: "direction decision",
                BaselineUpdate: new NovelBaselineRefUpdate(
                    Intent: new NovelDocumentRef(NovelIds.ContractDocumentId, 0),
                    ExpectedIntent: snapshot.IntentRevision,
                    IntentFollowsWrite: true)),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (commit.Status != NovelCommitStatus.Committed)
        {
            var detail = commit.Conflict is not null
                ? $"{commit.Conflict.Code}: {commit.Conflict.Message}"
                : $"{commit.Denied?.Code}: {commit.Denied?.Message}";
            throw new NovelException(
                commit.Conflict is not null ? NovelErrorCodes.StaleRevision : NovelErrorCodes.ScopeDenied,
                $"direction decision commit failed: {detail}");
        }

        var after = await _store.GetSnapshotAsync(bookId, branchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");
        var contractRevision = commit.Receipt!.DocumentRevisions[NovelIds.ContractDocumentId];
        var intentRevision = after.IntentRevision?.Revision;

        await AppendOrThrowAsync(
            caller, bookId, branchId, $"{requestId}:direction-record",
            NovelRecordKinds.DirectionDecision, requestId,
            BatchJson.ToJson(new DirectionRecordBody(
                requestId, fingerprint, NovelIds.ContractDocumentId, contractRevision, intentRevision,
                [.. candidates.Select(item => item.Concept.ConceptId)],
                [NovelIds.ProtagonistDocumentId, NovelIds.WorldDocumentId],
                NovelIds.OutlineDocumentId,
                [.. candidates
                    .Select(item => ConceptSetIdOf(item.Concept.ConceptId))
                    .Where(id => !string.IsNullOrEmpty(id))
                    .Distinct(StringComparer.Ordinal)],
                briefIds,
                effectiveExcluded)),
            createOnly: true,
            conflictCode: NovelErrorCodes.RequestConflict,
            conflictMessage: $"direction decision {requestId} already recorded",
            cancellation).ConfigureAwait(false);

        return new DirectionDecision.Adopted(
            NovelIds.ContractDocumentId,
            contractRevision,
            [NovelIds.ProtagonistDocumentId, NovelIds.WorldDocumentId],
            NovelIds.OutlineDocumentId);
    }

    /// <inheritdoc />
    public async ValueTask<OutlineVariant> ProposeVariantAsync(
        string requestId, NovelCaller caller, VariantDraft draft, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(draft);

        var variantId = $"variant-{requestId}";
        var fingerprint = Fingerprint(new
        {
            operation = "propose-variant",
            draft,
            caller.Scope,
            caller.Actor,
        });

        // 变体记录落在变体自己的非正史分支上，因此重放查找要跨分支（同书）。
        var existingVariant = await FindVariantRecordAsync(caller, draft.BookId, variantId, cancellation)
            .ConfigureAwait(false);
        if (existingVariant is { } existing)
        {
            return ReplayVariant(existing, fingerprint);
        }

        var inflight = await GetRecordAsync(
            caller, draft.BookId, draft.BaseBranchId, NovelRecordKinds.PlanningInflight,
            $"variant:{requestId}", cancellation).ConfigureAwait(false);
        if (inflight is not null)
        {
            var body = BatchJson.FromJson<InflightBody>(inflight.BodyJson);
            if (body is not null && !string.Equals(body.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"requestId {requestId} was already used with a different variant draft");
            }

            throw new NovelException(
                NovelErrorCodes.OutcomeUnknown,
                $"variant proposal {requestId} already has an unresolved in-flight call",
                retryable: true);
        }

        var snapshot = await _store.GetSnapshotAsync(
            draft.BookId, draft.BaseBranchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");

        // 只有真正要新推演时才要求模型在场（重放/未决判定都不调用模型）。
        RequireModel(out var model);

        // 先赢执行权，再建分支/调模型：任何再来一次都不得重复建分支或重复计费。
        await ClaimOrThrowUnknownAsync(
            caller, draft.BookId, draft.BaseBranchId, "variant", $"variant:{requestId}",
            new InflightBody(requestId, fingerprint, "propose-variant",
                ModelStatus.Provider, ModelStatus.Model),
            requestId, cancellation).ConfigureAwait(false);

        var branch = await _store.CreateBranchAsync(
            new NovelCreateBranchRequest(
                $"variant:{requestId}", snapshot, Label: $"variant-{ShortHash(requestId)}"),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);

        var raw = await model.GenerateAsync(
            new NovelGenerationRequest(
                $"variant:{variantId}",
                "你是剧情策划。在大纲分支上推演，输出 JSON："
                + "plannedEvents[]/immediateConsequences[]/longTermConsequences[]/"
                + "characterMotivations[]/manuscriptChanges[]/requiredForeshadowing[]/"
                + "uncertainAssumptions[]。",
                JsonSerializer.Serialize(draft, BatchJson.Options)),
            cancellation).ConfigureAwait(false);
        var envelope = NovelEnvelopeJson.TryParse<VariantEnvelope>(raw)
            ?? throw new NovelException(
                NovelProductionErrorCodes.InvalidModelOutput,
                "variant output is not parseable; refusing to fake");

        var variant = new OutlineVariant(
            variantId, draft.BookId, branch.BranchId, snapshot.Revision, draft.DivergencePoint,
            envelope.UncertainAssumptions.Count > 0 ? envelope.UncertainAssumptions : [.. draft.Assumptions],
            envelope.PlannedEvents, envelope.LongTermConsequences, envelope.RequiredForeshadowing,
            envelope.ManuscriptChanges.Count > 0 ? envelope.ManuscriptChanges : [NovelIds.OutlineDocumentId],
            OutlineVariantStatus.Proposed);
        var record = new VariantRecordBody(
            fingerprint, variant, snapshot, envelope.ImmediateConsequences,
            envelope.LongTermConsequences, envelope.CharacterMotivations, envelope.ManuscriptChanges);
        await AppendOrThrowAsync(
            caller, draft.BookId, branch.BranchId, $"{requestId}:variant-record",
            NovelRecordKinds.VariantBody, variantId, BatchJson.ToJson(record),
            createOnly: true,
            conflictCode: NovelErrorCodes.RequestConflict,
            conflictMessage: $"variant {variantId} already recorded",
            cancellation).ConfigureAwait(false);
        return variant;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<OutlineVariant>> ListVariantsAsync(
        NovelCaller caller, string bookId, CancellationToken cancellation = default)
    {
        var book = await _store.GetBookAsync(bookId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, $"book {bookId} not found");
        var selectionRecord = await _store.GetRecordAsync(
            bookId, "main", NovelRecordKinds.Selection, NovelIds.SelectionId(bookId),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        var selectedVariantId = selectionRecord is null
            ? null
            : BatchJson.FromJson<SelectionStateBody>(selectionRecord.BodyJson)?.VariantId;
        var result = new List<OutlineVariant>();
        foreach (var branch in book.Branches)
        {
            var bodies = await _store.QueryRecordsAsync(
                new NovelRecordQuery(bookId, branch.BranchId, NovelRecordKinds.VariantBody, Limit: 100),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            foreach (var body in bodies)
            {
                var variant = ReadVariant(body.BodyJson);
                if (variant is null)
                {
                    continue;
                }

                var latest = await _store.GetRecordAsync(
                    bookId, branch.BranchId, NovelRecordKinds.VariantState, variant.VariantId,
                    caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
                if (latest is not null && ParseStatus(latest.BodyJson) is { } parsed)
                {
                    variant = variant with { Status = parsed };
                }

                // 并发选向可能让某个变体残留 Selected 状态：selection 记录是唯一权威。
                if (selectedVariantId is not null &&
                    variant.VariantId != selectedVariantId &&
                    variant.Status == OutlineVariantStatus.Selected)
                {
                    variant = variant with { Status = OutlineVariantStatus.Superseded };
                }
                else if (selectedVariantId == variant.VariantId)
                {
                    variant = variant with { Status = OutlineVariantStatus.Selected };
                }

                result.Add(variant);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async ValueTask<VariantComparison> CompareVariantsAsync(
        NovelCaller caller, string bookId, string variantAId, string variantBId,
        CancellationToken cancellation = default)
    {
        var (a, recordA) = await RequireVariantAsync(caller, bookId, variantAId, cancellation)
            .ConfigureAwait(false);
        var (b, recordB) = await RequireVariantAsync(caller, bookId, variantBId, cancellation)
            .ConfigureAwait(false);

        // 只从已记录的分支推演里汇总（不重新问模型、不给伪客观总分）。
        return new VariantComparison(
            a.VariantId,
            b.VariantId,
            Merge(a.VariantId, recordA.ImmediateConsequences, b.VariantId, recordB.ImmediateConsequences),
            Merge(a.VariantId, recordA.LongTermConsequences, b.VariantId, recordB.LongTermConsequences),
            Merge(a.VariantId, recordA.CharacterMotivations, b.VariantId, recordB.CharacterMotivations),
            Merge(a.VariantId, recordA.ManuscriptChanges, b.VariantId, recordB.ManuscriptChanges),
            Merge(a.VariantId, a.Assumptions, b.VariantId, b.Assumptions));

        static IReadOnlyList<string> Merge(
            string labelA, IReadOnlyList<string> first, string labelB, IReadOnlyList<string> second)
            => [.. first.Select(item => $"{labelA}: {item}"), .. second.Select(item => $"{labelB}: {item}")];
    }

    /// <inheritdoc />
    public async ValueTask<VariantSelectionOutcome> SelectVariantAsync(
        string requestId, NovelCaller caller, string bookId, string variantId,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        caller.RequireHuman(nameof(SelectVariantAsync));

        var fingerprint = Fingerprint(new
        {
            operation = "select-variant",
            bookId,
            variantId,
            caller.Scope,
            caller.Actor,
        });
        var (candidateVariant, candidateRecord) = await RequireVariantAsync(
            caller, bookId, variantId, cancellation).ConfigureAwait(false);
        var baseBranchId = candidateRecord.BaseSnapshot.BranchId;

        var prior = await GetRecordAsync(
            caller, bookId, baseBranchId, NovelRecordKinds.VariantSelection, requestId)
            .ConfigureAwait(false);
        if (prior is not null)
        {
            var body = BatchJson.FromJson<SelectionRecordBody>(prior.BodyJson)
                ?? throw new NovelException(NovelErrorCodes.Corrupt, "malformed selection record");
            if (!string.Equals(body.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"requestId {requestId} was already used for a different variant selection");
            }

            if (body.Conflict)
            {
                return new VariantSelectionOutcome.Conflict(body.BaseBranchRevision);
            }

            var (replayedVariant, replayedRecord) = await RequireVariantAsync(
                caller, bookId, body.VariantId, cancellation).ConfigureAwait(false);
            var selectedSnapshot = await _store.GetSnapshotAsync(
                bookId, replayedVariant.BranchId, caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
                ?? throw new NovelException(NovelErrorCodes.NotFound, "variant branch not found");
            _ = replayedRecord;
            return new VariantSelectionOutcome.Selected(body.VariantId, selectedSnapshot);
        }

        var variant = candidateVariant;
        var record = candidateRecord;
        if (variant.Status is OutlineVariantStatus.Rejected or OutlineVariantStatus.Superseded)
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidState,
                $"variant {variantId} is {variant.Status}; cannot select a rejected branch");
        }

        // 基底验证比较“源分支（基底快照所属分支）”的冻结修订向量，而不是变体分支自己的 head。
        var baseSnapshotNow = await _store.GetSnapshotAsync(
            bookId, baseBranchId, caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "base branch not found");
        if (!SameSnapshot(record.BaseSnapshot, baseSnapshotNow))
        {
            await AppendOrThrowAsync(
                caller, bookId, baseBranchId, $"{requestId}:selection-record",
                NovelRecordKinds.VariantSelection, requestId,
                BatchJson.ToJson(new SelectionRecordBody(
                    requestId, fingerprint, variantId, baseSnapshotNow.Revision, Conflict: true)),
                createOnly: true,
                conflictCode: NovelErrorCodes.RequestConflict,
                conflictMessage: $"selection {requestId} already recorded",
                cancellation).ConfigureAwait(false);
            return new VariantSelectionOutcome.Conflict(baseSnapshotNow.Revision);
        }

        // 并发选向的单一权威：本书只有一条 selection 记录，CAS 决定唯一赢家；
        // 只有赢家再写各变体状态，避免两个并发选向都把自己标成 Selected。
        var previousSelected = await CommitSelectionAsync(
            caller, bookId, variantId, requestId, cancellation).ConfigureAwait(false);
        var variants = await ListVariantsAsync(caller, bookId, cancellation).ConfigureAwait(false);
        foreach (var other in variants.Where(item =>
            item.VariantId != variantId &&
            item.VariantId != previousSelected &&
            item.Status == OutlineVariantStatus.Proposed))
        {
            await SetVariantStateAsync(caller, bookId, other.BranchId, other, OutlineVariantStatus.Rejected,
                $"reject:{requestId}:{other.VariantId}", cancellation).ConfigureAwait(false);
        }

        foreach (var previous in variants.Where(item =>
            item.VariantId == previousSelected &&
            item.Status is OutlineVariantStatus.Selected or OutlineVariantStatus.Proposed))
        {
            await SetVariantStateAsync(caller, bookId, previous.BranchId, previous,
                OutlineVariantStatus.Superseded, $"supersede:{requestId}:{previous.VariantId}", cancellation)
                .ConfigureAwait(false);
        }

        await SetVariantStateAsync(caller, bookId, variant.BranchId, variant,
            OutlineVariantStatus.Selected, $"select:{requestId}:{variantId}", cancellation)
            .ConfigureAwait(false);

        await AppendOrThrowAsync(
            caller, bookId, baseBranchId, $"{requestId}:selection-record",
            NovelRecordKinds.VariantSelection, requestId,
            BatchJson.ToJson(new SelectionRecordBody(
                requestId, fingerprint, variantId, baseSnapshotNow.Revision, Conflict: false)),
            createOnly: true,
            conflictCode: NovelErrorCodes.RequestConflict,
            conflictMessage: $"selection {requestId} already recorded",
            cancellation).ConfigureAwait(false);

        // 选中只成为“当前计划”，不把计划事件提升为已发生事实（canon 不变）。
        var planSnapshot = await _store.GetSnapshotAsync(
            bookId, variant.BranchId, caller.Scope, caller.Actor, cancellation).ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "variant branch not found");
        return new VariantSelectionOutcome.Selected(variantId, planSnapshot);
    }

    /// <inheritdoc />
    public async ValueTask<ExpandSettingResult> ExpandSettingDocumentAsync(
        string requestId, NovelCaller caller, string bookId, string branchId, string documentId,
        string instruction, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);

        var fingerprint = Fingerprint(new
        {
            operation = "expand-setting",
            bookId,
            branchId,
            documentId,
            instruction,
            caller.Scope,
            caller.Actor,
        });
        var resultRecordId = $"expand:{requestId}";
        var existingResult = await GetRecordAsync(
            caller, bookId, branchId, NovelRecordKinds.ExpandResult, resultRecordId, cancellation)
            .ConfigureAwait(false);
        if (existingResult is not null)
        {
            var stored = BatchJson.FromJson<ExpandResultBody>(existingResult.BodyJson)
                ?? throw new NovelException(NovelErrorCodes.Corrupt, "malformed expand result record");
            if (!string.Equals(stored.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new NovelException(
                    NovelErrorCodes.RequestConflict,
                    $"requestId {requestId} was already used for a different expansion");
            }

            return new ExpandSettingResult(documentId, stored.Revision, ModelStatus);
        }

        var inflight = await GetRecordAsync(
            caller, bookId, branchId, NovelRecordKinds.PlanningInflight, resultRecordId, cancellation)
            .ConfigureAwait(false);
        if (inflight is not null)
        {
            throw new NovelException(
                NovelErrorCodes.OutcomeUnknown,
                $"expansion {requestId} already has an unresolved in-flight call",
                retryable: true);
        }

        var snapshot = await _store.GetSnapshotAsync(bookId, branchId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, "book/branch not found");
        var existing = await _store.GetDocumentAsync(
            new NovelDocumentQuery(bookId, branchId, documentId), caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);

        RequireModel(out var model);

        await ClaimOrThrowUnknownAsync(
            caller, bookId, branchId, "expand", resultRecordId,
            new InflightBody(requestId, fingerprint, "expand-setting",
                ModelStatus.Provider, ModelStatus.Model),
            requestId, cancellation).ConfigureAwait(false);

        var currentText = existing is null
            ? string.Empty
            : string.Join("\n\n", existing.Blocks.Select(block => block.Text));
        var raw = await model.GenerateAsync(
            new NovelGenerationRequest(
                resultRecordId,
                "你是设定编辑。按指令扩写设定文档，输出完整 Markdown 正文（不要解释）。",
                $"document={documentId}\nkind={existing?.Kind.ToString() ?? NovelDocumentKind.Custom.ToString()}\n"
                + $"instruction={instruction}\n\n=== 现有正文 ===\n{currentText}"),
            cancellation).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new NovelException(
                NovelProductionErrorCodes.InvalidModelOutput, "setting expansion returned empty text");
        }

        var change = existing is null
            ? new NovelChange(
                NovelChangeKind.CreateDocument,
                DocumentId: documentId,
                DocumentKind: NovelDocumentKind.Custom,
                Title: documentId,
                ExpectedRevision: 0,
                InitialBlocks: [new NovelBlock("body", raw, NovelBlockOwnership.AiManaged)])
            : new NovelChange(
                NovelChangeKind.PatchBlocks,
                DocumentId: documentId,
                ExpectedRevision: existing.Revision,
                BlockPatches:
                [
                    new NovelBlockPatch(
                        existing.Blocks.FirstOrDefault()?.BlockId ?? "body",
                        NovelBlockPatchKind.Upsert, raw, Ownership: NovelBlockOwnership.AiManaged),
                ]);
        var writeScope = new NovelWriteScope(
            bookId, branchId, [documentId],
            [existing is null ? NovelWriteOperation.CreateDocument : NovelWriteOperation.EditBlocks]);
        // 生成式设定扩写固定生成前的基线指针：模型等待期间作者只换 Canon/Intent（文档未改）
        // 也应使这次候选失效，不能拿当前指针重新组装。
        var commit = await _store.CommitAsync(
            new NovelCommitRequest(
                resultRecordId,
                new NovelReadSet(
                    existing is null ? [] : [new NovelDocumentRef(documentId, existing.Revision)],
                    Complete: true,
                    Baselines: new NovelBaselineDependency(
                        snapshot.CanonRevision, snapshot.IntentRevision)),
                writeScope,
                [change],
                BaseSnapshot: snapshot,
                Message: $"expand setting {documentId}"),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        switch (commit.Status)
        {
            case NovelCommitStatus.Committed:
                var revision = commit.Receipt!.DocumentRevisions[documentId];
                await AppendOrThrowAsync(
                    caller, bookId, branchId, $"{resultRecordId}:record",
                    NovelRecordKinds.ExpandResult, resultRecordId,
                    BatchJson.ToJson(new ExpandResultBody(fingerprint, documentId, revision)),
                    createOnly: true,
                    conflictCode: NovelErrorCodes.RequestConflict,
                    conflictMessage: $"expansion {requestId} already recorded",
                    cancellation).ConfigureAwait(false);
                return new ExpandSettingResult(documentId, revision, ModelStatus);
            case NovelCommitStatus.Conflict:
                throw new NovelException(
                    NovelErrorCodes.StaleRevision,
                    $"setting document changed during expansion: {commit.Conflict?.Message}");
            default:
                throw new NovelException(
                    NovelErrorCodes.ScopeDenied, commit.Denied?.Message ?? "scope denied");
        }
    }

    internal sealed record ExpandResultBody(string Fingerprint, string DocumentId, long Revision);

    /// <summary>变体推演信封（模型输出约定）。</summary>
    public sealed record VariantEnvelope(
        IReadOnlyList<string> PlannedEvents,
        IReadOnlyList<string> ImmediateConsequences,
        IReadOnlyList<string> LongTermConsequences,
        IReadOnlyList<string> CharacterMotivations,
        IReadOnlyList<string> ManuscriptChanges,
        IReadOnlyList<string> RequiredForeshadowing,
        IReadOnlyList<string> UncertainAssumptions);

    /// <summary>状态记录体是 JSON 字符串（含引号）；解析失败返回 null（不猜默认值）。</summary>
    private static OutlineVariantStatus? ParseStatus(string bodyJson)
    {
        try
        {
            var text = JsonSerializer.Deserialize<string>(bodyJson);
            return Enum.TryParse<OutlineVariantStatus>(text, out var parsed) ? parsed : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ConceptRecordId(string requestId) => $"concepts:{requestId}";

    private static string ShortHash(string value) => NovelHash.Sha256Hex(value)[..6];

    /// <summary>
    /// 把一侧主角描述的**取名结果**写成短快照（待决项要让作者一眼看出是哪边没取到名字），
    /// 失败时截断原文到 20 字，避免把整段人生档案塞进契约。
    /// </summary>
    private static string DescribeNameProbe(string text)
    {
        if (NovelProtagonistName.TryExtract(text, out var name))
        {
            return $"已提取「{name}」";
        }

        var flat = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        var head = flat.Length <= 20 ? flat : flat[..20] + "…";
        return $"未提取出（原文开头「{head}」）";
    }

    private static string Fingerprint(object payload) => NovelHash.CanonicalHash(payload);

    /// <summary>从稳定 id 里取候选集合 id（<c>set-xxxxxxxx-concept-N</c>）。</summary>
    private static string ConceptSetIdOf(string conceptId)
    {
        var marker = conceptId.LastIndexOf("-concept-", StringComparison.Ordinal);
        return marker <= 0 ? string.Empty : conceptId[..marker];
    }

    private void RequireModel(out INovelGenerationModel model)
    {
        var status = _statusProbe();
        model = _modelResolver()!;
        if (!status.Available || model is null)
        {
            throw new NovelException(
                NovelProductionErrorCodes.LlmUnavailable,
                $"model service unavailable: {status.Reason ?? "not-provisioned"}");
        }
    }

    private static ConceptGenerationResult ReplayConcept(string bodyJson, string fingerprint)
    {
        var body = BatchJson.FromJson<ConceptRecordBody>(bodyJson)
            ?? throw new NovelException(NovelErrorCodes.Corrupt, "malformed concept result record");
        if (!string.Equals(body.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.RequestConflict,
                $"requestId {body.RequestId} was already used with a different opening brief");
        }

        return body.Result ?? throw new NovelException(
            NovelProductionErrorCodes.InvalidModelOutput,
            body.InvalidReason ?? "model returned no usable concepts");
    }

    private static OutlineVariant ReplayVariant(string bodyJson, string fingerprint)
    {
        var record = BatchJson.FromJson<VariantRecordBody>(bodyJson)
            ?? throw new NovelException(NovelErrorCodes.Corrupt, "malformed variant record");
        if (!string.Equals(record.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.RequestConflict,
                $"requestId for variant {record.Variant.VariantId} was already used with a different draft");
        }

        return record.Variant;
    }

    private async ValueTask<string?> FindVariantRecordAsync(
        NovelCaller caller, string bookId, string variantId, CancellationToken cancellation)
    {
        var book = await _store.GetBookAsync(bookId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, $"book {bookId} not found");
        foreach (var branch in book.Branches)
        {
            var record = await _store.GetRecordAsync(
                bookId, branch.BranchId, NovelRecordKinds.VariantBody, variantId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (record is not null)
            {
                return record.BodyJson;
            }
        }

        return null;
    }

    private static OutlineVariant? ReadVariant(string bodyJson)
    {
        var record = BatchJson.FromJson<VariantRecordBody>(bodyJson);
        return record?.Variant;
    }

    /// <summary>
    /// 语义快照比较：只比“源设定是否真的变了”——文档修订向量、冻结结构、Canon/Intent 基线。
    /// 不比分支 head 修订号：建分支本身就会推进基底分支的 revision，那不代表源设定被改动。
    /// </summary>
    private static bool SameSnapshot(NovelSnapshot frozen, NovelSnapshot current)
    {
        if (frozen.DocumentRevisions.Count != current.DocumentRevisions.Count ||
            !ReferenceEquals(frozen.CanonRevision?.DocumentId, current.CanonRevision?.DocumentId) ||
            frozen.CanonRevision?.Revision != current.CanonRevision?.Revision ||
            frozen.IntentRevision?.DocumentId != current.IntentRevision?.DocumentId ||
            frozen.IntentRevision?.Revision != current.IntentRevision?.Revision)
        {
            return false;
        }

        foreach (var entry in frozen.DocumentRevisions)
        {
            if (!current.DocumentRevisions.TryGetValue(entry.Key, out var revision) ||
                revision != entry.Value)
            {
                return false;
            }
        }

        return frozen.Structure.Count == current.Structure.Count &&
            frozen.Structure.Zip(current.Structure).All(pair =>
                string.Equals(pair.First.NodeId, pair.Second.NodeId, StringComparison.Ordinal) &&
                pair.First.Kind == pair.Second.Kind &&
                string.Equals(pair.First.DocumentId, pair.Second.DocumentId, StringComparison.Ordinal) &&
                string.Equals(pair.First.OrderKey, pair.Second.OrderKey, StringComparison.Ordinal));
    }

    private async ValueTask<(OutlineVariant Variant, VariantRecordBody Record)> RequireVariantAsync(
        NovelCaller caller, string bookId, string variantId, CancellationToken cancellation)
    {
        var book = await _store.GetBookAsync(bookId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false)
            ?? throw new NovelException(NovelErrorCodes.NotFound, $"book {bookId} not found");
        foreach (var branch in book.Branches)
        {
            var record = await _store.GetRecordAsync(
                bookId, branch.BranchId, NovelRecordKinds.VariantBody, variantId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (record is null)
            {
                continue;
            }

            var body = BatchJson.FromJson<VariantRecordBody>(record.BodyJson)
                ?? throw new NovelException(NovelErrorCodes.Corrupt, "malformed variant record");
            var state = await _store.GetRecordAsync(
                bookId, branch.BranchId, NovelRecordKinds.VariantState, variantId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            var status = state is not null && ParseStatus(state.BodyJson) is { } parsed
                ? parsed
                : body.Variant.Status;
            return (body.Variant with { Status = status }, body);
        }

        throw new NovelException(NovelErrorCodes.NotFound, $"variant {variantId} not found");
    }

    /// <summary>selection 记录体：本书当前选中的变体。</summary>
    internal sealed record SelectionStateBody(string VariantId, string BranchId, string RequestId);

    /// <summary>
    /// 以 CAS 写入“本书当前选中变体”，同一次并发只产生一个赢家；返回被取代的旧选中 id。
    /// 记录不存在时 CreateOnly，存在时 ExpectedRevision 作 CAS，输家重试读最新值。
    /// </summary>
    private async ValueTask<string?> CommitSelectionAsync(
        NovelCaller caller, string bookId, string variantId, string requestId,
        CancellationToken cancellation)
    {
        var recordId = NovelIds.SelectionId(bookId);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var current = await _store.GetRecordAsync(
                bookId, "main", NovelRecordKinds.Selection, recordId,
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            var previous = current is null
                ? null
                : BatchJson.FromJson<SelectionStateBody>(current.BodyJson)?.VariantId;
            var result = await _store.AppendRecordsAsync(
                new NovelRecordAppendRequest(
                    $"selection:{bookId}:{variantId}:{current?.Revision ?? 0}:{Guid.NewGuid():N}",
                    bookId, "main",
                    [new NovelRecordChange(
                        NovelRecordKinds.Selection, recordId,
                        BatchJson.ToJson(new SelectionStateBody(variantId, "main", requestId)),
                        ExpectedRevision: current?.Revision,
                        CreateOnly: current is null)]),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            if (result.Status == NovelCommitStatus.Committed)
            {
                return previous;
            }
        }

        throw new NovelException(
            NovelProductionErrorCodes.InvalidState,
            $"variant selection for book {bookId} kept losing the CAS race; retry");
    }

    private async ValueTask SetVariantStateAsync(
        NovelCaller caller, string bookId, string branchId, OutlineVariant variant,
        OutlineVariantStatus status, string requestId, CancellationToken cancellation)
    {
        var current = await _store.GetRecordAsync(
            bookId, branchId, NovelRecordKinds.VariantState, variant.VariantId,
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        var result = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                requestId, bookId, branchId,
                [new NovelRecordChange(
                    NovelRecordKinds.VariantState, variant.VariantId,
                    BatchJson.ToJson(status.ToString()),
                    ExpectedRevision: current?.Revision)]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (result.Status != NovelCommitStatus.Committed && current is null)
        {
            throw new NovelException(
                result.Conflict?.Code ?? result.Denied?.Code ?? NovelErrorCodes.InvalidRequest,
                $"variant state write rejected for {variant.VariantId}: " +
                $"{result.Conflict?.Message ?? result.Denied?.Message}");
        }
    }

    /// <summary>
    /// 按全局唯一候选 id 解析真实存放的候选记录（跨所有已生成轮次），并带回该轮的原始 brief。
    /// <paramref name="conceptId"/> 为 null 表示未选择（返回 null）；非 null 但找不到即拒绝。
    /// </summary>
    private async ValueTask<(BookConcept Concept, OpeningBrief? Brief)?> RequireConceptAsync(
        NovelCaller caller, string bookId, string? conceptId, CancellationToken cancellation)
    {
        if (conceptId is null)
        {
            return null;
        }

        NovelRecordView? after = null;
        while (true)
        {
            var page = await _store.QueryRecordsAsync(
                new NovelRecordQuery(
                    bookId, "main", NovelRecordKinds.ConceptResult, Limit: 100,
                    AfterRecordId: after?.RecordId),
                caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
            foreach (var record in page)
            {
                var body = BatchJson.FromJson<ConceptRecordBody>(record.BodyJson);
                if (body?.Result is null)
                {
                    continue;
                }

                var concept = body.Result.Concepts.FirstOrDefault(item => item.ConceptId == conceptId);
                if (concept is not null)
                {
                    var brief = body.SourceBrief ?? body.Result.SourceBrief;
                    if (brief is not null && !string.Equals(brief.BookId, bookId, StringComparison.Ordinal))
                    {
                        throw new NovelException(
                            NovelErrorCodes.CrossBranch,
                            $"concept {conceptId} belongs to another book ({brief.BookId})");
                    }

                    return (concept, brief);
                }
            }

            if (page.Count < 100)
            {
                break;
            }

            after = page[^1];
        }

        throw new NovelException(
            NovelErrorCodes.NotFound,
            $"concept {conceptId} does not exist in any stored concept generation of book {bookId}; " +
            "regenerate candidates instead of reusing a stale id");
    }

    private async ValueTask<NovelRecordView?> GetRecordAsync(
        NovelCaller caller, string bookId, string branchId, string kind, string recordId,
        CancellationToken cancellation = default)
        => await _store.GetRecordAsync(
            bookId, branchId, kind, recordId, caller.Scope, caller.Actor, cancellation)
            .ConfigureAwait(false);

    /// <summary>
    /// 持久执行权 CAS：稳定记录 id + CreateOnly，每次尝试用独立 nonce 的 append requestId。
    /// 赢得者继续调用外部模型；未赢得者按已存意图如实报 unknown（同载荷）或 conflict（异载荷），
    /// 绝不发第二次调用，也不依赖实例内锁（跨实例/重启仍以持久记录为准）。
    /// </summary>
    private async ValueTask ClaimOrThrowUnknownAsync(
        NovelCaller caller, string bookId, string branchId, string operation,
        string claimRecordId, InflightBody body, string logicalRequestId,
        CancellationToken cancellation)
    {
        var attemptRequestId = $"claim:{operation}:{logicalRequestId}:{Guid.NewGuid():N}";
        var result = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                attemptRequestId, bookId, branchId,
                [new NovelRecordChange(
                    NovelRecordKinds.PlanningInflight, claimRecordId,
                    BatchJson.ToJson(body), CreateOnly: true)]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (result.Status == NovelCommitStatus.Committed)
        {
            return;
        }

        // 未赢得执行权：读取权威 claim，按载荷是否一致给出稳定语义。
        var existing = await GetRecordAsync(
            caller, bookId, branchId, NovelRecordKinds.PlanningInflight, claimRecordId, cancellation)
            .ConfigureAwait(false);
        var storedBody = existing is null
            ? null
            : BatchJson.FromJson<InflightBody>(existing.BodyJson);
        if (storedBody is not null &&
            !string.Equals(storedBody.Fingerprint, body.Fingerprint, StringComparison.Ordinal))
        {
            throw new NovelException(
                NovelErrorCodes.RequestConflict,
                $"requestId {logicalRequestId} was already used with a different payload " +
                $"(operation {storedBody.Operation})");
        }

        throw new NovelException(
            NovelErrorCodes.OutcomeUnknown,
            $"{operation} {logicalRequestId} is already claimed by an in-flight call; " +
            "do not retry silently — adopt the provider result or use a new requestId",
            retryable: true);
    }

    private async ValueTask AppendOrThrowAsync(
        NovelCaller caller, string bookId, string branchId, string requestId,
        string kind, string recordId, string bodyJson, bool createOnly,
        string conflictCode, string conflictMessage, CancellationToken cancellation)
    {
        var result = await _store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                requestId, bookId, branchId,
                [new NovelRecordChange(kind, recordId, bodyJson, CreateOnly: createOnly)]),
            caller.Scope, caller.Actor, cancellation).ConfigureAwait(false);
        if (result.Status == NovelCommitStatus.Committed)
        {
            return;
        }

        if (result.Conflict is not null)
        {
            throw new NovelException(conflictCode, $"{conflictMessage}: {result.Conflict.Message}",
                retryable: true);
        }

        throw new NovelException(
            NovelErrorCodes.ScopeDenied,
            $"record append denied: {result.Denied?.Code}: {result.Denied?.Message}");
    }
}
