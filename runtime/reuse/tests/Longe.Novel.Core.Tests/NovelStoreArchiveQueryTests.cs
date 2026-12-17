using Longe.Novel.Core;

namespace Longe.Novel.Core.Tests;

/// <summary>
/// N03 断言的三个轴必须严格区分：故事时点（不是章序）、读者获知位置与粒度、角色知情状态。
/// 未知一律保守排除，绝不当作命中。
/// </summary>
public sealed class NovelStoreArchiveQueryTests : NovelStoreTestBase
{
    [Fact]
    public async Task QueryClaims_SeparatesStoryTimeRevealAndActorKnowledge()
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "open-axes",
                "三轴",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [Block("c1", "归乡的第一段", NovelBlockOwnership.Author)]),
                ],
                Structure: Structure()),
            Scope,
            Author);

        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var quote = chapter.Blocks[0].Text;

        StoryClaim Claim(string id, StoryTime? time = null, NovelReaderReveal? reveal = null, IReadOnlyList<NovelActorKnowledge>? knowledge = null)
            => new(
                id,
                "lin",
                "经历",
                "事实",
                Kind: StoryClaimKind.Objective,
                Status: StoryClaimStatus.Provisional,
                StoryTime: time,
                Reveal: reveal,
                Knowledge: knowledge,
                Sources: [Source("ch1", "c1", chapter.Revision, quote)]);

        var patch = DerivedPatch(
            snapshot,
            chapter,
            "fp-axes",
            [
                // 插叙：事实发生在第一章事件，在第五章时点仍然成立（按事件而不是章序）。
                Claim("c-flash", new StoryTime(StoryTimeKind.Event, EventId: "e-ch1")),
                // 第十章才发生：第五章时点不可见。
                Claim("c-future", new StoryTime(StoryTimeKind.Event, EventId: "e-ch10")),
                // 未标注故事时间：带时点的查询一律保守排除。
                Claim("c-unknown"),
                Claim("c-rev8", reveal: new NovelReaderReveal(ChapterNodeId: "ch8")),
                Claim("c-clue5", reveal: new NovelReaderReveal(ChapterNodeId: "ch5", Granularity: NovelRevealGranularity.Clue)),
                Claim("c-scene", reveal: new NovelReaderReveal(ChapterNodeId: "ch3", SceneNodeId: "s3b")),
                Claim(
                    "c-know10",
                    new StoryTime(StoryTimeKind.Event, EventId: "e-ch10"),
                    knowledge: [new NovelActorKnowledge("lin", NovelKnowledgeState.Knows, new StoryTime(StoryTimeKind.Event, EventId: "e-ch10"))]),
                Claim(
                    "c-mis2",
                    new StoryTime(StoryTimeKind.Event, EventId: "e-ch2"),
                    knowledge: [new NovelActorKnowledge("lin", NovelKnowledgeState.Misbelieves, new StoryTime(StoryTimeKind.Event, EventId: "e-ch2"))]),
                Claim(
                    "c-forgot10",
                    new StoryTime(StoryTimeKind.Event, EventId: "e-ch10"),
                    knowledge:
                    [
                        new NovelActorKnowledge("lin", NovelKnowledgeState.Knows, new StoryTime(StoryTimeKind.Event, EventId: "e-ch2")),
                        new NovelActorKnowledge("lin", NovelKnowledgeState.Forgotten, new StoryTime(StoryTimeKind.Event, EventId: "e-ch10")),
                    ]),
            ]);
        Assert.Equal(NovelCommitStatus.Committed, (await Store.PublishDerivedAsync(patch, "d-axes", Scope, TaskActor)).Status);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;

        async Task<string[]> IdsAsync(StoryClaimQuery query)
            => [.. (await Store.QueryClaimsAsync(query, Scope, Author)).Claims
                .Select(c => c.ClaimId)
                .OrderBy(id => id, StringComparer.Ordinal)];

        // ---- 故事时点 ----
        var atCh5 = new StoryTime(StoryTimeKind.Event, EventId: "e-ch5", AfterEventIds: ["e-ch1"]);
        var byTime = await IdsAsync(new StoryClaimQuery(current, At: atCh5));
        Assert.Contains("c-flash", byTime);
        Assert.DoesNotContain("c-future", byTime);
        Assert.DoesNotContain("c-unknown", byTime);

        // 第十章时点：第十章之前的显式顺序才可见，未知顺序不猜。
        var atCh10 = new StoryTime(StoryTimeKind.Event, EventId: "e-ch10", AfterEventIds: ["e-ch1"]);
        var atLast = await IdsAsync(new StoryClaimQuery(current, At: atCh10));
        Assert.Contains("c-future", atLast);
        Assert.Contains("c-flash", atLast);

        // ---- 读者获知 ----
        var readerCh5 = await IdsAsync(new StoryClaimQuery(
            current, RevealBoundary: new NovelReaderReveal(ChapterNodeId: "ch5")));
        Assert.DoesNotContain("c-rev8", readerCh5);
        Assert.Contains("c-clue5", readerCh5);

        var readerCh8Clue = await IdsAsync(new StoryClaimQuery(
            current, RevealBoundary: new NovelReaderReveal(ChapterNodeId: "ch8", Granularity: NovelRevealGranularity.Clue)));
        Assert.DoesNotContain("c-rev8", readerCh8Clue);

        var readerCh8 = await IdsAsync(new StoryClaimQuery(current, RevealBoundary: new NovelReaderReveal(ChapterNodeId: "ch8")));
        Assert.Contains("c-rev8", readerCh8);

        var readerCh4 = await IdsAsync(new StoryClaimQuery(current, RevealBoundary: new NovelReaderReveal(ChapterNodeId: "ch4")));
        Assert.DoesNotContain("c-clue5", readerCh4);

        // 场景级边界：第三章第一场景看不到第三场景才揭示的事实。
        var sceneA = await IdsAsync(new StoryClaimQuery(
            current, RevealBoundary: new NovelReaderReveal(ChapterNodeId: "ch3", SceneNodeId: "s3a")));
        Assert.DoesNotContain("c-scene", sceneA);

        var sceneB = await IdsAsync(new StoryClaimQuery(
            current, RevealBoundary: new NovelReaderReveal(ChapterNodeId: "ch3", SceneNodeId: "s3b")));
        Assert.Contains("c-scene", sceneB);

        // ---- 角色知情 ----
        var knowsCh10 = await IdsAsync(new StoryClaimQuery(
            current,
            At: new StoryTime(StoryTimeKind.Event, EventId: "e-ch10"),
            KnowledgeActorId: "lin"));
        Assert.Contains("c-know10", knowsCh10);
        Assert.DoesNotContain("c-flash", knowsCh10); // 没有该角色知情记录，不默认全知

        var atCh2 = new StoryTime(StoryTimeKind.Event, EventId: "e-ch2", BeforeEventIds: ["e-ch10"]);
        var knowsCh2 = await IdsAsync(new StoryClaimQuery(current, At: atCh2, KnowledgeActorId: "lin"));
        Assert.DoesNotContain("c-know10", knowsCh2); // 第十章才知道，第二章看不到

        // 第二章的误信在该时点是“该角色已知”的（误信仍是知情状态）。
        var believesCh2 = await IdsAsync(new StoryClaimQuery(current, At: atCh2, KnowledgeActorId: "lin"));
        Assert.Contains("c-mis2", believesCh2);

        // 遗忘之后不再算知情。
        var knowsAfterForgot = await IdsAsync(new StoryClaimQuery(
            current,
            At: new StoryTime(StoryTimeKind.Event, EventId: "e-ch10"),
            KnowledgeActorId: "lin"));
        Assert.DoesNotContain("c-forgot10", knowsAfterForgot);

        // ---- 不带轴时全部可见 ----
        var all = await IdsAsync(new StoryClaimQuery(current, Limit: 100));
        Assert.Equal(9, all.Length);
    }

    private static IReadOnlyList<NovelStructureNode> Structure()
    {
        var nodes = new List<NovelStructureNode>
        {
            new("vol1", NovelStructureNodeKind.Volume, null, "000000", "第一卷"),
        };
        for (var i = 1; i <= 10; i++)
        {
            nodes.Add(new NovelStructureNode($"ch{i}", NovelStructureNodeKind.Chapter, "vol1", $"{i:000000}", $"第{i}章"));
        }

        nodes.Add(new NovelStructureNode("s3a", NovelStructureNodeKind.Scene, "ch3", "000000", "场景一"));
        nodes.Add(new NovelStructureNode("s3b", NovelStructureNodeKind.Scene, "ch3", "000001", "场景二"));
        return nodes;
    }
}
