using System.Text.Json;
using Longe.Novel.Core;
using Longe.Novel.Production;
using Longe.Novel.Production.Local;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// #1055 试写阻塞：模型输出**形状漂移**的信封宽容解析。
/// </summary>
/// <remarks>
/// <para>
/// 两份夹具是手写的合成样例，模仿早先一次真实试跑里同一份开书提示的两次原始输出形态
/// （截断的一份、完整的一份）：一次 <c>max_tokens</c> 截断且列表字段全是字符串，
/// 一次完整但 <c>firstThreeChapters</c> 是对象数组。严格解析两次都判“不可解析”，
/// 于是那次试跑里开书每次都会失败。
/// </para>
/// <para>
/// 这些用例钉住的是：宽容只放宽**字段形状**，不放宽“是不是 JSON”——截断仍然无效；
/// 良构输入的解析结果与写出字节都不变。
/// </para>
/// </remarks>
public sealed class NovelEnvelopeShapeTests
{
    private static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    [Fact]
    public void SampleOutputWithObjectArrayChapters_ParsesThreeUsableCandidates()
    {
        var envelopes = NovelEnvelopeJson.TryParseArray<ConceptEnvelope>(Fixture("concepts-object-chapters.txt"));

        Assert.NotNull(envelopes);
        Assert.Equal(3, envelopes.Count);
        foreach (var concept in envelopes)
        {
            Assert.False(string.IsNullOrWhiteSpace(concept.Title));
            Assert.False(string.IsNullOrWhiteSpace(concept.StoryPromise));
            Assert.False(string.IsNullOrWhiteSpace(concept.CoreConflict));

            // 每个候选的三章都是 3 条非空可读文本，且列表字段不是空的。
            Assert.Equal(3, concept.FirstThreeChapters.Count);
            Assert.All(concept.FirstThreeChapters, chapter => Assert.False(string.IsNullOrWhiteSpace(chapter)));
            Assert.NotEmpty(concept.MinimalWorldRules);
            Assert.NotEmpty(concept.LongTermRisks);
        }

        // 第一项的首章对象是 {"chapter":1,"title":"九级风","summary":…}：
        // 展平后必须同时含标题与摘要原文（不丢叶子值），且没有人读不了的 JSON 花括号/引号。
        var first = envelopes[0].FirstThreeChapters[0];
        Assert.Contains("九级风", first, StringComparison.Ordinal);
        Assert.Contains("百叶箱的门只关上一半", first, StringComparison.Ordinal);
        Assert.Contains("summary", first, StringComparison.Ordinal);
        Assert.DoesNotContain("{", first, StringComparison.Ordinal);
        Assert.DoesNotContain("\"", first, StringComparison.Ordinal);
    }

    [Fact]
    public void SampleTruncatedOutput_IsStillInvalid()
    {
        // 样例模仿 8192 上限时 thinking 吃掉大半预算、正文 JSON 在字符串中途被截断的输出：
        // 形状宽容绝不能把“截断”宽容成成功。
        var raw = Fixture("concepts-truncated.txt");
        Assert.Null(NovelEnvelopeJson.TryParseArray<ConceptEnvelope>(raw));
        Assert.Null(NovelEnvelopeJson.TryParse<ChapterDraftEnvelope>(raw));
        Assert.Null(NovelEnvelopeJson.TryParseArray<ConceptEnvelope>("这不是 JSON"));
    }

    [Fact]
    public void StringListField_AcceptsSingleStringBlankStringAndScalarElements()
    {
        Assert.Equal(
            ["世界规则一条"],
            NovelEnvelopeJson.TryParseArray<PlantedList>("""[{"rules":"世界规则一条"}]""")![0].Rules);

        // 空白串 = 没有内容 = 空列表（不伪造一个空条目）。
        Assert.Empty(NovelEnvelopeJson.TryParseArray<PlantedList>("""[{"rules":"  \n "}]""")![0].Rules);

        // 数组里的数字/布尔取字面文本；字符串原样保留（含空串，与放宽前一致）。
        Assert.Equal(
            ["甲", "42", "true", ""],
            NovelEnvelopeJson.TryParseArray<PlantedList>("""[{"rules":["甲",42,true,""]}]""")![0].Rules);

        // 单个数字也给一项，不丢。
        Assert.Equal(["7"], NovelEnvelopeJson.TryParseArray<PlantedList>("""[{"rules":7}]""")![0].Rules);
    }

