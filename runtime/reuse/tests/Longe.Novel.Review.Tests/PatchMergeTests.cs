using Longe.Novel.Core;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Review.Tests;

/// <summary>
/// N09（#1051）步骤 4：不相交补丁按确定规则安全合并，相交拒绝，且不得绕过 CAS。
/// 这些用例直接针对 `PatchMerge.TryMerge`（共享 Review Contracts 侧的确定性合并规则），
/// 不涉及模型或存储。
/// </summary>
public sealed class PatchMergeTests
{
    private static NovelChange Patch(string documentId, long expectedRevision, params string[] blockIds)
        => new(
            NovelChangeKind.PatchBlocks,
            documentId,
            ExpectedRevision: expectedRevision,
            BlockPatches: [.. blockIds.Select(id => new NovelBlockPatch(
                id, NovelBlockPatchKind.Upsert, Text: $"{id}-text", ExpectedVersion: expectedRevision))]);

    private static NovelChange Metadata(string documentId, long expectedRevision, string title)
        => new(NovelChangeKind.SetDocumentMetadata, documentId, Title: title, ExpectedRevision: expectedRevision);

    private static NovelChange Create(string documentId, params string[] blockIds)
        => new(
            NovelChangeKind.CreateDocument,
            documentId,
            DocumentKind: NovelDocumentKind.Manuscript,
            Title: "新章",
            InitialBlocks: [.. blockIds.Select(id => new NovelBlock(id, $"{id}-text", NovelBlockOwnership.AiManaged))]);

    /// <summary>不相交文档可以直接合并，且保留两侧顺序。</summary>
    [Fact]
    public void TryMerge_DisjointDocuments_MergesKeepingBothSidesOrder()
    {
        var first = Patch("doc-a", 3, "a1");
        var second = Patch("doc-b", 7, "b1");

        var merged = PatchMerge.TryMerge([first], [second]);

        Assert.NotNull(merged);
        Assert.Equal([first, second], merged);
    }

    /// <summary>同文档块级不相交可以合并（这是「不相交」的第二种情形）。</summary>
    [Fact]
    public void TryMerge_SameDocumentDisjointBlocks_Merges()
    {
        var first = Patch("doc-a", 3, "a1", "a2");
        var second = Patch("doc-a", 3, "a3");

        var merged = PatchMerge.TryMerge([first], [second]);

        Assert.NotNull(merged);
        Assert.Equal(3, merged!.SelectMany(change => change.BlockPatches ?? []).Count());
    }

    /// <summary>合并结果与调用顺序无关：两份不相交提案，两种入参顺序都合并出同样的补丁集合。</summary>
    [Fact]
    public void TryMerge_DisjointIsOrderIndependent()
    {
        var first = Patch("doc-a", 3, "a1");
        var second = Patch("doc-a", 3, "a2");

        var forward = PatchMerge.TryMerge([first], [second]);
        var reverse = PatchMerge.TryMerge([second], [first]);

        Assert.NotNull(forward);
        Assert.NotNull(reverse);
        static string[] Blocks(IReadOnlyList<NovelChange>? merged) =>
            [.. merged!.SelectMany(change => change.BlockPatches ?? []).Select(patch => patch.BlockId).Order(StringComparer.Ordinal)];
        Assert.Equal(Blocks(forward), Blocks(reverse));
    }

    /// <summary>同块重叠（任一方向）都必须拒绝：没有「后写覆盖」的合并语义。</summary>
    [Fact]
    public void TryMerge_OverlappingBlock_IsRejectedInBothDirections()
    {
        var first = Patch("doc-a", 3, "a1", "shared");
        var second = Patch("doc-a", 3, "shared", "a2");

        Assert.Null(PatchMerge.TryMerge([first], [second]));
        Assert.Null(PatchMerge.TryMerge([second], [first]));
    }

