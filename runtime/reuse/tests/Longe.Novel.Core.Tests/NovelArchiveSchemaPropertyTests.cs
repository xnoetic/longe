using Longe.Novel.Core;

namespace Longe.Novel.Core.Tests;

/// <summary>
/// N03 档案的性质测试：固定种子、确定性循环、每个性质 ≥ 200 例；失败时打印种子与样例号。
/// 不引入新依赖（自带的确定性 PRNG），不依赖随机挂起或真实时间。
/// </summary>
public sealed class NovelArchiveSchemaPropertyTests : NovelStoreTestBase
{
    private const ulong Seed = 0x1045_5EEDUL;

    private const int Cases = 200;

    private static readonly string[] Predicates = ["经历", "动机", "声音", "状态", "口音"];

    [Fact]
    public async Task Property_QueryClaims_NeverInventsClaims()
    {
        var rng = new Rng(Seed);
        var (book, snapshot) = await SeedArchiveAsync(rng, "prop-subset", claimCount: 120, revealChapters: true);
        var published = await AllIdsAsync(book.BookId, "main");
        Assert.Equal(120, published.Count);

        for (var i = 0; i < Cases; i++)
        {
            var query = RandomQuery(rng, snapshot);
            var result = await Store.QueryClaimsAsync(query, Scope, Author);
            foreach (var claim in result.Claims)
            {
                Assert.True(
                    published.Contains(claim.ClaimId),
                    $"seed={Seed:x} case={i} 返回了未发布的断言 {claim.ClaimId}");
            }

            var duplicates = result.Claims.GroupBy(c => c.ClaimId).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Assert.True(duplicates.Count == 0, $"seed={Seed:x} case={i} 结果重复：{string.Join(",", duplicates)}");
        }
    }

    [Fact]
    public async Task Property_RevealBoundary_IsMonotonic()
    {
        var rng = new Rng(Seed);
        var (_, snapshot) = await SeedArchiveAsync(rng, "prop-reveal", claimCount: 60, revealChapters: true);

        // 10 个边界各算一次可见集，再对 200 组有序边界对断言单调性。
        var visible = new Dictionary<int, HashSet<string>>();
        for (var chapter = 1; chapter <= 10; chapter++)
        {
            visible[chapter] = await VisibleAsync(snapshot, chapter);
        }

        for (var i = 0; i < Cases; i++)
        {
            var early = rng.Next(1, 11);
            var late = rng.Next(early, 11);
            var leaked = visible[early].Except(visible[late]).ToList();
            Assert.True(
                leaked.Count == 0,
                $"seed={Seed:x} case={i} 边界 ch{early} 可见但 ch{late} 不可见：{string.Join(",", leaked)}");
        }
    }

