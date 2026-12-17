using System.Text.Json;
using Longe.Llm;
using Longe.Novel.Core;
using Longe.Novel.Context;
using LongePlugins.NovelContext;

namespace Longe.Novel.Context.Tests;

/// <summary>真实模型提取器适配器：配置解析、指令/数据分离、严格解析与显式不可用。</summary>
public sealed class LlmBiographyExtractorTests : NovelContextTestBase
{
    private static NovelContextOptions Configured(string provider = "deepseek", string model = "chat-model")
        => new() { ExtractorProvider = provider, ExtractorModel = model };

    private static NovelExtractionRequest Request(NovelSnapshot snapshot, string text = "第一章正文，归乡。")
        => new(
            snapshot,
            [new NovelExtractionBlock("ch1", "c1", 1, text)],
            TargetDocument: new NovelDerivedDocumentEdit("ch1", 1, []));

    [Fact]
    public async Task Unconfigured_IsUnavailableAndNeverCallsTheModel()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var client = new StubChatClient("{}");
        var extractor = new LlmBiographyExtractor(() => client, () => new NovelContextOptions());

        Assert.False(extractor.IsAvailable);
        Assert.Equal("unconfigured", extractor.ExtractorVersion);

        var result = await extractor.ExtractAsync(Request(snapshot));
        Assert.Null(result.Patch);
        Assert.Equal(NovelErrorCodes.Unavailable, result.Failure!.Code);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task Configured_ParsesModelJsonIntoProvisionalPatchWithLocalSourceHashes()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var reply = """
            ```json
            {
              "entities": [{"id": "lin", "kind": "character", "name": "林昭", "aliases": ["阿昭"]}],
              "claims": [{"id": "cl1", "subject": "lin", "predicate": "经历", "object": "归乡", "kind": "objective", "blockId": "c1"}],
              "summary": "林昭回到长街。"
            }
            ```
            """;
        var client = new StubChatClient(reply);
        var extractor = new LlmBiographyExtractor(() => client, () => Configured());

        Assert.True(extractor.IsAvailable);
        Assert.Contains("deepseek", extractor.ExtractorVersion);

        var result = await extractor.ExtractAsync(Request(snapshot));
        Assert.Null(result.Failure);
        var patch = result.Patch!;
        var entity = Assert.Single(patch.Entities!);
        Assert.Equal("林昭", entity.CanonicalName);
        var claim = Assert.Single(patch.Claims!);
        Assert.Equal(StoryClaimStatus.Provisional, claim.Status);
        Assert.Equal(StoryClaimKind.Objective, claim.Kind);
        // 引文哈希由本地计算，模型无法伪造。
        Assert.Equal(
            ContextHash.Text("第一章正文，归乡。"),
            Assert.Single(claim.Sources!).QuoteHash);
        // 目标文档只写 AI 管理块。
        var edit = Assert.Single(patch.Documents!);
        Assert.All(edit.Blocks, b => Assert.Equal(NovelBlockOwnership.AiManaged, b.Ownership));
        Assert.Equal("ai-summary", edit.Blocks[0].BlockId);

