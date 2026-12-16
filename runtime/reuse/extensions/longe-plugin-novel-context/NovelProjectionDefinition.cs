using System.Text.Json;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Context;

namespace LongePlugins.NovelContext;

/// <summary>一次派生任务的不可变输入（durable task <c>Input</c> 的快照形状）。</summary>
internal sealed record NovelProjectionInput(
    NovelScope Scope,
    string BookId,
    string BranchId,
    string DocumentId,
    long Revision,
    string ContentHash,
    string Fingerprint,
    string ExtractorVersion,
    string TargetDocumentId);

/// <summary>派生任务结算输出。</summary>
internal sealed record NovelProjectionOutcome(
    string Outcome,
    string? Code = null,
    long? DocumentRevision = null,
    int? ClaimCount = null,
    string? Message = null);

/// <summary>arm memo：只有创建它的那次运行可以调用外部模型（避免重启后重复付费调用）。</summary>
internal sealed record ProjectionArmMarker(string Nonce);

/// <summary>result memo 的占位值：表示“本次运行还没有拿到结果”。</summary>
internal sealed record ProjectionResultMarker(string State);

/// <summary>result memo 的载荷：模型调用结果（成功或显式失败）。</summary>
internal sealed record ProjectionResultEnvelope(
    bool Succeeded,
    NovelDerivedPatch? Patch,
    string? Code,
    string? Message);