    [Fact]
    public void StringField_AcceptsObjectAndArrayAndKeepsEveryLeaf()
    {
        var concept = NovelEnvelopeJson.TryParse<PlantedText>(
            """{"title":{"章":"第一章","场景":["雨夜",{"地点":"钟表铺"}]}}""");

        Assert.NotNull(concept);
        // 展平只由输入里的键与叶子值拼成：每个叶子值都在，顺序即出现顺序。
        foreach (var leaf in new[] { "章", "第一章", "场景", "雨夜", "地点", "钟表铺" })
        {
            Assert.Contains(leaf, concept.Title, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("{", concept.Title, StringComparison.Ordinal);
        Assert.Equal("12", NovelEnvelopeJson.TryParse<PlantedText>("""{"title":12}""")!.Title);
        Assert.Equal("false", NovelEnvelopeJson.TryParse<PlantedText>("""{"title":false}""")!.Title);
    }

    [Fact]
    public void Flatten_IsDeterministicAndUsesTheDocumentedSeparators()
    {
        var element = Parse("""{"a":["x",{"b":1}],"c":null}""");

        Assert.Equal("a：x、b：1；c：", NovelEnvelopeJson.Flatten(element));
        Assert.Equal(NovelEnvelopeJson.Flatten(element), NovelEnvelopeJson.Flatten(element));
        Assert.Equal("原文", NovelEnvelopeJson.Flatten(Parse("\"原文\"")));
        Assert.Equal(string.Empty, NovelEnvelopeJson.Flatten(Parse("[]")));
        Assert.Equal(string.Empty, NovelEnvelopeJson.Flatten(Parse("{}")));
    }

    [Fact]
    public void RootObjectWrapper_UnwrapsOnlyASingleArrayProperty()
    {
        var wrapped = NovelEnvelopeJson.TryParseArray<PlantedText>(
            """{"concepts":[{"title":"甲"},{"title":"乙"}]}""");

        Assert.NotNull(wrapped);
        Assert.Equal(["甲", "乙"], wrapped.Select(item => item.Title).ToArray());

        // 零个数组属性 / 多个数组属性：不猜哪一个才是列表，维持失败。
        Assert.Null(NovelEnvelopeJson.TryParseArray<PlantedText>("""{"concepts":{"title":"甲"}}"""));
        Assert.Null(NovelEnvelopeJson.TryParseArray<PlantedText>(
            """{"concepts":[{"title":"甲"}],"alternatives":[{"title":"乙"}]}"""));
        Assert.Null(NovelEnvelopeJson.TryParseArray<PlantedText>("""{"concepts":"甲"}"""));
    }

    [Fact]
    public void RootObjectWrapper_EmptyArrayStillParsesAsEmptyList()
    {
        var empty = NovelEnvelopeJson.TryParseArray<PlantedText>("""{"concepts":[]}""");

        Assert.NotNull(empty);
        Assert.Empty(empty);
    }

    [Fact]
    public void WellFormedInput_ParsesExactlyLikeStrictDeserialization()
    {
        var strict = JsonSerializer.Deserialize<List<ConceptEnvelope>>(
            ModelEnvelopes.Concepts(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var lenient = NovelEnvelopeJson.TryParseArray<ConceptEnvelope>(ModelEnvelopes.Concepts())!;

        Assert.Equal(strict.Count, lenient.Count);
        for (var index = 0; index < strict.Count; index++)
        {
            Assert.Equal(strict[index].Title, lenient[index].Title);
            Assert.Equal(strict[index].StoryPromise, lenient[index].StoryPromise);
            Assert.Equal(strict[index].MinimalWorldRules, lenient[index].MinimalWorldRules);
            Assert.Equal(strict[index].FirstThreeChapters, lenient[index].FirstThreeChapters);
            Assert.Equal(strict[index].LongTermRisks, lenient[index].LongTermRisks);
            Assert.Equal(strict[index].Rationale, lenient[index].Rationale);
        }

        var strictChapter = JsonSerializer.Deserialize<ChapterDraftEnvelope>(
            ModelEnvelopes.Chapter(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var lenientChapter = NovelEnvelopeJson.TryParse<ChapterDraftEnvelope>(ModelEnvelopes.Chapter())!;
        Assert.Equal(strictChapter.PlotChanges, lenientChapter.PlotChanges);
        Assert.Equal(strictChapter.CoverageGaps, lenientChapter.CoverageGaps);
    }

    [Fact]
    public void WellFormedInput_SerializesByteForByte()
    {
        // 写出字节与“标准 STJ Web 选项”完全一致：memo、指纹、幂等都不受影响。
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var chapter = NovelEnvelopeJson.TryParse<ChapterDraftEnvelope>(ModelEnvelopes.Chapter())!;
        Assert.Equal(JsonSerializer.Serialize(chapter, options), NovelEnvelopeJson.Serialize(chapter));

        var concept = NovelEnvelopeJson.TryParseArray<ConceptEnvelope>(ModelEnvelopes.Concepts())![0];
        Assert.Equal(JsonSerializer.Serialize(concept, options), NovelEnvelopeJson.Serialize(concept));
    }

    [Fact]
    public void CanonicalFingerprint_IgnoresFenceAndDoesNotChangeShapeHandling()
    {
        foreach (var raw in new[]
        {
            ModelEnvelopes.Concepts(),
            ModelEnvelopes.Chapter(),
            ModelEnvelopes.Variant(),
        })
        {
            var canonical = NovelEnvelopeJson.Canonicalize(raw);
            Assert.NotEmpty(canonical);
            Assert.DoesNotContain("\n", canonical, StringComparison.Ordinal);
            Assert.Equal(canonical, NovelEnvelopeJson.Canonicalize(canonical));
            Assert.Equal(canonical, NovelEnvelopeJson.Canonicalize($"```json\n{raw}\n```"));
        }
    }

    [Fact]
    public void ConceptPrompt_NamesEveryFieldType()
    {
        var prompt = NovelPlanningService.ConceptSystemPrompt(3);

        Assert.Contains("JSON", prompt, StringComparison.Ordinal);
        foreach (var field in new[]
        {
            "title", "storyPromise", "protagonist", "desireGap", "coreConflict",
            "sustainMechanism", "minimalWorldRules", "firstThreeChapters",
            "openingSample", "longTermRisks", "rationale",
        })
        {
            Assert.Contains(field, prompt, StringComparison.Ordinal);
        }

        // 列表字段必须写明“字符串数组”，尤其 firstThreeChapters（早先试跑的输出就在这里漂移）。
        Assert.Contains("minimalWorldRules/longTermRisks 是字符串数组", prompt, StringComparison.Ordinal);
        Assert.Contains("firstThreeChapters 是 3 个字符串的数组", prompt, StringComparison.Ordinal);

        // 排除项：概念文本里根本不要出现（否定句也不要写），排除项单独进创作契约。
        Assert.Contains(
            "作者排除的元素（brief.excluded）不要出现在 storyPromise、coreConflict、"
            + "sustainMechanism、minimalWorldRules 里，否定句也不要写；"
            + "排除项会单独写进创作契约。",
            prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ConceptPrompt_StatesRequestedCandidateCount()
    {
        // 候选数来自 ConceptGenerationOptions.Count（1–8，缺省 3）：提示必须跟着变，不能写死。
        Assert.Contains(
            "生成 5 个可比较的候选概念", NovelPlanningService.ConceptSystemPrompt(5), StringComparison.Ordinal);
        Assert.Contains(
            "生成 1 个可比较的候选概念", NovelPlanningService.ConceptSystemPrompt(1), StringComparison.Ordinal);
        Assert.Contains(
            "生成 3 个可比较的候选概念", NovelPlanningService.ConceptSystemPrompt(3), StringComparison.Ordinal);

        // 「前三章」是字段语义，与候选数无关：要几个候选都写 3 章。
        Assert.Contains(
            "firstThreeChapters 是 3 个字符串的数组",
            NovelPlanningService.ConceptSystemPrompt(5), StringComparison.Ordinal);
    }

    /// <summary>最小信封：只有一个字符串列表字段（单独验证列表字段的宽容读取）。</summary>
    internal sealed record PlantedList(IReadOnlyList<string> Rules);

    /// <summary>最小信封：只有一个字符串字段。</summary>
    internal sealed record PlantedText(string Title);
}

/// <summary>
/// 端到端：<see cref="NovelPlanningService.GenerateConceptsAsync"/> 用合成的模型输出样例驱动。
/// </summary>
/// <remarks>
/// 走真实 core 权威 + 确定性脚本模型（不产生任何付费调用）：同一份提示的两种输出形态，
/// 形状漂移的那次必须成功、截断的那次必须 422 并记录无效结果——不伪造成功。
/// </remarks>
public sealed class NovelEnvelopeShapeEndToEndTests : IAsyncLifetime
{
    private NovelCoreFixture _fixture = null!;
    private ScriptedGenerationModel _model = null!;

    private NovelCaller Caller => new(_fixture.Scope, _fixture.Author);

    public async Task InitializeAsync()
    {
        _fixture = await NovelCoreFixture.CreateAsync();
        _model = new ScriptedGenerationModel();
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private NovelPlanningService CreateService()
        => new(_fixture.Store, () => _model, () => NovelModelStatus.AvailableOn("test", "scripted"));

    private static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public async Task GenerateConcepts_SampleShapeDriftedOutput_Succeeds()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(Fixture("concepts-object-chapters.txt"));
        var service = CreateService();

        var result = await service.GenerateConceptsAsync(
            "concepts-sample-shape", Caller,
            new OpeningBrief("brief-1", book.BookId, "想写一个冬天的悬疑故事", ["悬疑"], []));

        Assert.Equal(3, result.Concepts.Count);
        Assert.All(result.Concepts, concept =>
        {
            Assert.False(string.IsNullOrWhiteSpace(concept.Title));
            Assert.Equal(3, concept.FirstThreeChapters.Count);
            Assert.NotEmpty(concept.MinimalWorldRules);
            Assert.NotEmpty(concept.LongTermRisks);
        });
        // 首章对象里的标题/摘要以可读文本进入候选（不是 JSON 字面量、不是空串）。
        Assert.Contains("九级风", result.Concepts[0].FirstThreeChapters[0], StringComparison.Ordinal);
        Assert.DoesNotContain("{", result.Concepts[0].FirstThreeChapters[0], StringComparison.Ordinal);
        // 提示必须写明字段类型（模型不会猜），且候选数与请求一致（缺省 3）。
        Assert.Equal(NovelPlanningService.ConceptSystemPrompt(3), _model.Calls[0].SystemPrompt);
    }

    [Fact]
    public async Task GenerateConcepts_RequestedCountReachesThePrompt()
    {
        // Count 是 1–8 的入参（缺省 3）：调用方要 5 个时候提示必须说 5，否则与用户载荷里的
        // options.count 自相矛盾，模型只能随机按其中一个回答。夹具只给 3 个信封：候选数是
        // 提示约束，不是解析上限，服务不因此报无效输出。
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(Fixture("concepts-object-chapters.txt"));
        var service = CreateService();

        var result = await service.GenerateConceptsAsync(
            "concepts-sample-count", Caller,
            new OpeningBrief("brief-count", book.BookId, "想写一个冬天的悬疑故事", ["悬疑"], []),
            new ConceptGenerationOptions(Count: 5));

        Assert.Contains(
            "生成 5 个可比较的候选概念", _model.Calls[0].SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("生成 3 个可比较", _model.Calls[0].SystemPrompt, StringComparison.Ordinal);
        Assert.Equal(3, result.Concepts.Count);
    }

    [Fact]
    public async Task GenerateConcepts_SampleTruncatedOutput_ReportsInvalidModelOutput()
    {
        var book = await _fixture.CreateEmptyBookAsync();
        _model.Reply(Fixture("concepts-truncated.txt")).Reply("不应该被第二次调用");
        var service = CreateService();

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.GenerateConceptsAsync(
                "concepts-sample-truncated", Caller,
                new OpeningBrief("brief-2", book.BookId, "想写一个冬天的悬疑故事", ["悬疑"], [])));

        Assert.Equal(NovelProductionErrorCodes.InvalidModelOutput, failure.Failure.Code);
        Assert.Single(_model.Calls);
    }
}
