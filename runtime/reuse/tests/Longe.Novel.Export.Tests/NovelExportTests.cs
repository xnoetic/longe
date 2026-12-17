using Longe.Novel.Core;
using Longe.Novel.Export;
using Longe.Novel.Export.Local;
using Longe.Novel.Production;
using Longe.Novel.Review;
using Longe.Novel.Review.Local;

namespace Longe.Novel.Export.Tests;

/// <summary>
/// N12（#1054）完本快照与成书导出：冻结快照不可混版、审定门、工作稿降级、
/// owner-only 原子发布、hash 复核、requestId 幂等与可验证下载 seam。
/// </summary>
public sealed class NovelExportTests : IAsyncLifetime
{
    private ExportFixture _fixture = null!;
    private NovelExportService _service = null!;
    private string _bookId = string.Empty;

    private NovelCaller Caller => _fixture.Caller;

    public async Task InitializeAsync()
    {
        _fixture = await ExportFixture.CreateAsync();
        _service = _fixture.CreateService();
        _bookId = await _fixture.SeedBookAsync();
    }

    public async Task DisposeAsync() => await _fixture.DisposeAsync();

    private async Task<string> SnapshotAsync(string requestId = "completion-1")
    {
        var snapshot = await _service.CreateSnapshotAsync(
            requestId, Caller, _bookId, "main", []);
        return snapshot.SnapshotId;
    }

    /// <summary>
    /// 写入「确实做过规则+语义+占位检查」的覆盖证据（新版 provider 形状，带 CheckedKinds 与基线依赖）。
    /// 旧版 provider 的记录没有 CheckedKinds，导出侧按未审处理——那样只能工作稿导出。
    /// </summary>
    private async Task AddCoveringReviewsAsync(string reportId = "review-covering")
        => await _fixture.AppendReviewReportAsync(
            _bookId, reportId, ["chapter-0001", "chapter-0002"], ReviewCheckKinds.Default);

    [Fact]
    public async Task Snapshot_FreezesStructureAndIsCurrentImmediatelyAfterCreation()
    {
        var snapshotId = await SnapshotAsync();

        var completion = await _service.GetSnapshotAsync(Caller, _bookId, "main", snapshotId);
        Assert.NotNull(completion);
        Assert.Equal(["chapter-0001", "chapter-0002"], completion!.OrderedChapterIds);
        Assert.False(string.IsNullOrEmpty(completion.ManifestHash));
        // 保存快照本身会推进分支 head，但工作稿没改 → 必须仍为 current。
        Assert.True(await _service.IsSnapshotCurrentAsync(Caller, _bookId, "main", snapshotId));
    }

    [Fact]
    public async Task Snapshot_AfterAuthorEditsAndReorders_KeepsOriginalTextAndOrder()
    {
        var snapshotId = await SnapshotAsync();

        // 冻结后改第二章正文 + 重排章节顺序。
        await _fixture.EditChapterAsync(_bookId, "chapter-0002", "改稿后的第二章。", "author-edit-2");
        await _fixture.ReorderChaptersAsync(
            _bookId, ("chapter-0002", "第二章"), ("chapter-0001", "第一章"));

        Assert.False(await _service.IsSnapshotCurrentAsync(Caller, _bookId, "main", snapshotId));

        var receipt = await _service.ExportAsync(
            Caller,
            new ExportRequest(
                "export-1", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));
        await using var artifact = await _service.OpenArtifactAsync(Caller, _bookId, "main", "export-1");
        Assert.NotNull(artifact);
        using var reader = new StreamReader(artifact!.Content);
        var text = await reader.ReadToEndAsync();

        Assert.Contains("第一具尸首不是活人送来的", text); // 原文来自冻结快照
        Assert.DoesNotContain("改稿后的第二章", text, StringComparison.Ordinal);
        Assert.True(
            text.IndexOf("第一章", StringComparison.Ordinal) <
            text.IndexOf("第二章", StringComparison.Ordinal));
        Assert.Equal(receipt.ContentHash, artifact.ContentHash);
        // 正文字符数口径 = 章节正文的非空白字符（不含标题、导出清单、章节标题行）。
        var bodyCharacters = new[] { "雪落长街，第一具尸首不是活人送来的。", "账册上的名字被人划掉。" }
            .Sum(body => body.Count(character => !char.IsWhiteSpace(character)));
        Assert.Equal(bodyCharacters, receipt.CharacterCount);
    }

    // ---- 以下为 M58 N12 验收补丁：Markdown 必须带目录（TXT 不带） ----

    [Fact]
    public async Task Export_MarkdownCarriesOrderedTableOfContents_AndTxtStaysBodyOnly()
    {
        var snapshotId = await SnapshotAsync();

        async Task<string> ReadAsync(string requestId, ExportFormat format)
        {
            await _service.ExportAsync(Caller, new ExportRequest(
                requestId, _bookId, "main", snapshotId, format,
                new ExportOptions(AllowWorkingDraft: true)));
            await using var artifact = await _service.OpenArtifactAsync(Caller, _bookId, "main", requestId);
            using var reader = new StreamReader(artifact!.Content);
            return await reader.ReadToEndAsync();
        }

        var markdown = await ReadAsync("export-toc-md", ExportFormat.Markdown);
        var text = await ReadAsync("export-toc-txt", ExportFormat.Txt);

        // 目录存在且在正文之前，条目按冻结章节顺序，链接锚点与章节标题一一对应。
        // 章标题文本自带本章序号（「第一章」）时不再重复加「第 1 章」前缀（#1120）。
        Assert.Contains("## 目录", markdown, StringComparison.Ordinal);
        Assert.Contains("1. [第一章](#chapter-1)", markdown, StringComparison.Ordinal);
        Assert.Contains("2. [第二章](#chapter-2)", markdown, StringComparison.Ordinal);
        Assert.True(
            markdown.IndexOf("## 目录", StringComparison.Ordinal) <
            markdown.IndexOf("<a id=\"chapter-1\"></a>", StringComparison.Ordinal),
            "目录必须在正文之前");
        Assert.True(
            markdown.IndexOf("1. [第一章", StringComparison.Ordinal) <
            markdown.IndexOf("2. [第二章", StringComparison.Ordinal),
            "目录条目必须按冻结顺序");
        for (var index = 1; index <= 2; index++)
        {
            Assert.Contains($"(#chapter-{index})", markdown, StringComparison.Ordinal);
            Assert.Contains($"<a id=\"chapter-{index}\"></a>", markdown, StringComparison.Ordinal);
        }

        // TXT 是纯正文交付：不带目录，也不带锚点。
        Assert.DoesNotContain("目录", text, StringComparison.Ordinal);
        Assert.DoesNotContain("chapter-1", text, StringComparison.Ordinal);

        // 目录不计入正文字符数（口径只算章节正文的非空白字符）。
        var bodyCharacters = new[] { "雪落长街，第一具尸首不是活人送来的。", "账册上的名字被人划掉。" }
            .Sum(body => body.Count(character => !char.IsWhiteSpace(character)));
        var markdownReceipt = await _service.GetReceiptAsync(Caller, _bookId, "main", "export-toc-md");
        Assert.Equal(bodyCharacters, markdownReceipt!.CharacterCount);
    }

    [Fact]
    public async Task Export_WithoutCompleteReview_IsBlockedUntilWorkingDraftAllowed()
    {
        var snapshotId = await SnapshotAsync();

        var blocked = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.ExportAsync(
                Caller,
                new ExportRequest(
                    "export-blocked", _bookId, "main", snapshotId, ExportFormat.Markdown,
                    new ExportOptions())));
        Assert.Equal(NovelProductionErrorCodes.ExportBlocked, blocked.Failure.Code);

