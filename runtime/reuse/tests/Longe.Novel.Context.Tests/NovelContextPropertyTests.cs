using Longe.Novel.Core;
using Longe.Novel.Context;
using LongePlugins.NovelContext;

namespace Longe.Novel.Context.Tests;

/// <summary>
/// N05（#1047）上下文编译的性质测试：固定种子、固定用例数，失败信息带 seed + case。
/// 覆盖四项合同：跨书/跨分支不混入、POV/Purpose 不进同一缓存键、预算裁剪不丢硬约束、
/// 索引不完整不得报"全部已知"。
/// </summary>
public sealed class NovelContextPropertyTests : NovelContextTestBase
{
    private const int Seed = 20261031;
    private const int Cases = 200;

    private static NovelContextCompiler Compiler(INovelStore store, IStoryArchiveService archive)
        => new(
            store,
            archive,
            new StubExtractor(
                _ => new NovelExtractionResult(null, "fp", "stub-v1", new NovelFailure(NovelErrorCodes.Unavailable, "未配置")),
                "unconfigured")
            { IsAvailable = false },
            () => new NovelContextOptions());

    private static T Pick<T>(Random random, IReadOnlyList<T> items) => items[random.Next(items.Count)];

    private static void Fail(int index, string detail)
        => throw new Xunit.Sdk.XunitException($"seed={Seed} case={index}: {detail}");

    private static readonly NovelContextPurpose[] Purposes =
        [NovelContextPurpose.DraftScene, NovelContextPurpose.AuthorPlanning];

    private static readonly string?[] Povs = [null, "lin", "qi"];