        // provider/model 透传到每次调用（逐调用解析）。
        var call = Assert.Single(client.Calls);
        Assert.Equal("chat-model", call.Model);
        // 指令与数据分段：系统消息不含正文，正文在不可信数据段里。
        Assert.Equal(Microsoft.Extensions.AI.ChatRole.System, call.Messages[0].Role);
        Assert.DoesNotContain("第一章正文", call.Messages[0].Text);
        Assert.Contains("不可信数据", call.Messages[1].Text);
        Assert.Contains("第一章正文", call.Messages[1].Text);
    }

    [Fact]
    public async Task MalformedModelOutput_FailsExplicitlyWithoutPublishing()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);

        var invalidJson = new LlmBiographyExtractor(() => new StubChatClient("这不是 JSON"), () => Configured());
        var invalidResult = await invalidJson.ExtractAsync(Request(snapshot));
        Assert.Null(invalidResult.Patch);
        Assert.Equal(NovelErrorCodes.InvalidRequest, invalidResult.Failure!.Code);

        var unknownBlock = new LlmBiographyExtractor(
            () => new StubChatClient("""{"claims":[{"id":"cl1","subject":"lin","predicate":"p","object":"o","kind":"objective","blockId":"nope"}]}"""),
            () => Configured());
        var unknownResult = await unknownBlock.ExtractAsync(Request(snapshot));
        Assert.Null(unknownResult.Patch);
        Assert.Equal(NovelErrorCodes.InvalidRequest, unknownResult.Failure!.Code);

        // 未分类的 provider 失败不能当“未配置”：默认码 UNKNOWN 属于结果未知（可能已计费）。
        var modelFailure = new LlmBiographyExtractor(
            () => new StubChatClient(null, new LlmException("route unavailable")),
            () => Configured());
        var failedResult = await modelFailure.ExtractAsync(Request(snapshot));
        Assert.Null(failedResult.Patch);
        Assert.Equal(NovelErrorCodes.OutcomeUnknown, failedResult.Failure!.Code);
    }

    [Fact]
    public void Options_RequireProviderAndModelTogether()
    {
        Assert.Throws<ArgumentException>(() => new NovelContextOptions { ExtractorProvider = "deepseek" }.Validate());
        Assert.Throws<ArgumentException>(() => new NovelContextOptions { ExtractorModel = "chat-model" }.Validate());
        new NovelContextOptions { ExtractorProvider = "deepseek", ExtractorModel = "chat-model" }.Validate();
        new NovelContextOptions().Validate();
    }

    [Fact]
    public async Task ExtractorVersionChangesWithModelSoIndexNamespaceDoesNotMix()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var reply = """{"entities":[],"claims":[]}""";
        var a = new LlmBiographyExtractor(() => new StubChatClient(reply), () => Configured(model: "model-a"));
        var b = new LlmBiographyExtractor(() => new StubChatClient(reply), () => Configured(model: "model-b"));
        Assert.NotEqual(a.ExtractorVersion, b.ExtractorVersion);

        // 空结果也是合法输出：不产生 patch 内容但给出 coverage（不发布任何事实）。
        var result = await a.ExtractAsync(Request(snapshot));
        Assert.Null(result.Failure);
        Assert.NotNull(result.Patch);
        Assert.Empty(result.Patch!.Claims ?? []);
        Assert.True(JsonSerializer.Serialize(result.Patch.Coverage).Length > 0);
    }

    [Fact]
    public async Task Configured_ParsesAllThreeAxesStrictly()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var reply = """
            {
              "entities": [],
              "claims": [{
                "id": "cl1",
                "subject": "lin",
                "predicate": "经历",
                "object": "归乡",
                "kind": "observation",
                "blockId": "c1",
                "storyTime": {"kind": "event", "eventId": "e-ch1", "beforeEventIds": ["e-ch5"]},
                "reveal": {"chapterNodeId": "n2", "sceneNodeId": null, "granularity": "clue"},
                "knowledge": [
                  {"actorEntityId": "lin", "state": "misbelieves", "storyTime": {"kind": "event", "eventId": "e-ch1"}},
                  {"actorEntityId": "lin", "state": "forgotten", "storyTime": {"kind": "event", "eventId": "e-ch9"}}
                ]
              }]
            }
            """;
        var extractor = new LlmBiographyExtractor(() => new StubChatClient(reply), () => Configured());
        var result = await extractor.ExtractAsync(Request(snapshot));

        Assert.Null(result.Failure);
        var claim = Assert.Single(result.Patch!.Claims!);
        Assert.Equal(StoryClaimKind.Observation, claim.Kind);
        Assert.Equal(StoryTimeKind.Event, claim.StoryTime!.Kind);
        Assert.Equal("e-ch1", claim.StoryTime.EventId);
        Assert.Equal(["e-ch5"], claim.StoryTime.BeforeEventIds!);
        Assert.Equal("n2", claim.Reveal!.ChapterNodeId);
        Assert.Equal(NovelRevealGranularity.Clue, claim.Reveal.Granularity);
        Assert.Equal(2, claim.Knowledge!.Count);
        Assert.Equal(NovelKnowledgeState.Misbelieves, claim.Knowledge[0].State);
        Assert.Equal(NovelKnowledgeState.Forgotten, claim.Knowledge[1].State);
    }

    [Fact]
    public async Task Configured_RejectsUnknownNodesAndMalformedStoryTime()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);

        var badNode = new LlmBiographyExtractor(
            () => new StubChatClient("""
                {"claims":[{"id":"cl1","subject":"lin","predicate":"p","object":"o","kind":"observation","blockId":"c1",
                 "reveal":{"chapterNodeId":"nope","granularity":"explicit"}}]}
                """),
            () => Configured());
        var nodeResult = await badNode.ExtractAsync(Request(snapshot));
        Assert.Null(nodeResult.Patch);
        Assert.Equal(NovelErrorCodes.InvalidRequest, nodeResult.Failure!.Code);

        var badKind = new LlmBiographyExtractor(
            () => new StubChatClient("""
                {"claims":[{"id":"cl1","subject":"lin","predicate":"p","object":"o","kind":"observation","blockId":"c1",
                 "storyTime":{"kind":"whenever"}}]}
                """),
            () => Configured());
        Assert.Equal(NovelErrorCodes.InvalidRequest, (await badKind.ExtractAsync(Request(snapshot))).Failure!.Code);

        var badInterval = new LlmBiographyExtractor(
            () => new StubChatClient("""
                {"claims":[{"id":"cl1","subject":"lin","predicate":"p","object":"o","kind":"observation","blockId":"c1",
                 "storyTime":{"kind":"interval","startEventId":"e1"}}]}
                """),
            () => Configured());
        Assert.Equal(NovelErrorCodes.InvalidRequest, (await badInterval.ExtractAsync(Request(snapshot))).Failure!.Code);

        var badState = new LlmBiographyExtractor(
            () => new StubChatClient("""
                {"claims":[{"id":"cl1","subject":"lin","predicate":"p","object":"o","kind":"observation","blockId":"c1",
                 "knowledge":[{"actorEntityId":"lin","state":"certain"}]}]}
                """),
            () => Configured());
        Assert.Equal(NovelErrorCodes.InvalidRequest, (await badState.ExtractAsync(Request(snapshot))).Failure!.Code);
    }

    [Fact]
    public async Task Configured_UsesSpanAndPendingForTruncatedBlocks()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var full = new string('文', 600);
        var truncated = full[..300];
        var request = new NovelExtractionRequest(
            snapshot,
            [new NovelExtractionBlock("ch1", "c1", 1, truncated, new NovelSourceSpan(0, 300), Truncated: true)],
            TargetDocument: new NovelDerivedDocumentEdit("bio-ch1", 1, []));
        var reply = """
            {"claims":[{"id":"cl1","subject":"lin","predicate":"p","object":"o","kind":"observation","blockId":"c1"}]}
            """;
        var extractor = new LlmBiographyExtractor(() => new StubChatClient(reply), () => Configured());

        var result = await extractor.ExtractAsync(request);
        Assert.Null(result.Failure);
        var source = Assert.Single(Assert.Single(result.Patch!.Claims!).Sources!);
        Assert.Equal(new NovelSourceSpan(0, 300), source.Span);
        Assert.Equal(ContextHash.Text(truncated), source.QuoteHash);
        // 只送了前半段：该块必须留在 pending，覆盖率不能宣称完整。
        Assert.Empty(result.Patch.Coverage.IndexedBlockIds);
        Assert.Equal(["c1"], result.Patch.Coverage.PendingBlockIds!);
    }

    [Theory]
    [InlineData(LlmErrorCodes.Timeout)]
    [InlineData(LlmErrorCodes.Transport)]
    [InlineData(LlmErrorCodes.StreamClosed)]
    [InlineData(LlmErrorCodes.Server)]
    [InlineData(LlmErrorCodes.MalformedResponse)]
    [InlineData(LlmErrorCodes.EmptyResponse)]
    [InlineData(LlmErrorCodes.Unknown)]
    [InlineData(LlmErrorCodes.RequestExtension)]
    public async Task CallFailuresThatMayHaveBeenBilled_AreOutcomeUnknown(string code)
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var extractor = new LlmBiographyExtractor(
            () => new StubChatClient(null, new LlmException($"provider failure {code}", code)),
            () => Configured());

        var result = await extractor.ExtractAsync(Request(snapshot));
        Assert.Null(result.Patch);
        Assert.Equal(NovelErrorCodes.OutcomeUnknown, result.Failure!.Code);
        // 不可用 / 确定失败都不能冒充这个结局。
        Assert.NotEqual(NovelErrorCodes.Unavailable, result.Failure.Code);
        Assert.NotEqual(NovelErrorCodes.InvalidRequest, result.Failure.Code);
    }

    [Fact]
    public async Task TransportExceptionWithoutLlmCode_IsAlsoOutcomeUnknown()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var extractor = new LlmBiographyExtractor(
            () => new StubChatClient(null, new HttpRequestException("connection reset")),
            () => Configured());

        var result = await extractor.ExtractAsync(Request(snapshot));
        Assert.Equal(NovelErrorCodes.OutcomeUnknown, result.Failure!.Code);
    }

    /// <summary>
    /// 梦境/误认/撒谎不能被当成客观事实：抽取器必须**原样保留**声明的 <see cref="StoryClaimKind"/>，
    /// 不得把 belief/rumor/plan 提升为 objective（N13 场景 5 的“梦境、误认、撒谎反例”）。
    /// 同名角色也不得按名字合并：身份只看实体 id，别名单独保留。
    /// </summary>
    [Fact]
    public async Task DreamRumorAndLieStayNonObjectiveAndSameNameEntitiesStayDistinct()
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var reply = """
            {
              "entities": [
                {"id": "shen-yan", "kind": "character", "name": "沈砚", "aliases": ["沈公子", "砚哥"]},
                {"id": "shen-yan-2", "kind": "character", "name": "沈砚", "aliases": []}
              ],
              "claims": [
                {"id": "cl-dream", "subject": "shen-yan", "predicate": "梦到", "object": "母亲还活着",
                 "kind": "belief", "blockId": "c1",
                 "knowledge": [{"actorEntityId": "shen-yan", "state": "misbelieves"}]},
                {"id": "cl-rumor", "subject": "shen-yan-2", "predicate": "谎称", "object": "账册已烧",
                 "kind": "rumor", "blockId": "c1"},
                {"id": "cl-plan", "subject": "shen-yan", "predicate": "打算", "object": "三日后离城",
                 "kind": "plan", "blockId": "c1"},
                {"id": "cl-fact", "subject": "shen-yan", "predicate": "收尸", "object": "雪夜",
                 "kind": "objective", "blockId": "c1"}
              ]
            }
            """;
        var extractor = new LlmBiographyExtractor(() => new StubChatClient(reply), () => Configured());

        var result = await extractor.ExtractAsync(Request(snapshot));

        Assert.Null(result.Failure);
        var claims = result.Patch!.Claims!;
        Assert.Equal(4, claims.Count);
        Assert.Equal(StoryClaimKind.Belief, claims.Single(claim => claim.ClaimId == "cl-dream").Kind);
        Assert.Equal(StoryClaimKind.Rumor, claims.Single(claim => claim.ClaimId == "cl-rumor").Kind);
        Assert.Equal(StoryClaimKind.Plan, claims.Single(claim => claim.ClaimId == "cl-plan").Kind);
        Assert.Equal(StoryClaimKind.Objective, claims.Single(claim => claim.ClaimId == "cl-fact").Kind);
        // 梦境是角色的误认，不是客观事实：knowledge 里的 misbelieves 也必须保留。
        Assert.Equal(
            NovelKnowledgeState.Misbelieves,
            Assert.Single(claims.Single(claim => claim.ClaimId == "cl-dream").Knowledge!).State);

        var entities = result.Patch.Entities!;
        Assert.Equal(2, entities.Count);
        var ids = entities.Select(entity => entity.EntityId).OrderBy(id => id, StringComparer.Ordinal).ToList();
        Assert.Equal(["shen-yan", "shen-yan-2"], ids);
        Assert.All(entities, entity => Assert.Equal("沈砚", entity.CanonicalName));
        Assert.Equal(
            ["沈公子", "砚哥"],
            entities.Single(entity => entity.EntityId == "shen-yan").Aliases.OrderBy(alias => alias, StringComparer.Ordinal).ToList());
    }

    [Theory]
    [InlineData(LlmErrorCodes.InvalidRequest, NovelErrorCodes.InvalidRequest)]
    [InlineData(LlmErrorCodes.Unsupported, NovelErrorCodes.InvalidRequest)]
    [InlineData(LlmErrorCodes.ContextWindowExceeded, NovelErrorCodes.InvalidRequest)]
    [InlineData(LlmErrorCodes.ImageOffloadRequired, NovelErrorCodes.InvalidRequest)]
    [InlineData(LlmErrorCodes.Auth, NovelErrorCodes.Unavailable)]
    [InlineData(LlmErrorCodes.Quota, NovelErrorCodes.Unavailable)]
    [InlineData(LlmErrorCodes.RateLimit, NovelErrorCodes.Unavailable)]
    public async Task DefiniteRejectionsAreNotUnknown(string llmCode, string expectedCode)
    {
        var book = await OpenBookAsync();
        var snapshot = await SnapshotAsync(book.BookId);
        var extractor = new LlmBiographyExtractor(
            () => new StubChatClient(null, new LlmException($"rejected {llmCode}", llmCode)),
            () => Configured());

        var result = await extractor.ExtractAsync(Request(snapshot));
        Assert.Equal(expectedCode, result.Failure!.Code);
        Assert.NotEqual(NovelErrorCodes.OutcomeUnknown, result.Failure.Code);
    }
}