        var audit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.False(audit.FinalExportAllowed);
        Assert.True(audit.WorkingDraftExportAllowed);
        Assert.Contains(audit.BlockingIssues, issue => issue.Contains("未检查章节", StringComparison.Ordinal));

        // 补齐覆盖该冻结修订的完整审校报告后，审定导出才允许。
        await AddCoveringReviewsAsync();
        var finalAudit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.True(finalAudit.FinalExportAllowed, string.Join(";", finalAudit.BlockingIssues));

        var receipt = await _service.ExportAsync(
            Caller,
            new ExportRequest(
                "export-final", _bookId, "main", snapshotId, ExportFormat.Markdown,
                new ExportOptions()));
        Assert.DoesNotContain("working-draft-export", receipt.Warnings);
    }

    [Fact]
    public async Task Export_IsRequestIdIdempotent_AndRejectsDifferentPayload()
    {
        var snapshotId = await SnapshotAsync();
        var request = new ExportRequest(
            "export-1", _bookId, "main", snapshotId, ExportFormat.Txt,
            new ExportOptions(AllowWorkingDraft: true));

        var first = await _service.ExportAsync(Caller, request);
        var replayed = await _service.ExportAsync(Caller, request);
        Assert.Equal(first.ContentHash, replayed.ContentHash);
        Assert.Equal(first.FileRef, replayed.FileRef);

        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.ExportAsync(
                Caller, request with { Format = ExportFormat.Markdown }));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
    }

    [Fact]
    public async Task Export_UnsupportedFormat_ReturnsActionableFailure()
    {
        var snapshotId = await SnapshotAsync();
        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.ExportAsync(
                Caller,
                new ExportRequest(
                    "export-docx", _bookId, "main", snapshotId, ExportFormat.Docx,
                    new ExportOptions(AllowWorkingDraft: true))));
        Assert.Equal(NovelErrorCodes.UnsupportedFormat, failure.Failure.Code);
        Assert.Contains("Markdown", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>读校验会把产物归一为只读；篡改测试先恢复 owner 写权限再改字节。</summary>
    private static void MakeOwnerWritable(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task OpenArtifact_RejectsTamperedOrForeignArtifact()
    {
        var snapshotId = await SnapshotAsync();
        var receipt = await _service.ExportAsync(
            Caller,
            new ExportRequest(
                "export-1", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));

        // 跨作用域看不到回执（不泄漏存在性）。
        Assert.Null(await _service.GetReceiptAsync(
            new NovelCaller(_fixture.OtherScope, new NovelActor(NovelActorKind.Human, "human:other")),
            _bookId, "main", "export-1"));

        // 篡改产物字节 → hash 不再匹配，必须 fail closed 而不是静默返回。
        var path = Path.Combine(_fixture.ExportRoot, receipt.FileRef);
        MakeOwnerWritable(path);
        await File.WriteAllTextAsync(path, "tampered");
        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.OpenArtifactAsync(Caller, _bookId, "main", "export-1"));
        Assert.Equal(NovelErrorCodes.IdentityChanged, failure.Failure.Code);
    }


    [Fact]
    public async Task Export_RetryAfterPublicationWithoutReceipt_RecoversInsteadOfFailing()
    {
        var snapshotId = await SnapshotAsync();
        var request = new ExportRequest(
            "export-crash", _bookId, "main", snapshotId, ExportFormat.Txt,
            new ExportOptions(AllowWorkingDraft: true));
        var first = await _service.ExportAsync(Caller, request);

        // 崩溃窗口：产物已发布、回执没落盘。用「同一导出根 + 同一书 id + 同一快照 id」的
        // 全新 store 复现（没有回执记录，但文件在盘上且内容一致）。
        await using var other = await ExportFixture.CreateAsync(_fixture.ExportRoot);
        var otherBookId = await other.SeedBookAsync("雪落长街", _bookId);
        Assert.Equal(_bookId, otherBookId);
        var otherService = other.CreateService();
        var otherSnapshot = await otherService.CreateSnapshotAsync(
            "completion-1", other.Caller, otherBookId, "main", []);
        Assert.Equal(snapshotId, otherSnapshot.SnapshotId);

        var recovered = await otherService.ExportAsync(other.Caller, request);
        Assert.Equal(first.FileRef, recovered.FileRef);
        Assert.Equal(first.ContentHash, recovered.ContentHash);
        await using var artifact = await otherService.OpenArtifactAsync(
            other.Caller, otherBookId, "main", request.RequestId);
        Assert.NotNull(artifact);
        Assert.Equal(first.ContentHash, artifact!.ContentHash);
    }

    [Fact]
    public async Task Export_ExistingArtifactWithDifferentContent_FailsClosedInsteadOfOverwriting()
    {
        var snapshotId = await SnapshotAsync();
        var request = new ExportRequest(
            "export-orphan", _bookId, "main", snapshotId, ExportFormat.Txt,
            new ExportOptions(AllowWorkingDraft: true));
        await _service.ExportAsync(Caller, request);

        // 同一导出根与书/快照 id，但正文不同 ⇒ 渲染字节不同：不得静默覆盖已存在的产物。
        await using var other = await ExportFixture.CreateAsync(_fixture.ExportRoot);
        var otherBookId = await other.SeedBookAsync(
            "雪落长街", _bookId,
            [("第一章", "完全不同的第一章正文。"), ("第二章", "完全不同的第二章正文。")]);
        var otherService = other.CreateService();
        var otherSnapshot = await otherService.CreateSnapshotAsync(
            "completion-1", other.Caller, otherBookId, "main", []);
        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await otherService.ExportAsync(other.Caller, request));
        Assert.Equal(NovelErrorCodes.Corrupt, failure.Failure.Code);
    }

    [Fact]
    public async Task Export_ExcludesDocumentsOutsideFrozenChapterStructure()
    {
        await _fixture.AddNonChapterDocumentAsync(_bookId, "secret-notes", "作者秘密", "不可进入成稿的秘密设定。");
        await _fixture.AddNonChapterDocumentAsync(_bookId, "future-branch", "未采用的未来分支", "这是一条没有选用的分支。");
        var snapshotId = await SnapshotAsync();

        await _service.ExportAsync(
            Caller,
            new ExportRequest("export-scope", _bookId, "main", snapshotId, ExportFormat.Markdown,
                new ExportOptions(AllowWorkingDraft: true)));
        await using var artifact = await _service.OpenArtifactAsync(Caller, _bookId, "main", "export-scope");
        Assert.NotNull(artifact);
        using var reader = new StreamReader(artifact!.Content);
        var text = await reader.ReadToEndAsync();
        Assert.DoesNotContain("不可进入成稿的秘密设定", text, StringComparison.Ordinal);
        Assert.DoesNotContain("没有选用的分支", text, StringComparison.Ordinal);
        Assert.Contains("第一具尸首", text);
    }

    [Fact]
    public async Task Export_EmptyChapterOrPlaceholder_BlocksFinalButIsVisibleInWorkingDraft()
    {
        await using var fixture = await ExportFixture.CreateAsync();
        var bookId = await fixture.SeedBookAsync(
            "空章书稿", null,
            [("第一章", "正文正常。"), ("第二章", "TODO 补写追杀戏")]);
        // 第三份是**空的 manuscript** 章节（不是自定义设定文档）：空章属于硬问题。
        await fixture.AddManuscriptChapterAsync(bookId, "chapter-0003", "第三章", "000003", "");
        var service = fixture.CreateService();
        var completion = await service.CreateSnapshotAsync("completion-empty", fixture.Caller, bookId, "main", []);
        var audit = await service.AuditAsync(fixture.Caller, bookId, "main", completion.SnapshotId);
        Assert.False(audit.FinalExportAllowed);
        Assert.Contains(audit.BlockingIssues, issue => issue.Contains("空章", StringComparison.Ordinal));
        Assert.Contains(audit.BlockingIssues, issue => issue.Contains("未完成占位", StringComparison.Ordinal));

        var blocked = await Assert.ThrowsAsync<NovelException>(async () =>
            await service.ExportAsync(
                fixture.Caller,
                new ExportRequest("export-final-empty", bookId, "main", completion.SnapshotId,
                    ExportFormat.Txt, new ExportOptions())));
        Assert.Equal(NovelProductionErrorCodes.ExportBlocked, blocked.Failure.Code);

        // 作者显式选择工作稿导出可以拿走稿件，但导出清单必须列出空章与占位。
        var receipt = await service.ExportAsync(
            fixture.Caller,
            new ExportRequest("export-draft-empty", bookId, "main", completion.SnapshotId,
                ExportFormat.Txt, new ExportOptions(AllowWorkingDraft: true)));
        Assert.Contains(receipt.Warnings, warning => warning.Contains("空章", StringComparison.Ordinal));
        Assert.Contains(receipt.Warnings, warning => warning.Contains("未完成占位", StringComparison.Ordinal));
        Assert.Contains("working-draft-export", receipt.Warnings);
    }

    [Fact]
    public async Task Artifact_IsOwnerOnlyAndHiddenFromOtherScopes()
    {
        var snapshotId = await SnapshotAsync();
        var receipt = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-owner", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));

        // 跨作用域：回执与产物都当作不存在（隐藏存在性），不是 500。
        Assert.Null(await _service.GetReceiptAsync(
            new NovelCaller(_fixture.OtherScope, new NovelActor(NovelActorKind.Human, _fixture.OtherScope.OwnerId)),
            _bookId, "main", "export-owner"));
        Assert.Null(await _service.OpenArtifactAsync(
            new NovelCaller(_fixture.OtherScope, new NovelActor(NovelActorKind.Human, _fixture.OtherScope.OwnerId)),
            _bookId, "main", "export-owner"));

        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(_fixture.ExportRoot, receipt.FileRef);
        var mode = File.GetUnixFileMode(path);
        // 产物只允许 owner 访问；读校验会把文件归一为只读（0400 或 0600），绝不能有 group/other 位。
        Assert.True(mode.HasFlag(UnixFileMode.UserRead), "owner must be able to read the artifact");
        var foreign = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        Assert.Equal(UnixFileMode.None, mode & foreign);
        var directoryMode = File.GetUnixFileMode(Path.GetDirectoryName(path)!);
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, directoryMode);
    }

    [Fact]
    public async Task Export_UnsupportedFormats_LeaveNoArtifactBehind()
    {
        var snapshotId = await SnapshotAsync();
        foreach (var format in new[] { ExportFormat.Docx, ExportFormat.Epub })
        {
            var failure = await Assert.ThrowsAsync<NovelException>(async () =>
                await _service.ExportAsync(
                    Caller,
                    new ExportRequest($"export-{format}", _bookId, "main", snapshotId, format,
                        new ExportOptions(AllowWorkingDraft: true))));
            Assert.Equal(NovelErrorCodes.UnsupportedFormat, failure.Failure.Code);
        }

        Assert.Null(await _service.GetReceiptAsync(Caller, _bookId, "main", "export-Docx"));
        if (Directory.Exists(_fixture.ExportRoot))
        {
            var leaked = Directory.EnumerateFiles(_fixture.ExportRoot, "*", SearchOption.AllDirectories)
                .Where(file => file.EndsWith(".docx", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert.Empty(leaked);
        }
    }


    [Fact]
    public async Task Snapshot_CurrencyFollowsCanonAndIntentBaselines()
    {
        await _fixture.SetBaselinesAsync(_bookId, "chapter-0001", "chapter-0001");
        var snapshotId = await SnapshotAsync();
        var completion = await _service.GetSnapshotAsync(Caller, _bookId, "main", snapshotId);
        Assert.NotNull(completion);
        Assert.Equal("chapter-0001", completion!.SourceSnapshot.IntentRevision?.DocumentId);
        Assert.Equal("chapter-0001", completion.SourceSnapshot.CanonRevision?.DocumentId);
        Assert.True(await _service.IsSnapshotCurrentAsync(Caller, _bookId, "main", snapshotId));

        // 只推进基线引用（正文一字未改）：快照不再是「最新工作稿」，但成品仍来自旧快照。
        await _fixture.SetBaselinesAsync(_bookId, "chapter-0002", "chapter-0002");
        Assert.False(await _service.IsSnapshotCurrentAsync(Caller, _bookId, "main", snapshotId));
        var receipt = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-baseline", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));
        await using var artifact = await _service.OpenArtifactAsync(
            Caller, _bookId, "main", "export-baseline");
        Assert.NotNull(artifact);
        using var reader = new StreamReader(artifact!.Content);
        var text = await reader.ReadToEndAsync();
        Assert.Contains("第一具尸首不是活人送来的", text);
        Assert.Equal(receipt.ContentHash, artifact.ContentHash);
    }

    [Fact]
    public async Task Snapshot_RejectsPartialOrDuplicatedChapterOrder()
    {
        await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.CreateSnapshotAsync(
                "completion-partial", Caller, _bookId, "main", ["chapter-0001"]));
        await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.CreateSnapshotAsync(
                "completion-dup", Caller, _bookId, "main",
                ["chapter-0001", "chapter-0001"]));

        // 精确完整顺序可以创建，且幂等重放返回同一快照。
        var first = await _service.CreateSnapshotAsync(
            "completion-exact", Caller, _bookId, "main", ["chapter-0001", "chapter-0002"]);
        var replay = await _service.CreateSnapshotAsync(
            "completion-exact", Caller, _bookId, "main", ["chapter-0001", "chapter-0002"]);
        Assert.Equal(first.SnapshotId, replay.SnapshotId);
        Assert.Equal(first.ManifestHash, replay.ManifestHash);
        var conflict = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.CreateSnapshotAsync(
                "completion-exact", Caller, _bookId, "main", []));
        Assert.Equal(NovelErrorCodes.RequestConflict, conflict.Failure.Code);
    }

    [Fact]
    public async Task Audit_OutstandingChangeSetBlocksFinalExport()
    {
        var snapshotId = await SnapshotAsync();
        await AddCoveringReviewsAsync();
        var finalAudit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.True(finalAudit.FinalExportAllowed, string.Join(";", finalAudit.BlockingIssues));

        // 登记一条未清账（Deferred）改动集：审校覆盖没变，但不得再声称「全书无矛盾」。
        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "change-set-deferred", _bookId, "main",
                [new NovelRecordChange(
                    NovelReviewRecordKinds.ChangeSet, "change-1",
                    "{\"status\":\"Deferred\"}", CreateOnly: true)]),
            _fixture.Scope, _fixture.Author);
        var blocked = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.False(blocked.FinalExportAllowed);
        Assert.Contains(blocked.BlockingIssues, issue => issue.Contains("未清账改动集", StringComparison.Ordinal));

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.ExportAsync(
                Caller,
                new ExportRequest("export-blocked-change", _bookId, "main", snapshotId,
                    ExportFormat.Txt, new ExportOptions())));
        Assert.Equal(NovelProductionErrorCodes.ExportBlocked, failure.Failure.Code);

        var draft = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-draft-change", _bookId, "main", snapshotId,
                ExportFormat.Txt, new ExportOptions(AllowWorkingDraft: true)));
        Assert.Contains("working-draft-export", draft.Warnings);
    }

    [Fact]
    public async Task Audit_SupersededHistoryDoesNotBlockButConflictDoes()
    {
        var snapshotId = await SnapshotAsync();
        await AddCoveringReviewsAsync();

        // 已被作者新意图取代的旧账是历史：既不算未清，也不能被“关过/没过”误当成阻塞项。
        await AppendChangeSetAsync("change-superseded", "Superseded");
        var history = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.True(history.FinalExportAllowed, string.Join(";", history.BlockingIssues));
        Assert.DoesNotContain(
            history.Warnings, warning => warning.Contains("change-superseded", StringComparison.Ordinal));

        // 同源冲突的两份账都仍未清（Open）：导出照旧阻塞，不会被“已取代”过滤顺手放过。
        await AppendChangeSetAsync("change-conflict-a", "Open");
        await AppendChangeSetAsync("change-conflict-b", "Open");
        var blocked = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.False(blocked.FinalExportAllowed);
        Assert.Contains(
            blocked.BlockingIssues, issue => issue.Contains("change-conflict-a", StringComparison.Ordinal));
        Assert.DoesNotContain(
            blocked.BlockingIssues, issue => issue.Contains("change-superseded", StringComparison.Ordinal));
        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.ExportAsync(
                Caller,
                new ExportRequest("export-blocked-conflict", _bookId, "main", snapshotId,
                    ExportFormat.Txt, new ExportOptions())));
        Assert.Equal(NovelProductionErrorCodes.ExportBlocked, failure.Failure.Code);
    }

    private async Task AppendChangeSetAsync(string recordId, string status, long? expectedRevision = null)
    {
        var appended = await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"{recordId}:{status}", _bookId, "main",
                [new NovelRecordChange(
                    NovelReviewRecordKinds.ChangeSet, recordId,
                    $"{{\"status\":\"{status}\"}}", expectedRevision, CreateOnly: expectedRevision is null)]),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, appended.Status);
    }

    private async Task AppendWaiverAsync(string recordId, string findingId, string reason)
    {
        var appended = await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                $"{recordId}:waive", _bookId, "main",
                [new NovelRecordChange(
                    NovelReviewRecordKinds.Waiver, recordId,
                    System.Text.Json.JsonSerializer.Serialize(
                        new EvidenceWaiver(findingId, reason, "chapter-0002", "fp-1", true, DateTimeOffset.UtcNow),
                        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
                    CreateOnly: true)]),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, appended.Status);
    }

    [Fact]
    public async Task Audit_CurrentOutstandingChangeSet_IsInBlockingAndWarningsExactlyOnce()
    {
        // 冻结时没有未清账；快照之后才出现当前未清账改动集：当前与冻结的并集里它只算一条。
        var snapshotId = await SnapshotAsync();
        await AddCoveringReviewsAsync();
        await AppendChangeSetAsync("change-1", "Deferred");

        var audit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);

        const string line = "未清账改动集：change-1";
        Assert.Single(audit.BlockingIssues, issue => issue == line);
        Assert.Single(audit.Warnings, warning => warning == line);
        Assert.Equal(audit.Warnings.Count, audit.Warnings.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task Audit_OutstandingBothAtFreezeAndNow_IsNotDuplicated()
    {
        // 冻结时已未清账、当前仍未清账：completion.OutstandingChangeSetIds 与当前扫描各给一次。
        await AppendChangeSetAsync("change-1", "Deferred");
        var snapshotId = await SnapshotAsync();
        await AddCoveringReviewsAsync();

        var audit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);

        const string line = "未清账改动集：change-1";
        Assert.Single(audit.BlockingIssues, issue => issue == line);
        Assert.Single(audit.Warnings, warning => warning == line);
        Assert.Equal(audit.Warnings.Count, audit.Warnings.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task Audit_ChangeSetOutstandingOnlyAtFreeze_StaysInBlockingAndWarningsOnce()
    {
        // 冻结时未清账、之后已关闭：并集语义仍把它同时放进阻塞项与警告（#1054 验收第 2 条），且各一次。
        await AppendChangeSetAsync("change-1", "Deferred");
        var snapshotId = await SnapshotAsync();
        await AppendChangeSetAsync("change-1", "Closed", expectedRevision: 1);
        await AddCoveringReviewsAsync();

        var audit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);

        const string line = "未清账改动集：change-1";
        Assert.Single(audit.BlockingIssues, issue => issue == line);
        Assert.Single(audit.Warnings, warning => warning == line);
        Assert.False(audit.FinalExportAllowed);
    }

    [Fact]
    public async Task Audit_WaiverAtFreezeAndNow_AppearsOnceInWarnings()
    {
        // 豁免在快照前登记：冻结快照与当前扫描各会产出一次同样的警告。
        await AppendWaiverAsync("waiver-1", "finding-x", "伏笔有意悬置到第二卷");
        var snapshotId = await SnapshotAsync();
        await AddCoveringReviewsAsync();

        var audit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);

        Assert.Single(audit.Warnings, warning => warning == "豁免：finding-x（伏笔有意悬置到第二卷）");
        Assert.Equal(audit.Warnings.Count, audit.Warnings.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task Audit_FrozenAndLaterWaivers_EachAppearOnce()
    {
        // 冻结时的豁免与快照之后新增的豁免各一条，互不遮蔽。
        await AppendWaiverAsync("waiver-1", "finding-x", "伏笔有意悬置到第二卷");
        var snapshotId = await SnapshotAsync();
        await AppendWaiverAsync("waiver-2", "finding-y", "作者确认");
        await AddCoveringReviewsAsync();

        var audit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);

        Assert.Single(audit.Warnings, warning => warning == "豁免：finding-x（伏笔有意悬置到第二卷）");
        Assert.Single(audit.Warnings, warning => warning == "豁免：finding-y（作者确认）");
    }

    [Theory]
    [InlineData(ExportFormat.Txt, "- 未清账改动集：change-1")]
    [InlineData(ExportFormat.Markdown, "> - 未清账改动集：change-1")]
    public async Task Export_WorkingDraftWithOutstandingChangeSet_ListsItOnceInReceiptIntentAndBody(
        ExportFormat format, string renderedLine)
    {
        await AppendChangeSetAsync("change-1", "Deferred");
        var snapshotId = await SnapshotAsync();
        await AppendWaiverAsync("waiver-1", "finding-x", "伏笔有意悬置到第二卷");

        var receipt = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-dedup", _bookId, "main", snapshotId, format,
                new ExportOptions(AllowWorkingDraft: true)));

        Assert.Single(receipt.Warnings, warning => warning == "未清账改动集：change-1");
        Assert.Single(receipt.Warnings, warning => warning == "豁免：finding-x（伏笔有意悬置到第二卷）");
        Assert.Single(receipt.Warnings, warning => warning == "working-draft-export");
        Assert.Equal(receipt.Warnings.Count, receipt.Warnings.Distinct(StringComparer.Ordinal).Count());

        await using var artifact = await _service.OpenArtifactAsync(Caller, _bookId, "main", "export-dedup");
        Assert.NotNull(artifact);
        using var reader = new StreamReader(artifact!.Content);
        var lines = (await reader.ReadToEndAsync()).Split('\n').Select(row => row.TrimEnd('\r')).ToArray();
        Assert.Single(lines, row => row == renderedLine);
        Assert.Single(lines, row => row.Contains("豁免：finding-x", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Export_ConcurrentSameRequest_StoresOneReceipt()
    {
        var snapshotId = await SnapshotAsync();
        var request = new ExportRequest(
            "export-concurrent", _bookId, "main", snapshotId, ExportFormat.Txt,
            new ExportOptions(AllowWorkingDraft: true));
        var first = _service.ExportAsync(Caller, request);
        var second = _service.ExportAsync(Caller, request);
        var results = await Task.WhenAll(first.AsTask(), second.AsTask());
        Assert.Equal(results[0].FileRef, results[1].FileRef);
        Assert.Equal(results[0].ContentHash, results[1].ContentHash);

        await using var artifact = await _service.OpenArtifactAsync(
            Caller, _bookId, "main", "export-concurrent");
        Assert.NotNull(artifact);
        Assert.Equal(results[0].ContentHash, artifact!.ContentHash);
    }

    [Fact]
    public async Task OpenArtifact_DistinguishesStableMissingFromUnverifiableFiles()
    {
        var snapshotId = await SnapshotAsync();
        var receipt = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-missing", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));
        var path = Path.Combine(_fixture.ExportRoot, receipt.FileRef);

        // 文件被删：稳定 missing ⇒ null（不是异常）。
        File.Delete(path);
        Assert.Null(await _service.OpenArtifactAsync(Caller, _bookId, "main", "export-missing"));

        // 同名目录：不是稳定 missing，也不是可验证文件 ⇒ fail closed。
        Directory.CreateDirectory(path);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await _service.OpenArtifactAsync(Caller, _bookId, "main", "export-missing"));
        Directory.Delete(path);

        // 权限错误：能打开但读不了 ≠ missing，必须 fail closed（不通过后续探查降级成 null）。
        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, "占位");
            File.SetUnixFileMode(path, UnixFileMode.None);
            await Assert.ThrowsAsync<NovelException>(async () =>
                await _service.OpenArtifactAsync(Caller, _bookId, "main", "export-missing"));
            // 恢复可读后又变成正常产物以外的内容：hash 不匹配 ⇒ identity 变化 fail closed。
            MakeOwnerWritable(path);
            await Assert.ThrowsAsync<NovelException>(async () =>
                await _service.OpenArtifactAsync(Caller, _bookId, "main", "export-missing"));
            File.Delete(path);
        }

        // 符号链接指向别处（即使内容相同）：类型/identity 不符 ⇒ fail closed，不当成 missing。
        var target = Path.Combine(_fixture.Home, "outside.txt");
        await File.WriteAllTextAsync(target, "越界内容");
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(path, target);
            await Assert.ThrowsAnyAsync<Exception>(async () =>
                await _service.OpenArtifactAsync(Caller, _bookId, "main", "export-missing"));
            File.Delete(path);
        }
    }


    [Fact]
    public async Task Export_ArtifactRefIsScopedPerBranchAndRequest()
    {
        var snapshotId = await SnapshotAsync();
        var mainReceipt = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-scope-id", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));

        // 同一 book + snapshot + requestId，但在另一分支：产物路径必须不同（不能互相踩）。
        var snapshot = await _fixture.Store.GetSnapshotAsync(_bookId, "main", _fixture.Scope, _fixture.Author);
        var fork = await _fixture.Store.CreateBranchAsync(
            new NovelCreateBranchRequest("fork-branch", snapshot!, "alt"), _fixture.Scope, _fixture.Author);
        var altSnapshot = await _service.CreateSnapshotAsync(
            "completion-1", Caller, _bookId, fork.BranchId, []);
        var altReceipt = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-scope-id", _bookId, fork.BranchId, altSnapshot.SnapshotId,
                ExportFormat.Txt, new ExportOptions(AllowWorkingDraft: true)));
        Assert.NotEqual(mainReceipt.FileRef, altReceipt.FileRef);

        // 换 requestId 就是换路径：恢复建议（用新 requestId 重新导出）确实有效。
        var retryReceipt = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-scope-id-2", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));
        Assert.NotEqual(mainReceipt.FileRef, retryReceipt.FileRef);
        // 同一快照 + 同一警告 ⇒ 内容确定性相同（同 hash），但路径按请求指纹隔离。
        Assert.Equal(mainReceipt.ContentHash, retryReceipt.ContentHash);
    }

    [Fact]
    public async Task Export_NoChaptersOrNonManuscriptChapter_IsRejected()
    {
        // 只有设定文档、没有章节的书：不允许产出「成书」。
        var book = await _fixture.Store.CreateBookAsync(
            new NovelCreateBookRequest("empty-book", "只有设定", BookId: "settings-only"),
            _fixture.Scope, _fixture.Author);
        await _fixture.AddNonChapterDocumentAsync(book.BookId, "world-notes", "世界观", "没有正文。");
        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.CreateSnapshotAsync("completion-empty-book", Caller, book.BookId, "main", []));
        Assert.Equal(NovelErrorCodes.InvalidRequest, failure.Failure.Code);

        // 章节绑定到非 manuscript 文档：拒绝（不能把设定文档当正文导出）。
        await _fixture.AddNonChapterDocumentAsync(_bookId, "outline-doc", "大纲", "大纲内容。");
        var snapshot = await _fixture.Store.GetSnapshotAsync(_bookId, "main", _fixture.Scope, _fixture.Author);
        var bind = await _fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "bind-outline-as-chapter",
                new NovelReadSet([]),
                new NovelWriteScope(_bookId, "main", ["outline-doc"], [NovelWriteOperation.ChangeStructure]),
                [
                    new NovelChange(
                        NovelChangeKind.EditStructure,
                        Structure: new NovelStructureEdit(
                            "outline-node", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Chapter,
                            ParentId: null, OrderKey: "009999", Title: "大纲", DocumentId: "outline-doc")),
                ],
                BaseSnapshot: snapshot),
            _fixture.Scope, _fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, bind.Status);
        var nonManuscript = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.CreateSnapshotAsync("completion-outline", Caller, _bookId, "main", []));
        Assert.Equal(NovelErrorCodes.InvalidRequest, nonManuscript.Failure.Code);
        Assert.Contains("manuscript", nonManuscript.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Snapshot_OrdersChaptersByStructureTraversalNotGlobalOrderKey()
    {
        await using var fixture = await ExportFixture.CreateAsync();
        var bookId = await fixture.SeedBookAsync("卷章书稿", null, [("第一卷第一章", "甲。"), ("第一卷第二章", "乙。")]);
        // 第二卷：OrderKey 从 001 重新开始（跨卷重置）。全局 OrderKey 排序会把 2 卷的章插到 1 卷前面。
        var snapshot = await fixture.Store.GetSnapshotAsync(bookId, "main", fixture.Scope, fixture.Author);
        var volume = new NovelStructureEdit(
            "volume-2", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Volume,
            ParentId: null, OrderKey: "000003", Title: "第二卷", DocumentId: null);
        var rekey = await fixture.Store.CommitAsync(
            new NovelCommitRequest(
                "volume-two",
                new NovelReadSet([]),
                new NovelWriteScope(
                    bookId, "main", ["chapter-0003", "chapter-0001"],
                    [NovelWriteOperation.CreateDocument, NovelWriteOperation.ChangeStructure]),
                [
                    new NovelChange(NovelChangeKind.EditStructure, Structure: volume),
                    new NovelChange(
                        NovelChangeKind.CreateDocument,
                        DocumentId: "chapter-0003",
                        DocumentKind: NovelDocumentKind.Manuscript,
                        Title: "第二卷第一章",
                        ExpectedRevision: 0,
                        InitialBlocks: [new NovelBlock("body", "丙。")]),
                    new NovelChange(
                        NovelChangeKind.EditStructure,
                        Structure: new NovelStructureEdit(
                            "chapter-node-0003", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Chapter,
                            ParentId: "volume-2", OrderKey: "001", Title: "第二卷第一章", DocumentId: "chapter-0003")),
                    new NovelChange(
                        NovelChangeKind.EditStructure,
                        Structure: new NovelStructureEdit(
                            "chapter-node-0001", NovelStructureEditKind.Upsert, NovelStructureNodeKind.Chapter,
                            ParentId: "volume-2", OrderKey: "002", Title: "第一卷第一章", DocumentId: "chapter-0001")),
                ],
                BaseSnapshot: snapshot),
            fixture.Scope, fixture.Author);
        Assert.Equal(NovelCommitStatus.Committed, rekey.Status);

        var service = fixture.CreateService();
        var completion = await service.CreateSnapshotAsync("completion-volumes", fixture.Caller, bookId, "main", []);
        // 遍历顺序：根级 chapter-node-0002 (000002) → 卷 (000003) 内 (001: chapter-0003, 002: chapter-0001)。
        // 若按全局 OrderKey 拍平，卷内的 001/002 会与根级 0000xx 交错。
        Assert.Equal(["chapter-0002", "chapter-0003", "chapter-0001"], completion.OrderedChapterIds);

        var receipt = await service.ExportAsync(
            fixture.Caller,
            new ExportRequest("export-volumes", bookId, "main", completion.SnapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));
        await using var artifact = await service.OpenArtifactAsync(
            fixture.Caller, bookId, "main", "export-volumes");
        Assert.NotNull(artifact);
        using var reader = new StreamReader(artifact!.Content);
        var text = await reader.ReadToEndAsync();
        // 卷内顺序由 (OrderKey, NodeId) 决定：卷 2 的 001 章在 002 章之前。
        Assert.True(
            text.IndexOf("第二卷第一章", StringComparison.Ordinal) <
            text.IndexOf("第一卷第一章", StringComparison.Ordinal));
        // 根级章节（第一卷第二章）在卷之前，卷内章节成组出现，不按全局 OrderKey 交错。
        Assert.True(
            text.IndexOf("第一卷第二章", StringComparison.Ordinal) <
            text.IndexOf("第二卷第一章", StringComparison.Ordinal));
        Assert.Equal(receipt.ContentHash, artifact.ContentHash);
    }

    [Fact]
    public async Task Export_ReplaysStoredIntentInsteadOfRecomputingWarnings()
    {
        var snapshotId = await SnapshotAsync();
        // 手工写入一份「早先已冻结」的意图：warnings 只有 working-draft-export。
        var chapters = new[] { ("chapter-0001", 1L), ("chapter-0002", 1L) };
        var frozen = await _fixture.Store.GetSnapshotAsync(_bookId, "main", _fixture.Scope, _fixture.Author);
        var texts = new List<(string DocumentId, long Revision, string Title, string Text)>();
        foreach (var chapter in chapters)
        {
            var document = await _fixture.Store.GetDocumentAsync(
                new NovelDocumentQuery(_bookId, "main", chapter.Item1, chapter.Item2),
                _fixture.Scope, _fixture.Author)
                ?? throw new InvalidOperationException("chapter missing");
            texts.Add((chapter.Item1, chapter.Item2, document.Title,
                string.Join("\n\n", document.Blocks.Select(block => block.Text.TrimEnd()))));
        }

        var chapterTexts = texts
            .Select(item => new NovelExportService.ChapterText(item.DocumentId, item.Title, item.Revision, item.Text))
            .ToArray();
        var draftIntent = new NovelExportService.ExportIntentBody(
            "export-intent-replay",
            FingerprintForIntent("export-intent-replay", snapshotId),
            snapshotId,
            ExportFormat.Txt,
            "books/legacy/export-book/main/" + snapshotId + "/legacy.txt",
            "雪落长街",
            ["working-draft-export"],
            chapterTexts
                .Select(chapter => new NovelExportService.ExportIntentChapter(chapter.DocumentId, chapter.Revision))
                .ToArray(),
            chapterTexts.Sum(chapter => (long)chapter.Text.Count(character => !char.IsWhiteSpace(character))),
            DateTimeOffset.Parse("2026-10-01T00:00:00Z"),
            null);
        // 意图里的内容 hash 必须就是「用这份意图重放」的字节 hash（恢复按它复核）。
        var intent = draftIntent with
        {
            ContentHash = Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(
                        NovelExportService.RenderIntent(draftIntent, chapterTexts)))),
        };
        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "export-intent-replay:intent", _bookId, "main",
                [new NovelRecordChange(
                    NovelExportRecordKinds.Intent, "export-intent-replay:intent",
                    System.Text.Json.JsonSerializer.Serialize(intent,
                        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
                    CreateOnly: true)]),
            _fixture.Scope, _fixture.Author);

        // 现在补一份审校报告（会改变当前 audit 的 warnings/覆盖）：导出必须用原意图，不重新判定。
        await AddCoveringReviewsAsync();
        var receipt = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-intent-replay", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));
        Assert.Equal(["working-draft-export"], receipt.Warnings);
        Assert.Equal("books/legacy/export-book/main/" + snapshotId + "/legacy.txt", receipt.FileRef);

        await using var artifact = await _service.OpenArtifactAsync(
            Caller, _bookId, "main", "export-intent-replay");
        Assert.NotNull(artifact);
        using var reader = new StreamReader(artifact!.Content);
        var text = await reader.ReadToEndAsync();
        Assert.Contains("working-draft-export", text);
        Assert.DoesNotContain("未清账改动集", text);
    }

    /// <summary>复算意图指纹（与 provider 的 payload 指纹同口径）。</summary>
    private string FingerprintForIntent(string requestId, string snapshotId)
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            operation = "export",
            BookId = _bookId,
            BranchId = "main",
            SnapshotId = snapshotId,
            Format = ExportFormat.Txt,
            Options = new ExportOptions(AllowWorkingDraft: true),
            Scope = _fixture.Scope,
            Actor = _fixture.Author,
        }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        return Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
    }

    [Fact]
    public async Task AuditAndReceipt_FailClosedOnMalformedRecords()
    {
        var snapshotId = await SnapshotAsync();
        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "broken-report", _bookId, "main",
                [new NovelRecordChange(NovelReviewRecordKinds.Report, "report-broken", "{not-json", CreateOnly: true)]),
            _fixture.Scope, _fixture.Author);
        var auditFailure = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.AuditAsync(Caller, _bookId, "main", snapshotId));
        Assert.Equal(NovelErrorCodes.Corrupt, auditFailure.Failure.Code);

        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "broken-receipt", _bookId, "main",
                [new NovelRecordChange(NovelExportRecordKinds.Receipt, "broken-receipt", "{not-json", CreateOnly: true)]),
            _fixture.Scope, _fixture.Author);
        var receiptFailure = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.GetReceiptAsync(Caller, _bookId, "main", "broken-receipt"));
        Assert.Equal(NovelErrorCodes.Corrupt, receiptFailure.Failure.Code);
    }

    [Fact]
    public async Task Export_Appendix_IsExplicitlyUnsupported()
    {
        var snapshotId = await SnapshotAsync();
        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.ExportAsync(
                Caller,
                new ExportRequest("export-appendix", _bookId, "main", snapshotId, ExportFormat.Txt,
                    new ExportOptions(AllowWorkingDraft: true, Appendix: "world-notes"))));
        Assert.Equal(NovelErrorCodes.UnsupportedFormat, failure.Failure.Code);
        Assert.Null(await _service.GetReceiptAsync(Caller, _bookId, "main", "export-appendix"));
    }


    [Fact]
    public async Task RealReviewRecords_BlockFinalExport_AndCleanReportDoesNotClearIt()
    {
        var blockingFinding = System.Text.Json.JsonSerializer.Serialize(new object[]
        {
            new
            {
                documentId = "chapter-0001",
                kind = "verifiable-conflict",
                severity = "major",
                explanation = "第一章说尸首不是活人送来的，但同一章又说送尸人是个活着的更夫。",
                evidence = new object[]
                {
                    new { documentId = "chapter-0001", blockId = "body", quote = "第一具尸首不是活人送来的" },
                },
            },
        });
        var model = new ReviewScriptedModel().Reply(blockingFinding).Reply("[]");
        var review = new NovelReviewService(
            _fixture.Store, () => model, () => NovelModelStatus.AvailableOn("test", "review"));
        var snapshot = await _fixture.Store.GetSnapshotAsync(_bookId, "main", _fixture.Scope, _fixture.Author);
        var first = await review.ReviewAsync(
            "review-blocking", Caller,
            new ReviewRequest(
                snapshot!, ["chapter-0001", "chapter-0002"], [], ReviewCheckKinds.Default, 1));
        Assert.Contains(first.Findings, finding => finding.Kind == FindingKind.VerifiableConflict);

        var snapshotId = await SnapshotAsync();
        // 真实 provider 会自己记录实际完成的检查类别（新版会真的做规则/语义/占位检查）；
        // 这里断言报告里**实际**的 CheckedKinds，而不是假设它缺字段。
        var actualKinds = first.EffectiveCheckedKinds;
        var certifying = ReviewCheckKinds.Default.All(
            kind => actualKinds.Contains(kind, StringComparer.Ordinal));
        var audit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.False(audit.FinalExportAllowed);
        // 不论 provider 是否记录检查类别，读到冻结修订的重大发现都必须阻塞。
        Assert.Contains(audit.BlockingIssues, issue => issue.Contains("未解决高影响问题", StringComparison.Ordinal));
        // 覆盖是否成立，取决于报告实际完成的检查类别。
        Assert.Equal(
            !certifying,
            audit.BlockingIssues.Any(issue => issue.Contains("未检查章节", StringComparison.Ordinal)));

        // 再补一份「实际完成规则+语义+占位」的 clean 覆盖证据：覆盖到位了，但更早的重大发现仍然阻塞。
        await _fixture.AppendReviewReportAsync(
            _bookId, "review-clean-covering", ["chapter-0001", "chapter-0002"], ReviewCheckKinds.Default);
        var afterClean = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.False(afterClean.FinalExportAllowed);
        Assert.DoesNotContain(afterClean.BlockingIssues, issue => issue.Contains("未检查章节", StringComparison.Ordinal));
        Assert.Contains(afterClean.BlockingIssues, issue => issue.Contains("未解决高影响问题", StringComparison.Ordinal));

        var blocked = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.ExportAsync(
                Caller,
                new ExportRequest("export-final-blocked", _bookId, "main", snapshotId,
                    ExportFormat.Txt, new ExportOptions())));
        Assert.Equal(NovelProductionErrorCodes.ExportBlocked, blocked.Failure.Code);

        // 作者仍能明确导出工作稿，清单里带上工作稿标记与（空）阻塞提示。
        var draft = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-draft-with-findings", _bookId, "main", snapshotId,
                ExportFormat.Txt, new ExportOptions(AllowWorkingDraft: true)));
        Assert.Contains("working-draft-export", draft.Warnings);
        await using var artifact = await _service.OpenArtifactAsync(
            Caller, _bookId, "main", "export-draft-with-findings");
        Assert.NotNull(artifact);
        using var reader = new StreamReader(artifact!.Content);
        var text = await reader.ReadToEndAsync();
        Assert.Contains("第一具尸首不是活人送来的", text);
        // 审校发现/证据不进成稿正文（成品只含章节正文 + 清单）。
        Assert.DoesNotContain("更夫", text);
    }


    [Fact]
    public async Task Audit_ReportsFromOlderBaselineDoNotCoverSnapshotTakenAfterBaselineChange()
    {
        // 先在「无基线」状态跑完整审校，然后作者把 Intent/Canon 指到某一章，再冻结快照。
        await AddCoveringReviewsAsync();
        await _fixture.SetBaselinesAsync(_bookId, "chapter-0001", "chapter-0001");
        var snapshotId = await SnapshotAsync();

        var audit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        // 旧报告读的是「无基线」的输入快照：基线变了就不能再算覆盖这份冻结状态。
        Assert.False(audit.FinalExportAllowed);
        Assert.Contains(audit.BlockingIssues, issue => issue.Contains("未检查章节", StringComparison.Ordinal));

        // 在新基线状态下重新审校（新版 provider 形状，带 CheckedKinds 与基线依赖）才重新获得覆盖。
        await _fixture.AppendReviewReportAsync(
            _bookId, "review-after-baseline", ["chapter-0001", "chapter-0002"], ReviewCheckKinds.Default);
        var refreshed = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.True(refreshed.FinalExportAllowed, string.Join(";", refreshed.BlockingIssues));
    }

    [Fact]
    public async Task Export_ReopensAfterRestart_AndIsolatesForeignRoots()
    {
        var snapshotId = await SnapshotAsync();
        var receipt = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-restart", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));

        // 重启 = 新建服务实例（同一 store / 同一导出根）：回执与产物都必须照常可读。
        var restarted = new NovelExportService(_fixture.Store, _fixture.ExportRoot);
        var reread = await restarted.GetReceiptAsync(Caller, _bookId, "main", "export-restart");
        Assert.NotNull(reread);
        Assert.Equal(receipt.ContentHash, reread!.ContentHash);
        await using (var artifact = await restarted.OpenArtifactAsync(Caller, _bookId, "main", "export-restart"))
        {
            Assert.NotNull(artifact);
            Assert.Equal(receipt.ContentHash, artifact!.ContentHash);
            // exact-handle 打开后是只读流：调用方拿不到写路径。
            Assert.True(artifact.Content.CanRead);
            Assert.False(artifact.Content.CanWrite);
        }

        // 同一 requestId 在重启后仍是幂等：返回原回执与同一 FileRef。
        var replay = await restarted.ExportAsync(
            Caller,
            new ExportRequest("export-restart", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));
        Assert.Equal(receipt.FileRef, replay.FileRef);

        // 换一个导出根（另一个 home 隔离实例）：看不到别人 home 里的产物 ⇒ null，不是异常也不是串家。
        var foreignRoot = Path.Combine(_fixture.Home, "other-exports");
        var foreign = new NovelExportService(_fixture.Store, foreignRoot);
        Assert.Null(await foreign.OpenArtifactAsync(Caller, _bookId, "main", "export-restart"));
    }


    [Fact]
    public async Task Audit_WaivedFindingStopsBlockingButStaysInTheExportChecklist()
    {
        var blockingFinding = System.Text.Json.JsonSerializer.Serialize(new object[]
        {
            new
            {
                documentId = "chapter-0002",
                kind = "verifiable-conflict",
                severity = "critical",
                explanation = "账册上的名字被人划掉，但同一章又说账册完好。",
                evidence = new object[]
                {
                    new { documentId = "chapter-0002", blockId = "body", quote = "账册上的名字被人划掉" },
                },
            },
        });
        var review = new NovelReviewService(
            _fixture.Store, () => new ReviewScriptedModel().Reply(blockingFinding),
            () => NovelModelStatus.AvailableOn("test", "review"));
        var snapshot = await _fixture.Store.GetSnapshotAsync(_bookId, "main", _fixture.Scope, _fixture.Author);
        var report = await review.ReviewAsync(
            "review-waived", Caller,
            new ReviewRequest(snapshot!, ["chapter-0001", "chapter-0002"], [], ReviewCheckKinds.Default, 1));
        var finding = report.Findings.Single();
        var snapshotId = await SnapshotAsync();
        // 覆盖证据用新版 provider 形状补齐，这样唯一阻塞项就是那条未解决发现。
        await _fixture.AppendReviewReportAsync(
            _bookId, "review-waived-covering", ["chapter-0001", "chapter-0002"], ReviewCheckKinds.Default);
        var blocked = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.False(blocked.FinalExportAllowed);
        Assert.Contains(blocked.BlockingIssues, issue => issue.Contains("未解决高影响问题", StringComparison.Ordinal));

        // 作者登记带理由与证据指纹的豁免：不再阻塞审定，但导出清单必须保留这条豁免。
        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "waive-finding", _bookId, "main",
                [new NovelRecordChange(
                    NovelReviewRecordKinds.Waiver, "waiver-1",
                    System.Text.Json.JsonSerializer.Serialize(
                        new EvidenceWaiver(finding.Id, "伏笔有意悬置到第二卷", "chapter-0002", "fp-1", true, DateTimeOffset.UtcNow),
                        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
                    CreateOnly: true)]),
            _fixture.Scope, _fixture.Author);

        var audited = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.True(audited.FinalExportAllowed, string.Join(";", audited.BlockingIssues));
        Assert.Contains(audited.Warnings, warning => warning.Contains(finding.Id, StringComparison.Ordinal));

        var receipt = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-waived", _bookId, "main", snapshotId, ExportFormat.Txt, new ExportOptions()));
        Assert.Contains(receipt.Warnings, warning => warning.Contains("豁免", StringComparison.Ordinal));
        Assert.DoesNotContain("working-draft-export", receipt.Warnings);
    }


    [Fact]
    public async Task Export_IncompleteStoredIntent_FailsClosed()
    {
        var snapshotId = await SnapshotAsync();
        var incomplete = new NovelExportService.ExportIntentBody(
            "export-broken-intent",
            FingerprintForIntent("export-broken-intent", snapshotId),
            snapshotId,
            ExportFormat.Txt,
            "books/x/y/main/" + snapshotId + "/broken.txt",
            "雪落长街",
            ["working-draft-export"],
            [new NovelExportService.ExportIntentChapter("chapter-0001", 1)],
            0,
            DateTimeOffset.UtcNow,
            null);
        await _fixture.Store.AppendRecordsAsync(
            new NovelRecordAppendRequest(
                "export-broken-intent:intent:main", _bookId, "main",
                [new NovelRecordChange(
                    NovelExportRecordKinds.Intent, "export-broken-intent:intent",
                    System.Text.Json.JsonSerializer.Serialize(incomplete,
                        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)),
                    CreateOnly: true)]),
            _fixture.Scope, _fixture.Author);

        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.ExportAsync(
                Caller,
                new ExportRequest("export-broken-intent", _bookId, "main", snapshotId, ExportFormat.Txt,
                    new ExportOptions(AllowWorkingDraft: true))));
        Assert.Equal(NovelErrorCodes.Corrupt, failure.Failure.Code);
        Assert.Null(await _service.GetReceiptAsync(Caller, _bookId, "main", "export-broken-intent"));
    }


    [Fact]
    public async Task Audit_UsesFrozenPinNotHead_ForHistoricalCoverage()
    {
        // 冻结快照（章节 r1），随后作者改第二章（head 前进到 r2）。
        await _fixture.AppendReviewReportAsync(
            _bookId, "review-frozen", ["chapter-0001", "chapter-0002"], ReviewCheckKinds.Default);
        var snapshotId = await SnapshotAsync();
        await _fixture.EditChapterAsync(_bookId, "chapter-0002", "改稿后的第二章。", "head-edit-2");
        Assert.False(await _service.IsSnapshotCurrentAsync(Caller, _bookId, "main", snapshotId));

        // 报告读的是冻结修订 ⇒ 即使 head 已前进，仍覆盖这份历史快照（审定门只看冻结 pin）。
        var frozenAudit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.True(frozenAudit.FinalExportAllowed, string.Join(";", frozenAudit.BlockingIssues));

        // 只读了 head 新修订的报告不能覆盖旧快照：新建一份快照（读新修订）并要求它必须有自己的覆盖。
        var headSnapshot = await _service.CreateSnapshotAsync("completion-head", Caller, _bookId, "main", []);
        var headAudit = await _service.AuditAsync(Caller, _bookId, "main", headSnapshot.SnapshotId);
        Assert.False(headAudit.FinalExportAllowed);
        Assert.Contains(headAudit.BlockingIssues, issue => issue.Contains("未检查章节", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Audit_BaselinePointerRevisionChange_InvalidatesOlderReports()
    {
        await _fixture.SetBaselinesAsync(_bookId, "chapter-0001", "chapter-0001");
        await _fixture.AppendReviewReportAsync(
            _bookId, "review-canon-r1", ["chapter-0001", "chapter-0002"], ReviewCheckKinds.Default);
        var snapshotId = await SnapshotAsync();
        var covered = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.True(covered.FinalExportAllowed, string.Join(";", covered.BlockingIssues));

        // 基线指针仍指向同一文档，但修订推进（Canon r1 → r2）：旧报告的基线依赖过期，
        // 对**新**冻结快照不再算覆盖（同一文档不算「基线未变」）。
        await _fixture.EditChapterAsync(_bookId, "chapter-0001", "第一具尸首不是活人送来的。补一句。", "canon-edit");
        await _fixture.SetBaselinesAsync(_bookId, "chapter-0001", "chapter-0001");
        var nextSnapshot = await _service.CreateSnapshotAsync("completion-canon-r2", Caller, _bookId, "main", []);
        var stale = await _service.AuditAsync(Caller, _bookId, "main", nextSnapshot.SnapshotId);
        Assert.False(stale.FinalExportAllowed);
    }


    [Fact]
    public async Task Audit_LegacyReportWithoutCheckedKinds_IsTreatedAsUnreviewed()
    {
        // 旧版 provider 形状：报告能读到冻结修订，但没有 CheckedKinds/Baselines 字段。
        await _fixture.AppendLegacyReviewReportAsync(
            _bookId, "review-legacy", ["chapter-0001", "chapter-0002"]);
        var snapshotId = await SnapshotAsync();

        var audit = await _service.AuditAsync(Caller, _bookId, "main", snapshotId);
        Assert.False(audit.FinalExportAllowed);
        Assert.Contains(audit.BlockingIssues, issue => issue.Contains("未检查章节", StringComparison.Ordinal));

        // 作者仍可显式导出工作稿；判定不因为「字段缺省」而当通过。
        var draft = await _service.ExportAsync(
            Caller,
            new ExportRequest("export-legacy-draft", _bookId, "main", snapshotId, ExportFormat.Txt,
                new ExportOptions(AllowWorkingDraft: true)));
        Assert.Contains("working-draft-export", draft.Warnings);
    }

    [Fact]
    public async Task Snapshot_RejectsChapterOrderThatDoesNotMatchFrozenStructure()
    {
        var failure = await Assert.ThrowsAsync<NovelException>(async () =>
            await _service.CreateSnapshotAsync(
                "completion-bad", Caller, _bookId, "main", ["chapter-0002", "chapter-0001"]));
        Assert.Equal(NovelErrorCodes.InvalidRequest, failure.Failure.Code);
    }
}