    [Fact]
    public async Task Property_BranchQueries_AreIsolated()
    {
        var rng = new Rng(Seed);
        var (book, snapshot) = await SeedArchiveAsync(rng, "prop-branch", claimCount: 30, revealChapters: false);
        var branch = await Store.CreateBranchAsync(
            new NovelCreateBranchRequest("br-1", snapshot, "alt", "探索分支"),
            Scope,
            Author);
        var branchSnapshot = (await Store.GetSnapshotAsync(book.BookId, "alt", Scope, Author))!;
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "alt", "ch1"), Scope, Author))!;
        var branchClaims = Enumerable.Range(0, 30)
            .Select(i => new StoryClaim(
                $"alt-{i:000}",
                $"e{i % 4}",
                Predicates[i % Predicates.Length],
                $"分支事实 {i}",
                Kind: StoryClaimKind.Objective,
                Status: StoryClaimStatus.Provisional,
                Sources: [Source("ch1", "c1", chapter.Revision, Quote)]))
            .ToList();
        var published = await Store.PublishDerivedAsync(
            new NovelDerivedPatch(
                branchSnapshot,
                new NovelDerivationCoverage(
                    "fixture-v1",
                    "fp-alt",
                    new Dictionary<string, long> { ["ch1"] = chapter.Revision },
                    chapter.Blocks.Select(b => b.BlockId).ToList(),
                    DateTimeOffset.UtcNow),
                Claims: branchClaims,
                SourceTaskId: "task:derive"),
            "d-alt",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, published.Status);
        Assert.Equal("alt", branch.BranchId);

        var mainIds = await AllIdsAsync(book.BookId, "main");
        var altIds = await AllIdsAsync(book.BookId, "alt");
        Assert.DoesNotContain(altIds, id => mainIds.Contains(id));
        Assert.DoesNotContain(mainIds, id => altIds.Contains(id));

        for (var i = 0; i < Cases; i++)
        {
            var mainResult = await Store.QueryClaimsAsync(RandomQuery(rng, snapshot), Scope, Author);
            Assert.True(
                mainResult.Claims.All(c => mainIds.Contains(c.ClaimId)),
                $"seed={Seed:x} case={i} 主线查询读到分支断言");

            var altResult = await Store.QueryClaimsAsync(RandomQuery(rng, branchSnapshot), Scope, Author);
            Assert.True(
                altResult.Claims.All(c => altIds.Contains(c.ClaimId)),
                $"seed={Seed:x} case={i} 分支查询读到主线断言");
        }
    }

    [Fact]
    public async Task Property_InvalidatedSource_IsNeverValidEvidence()
    {
        var rng = new Rng(Seed);
        var book = await CreateBookAsync("prop-retract", withRevealStructure: false);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;

        var retractedIds = new HashSet<string>(StringComparer.Ordinal);
        var claims = new List<StoryClaim>();
        const int claimTotal = 120;
        for (var i = 0; i < claimTotal; i++)
        {
            var fromC1 = i % 2 == 0;
            var claimId = $"{(fromC1 ? "c1" : "c2")}-claim-{i:000}";
            if (fromC1)
            {
                retractedIds.Add(claimId);
            }

            claims.Add(new StoryClaim(
                claimId,
                $"e{i % 4}",
                Predicates[i % Predicates.Length],
                $"事实 {i}",
                Kind: StoryClaimKind.Objective,
                Status: StoryClaimStatus.Provisional,
                Sources: [Source("ch1", fromC1 ? "c1" : "c2", chapter.Revision, fromC1 ? Quote : SecondQuote)]));
        }

        Assert.Equal(
            NovelCommitStatus.Committed,
            (await Store.PublishDerivedAsync(
                DerivedPatchWithBlocks(snapshot, chapter, "fp-retract-1", claims, "fixture-v1"),
                "d-retract-1",
                Scope,
                TaskActor)).Status);

        var afterPublish = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        Assert.Equal(
            NovelCommitStatus.Committed,
            (await Store.PublishDerivedAsync(
                DerivedPatchWithBlocks(afterPublish, chapter, "fp-retract-2", null, "fixture-v1") with
                {
                    Retractions = [new NovelSourceRetraction("ch1", "c1", chapter.Revision, null, "源改写")],
                },
                "d-retract-2",
                Scope,
                TaskActor)).Status);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var all = await Store.QueryClaimsAsync(new StoryClaimQuery(current, Limit: 400), Scope, Author);
        var retractedNow = all.Claims.Where(c => retractedIds.Contains(c.ClaimId)).ToList();
        Assert.True(
            retractedNow.All(c => c.Status == StoryClaimStatus.Retracted),
            $"seed={Seed:x} 来源撤回后仍有非 Retracted 状态：{string.Join(",", retractedNow.Where(c => c.Status != StoryClaimStatus.Retracted).Select(c => c.ClaimId))}");

        for (var i = 0; i < Cases; i++)
        {
            var result = await Store.QueryClaimsAsync(RandomQuery(rng, current) with { Limit = 400 }, Scope, Author);
            var invalid = result.Claims
                .Where(c => retractedIds.Contains(c.ClaimId) && c.Status != StoryClaimStatus.Retracted)
                .Select(c => c.ClaimId)
                .ToList();
            Assert.True(
                invalid.Count == 0,
                $"seed={Seed:x} case={i} 来源失效的断言被当成有效证据：{string.Join(",", invalid)}");
            var overlap = result.Claims.Select(c => c.ClaimId).Intersect(result.UnresolvedClaimIds).ToList();
            Assert.True(
                overlap.Count == 0,
                $"seed={Seed:x} case={i} 未解析断言混入可信结果：{string.Join(",", overlap)}");
        }
    }

    [Fact]
    public void Property_Validator_AcceptsEveryNonBlankClaim()
    {
        // 校验器只拒明确错误（谓词空、客体空），且与主体种类无关：规范键写在未登记它的种类上
        // 就是那个种类的自定义谓词。逐例比较「谓词非空 ∧ 客体非空」这个期望。
        var rng = new Rng(Seed);
        var kinds = Enum.GetValues<StoryEntityKind>();
        var predicates = kinds.SelectMany(NovelArchiveSchema.Fields)
            .Select(f => f.Predicate)
            .Concat(["口音", "口头禅", "纸张", "习惯"])
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var objects = new[] { "事实", "重伤", "青云门" };
        var blanks = new[] { "", " ", "\t" };

        for (var i = 0; i < Cases; i++)
        {
            var kind = kinds[rng.Next(kinds.Length)];
            var predicate = rng.Chance(15)
                ? blanks[rng.Next(blanks.Length)]
                : predicates[rng.Next(predicates.Length)];
            var objectText = rng.Chance(15) ? blanks[rng.Next(blanks.Length)] : objects[rng.Next(objects.Length)];
            var claim = new StoryClaim($"c-{i}", "shen", predicate, objectText);
            var expectedAllowed = !string.IsNullOrWhiteSpace(predicate) && !string.IsNullOrWhiteSpace(objectText);

            var thrown = Record.Exception(() => NovelArchiveSchema.Validate(claim));
            if (expectedAllowed)
            {
                Assert.True(
                    thrown is null,
                    $"seed={Seed:x} case={i} {kind}/{predicate} 应被接受，实际拒绝：{thrown?.Message}");
            }
            else
            {
                var failure = Assert.IsType<NovelException>(thrown);
                Assert.True(
                    failure.Failure.Code == NovelErrorCodes.InvalidRequest,
                    $"seed={Seed:x} case={i} {kind}/{predicate} 拒绝错误码不对：{failure.Failure.Code}");
            }
        }
    }


    private const string Quote = "雪落长街的第一段";

    private const string SecondQuote = "雪落长街的第二段";

    private async Task<(NovelBookView Book, NovelSnapshot Main)> SeedArchiveAsync(
        Rng rng,
        string requestId,
        int claimCount,
        bool revealChapters)
    {
        var book = await CreateBookAsync(requestId, revealChapters);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var claims = new List<StoryClaim>();
        for (var i = 0; i < claimCount; i++)
        {
            var fromC1 = rng.Chance(50);
            claims.Add(new StoryClaim(
                $"claim-{i:000}",
                $"e{rng.Next(4)}",
                Predicates[rng.Next(Predicates.Length)],
                $"事实 {i}",
                Kind: StoryClaimKind.Objective,
                Status: StoryClaimStatus.Provisional,
                StoryTime: rng.Chance(50) ? new StoryTime(StoryTimeKind.Event, EventId: $"ev{rng.Next(3)}") : null,
                Reveal: revealChapters && rng.Chance(60)
                    ? new NovelReaderReveal(ChapterNodeId: $"n{rng.Next(1, 11)}")
                    : null,
                Knowledge: rng.Chance(40)
                    ? [new NovelActorKnowledge($"a{rng.Next(3)}", NovelKnowledgeState.Knows, new StoryTime(StoryTimeKind.Event, EventId: $"ev{rng.Next(3)}"))]
                    : null,
                Sources: [Source("ch1", fromC1 ? "c1" : "c2", chapter.Revision, fromC1 ? Quote : SecondQuote)]));
        }

        Assert.Equal(
            NovelCommitStatus.Committed,
            (await Store.PublishDerivedAsync(
                DerivedPatchWithBlocks(snapshot, chapter, $"fp-{requestId}", claims, "fixture-v1"),
                $"d-{requestId}",
                Scope,
                TaskActor)).Status);
        var main = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        return (book, main);
    }

    private async Task<NovelBookView> CreateBookAsync(string requestId, bool withRevealStructure)
    {
        var blocks = new[] { Block("c1", Quote, NovelBlockOwnership.Author), Block("c2", SecondQuote, NovelBlockOwnership.Author) };
        var structure = new List<NovelStructureNode>
        {
            new("vol1", NovelStructureNodeKind.Volume, null, "000000", "第一卷"),
        };
        var chapters = withRevealStructure ? 10 : 2;
        for (var i = 1; i <= chapters; i++)
        {
            structure.Add(new NovelStructureNode($"n{i}", NovelStructureNodeKind.Chapter, "vol1", $"{i:000000}", $"第{i}章"));
        }

        return await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                $"open-{requestId}",
                "雪落长街",
                InitialDocuments:
                [
                    new NovelInitialDocument("ch1", NovelDocumentKind.Manuscript, "第一章", blocks),
                ],
                Structure: structure),
            Scope,
            Author);
    }

    private async Task<HashSet<string>> AllIdsAsync(string bookId, string branchId)
    {
        var snapshot = (await Store.GetSnapshotAsync(bookId, branchId, Scope, Author))!;
        var result = await Store.QueryClaimsAsync(new StoryClaimQuery(snapshot, Limit: 1000), Scope, Author);
        return result.Claims.Select(c => c.ClaimId).ToHashSet(StringComparer.Ordinal);
    }

    private async Task<HashSet<string>> VisibleAsync(NovelSnapshot snapshot, int chapter)
    {
        var result = await Store.QueryClaimsAsync(
            new StoryClaimQuery(snapshot, RevealBoundary: new NovelReaderReveal(ChapterNodeId: $"n{chapter}"), Limit: 1000),
            Scope,
            Author);
        return result.Claims.Select(c => c.ClaimId).ToHashSet(StringComparer.Ordinal);
    }

    private static StoryClaimQuery RandomQuery(Rng rng, NovelSnapshot snapshot)
    {
        var query = new StoryClaimQuery(snapshot);
        if (rng.Chance(40))
        {
            query = query with { EntityId = $"e{rng.Next(4)}" };
        }

        if (rng.Chance(40))
        {
            query = query with { At = new StoryTime(StoryTimeKind.Event, EventId: $"ev{rng.Next(3)}") };
        }

        if (rng.Chance(40))
        {
            query = query with { RevealBoundary = new NovelReaderReveal(ChapterNodeId: $"n{rng.Next(1, 11)}") };
        }

        if (rng.Chance(30))
        {
            query = query with { KnowledgeActorId = $"a{rng.Next(3)}" };
        }

        if (rng.Chance(20))
        {
            query = query with { Statuses = [StoryClaimStatus.Confirmed] };
        }

        return query;
    }

    /// <summary>派生包：文档块覆盖按两个块声明（来源可分别指向 c1/c2）。</summary>
    private static NovelDerivedPatch DerivedPatchWithBlocks(
        NovelSnapshot snapshot,
        NovelDocumentRevision document,
        string fingerprint,
        IReadOnlyList<StoryClaim>? claims,
        string extractorVersion)
        => new(
            snapshot,
            new NovelDerivationCoverage(
                extractorVersion,
                fingerprint,
                new Dictionary<string, long> { [document.DocumentId] = document.Revision },
                document.Blocks.Select(b => b.BlockId).ToList(),
                DateTimeOffset.UtcNow),
            Claims: claims,
            SourceTaskId: "task:derive");

    /// <summary>确定性 PRNG（xorshift64*）：固定种子，跨平台可复现。</summary>
    private sealed class Rng(ulong seed)
    {
        private ulong _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;

        public ulong Next()
        {
            _state ^= _state >> 12;
            _state ^= _state << 25;
            _state ^= _state >> 27;
            return _state * 2685821657736338717UL;
        }

        public int Next(int maxExclusive) => (int)(Next() % (ulong)maxExclusive);

        public int Next(int minInclusive, int maxExclusive) => minInclusive + Next(maxExclusive - minInclusive);

        public bool Chance(int percent) => Next(100) < percent;
    }
}
