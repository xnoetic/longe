using Longe.Novel.Core;
using LongePlugins.NovelCore;

namespace Longe.Novel.Core.Tests;

/// <summary>
/// N03 规范字段 schema：按种类的规范键表（全部可空）、只拒明确错误的校验器，
/// 以及带版本、幂等且单调的档案记录迁移。
/// </summary>
public sealed class NovelArchiveSchemaTests : NovelStoreTestBase
{
    [Fact]
    public void Schema_DeclaresCanonicalFieldsPerKind()
    {
        Assert.Equal(
            new[] { "经历", "动机", "声音", "弧线" },
            NovelArchiveSchema.Fields(StoryEntityKind.Character).Select(f => f.Predicate));
        Assert.Equal(
            new[] { "条件", "例外", "代价" },
            NovelArchiveSchema.Fields(StoryEntityKind.WorldRule).Select(f => f.Predicate));
        Assert.Equal(
            new[] { "归属", "状态" },
            NovelArchiveSchema.Fields(StoryEntityKind.Item).Select(f => f.Predicate));
        Assert.Equal(
            new[] { "边界" },
            NovelArchiveSchema.Fields(StoryEntityKind.Ability).Select(f => f.Predicate));

        // 地点/组织/概念/自定义没有规范字段：没有规范字段不等于不能建档。
        foreach (var kind in new[]
                 {
                     StoryEntityKind.Location,
                     StoryEntityKind.Organization,
                     StoryEntityKind.Concept,
                     StoryEntityKind.Custom,
                     (StoryEntityKind)99,
                 })
        {
            Assert.Empty(NovelArchiveSchema.Fields(kind));
        }

        // 基数只是录入提示：两值都存在，且规范键跨种类去向可判定。
        Assert.Equal(StoryFieldCardinality.Many, Single("经历").Cardinality);
        Assert.Equal(StoryFieldCardinality.Single, Single("动机").Cardinality);
        Assert.Equal(new[] { StoryEntityKind.Item }, NovelArchiveSchema.KindsFor("归属"));
        Assert.Empty(NovelArchiveSchema.KindsFor("口音"));
        Assert.True(NovelArchiveSchema.IsCanonicalPredicate("边界"));
        Assert.False(NovelArchiveSchema.IsCanonicalPredicate("口音"));
        Assert.Equal("归属", NovelArchiveSchema.LabelFor("归属"));
        Assert.Null(NovelArchiveSchema.LabelFor("口音"));
        Assert.Equal(NovelArchiveSchema.CurrentVersion, NovelArchiveSchema.CurrentVersion);
        Assert.True(NovelArchiveSchema.CurrentVersion > NovelArchiveSchema.Unversioned);

        static StoryFieldDefinition Single(string predicate)
            => NovelArchiveSchema.Fields(StoryEntityKind.Character)
                .Concat(NovelArchiveSchema.Fields(StoryEntityKind.Item))
                .Single(f => f.Predicate == predicate);
    }