    /// <summary>同一份提案与自身合并同样被拒（防止把同一次写入算成两次）。</summary>
    [Fact]
    public void TryMerge_ProposalWithItself_IsRejected()
    {
        var patch = Patch("doc-a", 3, "a1");

        Assert.Null(PatchMerge.TryMerge([patch], [patch]));
    }

    /// <summary>同文档的创建 + 补丁不合并（顺序会改变语义，交给上层拒绝或串行）。</summary>
    [Fact]
    public void TryMerge_CreateDocumentOnEitherSide_IsRejected()
    {
        var create = Create("doc-new", "n1");
        var patch = Patch("doc-new", 1, "n2");

        Assert.Null(PatchMerge.TryMerge([create], [patch]));
        Assert.Null(PatchMerge.TryMerge([patch], [create]));
    }

    /// <summary>不同文档的创建可以合并（互不影响）。</summary>
    [Fact]
    public void TryMerge_CreateOnDifferentDocuments_Merges()
    {
        var create = Create("doc-new", "n1");
        var patch = Patch("doc-a", 3, "a1");

        Assert.NotNull(PatchMerge.TryMerge([create], [patch]));
    }

    /// <summary>
    /// 合并不得重写任何补丁的期望版本：CAS 仍由核心按每个补丁自己的 ExpectedVersion 执行，
    /// 合并只是把两批改动放在同一个提交里。
    /// </summary>
    [Fact]
    public void TryMerge_PreservesExpectedVersions_SoCoreCasStillApplies()
    {
        var first = Patch("doc-a", 3, "a1");
        var second = Patch("doc-a", 4, "a2");

        var merged = PatchMerge.TryMerge([first], [second]);

        Assert.NotNull(merged);
        var patches = merged!.SelectMany(change => change.BlockPatches ?? []).ToList();
        Assert.Equal(2, patches.Count);
        Assert.All(patches, patch => Assert.NotNull(patch.ExpectedVersion));
        // 合并结果与原提案是同一批对象：没有任何就地改写。
        Assert.Same(first, merged[0]);
        Assert.Same(second, merged[1]);
        Assert.Equal(3, patches[0].ExpectedVersion);
        Assert.Equal(4, patches[1].ExpectedVersion);
    }

    /// <summary>元数据改动与块补丁同文档可合并（两者不改同一块），但仍然各自带 CAS 版本。</summary>
    [Fact]
    public void TryMerge_MetadataAndBlockPatchOnSameDocument_Merges()
    {
        var metadata = Metadata("doc-a", 3, "新标题");
        var patch = Patch("doc-a", 3, "a1");

        var merged = PatchMerge.TryMerge([metadata], [patch]);

        Assert.NotNull(merged);
        Assert.Equal(2, merged!.Count);
        Assert.All(merged, change => Assert.Equal(3, change.ExpectedRevision));
    }

    /// <summary>结构改动没有 DocumentId：不与任何文档块冲突，直接保留。</summary>
    [Fact]
    public void TryMerge_StructureEditWithoutDocument_IsKept()
    {
        var structure = new NovelChange(
            NovelChangeKind.EditStructure,
            Structure: new NovelStructureEdit("ch9", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Chapter, OrderKey: "009", Title: "第九章"));
        var patch = Patch("doc-a", 3, "a1");

        var merged = PatchMerge.TryMerge([structure], [patch]);

        Assert.NotNull(merged);
        Assert.Contains(merged!, change => change.Kind == NovelChangeKind.EditStructure);
    }

    /// <summary>同文档的初始块（创建）与块补丁块 id 交叉也算重叠：不允许「一边建、一边补」被拼进同一提交。</summary>
    [Fact]
    public void TryMerge_InitialBlockAndPatchOnSameBlock_IsRejected()
    {
        var create = Create("doc-new", "n1");
        var patch = Patch("doc-new", 1, "n1");

        Assert.Null(PatchMerge.TryMerge([create], [patch]));
    }
}
