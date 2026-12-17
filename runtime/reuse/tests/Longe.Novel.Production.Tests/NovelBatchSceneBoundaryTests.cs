using Longe.Novel.Core;
using Longe.Novel.Production.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// #1126：批次阅读边界推导与章节定位提示。
///
/// 真实试写（本机工件目录下的 m58-followups/1121/live-final/trial/live-trial/，不入库）
/// 里第 3 章的章纲与起草都拿不到第 1、2 章正文：本章结构节点要到起草提交才创建，旧规则却把
/// 「第 N 个章节点」或合成 id 当边界，编译器判定边界不可判定后整体排除正文。
/// </summary>
public sealed class NovelBatchSceneBoundaryTests
{
    private static NovelSnapshot Snapshot(params NovelStructureNode[] structure)
        => new(
            "book-1",
            "main",
            1,
            new Dictionary<string, long>(StringComparer.Ordinal),
            structure,
            CapturedAt: DateTimeOffset.UnixEpoch);

    /// <summary>章节点；<paramref name="boundChapter"/> 为空表示未绑定任何章正文。</summary>
    private static NovelStructureNode ChapterNode(
        string nodeId, string orderKey, int? boundChapter)
        => new(
            nodeId,
            NovelStructureNodeKind.Chapter,
            ParentId: null,
            OrderKey: orderKey,
            Title: nodeId,
            DocumentId: boundChapter is null ? null : NovelIds.ChapterDocumentId(boundChapter.Value));

    [Fact]
    public void DeriveSceneNodeId_TakesTheLatestEarlierChapterNode_WhenThisChapterHasNoNode()
    {
        // 章纲/起草时结构里只有已写完的章（第 1、2 章），第 3 章自己的节点还没建。
        var snapshot = Snapshot(
            ChapterNode("n1", "000001", 1),
            ChapterNode("n2", "000002", 2));

        Assert.Equal("n2", NovelBatchEngine.DeriveSceneNodeId(snapshot, 3));
    }

    [Fact]
    public void DeriveSceneNodeId_KeepsThisChaptersOwnNode_WhenItExists()
    {
        var snapshot = Snapshot(
            ChapterNode("n1", "000001", 1),
            ChapterNode("n2", "000002", 2),
            ChapterNode("n3", "000003", 3));

        Assert.Equal("n3", NovelBatchEngine.DeriveSceneNodeId(snapshot, 3));
    }

    [Fact]
    public void DeriveSceneNodeId_WithoutEarlierChapter_KeepsThePositionalFallback()
    {
        // 修复前行为：还没有任何已绑定章节时，取第 N 个章节点（结构这里只含章节点）。
        var snapshot = Snapshot(
            ChapterNode("n1", "000001", null),
            ChapterNode("n2", "000002", null));

        Assert.Equal("n2", NovelBatchEngine.DeriveSceneNodeId(snapshot, 2));

        // 连第 N 个章节点都没有：沿用与起草提交相同的稳定 id（编译器按边界不可判定记账）。
        Assert.Equal("chapter-node-0003", NovelBatchEngine.DeriveSceneNodeId(snapshot, 3));
        Assert.Equal("chapter-node-0001", NovelBatchEngine.DeriveSceneNodeId(Snapshot(), 1));
    }

    [Fact]
    public void DeriveSceneNodeId_DoesNotUseALaterChapterNode_WhenDerivingAMiddleChapter()
    {
        // 结构只有第 1、2、4 章（第 3 章还没写）：旧位置回退取第 3 个章节点 = 第 4 章节点，
        // 会把后章当阅读边界，起草时读到未来正文。
        var snapshot = Snapshot(
            ChapterNode("n1", "000001", 1),
            ChapterNode("n2", "000002", 2),
            ChapterNode("n4", "000004", 4));

        Assert.Equal("n2", NovelBatchEngine.DeriveSceneNodeId(snapshot, 3));
    }

    [Fact]
    public void DeriveSceneNodeId_PositionalFallback_RejectsANodeBoundToAnotherChapter()
    {
        // 没有任何前序章节，位置回退命中的节点却绑定在第 5 章正文上：不能拿它当边界。
        var snapshot = Snapshot(
            ChapterNode("n5", "000005", 5),
            ChapterNode("n6", "000006", 6));

        Assert.Equal("chapter-node-0001", NovelBatchEngine.DeriveSceneNodeId(snapshot, 1));
    }

    [Fact]
    public void DeriveSceneNodeId_PositionalFallback_RejectsALaterChapterBehindAnUnboundNode()
    {
        // 结构 [第 5 章节点, 未绑定章节点]，推导第 2 章：位置回退取第 2 个（未绑定）节点当边界，
        // 第 5 章正文落在这个边界之前，起草时读到未来正文。前 N 个章节点不是全未绑定，
        // 所以必须退回合成 id（边界不可判定 → 保守排除正文）。
        var snapshot = Snapshot(
            ChapterNode("n5", "000001", 5),
            ChapterNode("nu", "000002", null));

        Assert.Equal("chapter-node-0002", NovelBatchEngine.DeriveSceneNodeId(snapshot, 2));
    }

    [Fact]
    public void DeriveSceneNodeId_PrefersTheStableOrderKeyOverTheStructureListOrder()
    {
        // 快照结构按 OrderKey 排序（core 的阅读顺序口径），不能按传入列表顺序猜。
        var snapshot = Snapshot(
            ChapterNode("n2", "000002", 2),
            ChapterNode("n1", "000001", 1));

        Assert.Equal("n2", NovelBatchEngine.DeriveSceneNodeId(snapshot, 3));
    }
}