    [Fact]
    public async Task CharacterCanonicalFields_RoundTrip()
    {
        var (book, chapter, snapshot) = await SetupAsync("canon");
        await Store.UpsertEntityAsync(
            book.BookId,
            "main",
            new StoryEntity("shen", StoryEntityKind.Character, "沈砚", ["小七"]),
            expectedRevision: 0,
            requestId: "entity-shen",
            Scope,
            Author);

        var claims = new[]
        {
            Claim("shen-history-1", "shen", "经历", "幼年在长街走失"),
            Claim("shen-history-2", "shen", "经历", "十年后回到巡夜司"),
            Claim("shen-motive", "shen", "动机", "查清父亲死因"),
            Claim("shen-voice", "shen", "声音", "话少，句尾常带反问"),
            Claim("shen-arc", "shen", "弧线", "从独行到肯托付同伴"),
        };
        var status = await Store.PublishDerivedAsync(
            DerivedPatch(snapshot, chapter, "fp-canon", claims),
            "d-canon",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, status.Status);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var stored = await Store.QueryClaimsAsync(new StoryClaimQuery(current, EntityId: "shen"), Scope, Author);
        Assert.Equal(5, stored.Claims.Count);
        Assert.Equal(2, stored.Claims.Count(c => c.Predicate == "经历"));
        Assert.Contains(stored.Claims, c => c.Predicate == "动机" && c.ObjectText == "查清父亲死因");
        Assert.All(stored.Claims, c => Assert.Equal(NovelArchiveSchema.CurrentVersion, c.SchemaVersion));

        var entity = (await Store.GetEntityAsync(book.BookId, "main", "shen", Scope, Author))!;
        Assert.Equal(NovelArchiveSchema.CurrentVersion, entity.SchemaVersion);

        // 再读一遍（走重放路径）也必须拿到已迁移版本与原语义。
        await using var reopened = NewStore();
        reopened.Startup();
        var replayedSnapshot = (await reopened.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var replayed = await reopened.QueryClaimsAsync(
            new StoryClaimQuery(replayedSnapshot, EntityId: "shen"),
            Scope,
            Author);
        Assert.Equal(5, replayed.Claims.Count);
        Assert.All(replayed.Claims, c => Assert.Equal(NovelArchiveSchema.CurrentVersion, c.SchemaVersion));
    }

    [Fact]
    public async Task WorldRuleItemAbilityFields_RoundTrip()
    {
        var (book, chapter, snapshot) = await SetupAsync("kinds");
        var entities = new[]
        {
            new StoryEntity("rule-night", StoryEntityKind.WorldRule, "宵禁后不得点灯", []),
            new StoryEntity("blade", StoryEntityKind.Item, "断水刀", ["旧刀"]),
            new StoryEntity("sight", StoryEntityKind.Ability, "夜视", []),
        };
        var claims = new[]
        {
            Claim("rule-cond", "rule-night", "条件", "入夜后巡夜司敲更三下"),
            Claim("rule-exc", "rule-night", "例外", "丧仪之家可点一盏"),
            Claim("rule-cost", "rule-night", "代价", "违者逐出长街"),
            Claim("blade-owner", "blade", "归属", "沈砚"),
            Claim("blade-state", "blade", "状态", "刀身有豁口"),
            Claim("sight-edge", "sight", "边界", "只看得到轮廓，看不到颜色"),
        };
        var status = await Store.PublishDerivedAsync(
            DerivedPatch(snapshot, chapter, "fp-kinds", claims) with { Entities = entities },
            "d-kinds",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, status.Status);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        foreach (var (entityId, expected) in new[]
                 {
                     ("rule-night", new[] { "条件", "例外", "代价" }),
                     ("blade", new[] { "归属", "状态" }),
                     ("sight", new[] { "边界" }),
                 })
        {
            var stored = await Store.QueryClaimsAsync(new StoryClaimQuery(current, EntityId: entityId), Scope, Author);
            Assert.Equal(
                expected.OrderBy(p => p, StringComparer.Ordinal),
                stored.Claims.Select(c => c.Predicate).OrderBy(p => p, StringComparer.Ordinal));
        }

        Assert.Equal(StoryEntityKind.Item, (await Store.GetEntityAsync(book.BookId, "main", "blade", Scope, Author))!.Kind);
    }

    [Fact]
    public async Task CanonicalFields_MayAllBeEmpty()
    {
        var (book, chapter, snapshot) = await SetupAsync("empty");
        var entities = new[]
        {
            new StoryEntity("shen", StoryEntityKind.Character, "沈砚", []),
            new StoryEntity("street", StoryEntityKind.Location, "长街", []),
            new StoryEntity("watch", StoryEntityKind.Organization, "巡夜司", []),
            new StoryEntity("night", StoryEntityKind.Concept, "宵禁", []),
            new StoryEntity("custom-1", StoryEntityKind.Custom, "旧信", []),
        };
        var status = await Store.PublishDerivedAsync(
            DerivedPatch(snapshot, chapter, "fp-empty", null) with { Entities = entities },
            "d-empty",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, status.Status);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        foreach (var entity in entities)
        {
            var stored = await Store.GetEntityAsync(book.BookId, "main", entity.EntityId, Scope, Author);
            Assert.NotNull(stored);
            Assert.Equal(entity.CanonicalName, stored!.CanonicalName);
            var claims = await Store.QueryClaimsAsync(new StoryClaimQuery(current, EntityId: entity.EntityId), Scope, Author);
            Assert.Empty(claims.Claims);
        }
    }

    [Fact]
    public async Task FreeFormPredicates_RemainLegal()
    {
        var (book, chapter, snapshot) = await SetupAsync("free");
        var entities = new[]
        {
            new StoryEntity("shen", StoryEntityKind.Character, "沈砚", []),
            new StoryEntity("custom-1", StoryEntityKind.Custom, "旧信", []),
        };
        var claims = new[]
        {
            Claim("free-accent", "shen", "口音", "带江北腔"),
            Claim("free-verb", "shen", "口头禅", "「先说结论」"),
            Claim("free-custom", "custom-1", "纸张", "受潮发黄"),
        };
        var status = await Store.PublishDerivedAsync(
            DerivedPatch(snapshot, chapter, "fp-free", claims) with { Entities = entities },
            "d-free",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, status.Status);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var stored = await Store.QueryClaimsAsync(new StoryClaimQuery(current), Scope, Author);
        Assert.Equal(3, stored.Claims.Count);
        Assert.Contains(stored.Claims, c => c.Predicate == "口音");
    }

    [Fact]
    public async Task CanonicalKey_OnUnknownSubject_IsAccepted()
    {
        // 派生只提供带来源的证据：主体尚未建档时无法判定种类，未知不是错误。
        var (book, chapter, snapshot) = await SetupAsync("unknown-subject");
        var status = await Store.PublishDerivedAsync(
            DerivedPatch(snapshot, chapter, "fp-unknown", [Claim("ghost-edge", "ghost", "边界", "只在镜中可见")]),
            "d-unknown",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, status.Status);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var stored = await Store.QueryClaimsAsync(new StoryClaimQuery(current, EntityId: "ghost"), Scope, Author);
        Assert.Equal("边界", Assert.Single(stored.Claims).Predicate);
    }

    [Fact]
    public async Task CanonicalKeyOfAnotherKind_StaysPersistable()
    {
        // 第二批判定不能因为「边界」登记在能力上就拒收道具的断言：整批照常落盘。
        var (book, chapter, snapshot) = await SetupAsync("other-kind");
        var accepted = await Store.PublishDerivedAsync(
            DerivedPatch(snapshot, chapter, "fp-other-1", [Claim("blade-owner", "blade", "归属", "沈砚")])
                with
            { Entities = [new StoryEntity("blade", StoryEntityKind.Item, "断水刀", [])] },
            "d-other-1",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, accepted.Status);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var second = await Store.PublishDerivedAsync(
            DerivedPatch(current, chapter, "fp-other-2", [Claim("blade-edge", "blade", "边界", "斩断水面")]),
            "d-other-2",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, second.Status);

        var after = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var claims = await Store.QueryClaimsAsync(new StoryClaimQuery(after, EntityId: "blade"), Scope, Author);
        Assert.Equal(
            ["归属", "边界"],
            claims.Claims.Select(c => c.Predicate).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Migration_IsIdempotentAndVersionMonotone()
    {
        var unversionedEntity = new StoryEntity("shen", StoryEntityKind.Character, "沈砚", ["小七"]);
        var migratedEntity = NovelArchiveSchema.Migrate(unversionedEntity);
        Assert.Equal(NovelArchiveSchema.Unversioned, unversionedEntity.SchemaVersion);
        Assert.Equal(NovelArchiveSchema.CurrentVersion, migratedEntity.SchemaVersion);
        Assert.Equal(migratedEntity, NovelArchiveSchema.Migrate(migratedEntity));
        Assert.Equal(unversionedEntity with { SchemaVersion = NovelArchiveSchema.CurrentVersion }, migratedEntity);
        Assert.True(NovelArchiveSchema.Migrate(migratedEntity).SchemaVersion >= unversionedEntity.SchemaVersion);

        var unversionedClaim = new StoryClaim("c-1", "shen", "经历", "幼年走失");
        var migratedClaim = NovelArchiveSchema.Migrate(unversionedClaim);
        Assert.Equal(NovelArchiveSchema.CurrentVersion, migratedClaim.SchemaVersion);
        Assert.Equal(migratedClaim, NovelArchiveSchema.Migrate(migratedClaim));
        Assert.Equal("幼年走失", migratedClaim.ObjectText);
    }

    [Fact]
    public void UnknownHigherVersion_FailsClosed()
    {
        var future = NovelArchiveSchema.CurrentVersion + 1;
        var entityFailure = Assert.Throws<NovelException>(() =>
            NovelArchiveSchema.Migrate(new StoryEntity("shen", StoryEntityKind.Character, "沈砚", [], SchemaVersion: future)));
        Assert.Equal(NovelErrorCodes.UnsupportedFormat, entityFailure.Failure.Code);

        var claimFailure = Assert.Throws<NovelException>(() =>
            NovelArchiveSchema.Migrate(new StoryClaim("c-1", "shen", "经历", "事实", SchemaVersion: future)));
        Assert.Equal(NovelErrorCodes.UnsupportedFormat, claimFailure.Failure.Code);

        var negative = Assert.Throws<NovelException>(() =>
            NovelArchiveSchema.Migrate(new StoryEntity("shen", StoryEntityKind.Character, "沈砚", [], SchemaVersion: -1)));
        Assert.Equal(NovelErrorCodes.UnsupportedFormat, negative.Failure.Code);

        // 写路径同样 fail closed，且不落盘。
        Assert.Throws<NovelException>(() =>
            NovelArchiveSchema.Validate(new StoryEntity("shen", StoryEntityKind.Character, "沈砚", [], SchemaVersion: future)));
    }

    [Fact]
    public void EntityShape_IsValidatedInCore()
    {
        var blank = Assert.Throws<NovelException>(() =>
            NovelArchiveSchema.Validate(new StoryEntity("shen", StoryEntityKind.Character, "  ", [])));
        Assert.Equal(NovelErrorCodes.InvalidRequest, blank.Failure.Code);

        var unknownKind = Assert.Throws<NovelException>(() =>
            NovelArchiveSchema.Validate(new StoryEntity("shen", (StoryEntityKind)99, "沈砚", [])));
        Assert.Equal(NovelErrorCodes.InvalidRequest, unknownKind.Failure.Code);

        var blankAlias = Assert.Throws<NovelException>(() =>
            NovelArchiveSchema.Validate(new StoryEntity("shen", StoryEntityKind.Character, "沈砚", [" "])));
        Assert.Equal(NovelErrorCodes.InvalidRequest, blankAlias.Failure.Code);

        var blankPredicate = Assert.Throws<NovelException>(() =>
            NovelArchiveSchema.Validate(new StoryClaim("c-1", "shen", " ", "事实")));
        Assert.Equal(NovelErrorCodes.InvalidRequest, blankPredicate.Failure.Code);

        var blankObject = Assert.Throws<NovelException>(() =>
            NovelArchiveSchema.Validate(new StoryClaim("c-1", "shen", "经历", " ")));
        Assert.Equal(NovelErrorCodes.InvalidRequest, blankObject.Failure.Code);
    }

    [Fact]
    public void CanonicalKey_IsAcceptedOnEveryKind()
    {
        // 规范键只是录入/展示口径，不是拒绝依据：「沈砚 状态 重伤」「某能力 代价 折寿」
        // 这类正常断言不因为用词登记在别的种类上就被拒。
        foreach (var predicate in new[] { "状态", "归属", "代价", "边界", "条件", "例外", "经历" })
        {
            NovelArchiveSchema.Validate(new StoryClaim("c-1", "shen", predicate, "事实"));
        }

        // 字段表本身不变：归属仍登记在道具上（供 UI 与文档使用），口音仍是自定义谓词。
        Assert.Equal(new[] { StoryEntityKind.Item }, NovelArchiveSchema.KindsFor("归属"));
        Assert.Empty(NovelArchiveSchema.KindsFor("口音"));
    }

    [Fact]
    public async Task UnversionedJournalRecord_MigratesOnRead()
    {
        var (book, chapter, snapshot) = await SetupAsync("legacy");
        await Store.UpsertEntityAsync(
            book.BookId,
            "main",
            new StoryEntity("shen", StoryEntityKind.Character, "沈砚", []),
            expectedRevision: 0,
            requestId: "entity-shen",
            Scope,
            Author);
        Assert.Equal(
            NovelCommitStatus.Committed,
            (await Store.PublishDerivedAsync(
                DerivedPatch(snapshot, chapter, "fp-legacy", [Claim("shen-history", "shen", "经历", "幼年走失")]),
                "d-legacy",
                Scope,
                TaskActor)).Status);

        // 模拟旧记录：把最后一行里的实体/断言版本改回 0（序列化时省略字段）。
        RewriteLastJournalRecord(record =>
        {
            record.Entities = [.. record.Entities.Select(e => e with { SchemaVersion = 0 })];
            record.Claims = [.. record.Claims.Select(c => c with { SchemaVersion = 0 })];
        });

        await using var reopened = NewStore();
        reopened.Startup();
        var current = (await reopened.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var claims = await reopened.QueryClaimsAsync(new StoryClaimQuery(current, EntityId: "shen"), Scope, Author);
        var claim = Assert.Single(claims.Claims);
        Assert.Equal("幼年走失", claim.ObjectText);
        Assert.Equal(NovelArchiveSchema.CurrentVersion, claim.SchemaVersion);
        var entity = (await reopened.GetEntityAsync(book.BookId, "main", "shen", Scope, Author))!;
        Assert.Equal(NovelArchiveSchema.CurrentVersion, entity.SchemaVersion);
    }

    [Fact]
    public async Task HigherVersionJournalRecord_FailsClosedOnRead()
    {
        var (book, chapter, snapshot) = await SetupAsync("future");
        Assert.Equal(
            NovelCommitStatus.Committed,
            (await Store.PublishDerivedAsync(
                DerivedPatch(snapshot, chapter, "fp-future", [Claim("shen-history", "shen", "经历", "幼年走失")]),
                "d-future",
                Scope,
                TaskActor)).Status);

        RewriteLastJournalRecord(record =>
            record.Claims = [.. record.Claims.Select(c => c with { SchemaVersion = NovelArchiveSchema.CurrentVersion + 1 })]);

        await using var reopened = NewStore();
        reopened.Startup();
        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await reopened.GetSnapshotAsync(book.BookId, "main", Scope, Author));
        Assert.Equal(NovelErrorCodes.UnsupportedFormat, failure.Failure.Code);
    }

    [Fact]
    public async Task RealisticGenre_BuildsCompleteArchiveWithoutAbilityOrWorldRule()
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                "open-realistic",
                "长街旧案",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [Block("c1", RealisticQuote, NovelBlockOwnership.Author)]),
                ]),
            Scope,
            Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;