/// <summary>
/// 人物小传派生的 durable 定义（N04）：<c>extract</c> → <c>publish</c> 两阶段，
/// 外部模型调用恰好一次，结果只经 core 的 <see cref="IStoryArchiveService.PublishDerivedAsync"/> 发布，
/// 且写到**独立的派生文档**（<c>bio-&lt;正文文档&gt;</c>，Kind = Character），不污染正文。
/// </summary>
/// <remarks>
/// <para>
/// <b>三个崩溃窗口</b>（每个都由持久事实裁决，不靠运气）：
/// </para>
/// <list type="number">
/// <item>arm 已写、结果未写：重启看到别人的 nonce + 无 result ⇒ <c>outcome-unknown</c>，绝不重调；</item>
/// <item>result 已写、检查点未推进：重启先读 result memo ⇒ 直接进入 publish，不重调模型；</item>
/// <item>publish 已提交、任务未结算：发布 requestId 幂等 ⇒ 重放返回原回执。</item>
/// </list>
/// <para>
/// <b>乱序与作者抢先编辑：</b>extract 前复核当前修订仍是固定输入修订，否则以 <c>superseded</c> 完成；
/// publish 撞上 CAS 冲突时同样以 <c>superseded</c> 完成（新稿为准，保留候选不覆盖），不重试。
/// </para>
/// <para>
/// <b>失败关闭：</b>publish 阶段的输入不可解析时直接 Faulted，绝不用缺省 scope 兜底（那会变成替别人写书）。
/// </para>
/// </remarks>
internal sealed class NovelProjectionDefinition(
    INovelStore store,
    IStoryArchiveService archive,
    IBiographyExtractor extractor,
    Func<NovelContextOptions> resolveOptions) : IDurableTaskDefinition
{
    /// <summary>durable 任务类别。</summary>
    internal const string KindName = "longe.novel.projection";

    private const string ArmMemoKey = "arm";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <inheritdoc />
    public string Kind => KindName;

    /// <inheritdoc />
    public int Version => 1;

    /// <inheritdoc />
    public DurableTaskCheckpoint Initial(JsonElement input) => new("extract", input.Clone());

    /// <inheritdoc />
    public async ValueTask<DurableTaskStepResult> RunAsync(DurableTaskRecord task, IDurableTaskContext context)
    {
        var cancellation = context.CancellationToken;
        var actor = new NovelActor(NovelActorKind.Task, "task:" + task.Id);
        return task.Checkpoint.Phase switch
        {
            "extract" => await ExtractAsync(task, context, actor, cancellation).ConfigureAwait(false),
            "publish" => await PublishAsync(task, actor, cancellation).ConfigureAwait(false),
            _ => new DurableTaskStepResult.Done(DurableTaskOutcome.Orphaned),
        };
    }

    private async ValueTask<DurableTaskStepResult> ExtractAsync(
        DurableTaskRecord task,
        IDurableTaskContext context,
        NovelActor actor,
        CancellationToken cancellation)
    {
        NovelProjectionInput? input;
        try
        {
            input = task.Checkpoint.Body?.Deserialize<NovelProjectionInput>(JsonOptions)
                ?? task.Input.Deserialize<NovelProjectionInput>(JsonOptions);
        }
        catch (JsonException)
        {
            input = null;
        }

        if (input is null)
        {
            return Done("invalid-input", code: NovelErrorCodes.Corrupt, message: "派生任务输入不可解析");
        }

        // 已武装的世代优先：先恢复它落盘的结果（不受当前模型可用性影响），
        // 这样“模型调用成功、检查点未推进”的崩溃窗口不会丢结果、也不会重调。
        if (ReadMemo<ProjectionArmMarker>(task, ArmMemoKey) is { Nonce.Length: > 0 } armed)
        {
            var recovered = ReadMemo<ProjectionResultEnvelope>(task, ResultKey(armed.Nonce))
                ?? await ProbeForeignResultAsync(context, armed.Nonce, cancellation).ConfigureAwait(false);
            return recovered is not null
                ? FromEnvelope(recovered)
                : Done(
                    "outcome-unknown",
                    code: NovelErrorCodes.Unavailable,
                    message: "上一次运行已发起过模型调用但结果未落盘，禁止自动重调");
        }

        var snapshot = await store.GetSnapshotAsync(input.BookId, input.BranchId, input.Scope, actor, cancellation)
            .ConfigureAwait(false);
        if (snapshot is null)
        {
            // 作品/分支已不存在（或作用域不再可见）：没有可驱动的对象，不臆造状态。
            return new DurableTaskStepResult.Done(DurableTaskOutcome.Orphaned);
        }

        if (!snapshot.DocumentRevisions.TryGetValue(input.DocumentId, out var current)
            || current != input.Revision)
        {
            return Done(
                "superseded",
                code: NovelErrorCodes.StaleRevision,
                message: "派生输入修订已变化（作者抢先编辑），保留候选不覆盖");
        }

        var document = await store.GetDocumentAsync(
                new NovelDocumentQuery(input.BookId, input.BranchId, input.DocumentId, input.Revision),
                input.Scope,
                actor,
                cancellation)
            .ConfigureAwait(false);
        if (document is null)
        {
            return Done("superseded", code: NovelErrorCodes.NotFound, message: "派生输入文档修订不可读");
        }

        // 不可用就不装：既不写 arm memo，也不调用模型，直接显式失败。
        if (!extractor.IsAvailable)
        {
            return Done("unavailable", code: NovelErrorCodes.Unavailable, message: "提取模型未配置或不可用");
        }

        // 先写者胜：只有创建 arm memo 的运行可以调用模型（并发的另一代同样走恢复路径）。
        var nonce = Guid.NewGuid().ToString("N");
        var armedMemo = await context.MemoAsync(
            ArmMemoKey,
            JsonSerializer.SerializeToElement(new ProjectionArmMarker(nonce)),
            cancellation).ConfigureAwait(false);
        var winner = armedMemo.Deserialize<ProjectionArmMarker>(JsonOptions)?.Nonce;
        if (winner != nonce)
        {
            var recovered = winner is null
                ? null
                : ReadMemo<ProjectionResultEnvelope>(task, ResultKey(winner))
                    ?? await ProbeForeignResultAsync(context, winner, cancellation).ConfigureAwait(false);
            return recovered is not null
                ? FromEnvelope(recovered)
                : Done(
                    "outcome-unknown",
                    code: NovelErrorCodes.Unavailable,
                    message: "上一次运行已发起过模型调用但结果未落盘，禁止自动重调");
        }

        var options = resolveOptions();
        var (blocks, pending) = BuildBlocks(document, options);
        if (blocks.Count == 0)
        {
            // 空文档不调用模型：直接以完成结算（没有可抽取内容，也不算“不可用”）。
            return Done("empty", documentRevision: input.Revision, claimCount: 0);
        }

        var entities = await archive.ListEntitiesAsync(input.BookId, input.BranchId, input.Scope, actor, cancellation)
            .ConfigureAwait(false);
        // 目标文档修订在 extract 时固定（不存在 ⇒ 本次发布时会先建到 r1），
        // 这样重放同一检查点时载荷哈希不变，core 的 requestId 幂等才能命中。
        var targetRevision = snapshot.DocumentRevisions.TryGetValue(input.TargetDocumentId, out var existingTargetRevision)
            ? existingTargetRevision
            : 1;
        var request = new NovelExtractionRequest(
            snapshot,
            blocks,
            entities,
            new NovelDerivedDocumentEdit(input.TargetDocumentId, targetRevision, []));
        var extraction = await extractor.ExtractAsync(request, cancellation).ConfigureAwait(false);

        // 先把候选包补成**最终**形态（未送出的块/截断后半段并入 pending），再写 result memo：
        // 恢复路径与正常路径必须拿到同一份 patch，否则超限 pending 会在重启后丢失。
        var patch = extraction.Failure is null && extraction.Patch is not null
            ? FinalizePatch(extraction.Patch, pending)
            : extraction.Patch;

        await context.MemoAsync(
            ResultKey(nonce),
            JsonSerializer.SerializeToElement(new ProjectionResultEnvelope(
                extraction.Failure is null && patch is not null,
                patch,
                extraction.Failure?.Code,
                extraction.Failure?.Message)),
            cancellation).ConfigureAwait(false);

        if (extraction.Failure is { } failure)
        {
            // 结果未知（可能已计费）必须与“确定失败/未配置”分开传递，恢复时也保持同一结局。
            return Done(FailureOutcome(failure.Code), code: failure.Code, message: failure.Message);
        }

        if (patch is null)
        {
            return Done("failed", code: NovelErrorCodes.Corrupt, message: "提取器没有返回候选派生包");
        }

        return new DurableTaskStepResult.Advance(new DurableTaskCheckpoint(
            "publish",
            JsonSerializer.SerializeToElement(patch)));
    }

    /// <summary>
    /// 把候选包补成最终形态：未送进模型（超出上限）与被截断后半段的块都显式留在 pending，
    /// 覆盖率必须如实反映缺口。正常路径与 memo 恢复路径都走这一个函数。
    /// </summary>
    internal static NovelDerivedPatch FinalizePatch(NovelDerivedPatch patch, IReadOnlyList<string> pending)
    {
        var indexed = patch.Coverage.IndexedBlockIds.ToHashSet(StringComparer.Ordinal);
        var coveredPending = patch.Coverage.PendingBlockIds?.ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var blockId in pending)
        {
            // 没送出的块也不该被算作“已索引”。
            indexed.Remove(blockId);
            coveredPending.Add(blockId);
        }

        return patch with
        {
            Coverage = patch.Coverage with
            {
                IndexedBlockIds = [.. indexed.OrderBy(id => id, StringComparer.Ordinal)],
                PendingBlockIds = [.. coveredPending.OrderBy(id => id, StringComparer.Ordinal)],
            },
            Documents = patch.Documents,
        };
    }

    /// <summary>取送模型的块：超上限的块与截断后半段都进 pending。</summary>
    private static (List<NovelExtractionBlock> Blocks, List<string> Pending) BuildBlocks(
        NovelDocumentRevision document,
        NovelContextOptions options)
    {
        var blocks = new List<NovelExtractionBlock>();
        var pending = new List<string>();
        foreach (var block in document.Blocks)
        {
            if (blocks.Count >= options.MaxInputBlocks)
            {
                pending.Add(block.BlockId);
                continue;
            }

            if (block.Text.Length <= options.MaxBlockCharacters)
            {
                blocks.Add(new NovelExtractionBlock(document.DocumentId, block.BlockId, document.Revision, block.Text));
                continue;
            }

            var text = block.Text[..options.MaxBlockCharacters];
            blocks.Add(new NovelExtractionBlock(
                document.DocumentId,
                block.BlockId,
                document.Revision,
                text,
                new NovelSourceSpan(0, text.Length),
                Truncated: true));
            pending.Add(block.BlockId);
        }

        return (blocks, pending);
    }

    /// <summary>结果 memo 的键按 arm nonce 分代：每代只写一次，不会被自己的占位值挡住。</summary>
    private static string ResultKey(string nonce) => "result:" + nonce;

    /// <summary>从记录里读 memo（无副作用）：恢复判断不依赖“探测即写入”的语义。</summary>
    private static T? ReadMemo<T>(DurableTaskRecord task, string key)
        where T : class
    {
        if (task.Memos is null || !task.Memos.TryGetValue(key, out var value))
        {
            return null;
        }

        try
        {
            return value.Deserialize<T>(JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 兼容“记录里的 memo 还没同步到当前视图”的情况：对**别人的** nonce 做一次探测
    /// （最坏只写入一个占位值，不会挡住那一代自己写结果）。
    /// </summary>
    private static async ValueTask<ProjectionResultEnvelope?> ProbeForeignResultAsync(
        IDurableTaskContext context,
        string holderNonce,
        CancellationToken cancellation)
    {
        var stored = await context.MemoAsync(
            ResultKey(holderNonce),
            JsonSerializer.SerializeToElement(new ProjectionResultMarker("probed")),
            cancellation).ConfigureAwait(false);
        if (stored.ValueKind != JsonValueKind.Object || !stored.TryGetProperty("Succeeded", out _))
        {
            return null;
        }

        return stored.Deserialize<ProjectionResultEnvelope>(JsonOptions);
    }

    private DurableTaskStepResult FromEnvelope(ProjectionResultEnvelope envelope)
        => envelope is { Succeeded: true, Patch: not null }
            ? new DurableTaskStepResult.Advance(new DurableTaskCheckpoint(
                "publish",
                JsonSerializer.SerializeToElement(envelope.Patch)))
            : Done(
                FailureOutcome(envelope.Code),
                code: envelope.Code ?? NovelErrorCodes.Corrupt,
                message: envelope.Message);

    /// <summary>失败结局：结果未知与确定失败分开，恢复路径不得把 unknown 降级成 failed。</summary>
    internal static string FailureOutcome(string? code)
        => string.Equals(code, NovelErrorCodes.OutcomeUnknown, StringComparison.Ordinal)
            ? "outcome-unknown"
            : "failed";

    private async ValueTask<DurableTaskStepResult> PublishAsync(
        DurableTaskRecord task,
        NovelActor actor,
        CancellationToken cancellation)
    {
        NovelDerivedPatch? patch;
        try
        {
            patch = task.Checkpoint.Body?.Deserialize<NovelDerivedPatch>(JsonOptions);
        }
        catch (JsonException)
        {
            patch = null;
        }

        if (patch is null)
        {
            // 失败关闭：没有候选包就没有可发布内容，不用缺省 scope 兜底。
            return Done("invalid-input", code: NovelErrorCodes.Corrupt, message: "派生候选包不可解析");
        }

        NovelProjectionInput? input;
        try
        {
            input = task.Input.Deserialize<NovelProjectionInput>(JsonOptions);
        }
        catch (JsonException)
        {
            input = null;
        }

        if (input is null)
        {
            return Done("invalid-input", code: NovelErrorCodes.Corrupt, message: "派生任务输入不可解析");
        }

        // 派生目标文档必须存在且是独立文档（不是正文）；缺失时先由 core 建出来（幂等 requestId）。
        var (failure, alignedPatch) = await EnsureTargetDocumentAsync(input, patch, actor, cancellation).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var result = await archive.PublishDerivedAsync(alignedPatch, PublishRequestId(task.Id), input.Scope, actor, cancellation)
            .ConfigureAwait(false);
        return result.Status switch
        {
            NovelCommitStatus.Committed => Done(
                "published",
                documentRevision: result.Receipt?.Revision,
                claimCount: patch.Claims?.Count ?? 0),
            NovelCommitStatus.Conflict => Done(
                "superseded",
                code: result.Conflict?.Code,
                message: result.Conflict?.Message),
            _ => Done("denied", code: result.Denied?.Code, message: result.Denied?.Message),
        };
    }

    private async ValueTask<(DurableTaskStepResult? Failure, NovelDerivedPatch Patch)> EnsureTargetDocumentAsync(
        NovelProjectionInput input,
        NovelDerivedPatch patch,
        NovelActor actor,
        CancellationToken cancellation)
    {
        var snapshot = await store.GetSnapshotAsync(input.BookId, input.BranchId, input.Scope, actor, cancellation)
            .ConfigureAwait(false);
        if (snapshot is null)
        {
            return (new DurableTaskStepResult.Done(DurableTaskOutcome.Orphaned), patch);
        }

        if (snapshot.DocumentRevisions.ContainsKey(input.TargetDocumentId))
        {
            // 已存在：不重写期望修订（重放同一检查点必须保持同一载荷哈希），CAS 由 core 裁决。
            return (null, patch);
        }

        var created = await store.CommitAsync(
                new NovelCommitRequest(
                    CreateTargetRequestId(input.Fingerprint),
                    new NovelReadSet([], Complete: true),
                    new NovelWriteScope(
                        input.BookId,
                        input.BranchId,
                        [input.TargetDocumentId],
                        [NovelWriteOperation.CreateDocument]),
                    [
                        new NovelChange(
                            NovelChangeKind.CreateDocument,
                            input.TargetDocumentId,
                            NovelDocumentKind.Character,
                            $"人物小传（{input.DocumentId}）",
                            InitialBlocks: []),
                    ],
                    SourceTaskId: "task:novel-projection"),
                input.Scope,
                actor,
                cancellation)
            .ConfigureAwait(false);
        if (created.Status == NovelCommitStatus.Committed)
        {
            return (null, patch);
        }

        // 并发创建（另一个任务先建好了）：按已存在继续；其它失败关闭。
        var refreshed = await store.GetSnapshotAsync(input.BookId, input.BranchId, input.Scope, actor, cancellation)
            .ConfigureAwait(false);
        return refreshed is not null && refreshed.DocumentRevisions.ContainsKey(input.TargetDocumentId)
            ? (null, patch)
            : (Done("denied", code: created.Denied?.Code ?? created.Conflict?.Code, message: "派生目标文档创建失败"), patch);
    }

    /// <summary>发布幂等键：同任务重放返回原回执，不重复写权威。</summary>
    internal static string PublishRequestId(string taskId) => "novel-projection-" + taskId;

    /// <summary>派生目标文档的创建幂等键（同一输入指纹只建一次）。</summary>
    internal static string CreateTargetRequestId(string fingerprint)
        => "novel-projection-target-"
            + (fingerprint.Length >= 32 ? fingerprint[..32] : ContextHash.Text(fingerprint));

    /// <summary>派生文档 id：<c>bio-&lt;正文文档 id&gt;</c>（不污染正文）。</summary>
    internal static string TargetDocumentIdFor(string documentId)
    {
        var candidate = "bio-" + documentId;
        return candidate.Length <= 64 ? candidate : "bio-" + ContextHash.Text(documentId)[..32];
    }

    private static DurableTaskStepResult Done(
        string outcome,
        string? code = null,
        long? documentRevision = null,
        int? claimCount = null,
        string? message = null)
        => new DurableTaskStepResult.Done(
            string.Equals(outcome, "published", StringComparison.Ordinal)
                || string.Equals(outcome, "superseded", StringComparison.Ordinal)
                || string.Equals(outcome, "empty", StringComparison.Ordinal)
                ? DurableTaskOutcome.Completed
                : DurableTaskOutcome.Faulted,
            JsonSerializer.SerializeToElement(new NovelProjectionOutcome(outcome, code, documentRevision, claimCount, message)));
}