    /// <summary>一本文档齐全的书：作者意图（两条硬约束）+ 一章两块的正文 + 卷/章结构。</summary>
    private async Task<string> CreatePropertyBookAsync(string suffix)
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "open-" + suffix,
                "性质书-" + suffix,
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "intent",
                        NovelDocumentKind.Outline,
                        "作者意图",
                        [Block("i1", "主角不得提前知道身世"), Block("i2", "不使用系统流")]),
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [Block("c1", "雪夜归乡。"), Block("c2", "旧友重逢。")]),
                ],
                Structure:
                [
                    new NovelStructureNode("vol1", NovelStructureNodeKind.Volume, null, "000000", "第一卷"),
                    new NovelStructureNode("n1", NovelStructureNodeKind.Chapter, "vol1", "000000", "第一章", "ch1"),
                ],
                IntentRevision: new NovelDocumentRef("intent", 1)),
            Scope,
            Author);
        return book.BookId;
    }

    /// <summary>声明派生覆盖：把 intent 与 ch1 的**指定块**标成已处理（其余按未覆盖记账）。</summary>
    private async Task PublishCoverageAsync(string bookId, IReadOnlyList<string> indexed, string fingerprint)
    {
        var snapshot = await SnapshotAsync(bookId);
        var intent = (await Store.GetDocumentAsync(new NovelDocumentQuery(bookId, "main", "intent"), Scope, Author))!;
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(bookId, "main", "ch1"), Scope, Author))!;
        var patch = new NovelDerivedPatch(
            snapshot,
            new NovelDerivationCoverage(
                "property-v1",
                fingerprint,
                new Dictionary<string, long>
                {
                    ["intent"] = intent.Revision,
                    ["ch1"] = chapter.Revision,
                },
                indexed,
                DateTimeOffset.UtcNow),
            Claims: []);
        var result = await Store.PublishDerivedAsync(patch, "d-" + fingerprint, Scope, TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, result.Status);
    }

    /// <summary>预算裁剪：硬约束（作者禁令）永远在包里；放不下就整体失败，绝不静默丢掉禁令。</summary>
    [Fact]
    public async Task Compile_RandomBudgets_NeverDropAuthorConstraints()
    {
        var bookId = await CreatePropertyBookAsync("budget");
        var random = new Random(Seed);
        var compiler = Compiler(Store, Store);
        for (var index = 0; index < Cases; index++)
        {
            var budget = random.Next(1, 4000);
            var snapshot = await SnapshotAsync(bookId);
            var pack = await compiler.CompileAsync(
                new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: budget),
                Scope,
                Author);

            var constraints = pack.Content.Sections
                .Where(section => section.Role == NovelContextSectionRole.AuthorConstraint)
                .Select(section => section.Text)
                .ToList();
            var constraintText = string.Join("\n", constraints);
            if (!constraintText.Contains("主角不得提前知道身世", StringComparison.Ordinal)
                || !constraintText.Contains("不使用系统流", StringComparison.Ordinal))
            {
                Fail(index, $"budget={budget} 硬约束被裁剪（status={pack.Status}）");
            }

            if (pack.Status == NovelContextStatus.InsufficientBudget)
            {
                if (pack.Failure?.Code != NovelErrorCodes.InsufficientBudget)
                {
                    Fail(index, $"budget={budget} 预算不足但失败码是 {pack.Failure?.Code}");
                }

                // 只有"硬段本身放不下"这条路径必须整包不带正文片段；
                // 另一条 InsufficientBudget 路径是"硬段放得下、连缺口说明都放不下"，它显式拒绝
                // 被裁掉缺口的包，正文片段留在包里但已标记失败，调用方不得使用。
                var hardSectionOverflow = pack.Failure?.Message.Contains("不可裁剪", StringComparison.Ordinal) == true;
                if (hardSectionOverflow
                    && pack.Content.Sections.Any(section => section.Role == NovelContextSectionRole.StoryText))
                {
                    Fail(index, $"budget={budget} 硬约束放不下却仍塞进正文片段");
                }
            }
        }
    }

    /// <summary>缓存键：同一请求重复编译给出同一 PackId；POV/Purpose 不同的请求不得共用同一个键。</summary>
    [Fact]
    public async Task Compile_PackId_RepeatsForSameRequestAndSeparatesPovAndPurpose()
    {
        var bookId = await CreatePropertyBookAsync("packid");
        var random = new Random(Seed + 1);
        var compiler = Compiler(Store, Store);
        for (var index = 0; index < Cases; index++)
        {
            var snapshot = await SnapshotAsync(bookId);
            var purpose = Pick(random, Purposes);
            var pov = Pick(random, Povs);
            var budget = random.Next(500, 4000);
            NovelContextRequest Request(NovelContextPurpose forPurpose, string? forPov)
                => new(snapshot, forPurpose, SceneId: "n1", PovEntityId: forPov, TokenBudget: budget);

            var first = await compiler.CompileAsync(Request(purpose, pov), Scope, Author);
            var again = await compiler.CompileAsync(Request(purpose, pov), Scope, Author);
            if (first.PackId != again.PackId)
            {
                Fail(index, $"同一请求两次编译 PackId 不同：{first.PackId} vs {again.PackId}");
            }

            var otherPurpose = purpose == NovelContextPurpose.DraftScene
                ? NovelContextPurpose.AuthorPlanning
                : NovelContextPurpose.DraftScene;
            var otherPov = pov == "lin" ? "qi" : "lin";
            var differentPurpose = await compiler.CompileAsync(Request(otherPurpose, pov), Scope, Author);
            var differentPov = await compiler.CompileAsync(Request(purpose, otherPov), Scope, Author);
            if (first.PackId == differentPurpose.PackId)
            {
                Fail(index, $"Purpose {purpose}/{otherPurpose} 共用缓存键 {first.PackId}");
            }

            if (first.PackId == differentPov.PackId && pov != otherPov)
            {
                Fail(index, $"POV {pov ?? "null"}/{otherPov} 共用缓存键 {first.PackId}");
            }
        }
    }

    /// <summary>索引不完整时不得报"全部已知"：只有依赖文档全部块级覆盖才允许 Complete。</summary>
    [Fact]
    public async Task Compile_IncompleteIndex_IsNeverReportedAsComplete()
    {
        var random = new Random(Seed + 2);
        var compiler = Compiler(Store, Store);
        for (var index = 0; index < Cases; index++)
        {
            var bookId = await CreatePropertyBookAsync("index-" + index);
            var indexed = random.Next(4) switch
            {
                0 => Array.Empty<string>(),
                1 => ["i1", "i2"],
                2 => ["i1", "i2", "c1"],
                _ => ["i1", "i2", "c1", "c2"],
            };
            await PublishCoverageAsync(bookId, indexed, "fp-" + index);
            var snapshot = await SnapshotAsync(bookId);
            var pack = await compiler.CompileAsync(
                new NovelContextRequest(snapshot, NovelContextPurpose.DraftScene, SceneId: "n1", TokenBudget: 8000),
                Scope,
                Author);

            var complete = indexed.Length == 4;
            if (pack.Coverage.Complete != complete)
            {
                Fail(index, $"indexed=[{string.Join(',', indexed)}] 报 Complete={pack.Coverage.Complete}");
            }

            if (pack.Staleness.IsCurrent != complete)
            {
                Fail(index, $"indexed=[{string.Join(',', indexed)}] 报 IsCurrent={pack.Staleness.IsCurrent}");
            }

            var unresolved = pack.Content.Sections.Any(section => section.Role == NovelContextSectionRole.Unresolved);
            if (complete)
            {
                if (pack.Status != NovelContextStatus.Complete || unresolved)
                {
                    Fail(index, $"全量覆盖却报 status={pack.Status} unresolved={unresolved}");
                }
            }
            else
            {
                if (pack.Status != NovelContextStatus.Degraded || !unresolved)
                {
                    Fail(index, $"覆盖不全却报 status={pack.Status} unresolved={unresolved}");
                }

                if (pack.Coverage.UnindexedDocumentIds.Count == 0)
                {
                    Fail(index, $"覆盖不全却没有列出未索引文档（indexed=[{string.Join(',', indexed)}]）");
                }
            }
        }
    }

    /// <summary>跨书/跨分支不混入：包里只会出现所请求分支的修订，另一分支的正文不会渗进来。</summary>
    [Fact]
    public async Task Compile_PackReadsOnlyTheRequestedBookAndBranch()
    {
        var bookId = await CreatePropertyBookAsync("branch");
        var baseSnapshot = await SnapshotAsync(bookId);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(bookId, "main", "ch1"), Scope, Author))!;
        var committed = await Store.CommitAsync(
            new NovelCommitRequest(
                "edit-main",
                new NovelReadSet([new NovelDocumentRef("ch1", chapter.Revision)], Complete: true),
                new NovelWriteScope(bookId, "main", ["ch1"], [NovelWriteOperation.EditBlocks]),
                [
                    new NovelChange(
                        NovelChangeKind.PatchBlocks,
                        "ch1",
                        ExpectedRevision: chapter.Revision,
                        BlockPatches: [new NovelBlockPatch("c1", NovelBlockPatchKind.Upsert, "主线新稿：雪停了。")]),
                ]),
            Scope,
            Author);
        Assert.Equal(NovelCommitStatus.Committed, committed.Status);
        var branch = await Store.CreateBranchAsync(
            new NovelCreateBranchRequest("br-prop", baseSnapshot, "alt", "性质分支"), Scope, Author);
        Assert.Equal(baseSnapshot.Revision, branch.Revision);

        var random = new Random(Seed + 3);
        var compiler = Compiler(Store, Store);
        for (var index = 0; index < Cases; index++)
        {
            var branchId = random.Next(2) == 0 ? "main" : "alt";
            var snapshot = await SnapshotAsync(bookId, branchId);
            var pack = await compiler.CompileAsync(
                new NovelContextRequest(
                    snapshot,
                    Pick(random, Purposes),
                    SceneId: "n1",
                    TokenBudget: random.Next(500, 4000)),
                Scope,
                Author);

            if (pack.Request.Snapshot.BookId != bookId || pack.Request.Snapshot.BranchId != branchId)
            {
                Fail(index, $"{branchId} 的包指向了 {pack.Request.Snapshot.BookId}/{pack.Request.Snapshot.BranchId}");
            }

            foreach (var reference in pack.ReadSet)
            {
                if (!snapshot.DocumentRevisions.TryGetValue(reference.DocumentId, out var revision)
                    || revision != reference.Revision)
                {
                    Fail(index, $"{branchId} 的 readset 含不属于该快照的 {reference.DocumentId}@{reference.Revision}");
                }
            }

            var text = string.Join("\n", pack.Content.Sections.Select(section => section.Text));
            if (branchId == "main" && !text.Contains("主线新稿", StringComparison.Ordinal))
            {
                Fail(index, "main 分支的正文没有跟上自己的修订");
            }

            if (branchId == "alt"
                && (text.Contains("主线新稿", StringComparison.Ordinal)
                    || !text.Contains("雪夜归乡", StringComparison.Ordinal)))
            {
                Fail(index, "alt 分支的正文混入了 main 分支的修订");
            }
        }
    }
}