        var status = await Store.PublishDerivedAsync(
            DerivedPatch(
                snapshot,
                chapter,
                "fp-realistic",
                [
                    Claim("shen-history", "shen", "经历", "在长街长大", RealisticQuote),
                    Claim("shen-motive", "shen", "动机", "查清父亲死因", RealisticQuote),
                    Claim("blade-owner", "blade", "归属", "沈砚", RealisticQuote),
                    Claim("blade-state", "blade", "状态", "刀鞘裂了", RealisticQuote),
                    Claim("shen-accent", "shen", "口音", "江北腔", RealisticQuote),
                ]) with
            {
                Entities =
                [
                    new StoryEntity("shen", StoryEntityKind.Character, "沈砚", ["小七"]),
                    new StoryEntity("lin", StoryEntityKind.Character, "林昭", []),
                    new StoryEntity("street", StoryEntityKind.Location, "长街", []),
                    new StoryEntity("watch", StoryEntityKind.Organization, "巡夜司", []),
                    new StoryEntity("blade", StoryEntityKind.Item, "断水刀", []),
                ],
            },
            "d-realistic",
            Scope,
            TaskActor);
        Assert.Equal(NovelCommitStatus.Committed, status.Status);

        var entities = await Store.ListEntitiesAsync(book.BookId, "main", Scope, Author);
        Assert.Equal(5, entities.Count);
        Assert.DoesNotContain(entities, e => e.Kind == StoryEntityKind.Ability);
        Assert.DoesNotContain(entities, e => e.Kind == StoryEntityKind.WorldRule);

