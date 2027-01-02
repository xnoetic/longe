using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>semantics/whiteboard R-1 to R-11 (D-128): the signed whiteboard in a real Host, asked as its page and the Agent ask it.</summary>
public sealed class WhiteboardTests : IDisposable
{
    private const int PartBytes = 45_000;
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string home;

    public WhiteboardTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-board-host-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(home)) Directory.Delete(home, true); } catch { }
    }

    // R-1, R-6.
    [Fact]
    public async Task LargeChineseAndEmojiBoardChunkedSaveSurvivesHostRestartByteForByte()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var boardId = await CreateBoardAsync(host.Center, page, "三十万字");
            var text = new StringBuilder();
            for (var i = 0; i < 300; i++) text.Append(new string('字', 1000)).Append("😀");
            var content = CardContent("长文", text.ToString());
            Assert.True(content.Length > PartBytes * 3);
            var saved = await SaveBoardAsync(host.Center, page, boardId, 1, content);
            Assert.Equal(2, saved.GetProperty("board").GetProperty("revision").GetInt32());
            host.Center.LeaveWiring(page);

            host = await RestartHostAsync(host);
            page = await OpenBoardPageAsync(host.Center);
            var (read, board) = await ReadBoardAsync(host.Center, page, boardId);
            Assert.Equal(2, board.GetProperty("revision").GetInt32());
            Assert.Equal("三十万字", board.GetProperty("name").GetString());
            Assert.Equal(content.Length, read.Length);
            Assert.True(content.AsSpan().SequenceEqual(read));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-1, R-3: the board file is authoritative even if updating the index failed after the rename.
    [Fact]
    public async Task IndexWriteFailureCannotRollBackACommittedRevision()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var id = await CreateBoardAsync(host.Center, page, "修订");
            var first = CardContent("第一版", "已经写进白板文件");
            var blocked = Directory.CreateDirectory(Path.Combine(PrivateDir, "index.json.part"));
            var saved = await SaveBoardAsync(host.Center, page, id, 1, first);
            blocked.Delete();
            Assert.Equal(2, saved.GetProperty("board").GetProperty("revision").GetInt32());
            Assert.Equal("conflict", RefusedBy(await SaveBoardAsync(host.Center, page, id, 1, CardContent("旧版", "不能覆盖"))));
            var retry = await SaveBoardAsync(host.Center, page, id, 1, first);
            Assert.Equal(2, retry.GetProperty("board").GetProperty("revision").GetInt32());
            Assert.Equal(first, (await ReadBoardAsync(host.Center, page, id)).Content);
            host.Center.LeaveWiring(page);
            host = await RestartHostAsync(host);
            page = await OpenBoardPageAsync(host.Center);
            var (read, row) = await ReadBoardAsync(host.Center, page, id);
            Assert.Equal(first, read);
            Assert.Equal(2, row.GetProperty("revision").GetInt32());
            host.Center.LeaveWiring(page);
        }
        finally { await host.DisposeAsync(); }
    }

    // R-3.
    [Fact]
    public async Task StaleRevisionConflictsWithoutChangingDiskAndSameContentAgainIsNotAConflict()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var boardId = await CreateBoardAsync(host.Center, page, "修订");
            var first = CardContent("甲", "第一版");
            var second = CardContent("乙", "第二版");
            var saved = await SaveBoardAsync(host.Center, page, boardId, 1, first);
            Assert.Equal(2, saved.GetProperty("board").GetProperty("revision").GetInt32());
            var boardFile = Path.Combine(PrivateDir, "boards", boardId + ".json");
            var indexFile = Path.Combine(PrivateDir, "index.json");
            var boardBefore = File.ReadAllBytes(boardFile);
            var indexBefore = File.ReadAllBytes(indexFile);

            var conflict = await SaveBoardAsync(host.Center, page, boardId, 1, second);
            Assert.Equal("conflict", RefusedBy(conflict));
            Assert.True(boardBefore.AsSpan().SequenceEqual(File.ReadAllBytes(boardFile)));
            Assert.True(indexBefore.AsSpan().SequenceEqual(File.ReadAllBytes(indexFile)));

            var again = await SaveBoardAsync(host.Center, page, boardId, 1, first);
            AssertNotRefused(again);
            Assert.Equal(2, again.GetProperty("board").GetProperty("revision").GetInt32());
            Assert.True(boardBefore.AsSpan().SequenceEqual(File.ReadAllBytes(boardFile)));
            Assert.True(indexBefore.AsSpan().SequenceEqual(File.ReadAllBytes(indexFile)));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-2.
    [Fact]
    public async Task TruncatedBoardFileIsUnreadableForWorkerAndAgentWhileOtherBoardStillReads()
    {
        var host = await StartHostAsync(withWorkbench: true);
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var brokenId = await CreateBoardAsync(host.Center, page, "坏掉的");
            var goodId = await CreateBoardAsync(host.Center, page, "好的");
            var brokenContent = CardContent("坏", "改坏之前");
            var goodContent = CardContent("好", "完好无损");
            await SaveBoardAsync(host.Center, page, brokenId, 1, brokenContent);
            var goodSaved = await SaveBoardAsync(host.Center, page, goodId, 1, goodContent);
            Assert.Equal(2, goodSaved.GetProperty("board").GetProperty("revision").GetInt32());
            host.Center.LeaveWiring(page);
            await host.DisposeAsync();

            var brokenFile = Path.Combine(PrivateDir, "boards", brokenId + ".json");
            var bytes = File.ReadAllBytes(brokenFile);
            File.WriteAllBytes(brokenFile, bytes[..(bytes.Length / 2)]);
            host = await StartHostAsync(withWorkbench: true);
            page = await OpenBoardPageAsync(host.Center);

            var readBroken = await AskAsync(host.Center, page, "readBoard", new Dictionary<string, object?> { ["boardId"] = brokenId });
            Assert.Equal("unreadable", RefusedBy(readBroken));
            var state = await AskAsync(host.Center, page, "state", new { });
            var names = state.GetProperty("boards").EnumerateArray().Select(b => b.GetProperty("name").GetString()).ToArray();
            Assert.Contains("坏掉的", names);
            Assert.Contains("好的", names);

            var (readGood, goodBoard) = await ReadBoardAsync(host.Center, page, goodId);
            Assert.Equal(2, goodBoard.GetProperty("revision").GetInt32());
            Assert.True(goodContent.AsSpan().SequenceEqual(readGood));

            var wbKey = AppKey(host.Center, "ai.longe.workbench");
            var wbOpen = await host.Center.OpenAsync(wbKey);
            var boardKey = AppKey(host.Center, "ai.longe.baiban");
            await Assert.ThrowsAsync<HostError>(() => ResourceAsync(host.Center, wbKey, wbOpen.Generation, boardKey,
                "readContainer", new { containerId = brokenId }));
            var goodContainer = await ResourceAsync(host.Center, wbKey, wbOpen.Generation, boardKey,
                "readContainer", new { containerId = goodId });
            Assert.Equal(goodId, goodContainer.GetProperty("container").GetProperty("id").GetString());
            Assert.NotEmpty(goodContainer.GetProperty("items").EnumerateArray());
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-2.
    [Fact]
    public async Task CorruptIndexIsRebuiltFromBoardsAndOldFileIsKept()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var first = await CreateBoardAsync(host.Center, page, "甲板");
            await SaveBoardAsync(host.Center, page, first, 1, CardContent("甲", "一"));
            await CreateBoardAsync(host.Center, page, "乙板");
            host.Center.LeaveWiring(page);
            await host.DisposeAsync();

            File.WriteAllText(Path.Combine(PrivateDir, "index.json"), "{ not json");
            host = await StartHostAsync();
            page = await OpenBoardPageAsync(host.Center);
            var state = await AskAsync(host.Center, page, "state", new { });
            Assert.True(state.GetProperty("repaired").GetBoolean());
            var names = state.GetProperty("boards").EnumerateArray().Select(b => b.GetProperty("name").GetString()!).ToArray();
            Assert.Equal(2, names.Length);
            Assert.Contains("甲板", names);
            Assert.Contains("乙板", names);
            Assert.Single(Directory.GetFiles(PrivateDir, "index.unreadable-*.json"));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-2.
    [Fact]
    public async Task NewerIndexSchemaIsRefusedAndLeftUntouched()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            await CreateBoardAsync(host.Center, page, "未来的");
            host.Center.LeaveWiring(page);
            await host.DisposeAsync();

            var indexFile = Path.Combine(PrivateDir, "index.json");
            var index = JsonNode.Parse(File.ReadAllText(indexFile))!;
            index["schema"] = 2;
            index["boards"] = new JsonObject(); // R-2: a future schema need not use the old array shape.
            File.WriteAllText(indexFile, index.ToJsonString(Relaxed));
            var before = File.ReadAllBytes(indexFile);

            host = await StartHostAsync();
            page = await OpenBoardPageAsync(host.Center);
            var state = await AskAsync(host.Center, page, "state", new { });
            Assert.Equal("newer", RefusedBy(state));
            Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(indexFile)));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-2. One board of a later Longe is neither read nor written, and the others open as before.
    [Fact]
    public async Task BoardOfLaterLongeIsRefusedAndLeftUntouchedWhileOthersOpen()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var laterId = await CreateBoardAsync(host.Center, page, "后来的");
            var ownId = await CreateBoardAsync(host.Center, page, "这一版的");
            var own = CardContent("一", "照常打开");
            await SaveBoardAsync(host.Center, page, laterId, 1, CardContent("二", "写在后来的版本里"));
            await SaveBoardAsync(host.Center, page, ownId, 1, own);
            host.Center.LeaveWiring(page);
            await host.DisposeAsync();

            var file = Path.Combine(PrivateDir, "boards", laterId + ".json");
            var stored = JsonNode.Parse(File.ReadAllText(file))!;
            stored["schema"] = 2;
            File.WriteAllText(file, stored.ToJsonString(Relaxed));
            var before = File.ReadAllBytes(file);
            host = await StartHostAsync();
            page = await OpenBoardPageAsync(host.Center);
            Assert.Equal("newer", RefusedBy(await AskAsync(host.Center, page, "readBoard", new { boardId = laterId })));
            Assert.Equal("newer", RefusedBy(await SaveBoardAsync(host.Center, page, laterId, 2, CardContent("三", "盖上去"))));
            Assert.Equal("newer", RefusedBy(await AskAsync(host.Center, page, "renameBoard", new { boardId = laterId, name = "改个名" })));
            Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(file)));
            var (content, _) = await ReadBoardAsync(host.Center, page, ownId);
            Assert.True(own.AsSpan().SequenceEqual(content));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-5, R-4, R-11.
    [Fact]
    public async Task DeleteRestoreKeepsNameContentRevisionAndForgetRemovesBoardCopiesAndMarkdown()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var boardId = await CreateBoardAsync(host.Center, page, "可恢复");
            var content = CardContent("要点", "内容不变");
            await SaveBoardAsync(host.Center, page, boardId, 1, content);
            var boardFile = Path.Combine(PrivateDir, "boards", boardId + ".json");
            var copiesDir = Path.Combine(PrivateDir, "copies", boardId);
            Directory.CreateDirectory(copiesDir);
            File.Copy(boardFile, Path.Combine(copiesDir, "2026-12-30.json"));
            var tail = $"-{boardId[2..]}.md";
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(PrivateDir, "text"), "*" + tail));

            var deleted = await AskAsync(host.Center, page, "deleteBoard", new { boardId });
            Assert.Single(deleted.GetProperty("deleted").EnumerateArray(), b => b.GetProperty("id").GetString() == boardId);
            Assert.DoesNotContain(deleted.GetProperty("boards").EnumerateArray(), b => b.GetProperty("id").GetString() == boardId);

            var restored = await AskAsync(host.Center, page, "restoreBoard", new { boardId });
            Assert.Single(restored.GetProperty("boards").EnumerateArray(), b => b.GetProperty("id").GetString() == boardId);
            Assert.Empty(restored.GetProperty("deleted").EnumerateArray());
            var (read, board) = await ReadBoardAsync(host.Center, page, boardId);
            Assert.Equal("可恢复", board.GetProperty("name").GetString());
            Assert.Equal(2, board.GetProperty("revision").GetInt32());
            Assert.True(content.AsSpan().SequenceEqual(read));

            await AskAsync(host.Center, page, "deleteBoard", new { boardId });
            Assert.True(File.Exists(boardFile));
            Assert.True(Directory.Exists(copiesDir));
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(PrivateDir, "text"), "*" + tail));

            var forgotten = await AskAsync(host.Center, page, "forgetBoard", new { boardId });
            Assert.Empty(forgotten.GetProperty("deleted").EnumerateArray());
            Assert.False(File.Exists(boardFile));
            Assert.False(Directory.Exists(copiesDir));
            Assert.Empty(Directory.GetFiles(Path.Combine(PrivateDir, "text"), "*" + tail));

            var liveId = await CreateBoardAsync(host.Center, page, "不能直接删");
            var notDeleted = await AskAsync(host.Center, page, "forgetBoard", new { boardId = liveId });
            Assert.Equal("missing", RefusedBy(notDeleted));
            var state = await AskAsync(host.Center, page, "state", new { });
            Assert.Single(state.GetProperty("boards").EnumerateArray(), b => b.GetProperty("id").GetString() == liveId);
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-4, R-10: a restored copy must respect the lock at both snapshot and restore time.
    [Theory]
    [InlineData("secret", "public", "secret")]
    [InlineData("public", "secret", "secret")]
    [InlineData("public", "public", "public")]
    public async Task RestoredCopyKeepsStricterLock(string previous, string current, string expected)
    {
        await using var host = await StartHostAsync();
        var page = await OpenBoardPageAsync(host.Center);
        var boardId = await CreateBoardAsync(host.Center, page, "副本");
        const string day = "2026-12-29";
        AssertNotRefused(await AskAsync(host.Center, page, "setSensitivity", new { boardId, sensitivity = previous }));
        WriteCopyFile(boardId, day);
        AssertNotRefused(await AskAsync(host.Center, page, "setSensitivity", new { boardId, sensitivity = current }));
        var copied = await AskAsync(host.Center, page, "copyBoard", new { boardId, day, name = "恢复" });
        AssertNotRefused(copied);
        Assert.Equal(expected, copied.GetProperty("board").GetProperty("sensitivity").GetString());
        host.Center.LeaveWiring(page);
    }

    // R-4.
    [Fact]
    public async Task DailyCopyIsTakenBeforeFirstChangeOnNewDayRestoresToNewBoardAndKeepsSeven()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var boardId = await CreateBoardAsync(host.Center, page, "每日");
            var first = CardContent("一", "第一版");
            var second = CardContent("二", "第二版");
            await SaveBoardAsync(host.Center, page, boardId, 1, first);
            host.Center.LeaveWiring(page);
            await host.DisposeAsync();

            AgeBoard(boardId, DateTimeOffset.Now.AddDays(-2));
            host = await StartHostAsync();
            page = await OpenBoardPageAsync(host.Center);
            var saved = await SaveBoardAsync(host.Center, page, boardId, 2, second);
            Assert.Equal(3, saved.GetProperty("board").GetProperty("revision").GetInt32());
            var firstDay = DayOf(DateTimeOffset.Now.AddDays(-2));
            var copies = await AskAsync(host.Center, page, "copies", new { boardId });
            var copy = Assert.Single(copies.GetProperty("copies").EnumerateArray());
            Assert.Equal(firstDay, copy.GetProperty("day").GetString());
            Assert.Equal(1, copy.GetProperty("items").GetInt32());

            var copied = await AskAsync(host.Center, page, "copyBoard", new { boardId, day = firstDay, name = "备份" });
            AssertNotRefused(copied);
            var copyId = copied.GetProperty("board").GetProperty("id").GetString()!;
            Assert.NotEqual(boardId, copyId);
            Assert.Equal("备份", copied.GetProperty("board").GetProperty("name").GetString());
            var (copyContent, _) = await ReadBoardAsync(host.Center, page, copyId);
            Assert.True(first.AsSpan().SequenceEqual(copyContent));
            var (origContent, origBoard) = await ReadBoardAsync(host.Center, page, boardId);
            Assert.Equal(3, origBoard.GetProperty("revision").GetInt32());
            Assert.True(second.AsSpan().SequenceEqual(origContent));
            host.Center.LeaveWiring(page);
            await host.DisposeAsync();

            AgeBoard(boardId, DateTimeOffset.Now.AddDays(-11));
            for (var days = 10; days >= 3; days--) WriteCopyFile(boardId, DayOf(DateTimeOffset.Now.AddDays(-days)));
            host = await StartHostAsync();
            page = await OpenBoardPageAsync(host.Center);
            var next = await SaveBoardAsync(host.Center, page, boardId, 3, CardContent("再改", "又改了"));
            AssertNotRefused(next);
            Assert.Equal(4, next.GetProperty("board").GetProperty("revision").GetInt32());
            var finalCopies = await AskAsync(host.Center, page, "copies", new { boardId });
            var daysKept = finalCopies.GetProperty("copies").EnumerateArray().Select(c => c.GetProperty("day").GetString()!).OrderBy(d => d).ToArray();
            var expected = Enumerable.Range(2, 7).Select(n => DayOf(DateTimeOffset.Now.AddDays(-n))).OrderBy(d => d).ToArray();
            Assert.Equal(expected, daysKept);
            Assert.Equal(7, Directory.GetFiles(Path.Combine(PrivateDir, "copies", boardId), "*.json").Length);
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-6.
    [Fact]
    public async Task NameItemsSizeAndCountLimitsAreRefusedWithTheirCodes()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            Assert.Equal("bad_name", RefusedBy(await AskAsync(host.Center, page, "createBoard", new { name = "" })));
            Assert.Equal("bad_name", RefusedBy(await AskAsync(host.Center, page, "createBoard", new { name = new string('名', 61) })));
            Assert.Equal("bad_name", RefusedBy(await AskAsync(host.Center, page, "createBoard", new { name = "白\u200B板" })));
            var family = "👨‍👩‍👧";
            var firstReply = await AskAsync(host.Center, page, "createBoard", new { name = family });
            AssertNotRefused(firstReply);
            var firstId = firstReply.GetProperty("board").GetProperty("id").GetString()!;

            var cards = Enumerable.Range(1, 2001).Select(i => (object)new { id = "c" + i, kind = "card", x = 0, y = 0, w = 120, h = 60, color = "", title = "", body = "" }).ToArray();
            var tooMany = await SaveBoardAsync(host.Center, page, firstId, 1, JsonBytes(new
            {
                frames = Array.Empty<object>(), cards, edges = Array.Empty<object>()
            }));
            Assert.Equal("too_many", RefusedBy(tooMany));

            var tooLarge = await AskAsync(host.Center, page, "saveBoard", new Dictionary<string, object?>
            {
                ["boardId"] = firstId,
                ["base"] = 1,
                ["chunk"] = Convert.ToBase64String([1]),
                ["offset"] = 0,
                ["total"] = (8 << 20) + 1
            });
            Assert.Equal("too_large", RefusedBy(tooLarge));
            var tooLargeFile = await AskAsync(host.Center, page, "saveAsset", new { extension = "txt", chunk = Convert.ToBase64String([1]), offset = 0, total = (20 << 20) + 1 });
            Assert.Equal("too_large", RefusedBy(tooLargeFile));

            for (var i = 1; i < 100; i++) await CreateBoardAsync(host.Center, page, "板" + i);
            var full = await AskAsync(host.Center, page, "createBoard", new { name = "第一百零一块" });
            Assert.Equal("full", RefusedBy(full));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-6, R-36.
    [Fact]
    public async Task StateWithHundredLongNamesAndThirtyDeletedStillFitsInAnswer()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var name = string.Concat(Enumerable.Repeat("😀", 60));
            Assert.Equal(60, name.EnumerateRunes().Count());
            var ids = new List<string>();
            for (var i = 0; i < 100; i++) ids.Add(await CreateBoardAsync(host.Center, page, name));
            foreach (var id in ids.Take(30))
            {
                var deleted = await AskAsync(host.Center, page, "deleteBoard", new { boardId = id });
                AssertNotRefused(deleted);
            }
            for (var i = 0; i < 30; i++) await CreateBoardAsync(host.Center, page, name);
            var state = await AskAsync(host.Center, page, "state", new { });
            AssertNotRefused(state);
            Assert.Equal(100, state.GetProperty("boards").GetArrayLength());
            Assert.Equal(30, state.GetProperty("deleted").GetArrayLength());
            Assert.True(Encoding.UTF8.GetByteCount(state.GetRawText()) <= 64 * 1024,
                Encoding.UTF8.GetByteCount(state.GetRawText()).ToString(CultureInfo.InvariantCulture));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-7.
    [Fact]
    public async Task SameAssetIsStoredOnceChunkedReadMatchesAndBadNamesAreRefused()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var bytes = Enumerable.Range(0, 100_000).Select(i => (byte)((i * 31 + 7) % 251)).ToArray();
            async Task<string> SaveAssetAsync(string extension, byte[] content)
            {
                string? upload = null;
                var answer = default(JsonElement);
                for (var offset = 0; offset < content.Length; offset += PartBytes)
                {
                    var length = Math.Min(PartBytes, content.Length - offset);
                    var input = new Dictionary<string, object?>
                    {
                        ["extension"] = extension,
                        ["chunk"] = Convert.ToBase64String(content, offset, length),
                        ["offset"] = offset,
                        ["total"] = content.Length
                    };
                    if (upload != null) input["upload"] = upload;
                    answer = await AskAsync(host.Center, page, "saveAsset", input);
                    AssertNotRefused(answer);
                    if (!answer.TryGetProperty("asset", out _))
                    {
                        upload = answer.GetProperty("upload").GetString()!;
                        Assert.Equal(offset + length, answer.GetProperty("next").GetInt32());
                    }
                }
                Assert.Equal(content.Length, answer.GetProperty("total").GetInt32());
                return answer.GetProperty("asset").GetString()!;
            }

            var first = await SaveAssetAsync("png", bytes);
            var second = await SaveAssetAsync("png", bytes);
            Assert.Equal(first, second);
            Assert.Single(Directory.GetFiles(Path.Combine(PrivateDir, "assets")));

            using var read = new MemoryStream();
            int? offsetNow = null;
            while (true)
            {
                var input = new Dictionary<string, object?> { ["asset"] = first };
                if (offsetNow is { } at) input["offset"] = at;
                var part = await AskAsync(host.Center, page, "readAsset", input);
                AssertNotRefused(part);
                Assert.Equal(bytes.Length, part.GetProperty("total").GetInt32());
                read.Write(Convert.FromBase64String(part.GetProperty("chunk").GetString()!));
                offsetNow = part.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.Number ? next.GetInt32() : null;
                if (offsetNow is null) break;
            }
            Assert.True(bytes.AsSpan().SequenceEqual(read.ToArray()));

            var bad = await AskAsync(host.Center, page, "saveAsset", new
            {
                extension = "png/x", chunk = Convert.ToBase64String("abc"u8), offset = 0, total = 3
            });
            Assert.Equal("bad_asset", RefusedBy(bad));
            var traversal = await AskAsync(host.Center, page, "readAsset", new { asset = "../index.json" });
            Assert.Equal("missing", RefusedBy(traversal));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-10.
    [Fact]
    public async Task AgentReadsBoardStructureTextAndSecretsAndDeletedBoardsAreInvisible()
    {
        var host = await StartHostAsync(withWorkbench: true);
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var boardId = await CreateBoardAsync(host.Center, page, "方案白板");
            var content = JsonBytes(new
            {
                frames = new object[]
                {
                    new { id = "f1", x = 0, y = 0, w = 4000, h = 4000, title = "方案", note = "这一块放方案", color = "" }
                },
                cards = new object[]
                {
                    new { id = "c1", kind = "card", x = 100, y = 100, w = 264, h = 90, color = "", title = "总方案", body = "先做主体。", status = "confirmed", owner = "张三", parentId = "", decision = new { text = "按甲案推进", by = "李四", at = "2026-12-30" } },
                    new { id = "c2", kind = "card", x = 100, y = 300, w = 264, h = 90, color = "", title = "子任务", body = "细化步骤。", status = "discussing", owner = "王五", parentId = "c1" },
                    new { id = "n1", kind = "note", x = 100, y = 500, w = 240, h = 90, color = "", body = "记一条便签\n细节说明" },
                    new { id = "t1", kind = "text", x = 100, y = 700, w = 440, h = 90, color = "", title = "大标题", body = "", style = "heading", size = "m" },
                    new { id = "p1", kind = "flow", x = 100, y = 900, w = 176, h = 90, color = "", title = "开始", body = "流程说明", shape = "start", owner = "赵六" },
                    new { id = "tb1", kind = "table", x = 100, y = 1100, w = 520, h = 90, color = "", title = "对比表", body = "", cols = new[] { "项目", "工期" }, rows = new[] { new[] { "甲", "3天" }, new[] { "乙", "5天" } } },
                    new { id = "td1", kind = "todo", x = 100, y = 1300, w = 340, h = 90, color = "", title = "待办", items = new object[] { new { id = "ti1", text = "写方案", done = true, priority = "P0", owner = "张三", due = "2026-12-31", note = "已确认", from = "" }, new { id = "ti2", text = "评审", done = false, priority = "", owner = "", due = "", note = "", from = "" } } },
                    new { id = "tl1", kind = "timeline", x = 100, y = 1500, w = 640, h = 90, color = "", title = "时间线", items = new object[] { new { id = "li1", date = "2026-12-01", title = "立项", note = "通过", owner = "张三", status = "done" } } },
                    new { id = "g1", kind = "gantt", x = 100, y = 1700, w = 700, h = 90, color = "", title = "排期", items = new object[] { new { id = "gi1", title = "设计", owner = "王五", start = "2026-12-01", end = "2026-12-10", percent = 40, status = "doing" } } },
                    new { id = "i1", kind = "image", x = 100, y = 1900, w = 360, h = 90, color = "", asset = "", name = "截图.png", body = "" },
                    new { id = "fi1", kind = "file", x = 500, y = 1900, w = 280, h = 90, color = "", asset = "", name = "预算.xlsx", title = "", body = "" }
                },
                edges = new object[]
                {
                    new { id = "e1", from = "c1", to = "c2", label = "依据", color = "" }
                }
            });
            var saved = await SaveBoardAsync(host.Center, page, boardId, 1, content);
            Assert.Equal(2, saved.GetProperty("board").GetProperty("revision").GetInt32());

            var wbKey = AppKey(host.Center, "ai.longe.workbench");
            var wbOpen = await host.Center.OpenAsync(wbKey);
            var boardKey = AppKey(host.Center, "ai.longe.baiban");
            Task<JsonElement> Read(string operation, object input) => ResourceAsync(host.Center, wbKey, wbOpen.Generation, boardKey, operation, input);

            var containers = await Read("listContainers", new { });
            var container = Assert.Single(containers.GetProperty("containers").EnumerateArray(), c => c.GetProperty("id").GetString() == boardId);
            Assert.Equal("方案白板", container.GetProperty("name").GetString());
            Assert.Equal(12, container.GetProperty("itemCount").GetInt32());
            Assert.Equal("public", container.GetProperty("sensitivity").GetString());

            var listed = await Read("listItems", new { containerId = boardId });
            Assert.Equal("public", listed.GetProperty("sensitivity").GetString());
            Assert.Equal(12, listed.GetProperty("items").GetArrayLength());
            Assert.Equal("方案", ItemOf(listed, "f1").GetProperty("title").GetString());
            Assert.Equal("总方案", ItemOf(listed, "c1").GetProperty("title").GetString());

            var containerRead = await Read("readContainer", new { containerId = boardId });
            Assert.Equal("public", containerRead.GetProperty("sensitivity").GetString());
            Assert.False(string.IsNullOrEmpty(containerRead.GetProperty("digest").GetString()));
            Assert.Equal(12, containerRead.GetProperty("items").GetArrayLength());
            var section = ItemOf(containerRead, "f1").GetProperty("body").GetString()!;
            Assert.Contains("分区：方案", section);
            Assert.Contains("这一块放方案", section);
            Assert.Contains("里面有：", section);
            Assert.Contains("- 卡片：总方案", section);
            var c1 = ItemOf(containerRead, "c1").GetProperty("body").GetString()!;
            Assert.Contains("卡片：总方案", c1);
            Assert.Contains("分区：方案", c1);
            Assert.Contains("状态：已确认", c1);
            Assert.Contains("负责人：张三", c1);
            Assert.Contains("结论：按甲案推进（李四，2026-12-30）", c1);
            Assert.Contains("连到：子任务（依据）", c1);
            var c2 = ItemOf(containerRead, "c2").GetProperty("body").GetString()!;
            Assert.Contains("分区：方案", c2);
            Assert.Contains("上级：总方案", c2);
            Assert.Contains("状态：讨论中", c2);
            Assert.Contains("负责人：王五", c2);
            Assert.Contains("连自：总方案（依据）", c2);
            var note = ItemOf(containerRead, "n1").GetProperty("body").GetString()!;
            Assert.Contains("便签：记一条便签", note);
            Assert.Contains("细节说明", note);
            Assert.Contains("标题：大标题", ItemOf(containerRead, "t1").GetProperty("body").GetString()!);
            var flow = ItemOf(containerRead, "p1").GetProperty("body").GetString()!;
            Assert.Contains("流程节点（起止）：开始", flow);
            Assert.Contains("负责人：赵六", flow);
            var table = ItemOf(containerRead, "tb1").GetProperty("body").GetString()!;
            Assert.Contains("| 项目 | 工期 |", table);
            Assert.Contains("| --- | --- |", table);
            Assert.Contains("| 甲 | 3天 |", table);
            Assert.Contains("| 乙 | 5天 |", table);
            var todo = ItemOf(containerRead, "td1").GetProperty("body").GetString()!;
            Assert.Contains("- [x] 写方案（P0，负责人 张三，截止 2026-12-31），已确认", todo);
            Assert.Contains("- [ ] 评审", todo);
            Assert.Contains("- 2026-12-01：立项（已完成，负责人 张三），通过", ItemOf(containerRead, "tl1").GetProperty("body").GetString()!);
            Assert.Contains("- 设计：2026-12-01 至 2026-12-10（进行中，完成 40%，负责人 王五）", ItemOf(containerRead, "g1").GetProperty("body").GetString()!);
            var image = ItemOf(containerRead, "i1").GetProperty("body").GetString()!;
            Assert.Contains("图片：截图.png", image);
            Assert.Contains("文件名：截图.png", image);
            Assert.Contains("文件名：预算.xlsx", ItemOf(containerRead, "fi1").GetProperty("body").GetString()!);

            var itemRead = await Read("readItem", new { containerId = boardId, itemId = "td1" });
            Assert.Equal("public", itemRead.GetProperty("sensitivity").GetString());
            Assert.Equal("待办", itemRead.GetProperty("item").GetProperty("title").GetString());
            Assert.Contains("- [ ] 评审", itemRead.GetProperty("item").GetProperty("body").GetString());

            var search = await Read("search", new { containerId = boardId, query = "按甲案推进" });
            Assert.Equal("public", search.GetProperty("sensitivity").GetString());
            var hit = Assert.Single(search.GetProperty("hits").EnumerateArray());
            Assert.Equal("c1", hit.GetProperty("itemId").GetString());
            Assert.Contains("按甲案推进", hit.GetProperty("snippet").GetString());

            // D-130 / Whiteboard R-10: toggling to local-only ("secret") takes effect immediately without bumping revision.
            var locked = await AskAsync(host.Center, page, "setSensitivity", new { boardId, sensitivity = "secret" });
            AssertNotRefused(locked);
            Assert.Equal("secret", locked.GetProperty("board").GetProperty("sensitivity").GetString());
            Assert.Equal(2, locked.GetProperty("board").GetProperty("revision").GetInt32());
            Assert.Equal("secret", (await Read("readContainer", new { containerId = boardId })).GetProperty("sensitivity").GetString());
            Assert.Equal("secret", (await Read("search", new { containerId = boardId, query = "按甲案推进" })).GetProperty("sensitivity").GetString());

            await AskAsync(host.Center, page, "deleteBoard", new { boardId });
            var afterContainers = await Read("listContainers", new { });
            Assert.DoesNotContain(afterContainers.GetProperty("containers").EnumerateArray(), c => c.GetProperty("id").GetString() == boardId);
            var afterContainer = await Read("readContainer", new { containerId = boardId });
            AssertNoContainer(afterContainer);
            Assert.Empty(afterContainer.GetProperty("items").EnumerateArray());
            var afterItems = await Read("listItems", new { containerId = boardId });
            AssertNoContainer(afterItems);
            Assert.Empty(afterItems.GetProperty("items").EnumerateArray());
            var afterItem = await Read("readItem", new { containerId = boardId, itemId = "c1" });
            Assert.False(afterItem.TryGetProperty("item", out var gone) && gone.ValueKind != JsonValueKind.Null);
            var afterSearch = await Read("search", new { containerId = boardId, query = "按甲案推进" });
            Assert.Empty(afterSearch.GetProperty("hits").EnumerateArray());
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-10.
    [Fact]
    public async Task AgentRangeAndSearchCountCodePointsAndPageWithoutRepeatingOrMissingHits()
    {
        var host = await StartHostAsync(withWorkbench: true);
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var boardId = await CreateBoardAsync(host.Center, page, "长文");
            var block = string.Concat(Enumerable.Repeat("😀", 400)) + "灯下考据𠀀";
            var body = new StringBuilder();
            for (var i = 0; i < 40; i++) body.Append(block);
            var text = body.ToString();
            var fullBody = "卡片：长文\n\n" + text;
            var prefix = "卡片：长文\n\n".EnumerateRunes().Count();
            var total = fullBody.EnumerateRunes().Count();
            Assert.Equal(prefix + 40 * 405, total);
            var saved = await SaveBoardAsync(host.Center, page, boardId, 1, CardContent("长文", text));
            Assert.Equal(2, saved.GetProperty("board").GetProperty("revision").GetInt32());

            var wbKey = AppKey(host.Center, "ai.longe.workbench");
            var wbOpen = await host.Center.OpenAsync(wbKey);
            var boardKey = AppKey(host.Center, "ai.longe.baiban");
            Task<JsonElement> Read(string operation, object input) => ResourceAsync(host.Center, wbKey, wbOpen.Generation, boardKey, operation, input);

            var range = await Read("readItem", new { containerId = boardId, itemId = "c1", start = prefix + 400, end = prefix + 404 });
            Assert.Equal("灯下考据", range.GetProperty("item").GetProperty("body").GetString());
            Assert.Equal(prefix + 400, range.GetProperty("range").GetProperty("start").GetInt32());
            Assert.Equal(prefix + 404, range.GetProperty("range").GetProperty("end").GetInt32());
            var astral = await Read("readItem", new { containerId = boardId, itemId = "c1", start = prefix + 404, end = prefix + 405 });
            Assert.Equal("𠀀", astral.GetProperty("item").GetProperty("body").GetString());

            var gathered = new StringBuilder();
            int? start = 0;
            var chunks = 0;
            while (start is { } from)
            {
                var part = await Read("readItem", new { containerId = boardId, itemId = "c1", start = from });
                var piece = part.GetProperty("item").GetProperty("body").GetString()!;
                for (var i = 0; i < piece.Length; i++)
                {
                    if (char.IsHighSurrogate(piece[i]))
                    {
                        Assert.True(i + 1 < piece.Length && char.IsLowSurrogate(piece[i + 1]));
                        i++;
                    }
                    else Assert.False(char.IsLowSurrogate(piece[i]));
                }
                gathered.Append(piece);
                Assert.Equal(total, part.GetProperty("totalLength").GetInt32());
                chunks++;
                start = part.TryGetProperty("nextStart", out var next) && next.ValueKind == JsonValueKind.Number ? next.GetInt32() : null;
            }
            Assert.True(chunks >= 2);
            Assert.Equal(fullBody, gathered.ToString());

            var hits = new List<(string Item, int Start, int End)>();
            string? cursor = null;
            var pages = 0;
            do
            {
                var input = new Dictionary<string, object?> { ["containerId"] = boardId, ["query"] = "灯下考据" };
                if (cursor != null) input["cursor"] = cursor;
                var found = await Read("search", input);
                foreach (var hit in found.GetProperty("hits").EnumerateArray())
                    hits.Add((hit.GetProperty("itemId").GetString()!, hit.GetProperty("start").GetInt32(), hit.GetProperty("end").GetInt32()));
                cursor = found.TryGetProperty("nextCursor", out var nextCursor) && nextCursor.ValueKind == JsonValueKind.String ? nextCursor.GetString() : null;
                pages++;
            } while (cursor != null);
            Assert.True(pages >= 2);
            Assert.Equal(40, hits.Count);
            Assert.Equal(40, hits.Select(h => (h.Item, h.Start)).Distinct().Count());
            Assert.Equal(Enumerable.Range(0, 40).Select(i => prefix + i * 405 + 400).ToArray(), hits.Select(h => h.Start).ToArray());
            Assert.All(hits, h => Assert.Equal(h.Start + 4, h.End));
            foreach (var hit in hits)
            {
                var slice = await Read("readItem", new { containerId = boardId, itemId = hit.Item, start = hit.Start, end = hit.End });
                Assert.Equal("灯下考据", slice.GetProperty("item").GetProperty("body").GetString());
            }
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-11.
    [Fact]
    public async Task SaveWritesMarkdownCopyAndRenameReplacesOldFile()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var boardId = await CreateBoardAsync(host.Center, page, "项目计划");
            var content = JsonBytes(new
            {
                frames = new object[]
                {
                    new { id = "f1", x = 0, y = 0, w = 1000, h = 1000, title = "背景", note = "说明\n里面有：\n背景备注", color = "" },
                    new { id = "f2", x = 1200, y = 0, w = 500, h = 500, title = "材料", note = "里面有：\n不能删掉的说明", color = "" }
                },
                cards = new object[]
                {
                    new { id = "c1", kind = "card", x = 100, y = 100, w = 264, h = 90, color = "", title = "要点", body = "第一行\n第二行", status = "idea", owner = "", parentId = "" }
                },
                edges = Array.Empty<object>()
            });
            await SaveBoardAsync(host.Center, page, boardId, 1, content);
            var tail = $"-{boardId[2..]}.md";
            var textDir = Path.Combine(PrivateDir, "text");
            var oldFile = Path.Combine(textDir, "项目计划" + tail);
            Assert.True(File.Exists(oldFile));
            var markdown = File.ReadAllText(oldFile);
            Assert.Contains("# 项目计划", markdown);
            Assert.Contains("## 背景", markdown);
            Assert.Contains("说明\n里面有：\n背景备注", markdown);
            Assert.Contains("里面有：\n不能删掉的说明", markdown);
            Assert.DoesNotContain("- 卡片：要点", markdown);
            Assert.Contains("要点", markdown);
            Assert.Contains("第一行", markdown);

            var renamed = await AskAsync(host.Center, page, "renameBoard", new { boardId, name = "改名后的计划" });
            Assert.Equal("改名后的计划", renamed.GetProperty("board").GetProperty("name").GetString());
            var newFile = Path.Combine(textDir, "改名后的计划" + tail);
            Assert.True(File.Exists(newFile));
            Assert.False(File.Exists(oldFile));
            Assert.Single(Directory.GetFiles(textDir, "*" + tail));
            Assert.Contains("# 改名后的计划", File.ReadAllText(newFile));
            // Sixty of these take 240 bytes, and with its end the file name would be too long for the disk.
            var longest = string.Concat(Enumerable.Repeat("😀", 60));
            AssertNotRefused(await AskAsync(host.Center, page, "renameBoard", new { boardId, name = longest }));
            var only = Assert.Single(Directory.GetFiles(textDir, "*" + tail));
            Assert.StartsWith("😀😀", Path.GetFileName(only));
            Assert.Contains("# " + longest, File.ReadAllText(only));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-2. Good JSON can still hold no board. It is neither accepted nor opened, and nothing is written over it.
    [Fact]
    public async Task ContentThatIsNoBoardIsRefusedOnSaveAndUnreadableOnDisk()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var boardId = await CreateBoardAsync(host.Center, page, "形状不对");
            foreach (var bad in new[]
            {
                "[]", "{}", """{"frames":[],"cards":{},"edges":[]}""", """{"frames":[],"cards":[7],"edges":[]}""",
                """{"frames":[],"cards":[{"kind":"card"}],"edges":[]}""", """{"frames":[{"id":"x"}],"cards":[{"id":"x"}],"edges":[]}"""
            })
                Assert.Equal("bad_board", RefusedBy(await SaveBoardAsync(host.Center, page, boardId, 1, Encoding.UTF8.GetBytes(bad))));
            host.Center.LeaveWiring(page);
            await host.DisposeAsync();

            var file = Path.Combine(PrivateDir, "boards", boardId + ".json");
            var stored = JsonNode.Parse(File.ReadAllText(file))!;
            stored["board"]!["cards"] = new JsonObject();
            File.WriteAllText(file, stored.ToJsonString(Relaxed));
            var before = File.ReadAllBytes(file);
            host = await StartHostAsync();
            page = await OpenBoardPageAsync(host.Center);
            Assert.Equal("unreadable", RefusedBy(await AskAsync(host.Center, page, "readBoard", new { boardId })));
            Assert.Equal("unreadable", RefusedBy(await SaveBoardAsync(host.Center, page, boardId, 1, CardContent("新", "盖上去"))));
            Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(file)));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-2, R-3, R-5. The boards themselves know their names, and what was given up has nothing left to come back from.
    [Fact]
    public async Task LostIndexKeepsNewNamesAndGivenUpBoardsStayAway()
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var renamed = await CreateBoardAsync(host.Center, page, "旧名字");
            var forgotten = await CreateBoardAsync(host.Center, page, "彻底删掉的");
            var halfway = await CreateBoardAsync(host.Center, page, "删到一半断了电");
            AssertNotRefused(await AskAsync(host.Center, page, "renameBoard", new { boardId = renamed, name = "新名字" }));
            foreach (var boardId in new[] { forgotten, halfway }) await AskAsync(host.Center, page, "deleteBoard", new { boardId });
            await AskAsync(host.Center, page, "forgetBoard", new { boardId = forgotten });
            host.Center.LeaveWiring(page);
            await host.DisposeAsync();

            File.Delete(Path.Combine(PrivateDir, "boards", halfway + ".json"));
            host = await StartHostAsync();
            page = await OpenBoardPageAsync(host.Center);
            var state = await AskAsync(host.Center, page, "state", new { });
            Assert.Empty(state.GetProperty("deleted").EnumerateArray());
            host.Center.LeaveWiring(page);
            await host.DisposeAsync();

            File.WriteAllText(Path.Combine(PrivateDir, "index.json"), "");
            host = await StartHostAsync();
            page = await OpenBoardPageAsync(host.Center);
            state = await AskAsync(host.Center, page, "state", new { });
            var only = Assert.Single(state.GetProperty("boards").EnumerateArray());
            Assert.Equal((renamed, "新名字"), (only.GetProperty("id").GetString(), only.GetProperty("name").GetString()));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-4. A copy that was cut off is made again, in its header or behind it. An empty board leaves none.
    [Theory]
    [InlineData(40)]
    [InlineData(-3)]
    public async Task CutOffDailyCopyIsMadeAgainAndEmptyBoardLeavesNone(int length)
    {
        var host = await StartHostAsync();
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var boardId = await CreateBoardAsync(host.Center, page, "断过电");
            var emptyId = await CreateBoardAsync(host.Center, page, "空的");
            var first = CardContent("一", "断电以前");
            await SaveBoardAsync(host.Center, page, boardId, 1, first);
            host.Center.LeaveWiring(page);
            await host.DisposeAsync();

            var yesterday = DateTimeOffset.Now.AddDays(-1);
            AgeBoard(boardId, yesterday);
            AgeBoard(emptyId, yesterday);
            WriteCopyFile(boardId, DayOf(yesterday));
            var copy = Path.Combine(PrivateDir, "copies", boardId, DayOf(yesterday) + ".json");
            var whole = File.ReadAllBytes(copy);
            File.WriteAllBytes(copy, whole[..(length < 0 ? whole.Length + length : length)]);
            host = await StartHostAsync();
            page = await OpenBoardPageAsync(host.Center);
            AssertNotRefused(await SaveBoardAsync(host.Center, page, boardId, 2, CardContent("二", "第二天")));
            AssertNotRefused(await SaveBoardAsync(host.Center, page, emptyId, 1, CardContent("三", "第二天才写")));
            var restored = await AskAsync(host.Center, page, "copyBoard", new { boardId, day = DayOf(yesterday), name = "找回来的" });
            AssertNotRefused(restored);
            var (content, _) = await ReadBoardAsync(host.Center, page, restored.GetProperty("board").GetProperty("id").GetString()!);
            Assert.True(first.AsSpan().SequenceEqual(content));
            Assert.Empty((await AskAsync(host.Center, page, "copies", new { boardId = emptyId })).GetProperty("copies").EnumerateArray());
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-10. The end of a long title is found, odd sizes do not stop the reading, and a page of hits goes on after an edit.
    [Fact]
    public async Task AgentFindsEndOfLongTitleReadsOddSizesAndGoesOnAfterEdit()
    {
        var host = await StartHostAsync(withWorkbench: true);
        try
        {
            var page = await OpenBoardPageAsync(host.Center);
            var boardId = await CreateBoardAsync(host.Center, page, "边写边找");
            static object Card(int n, int y) => new { id = "c" + n, kind = "card", x = 0, y, w = 264, h = -50, color = "", title = "第 " + n + " 张", body = "灯下考据" };
            byte[] Content(IEnumerable<object> cards) => JsonBytes(new
            {
                frames = new object[] { new { id = "f1", x = -100, y = -1000, w = 600, h = 9000, title = new string('很', 100) + "尾巴上的词", note = "", color = "" } },
                cards = cards.ToArray(),
                edges = Array.Empty<object>()
            });
            var cards = Enumerable.Range(1, 45).Select(n => Card(n, n * 100)).ToList();
            await SaveBoardAsync(host.Center, page, boardId, 1, Content(cards));

            var wbKey = AppKey(host.Center, "ai.longe.workbench");
            var wbOpen = await host.Center.OpenAsync(wbKey);
            var boardKey = AppKey(host.Center, "ai.longe.baiban");
            Task<JsonElement> Read(string operation, object input) => ResourceAsync(host.Center, wbKey, wbOpen.Generation, boardKey, operation, input);

            var tail = Assert.Single((await Read("search", new { containerId = boardId, query = "尾巴上的词" })).GetProperty("hits").EnumerateArray());
            Assert.Equal("f1", tail.GetProperty("itemId").GetString());
            var part = await Read("readItem", new { containerId = boardId, itemId = "f1", start = tail.GetProperty("start").GetInt32(), end = tail.GetProperty("end").GetInt32() });
            Assert.Equal("尾巴上的词", part.GetProperty("item").GetProperty("body").GetString());

            var found = await Read("search", new { containerId = boardId, query = "灯下考据" });
            var ids = found.GetProperty("hits").EnumerateArray().Select(hit => hit.GetProperty("itemId").GetString()!).ToList();
            var cursor = found.GetProperty("nextCursor").GetString();
            // Someone writes on the board between two pages, above everything else.
            cards.Insert(0, Card(99, -500));
            await SaveBoardAsync(host.Center, page, boardId, 2, Content(cards));
            while (cursor != null)
            {
                found = await Read("search", new { containerId = boardId, query = "灯下考据", cursor });
                ids.AddRange(found.GetProperty("hits").EnumerateArray().Select(hit => hit.GetProperty("itemId").GetString()!));
                cursor = found.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            }
            Assert.Equal(Enumerable.Range(1, 45).Select(n => "c" + n), ids);
            await Assert.ThrowsAsync<HostError>(() => Read("search", new { containerId = boardId, query = "灯下考据", cursor = "gone:0" }));
            host.Center.LeaveWiring(page);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    // R-14, R-104, D-150, A-18. Creating a board directly from "送到白板" is atomic and idempotent on retry.
    [Fact]
    public async Task A18_D150_ReceiveSurfaceCreatesNewBoardAtomicallyAndReplaysIdempotently()
    {
        await using var host = await StartHostAsync(withWorkbench: true);
        var wbKey = AppKey(host.Center, "ai.longe.workbench");
        var wbIdentity = host.Center.BundledWorkbenchIdentity()!;
        var wbOpen = await host.Center.OpenAsync(wbKey);
        const string validUi = """
            {"version":"1.0","createSurface":{
              "surfaceId":"loan-new-board",
              "catalogId":"https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json",
              "dataModel":{"w":90},
              "components":[{"id":"root","component":"Column","children":["amount"]},
                {"id":"amount","component":"Slider","label":"贷款金额","unit":"万元","min":20,"max":300,"step":5,"value":{"@path":"/w"}}]}}
            """;
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(validUi));

        // Starts with zero boards; surfaceBoards returns an empty array cleanly.
        var initialBoards = await host.Center.SurfaceBoardAsync(null, null, false, JsonSerializer.SerializeToElement(new { }, Relaxed), CancellationToken.None);
        AssertNotRefused(initialBoards);
        Assert.Empty(initialBoards.GetProperty("boards").EnumerateArray());

        // Reject mutually exclusive or invalid inputs without creating any board.
        var badBoth = await host.Center.SurfaceBoardAsync(wbIdentity, wbOpen.Generation, true, JsonSerializer.SerializeToElement(new
        {
            boardId = "b-0123456789ab",
            @base = 1,
            createBoard = true,
            boardName = "冲突",
            requestId = "req-bad-both",
            title = "月供试算",
            payload
        }, Relaxed), CancellationToken.None);
        Assert.Equal("bad_input", RefusedBy(badBoth));

        var badName = await host.Center.SurfaceBoardAsync(wbIdentity, wbOpen.Generation, true, JsonSerializer.SerializeToElement(new
        {
            createBoard = true,
            boardName = "   ",
            requestId = "req-bad-name",
            title = "月供试算",
            payload
        }, Relaxed), CancellationToken.None);
        Assert.Equal("bad_name", RefusedBy(badName));

        // Atomic createBoard + receiveSurface succeeds with zero prior boards.
        var delivered = await host.Center.SurfaceBoardAsync(wbIdentity, wbOpen.Generation, true, JsonSerializer.SerializeToElement(new
        {
            createBoard = true,
            boardName = "家装预算",
            requestId = "req-create-1",
            title = "月供试算",
            payload
        }, Relaxed), CancellationToken.None);
        AssertNotRefused(delivered);
        var createdBoardId = delivered.GetProperty("boardId").GetString()!;
        var createdCardId = delivered.GetProperty("cardId").GetString()!;
        Assert.StartsWith("b-", createdBoardId);
        Assert.Equal(1, delivered.GetProperty("revision").GetInt32());

        // Idempotent retry with the same requestId returns the exact same board and card without creating a second board.
        var replay = await host.Center.SurfaceBoardAsync(wbIdentity, wbOpen.Generation, true, JsonSerializer.SerializeToElement(new
        {
            createBoard = true,
            boardName = "家装预算",
            requestId = "req-create-1",
            title = "月供试算",
            payload
        }, Relaxed), CancellationToken.None);
        AssertNotRefused(replay);
        Assert.Equal(createdBoardId, replay.GetProperty("boardId").GetString());
        Assert.Equal(createdCardId, replay.GetProperty("cardId").GetString());
        Assert.Equal(1, replay.GetProperty("revision").GetInt32());

        // Conflicting replay (same requestId, different boardName) is refused.
        var conflict = await host.Center.SurfaceBoardAsync(wbIdentity, wbOpen.Generation, true, JsonSerializer.SerializeToElement(new
        {
            createBoard = true,
            boardName = "另一块板",
            requestId = "req-create-1",
            title = "月供试算",
            payload
        }, Relaxed), CancellationToken.None);
        Assert.Equal("conflict", RefusedBy(conflict));

        // Verify exactly one board exists and contains the centered surface card.
        var boardsAfter = await host.Center.SurfaceBoardAsync(null, null, false, JsonSerializer.SerializeToElement(new { }, Relaxed), CancellationToken.None);
        var only = Assert.Single(boardsAfter.GetProperty("boards").EnumerateArray());
        Assert.Equal(createdBoardId, only.GetProperty("id").GetString());
        Assert.Equal("家装预算", only.GetProperty("name").GetString());
        Assert.Equal(1, only.GetProperty("revision").GetInt32());

        var page = await OpenBoardPageAsync(host.Center);
        var (content, _) = await ReadBoardAsync(host.Center, page, createdBoardId);
        using var doc = JsonDocument.Parse(content);
        var card = Assert.Single(doc.RootElement.GetProperty("cards").EnumerateArray());
        Assert.Equal(createdCardId, card.GetProperty("id").GetString());
        Assert.Equal("surface", card.GetProperty("kind").GetString());
        Assert.Equal("月供试算", card.GetProperty("title").GetString());
        Assert.Equal(-220, card.GetProperty("x").GetInt32());
        Assert.Equal(-208, card.GetProperty("y").GetInt32());
        host.Center.LeaveWiring(page);
    }

    private string PrivateDir => Path.Combine(home, "bundled-ai.longe.baiban-v1", "private");

    private sealed class Host(HostRuntime runtime, BuiltinServices services, ApplicationCenter center) : IAsyncDisposable
    {
        private bool disposed;
        internal HostRuntime Runtime { get; } = runtime;
        internal BuiltinServices Services { get; } = services;
        internal ApplicationCenter Center { get; } = center;

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            await Center.DisposeAsync();
            await Runtime.DisposeAsync();
        }
    }

    private async Task<Host> StartHostAsync(bool withWorkbench = false)
    {
        var services = new BuiltinServices(home);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        await center.StartAsync();
        await EnsureBundledAsync(center, services, withWorkbench);
        return new Host(runtime, services, center);
    }

    private static async Task EnsureBundledAsync(ApplicationCenter center, BuiltinServices services, bool withWorkbench)
    {
        var byId = services.Included.ToDictionary(
            b => VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId,
            b => b.Bundle, StringComparer.Ordinal);
        var wanted = withWorkbench ? new[] { "ai.longe.workbench", "ai.longe.baiban" } : new[] { "ai.longe.baiban" };
        foreach (var id in wanted)
            if (center.State().Applications.All(a => a.Id != id))
                await InstallBundleAsync(center, byId[id]);
    }

    private static async Task<string> InstallBundleAsync(ApplicationCenter center, SignedBundle bundle)
    {
        var preview = center.Inspect(bundle);
        var change = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
        var decision = new Decision(preview.Key, change, bundle, preview.Seal);
        var trial = center.PrepareTrial(decision);
        var receipt = await center.ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) });
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    private async Task<Host> RestartHostAsync(Host old, bool withWorkbench = false)
    {
        await old.DisposeAsync();
        return await StartHostAsync(withWorkbench);
    }

    private static void AssertNotRefused(JsonElement reply)
    {
        if (reply.TryGetProperty("refused", out var refused)) Assert.Fail($"refused: {refused}");
    }

    private static string AppKey(ApplicationCenter center, string id) =>
        center.State().Applications.Single(a => a.Id == id).Key;

    private static async Task<WiringPage> OpenBoardPageAsync(ApplicationCenter center)
    {
        var key = AppKey(center, "ai.longe.baiban");
        var opened = await center.OpenAsync(key);
        return center.AttendWiring(key, opened.Generation, opened.Token, _ => { });
    }

    private static async Task<JsonElement> AskAsync(ApplicationCenter center, WiringPage page, string operation, object input) =>
        await center.CallWorkerAsync(page, operation, JsonSerializer.SerializeToElement(input, Relaxed));

    private static async Task<JsonElement> ResourceAsync(ApplicationCenter center, string workbenchKey, long generation,
        string providerKey, string operation, object input) =>
        await center.CallResourceWiringAsync(workbenchKey, generation, providerKey, operation, JsonSerializer.SerializeToElement(input, Relaxed));

    private static string RefusedBy(JsonElement response)
    {
        if (!response.TryGetProperty("refused", out var code)) Assert.Fail($"not refused: {response}");
        return code.GetString()!;
    }

    private static async Task<string> CreateBoardAsync(ApplicationCenter center, WiringPage page, string name)
    {
        var reply = await AskAsync(center, page, "createBoard", new { name });
        AssertNotRefused(reply);
        return reply.GetProperty("board").GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> SaveBoardAsync(ApplicationCenter center, WiringPage page, string boardId, int baseRevision, byte[] content)
    {
        string? upload = null;
        var answer = default(JsonElement);
        for (var offset = 0; offset < content.Length; offset += PartBytes)
        {
            var length = Math.Min(PartBytes, content.Length - offset);
            var input = new Dictionary<string, object?>
            {
                ["boardId"] = boardId,
                ["base"] = baseRevision,
                ["chunk"] = Convert.ToBase64String(content, offset, length),
                ["offset"] = offset,
                ["total"] = content.Length
            };
            if (upload != null) input["upload"] = upload;
            answer = await AskAsync(center, page, "saveBoard", input);
            if (answer.TryGetProperty("refused", out _)) return answer;
            if (!answer.TryGetProperty("board", out _))
            {
                upload = answer.GetProperty("upload").GetString()!;
                Assert.Equal(offset + length, answer.GetProperty("next").GetInt32());
            }
        }
        Assert.True(answer.TryGetProperty("board", out _), answer.ToString());
        return answer;
    }

    private static async Task<(byte[] Content, JsonElement Board)> ReadBoardAsync(ApplicationCenter center, WiringPage page, string boardId)
    {
        using var stream = new MemoryStream();
        var first = await AskAsync(center, page, "readBoard", new Dictionary<string, object?> { ["boardId"] = boardId });
        AssertNotRefused(first);
        var board = first.GetProperty("board");
        var revision = board.GetProperty("revision").GetInt32();
        stream.Write(Convert.FromBase64String(first.GetProperty("chunk").GetString()!));
        int? next = first.TryGetProperty("next", out var nextValue) && nextValue.ValueKind == JsonValueKind.Number ? nextValue.GetInt32() : null;
        while (next is { } offset)
        {
            var more = await AskAsync(center, page, "readBoard",
                new Dictionary<string, object?> { ["boardId"] = boardId, ["offset"] = offset, ["revision"] = revision });
            AssertNotRefused(more);
            stream.Write(Convert.FromBase64String(more.GetProperty("chunk").GetString()!));
            next = more.TryGetProperty("next", out var moreNext) && moreNext.ValueKind == JsonValueKind.Number ? moreNext.GetInt32() : null;
        }
        return (stream.ToArray(), board);
    }

    private static byte[] JsonBytes(object value) => JsonSerializer.SerializeToUtf8Bytes(value, Relaxed);

    private static byte[] CardContent(string title, string body) => JsonBytes(new
    {
        frames = Array.Empty<object>(),
        cards = new object[] { new { id = "c1", kind = "card", x = 0, y = 0, w = 264, h = 90, color = "", title, body } },
        edges = Array.Empty<object>()
    });

    private static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string DayOf(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void AgeBoard(string boardId, DateTimeOffset when)
    {
        var stamp = Stamp(when);
        var path = Path.Combine(PrivateDir, "boards", boardId + ".json");
        var text = File.ReadAllText(path);
        var old = JsonNode.Parse(text)!["updatedAt"]!.GetValue<string>();
        var token = $"\"updatedAt\":\"{old}\"";
        var at = text.IndexOf(token, StringComparison.Ordinal);
        Assert.True(at >= 0);
        File.WriteAllText(path, text[..at] + $"\"updatedAt\":\"{stamp}\"" + text[(at + token.Length)..]);

        var indexFile = Path.Combine(PrivateDir, "index.json");
        var index = JsonNode.Parse(File.ReadAllText(indexFile))!;
        index["boards"]!.AsArray().Single(entry => entry!["id"]!.GetValue<string>() == boardId)!["updatedAt"] = stamp;
        File.WriteAllText(indexFile, index.ToJsonString(Relaxed));
    }

    private void WriteCopyFile(string boardId, string day)
    {
        var folder = Path.Combine(PrivateDir, "copies", boardId);
        Directory.CreateDirectory(folder);
        var source = Path.Combine(PrivateDir, "boards", boardId + ".json");
        var text = File.ReadAllText(source);
        var old = JsonNode.Parse(text)!["updatedAt"]!.GetValue<string>();
        var token = $"\"updatedAt\":\"{old}\"";
        var at = text.IndexOf(token, StringComparison.Ordinal);
        Assert.True(at >= 0);
        File.WriteAllText(Path.Combine(folder, day + ".json"),
            text[..at] + $"\"updatedAt\":\"{day}T12:00:00.000Z\"" + text[(at + token.Length)..]);
    }

    private static JsonElement ItemOf(JsonElement reply, string id) =>
        reply.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("id").GetString() == id);

    private static void AssertNoContainer(JsonElement reply)
    {
        Assert.False(reply.TryGetProperty("container", out var container) && container.ValueKind != JsonValueKind.Null);
    }
}