        var current = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        var claims = await Store.QueryClaimsAsync(new StoryClaimQuery(current), Scope, Author);
        Assert.Equal(5, claims.Claims.Count);
        Assert.Contains(claims.Claims, c => c.Predicate == "归属");
        Assert.Contains(claims.Claims, c => c.Predicate == "口音");
    }

    private async Task<(NovelBookView Book, NovelDocumentRevision Chapter, NovelSnapshot Snapshot)> SetupAsync(string requestId)
    {
        var book = await Store.CreateBookAsync(
            new NovelCreateBookRequest(
                $"open-{requestId}",
                "雪落长街",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [Block("c1", "雪落长街的第一段", NovelBlockOwnership.Author)]),
                ]),
            Scope,
            Author);
        var chapter = (await Store.GetDocumentAsync(new NovelDocumentQuery(book.BookId, "main", "ch1"), Scope, Author))!;
        var snapshot = (await Store.GetSnapshotAsync(book.BookId, "main", Scope, Author))!;
        return (book, chapter, snapshot);
    }

    private const string RealisticQuote = "巡夜司的灯在雨里灭了";

    private static StoryClaim Claim(
        string claimId,
        string subjectId,
        string predicate,
        string objectText,
        string quote = "雪落长街的第一段")
        => new(
            claimId,
            subjectId,
            predicate,
            objectText,
            Kind: StoryClaimKind.Objective,
            Status: StoryClaimStatus.Provisional,
            Sources: [Source("ch1", "c1", 1, quote)]);

    /// <summary>重写 journal 最后一行（同步重算链哈希，确保修改后仍通过链校验）。</summary>
    private void RewriteLastJournalRecord(Action<JournalRecord> mutate)
    {
        var path = Directory.GetFiles(Root, "journal.jsonl", SearchOption.AllDirectories).Single();
        var lines = File.ReadAllLines(path);
        var record = NovelJson.Deserialize<JournalRecord>(lines[^1])!;
        mutate(record);
        record.Chain = string.Empty;
        record.Chain = NovelJson.HashText(record.PrevChain + "\u001f" + NovelJson.Serialize(record));
        lines[^1] = NovelJson.Serialize(record);
        File.WriteAllLines(path, lines);
    }
}
