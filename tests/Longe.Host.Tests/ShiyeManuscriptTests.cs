using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>M15 #339 Part 1, M15-11 / M15-12 / M15-14, Shiye S-23..S-25, R-16..R-18, A-49..A-53.
/// End-to-end Host + real bundled <c>Longe.Shiye.Worker</c> + <c>AgentDesk</c> tests for:
/// 1) Manuscript container CRUD alongside notebooks, independent deep-copy from notebook (editing manuscript
///    leaves source notebook verbatim unchanged), lastPublished null slot (no diff history), and R-43 export.
/// 2) Paragraph provenance evolution: accepted model insert -> model; user 1-char edit -> model_edited;
///    split -> neither human; merge(human, model) -> model &amp; merge(human, model_edited) -> model_edited;
///    paste -> human / paste into model -> model_edited; worker anti-downgrade guard.
/// 3) Seamless #336 read/search/code-point range on manuscript volumes and #338 write-side diff cards
///    with same-turn same-volume multi-edit merging into ONE diff card (unaccepted = zero mutation).</summary>
public sealed class ShiyeManuscriptTests : IDisposable
{
    private readonly string home;
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));

    public ShiyeManuscriptTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-manuscript-host-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(false, []));
    }

    public void Dispose()
    {
        try { Directory.Delete(home, true); } catch { }
    }

    private static Completion Comp(string text, params ToolCall[] calls) => new(text, calls, new(10, 5));

    private sealed class StubModel(Func<Turn, Completion> respond) : IModel
    {
        public ModelProfile Profile { get; } = new("practice", "测试模型", "本机", false, 262144, 16384, true, 200 * 1024);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            var c = respond(turn);
            if (!string.IsNullOrEmpty(c.Text)) onText(c.Text);
            return Task.FromResult(c);
        }
    }

    private static JsonElement Elem(object o) => JsonSerializer.SerializeToElement(o);

    /// <summary>What the trusted dialog sends: the decision together with the digest of the text it is showing.</summary>
    private static JsonElement AcceptInput(AgentDesk desk, string session, string cardId)
    {
        var shown = AsJson(desk.Invoke("resourceWriteCard", Elem(new { session, cardId }), true));
        return Elem(new { session, cardId, accept = true, proposedDigest = shown.GetProperty("proposedDigest").GetString() });
    }

    private static JsonElement AsJson(object value) =>
        value is JsonElement je ? je : JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static async Task<string> InstallBundleAsync(ApplicationCenter center, SignedBundle bundle)
    {
        var preview = center.Inspect(bundle);
        var change = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
        var trial = center.PrepareTrial(new Decision(preview.Key, change, bundle, preview.Seal));
        var receipt = await center.ApplyAsync(new Decision(preview.Key, change, bundle, preview.Seal, new TrialResult(trial.Stamp, true)));
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    private static async Task<(string WbKey, string ShiyeKey)> InstallBundledAsync(ApplicationCenter center, IApplicationServices services)
    {
        var byId = services.Included.ToDictionary(
            b => VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId,
            b => b.Bundle, StringComparer.Ordinal);
        return (await InstallBundleAsync(center, byId["ai.longe.workbench"]),
                await InstallBundleAsync(center, byId["ai.longe.shiye"]));
    }

    [Fact]
    public async Task A49_CopyNotebookToManuscript_IndependentCopy_VolumeReorder_Metadata_AndR43Export()
    {
        var services = new BuiltinServices(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        await center.StartAsync();

        var (_, shiyeKey) = await InstallBundledAsync(center, services);
        var shiyeOpen = await center.OpenAsync(shiyeKey);
        var page = center.AttendWiring(shiyeKey, shiyeOpen.Generation, shiyeOpen.Token, _ => { });
        try
        {
            var st = await center.CallWorkerAsync(page, "state", Elem(new { from = 0 }));
            var rev = st.GetProperty("revision").GetInt64();

            // Seed notebook with two notes.
            var bk = await center.CallWorkerAsync(page, "createBook", Elem(new { name = "原笔记本", revision = rev }));
            rev = bk.GetProperty("revision").GetInt64();
            var bookId = bk.GetProperty("book").GetProperty("id").GetString()!;

            const string note1Body = "原笔第一段。\n\n原笔第二段。";
            var n1 = await center.CallWorkerAsync(page, "saveNote", Elem(new
            {
                bookId, title = "甲篇", chunk = note1Body, offset = 0, total = note1Body.Length, commit = true, revision = rev
            }));
            rev = n1.GetProperty("revision").GetInt64();
            var note1Id = n1.GetProperty("note").GetProperty("id").GetString()!;

            const string note2Body = "原笔乙篇正文。";
            var n2 = await center.CallWorkerAsync(page, "saveNote", Elem(new
            {
                bookId, title = "乙篇", chunk = note2Body, offset = 0, total = note2Body.Length, commit = true, revision = rev
            }));
            rev = n2.GetProperty("revision").GetInt64();

            // Copy notebook into an independent manuscript (S-23 / R-16).
            var copied = await center.CallWorkerAsync(page, "copyBookToManuscript", Elem(new
            {
                bookId,
                title = "山谷书稿",
                author = "李山人",
                summary = "由笔记本整理而来的独立书稿副本。",
                coverColor = "zhusha",
                revision = rev
            }));
            rev = copied.GetProperty("revision").GetInt64();
            var ms = copied.GetProperty("manuscript");
            var msId = ms.GetProperty("id").GetString()!;
            Assert.StartsWith("ms_", msId, StringComparison.Ordinal);
            Assert.Equal("山谷书稿", ms.GetProperty("title").GetString());
            Assert.Equal("李山人", ms.GetProperty("author").GetString());
            Assert.Equal("zhusha", ms.GetProperty("coverColor").GetString());
            Assert.Equal(bookId, ms.GetProperty("sourceBookId").GetString());
            Assert.False(ms.GetProperty("hasLastPublished").GetBoolean());

            // Verify volumes & human provenance on copied paragraphs.
            var msDetail = await center.CallWorkerAsync(page, "manuscript", Elem(new { manuscriptId = msId, from = 0 }));
            var vols = msDetail.GetProperty("volumes");
            Assert.Equal(2, vols.GetArrayLength());
            var vol1Id = vols[0].GetProperty("id").GetString()!;
            var vol2Id = vols[1].GetProperty("id").GetString()!;
            Assert.Equal("甲篇", vols[0].GetProperty("title").GetString());
            Assert.Equal("乙篇", vols[1].GetProperty("title").GetString());

            var v1 = await center.CallWorkerAsync(page, "volume", Elem(new { manuscriptId = msId, volumeId = vol1Id, from = 0 }));
            var paras = v1.GetProperty("paragraphs");
            Assert.Equal(2, paras.GetArrayLength());
            Assert.All(paras.EnumerateArray(), p =>
            {
                Assert.StartsWith("p_", p.GetProperty("id").GetString()!, StringComparison.Ordinal);
                Assert.Equal("human", p.GetProperty("provenance").GetString());
            });

            // Mutate manuscript: update metadata, edit volume 1, add volume 3, reorder volumes!
            var upd = await center.CallWorkerAsync(page, "updateManuscript", Elem(new
            {
                manuscriptId = msId, title = "山谷书稿·修订", author = "李山人", summary = "修订简介", coverColor = "mosong", revision = rev
            }));
            rev = upd.GetProperty("revision").GetInt64();

            var savePayload = JsonSerializer.Serialize(new
            {
                paragraphs = new[]
                {
                    new { id = paras[0].GetProperty("id").GetString(), text = "书稿已彻底改写的第一段。", originOp = "edit", sourceIds = new[] { paras[0].GetProperty("id").GetString()! }, userEdited = true }
                }
            });
            var savedVol = await center.CallWorkerAsync(page, "saveVolume", Elem(new
            {
                manuscriptId = msId, volumeId = vol1Id, title = "第一卷·新题",
                chunk = savePayload, offset = 0, total = savePayload.Length, commit = true, revision = rev
            }));
            rev = savedVol.GetProperty("revision").GetInt64();

            var reordered = await center.CallWorkerAsync(page, "reorderVolume", Elem(new
            {
                manuscriptId = msId, volumeId = vol2Id, toIndex = 0, revision = rev
            }));
            rev = reordered.GetProperty("revision").GetInt64();
            Assert.Equal(vol2Id, reordered.GetProperty("volumes")[0].GetProperty("id").GetString());
            Assert.Equal(vol1Id, reordered.GetProperty("volumes")[1].GetProperty("id").GetString());

            // Verify source notebook is 100% verbatim unchanged!
            var origBook = await center.CallWorkerAsync(page, "book", Elem(new { bookId, from = 0 }));
            Assert.Equal("原笔记本", origBook.GetProperty("book").GetProperty("name").GetString());
            Assert.Equal(2, origBook.GetProperty("notes").GetArrayLength());
            var origNote1 = await center.CallWorkerAsync(page, "note", Elem(new { bookId, noteId = note1Id, from = 0 }));
            Assert.Equal("甲篇", origNote1.GetProperty("note").GetProperty("title").GetString());
            Assert.Equal(note1Body, origNote1.GetProperty("text").GetString());
        }
        finally
        {
            center.LeaveWiring(page);
        }

        // Verify R-43 export ZIP includes manuscripts/<id>.json AND human-readable text in files/notes.txt!
        using var zip = new MemoryStream();
        await center.ExportFilesAsync(shiyeKey, () => zip);
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        Assert.Contains(archive.Entries, e => e.FullName.StartsWith("files/manuscripts/ms_", StringComparison.Ordinal) && e.FullName.EndsWith(".json", StringComparison.Ordinal));
        using var reader = new StreamReader(archive.GetEntry("files/notes.txt")!.Open(), Encoding.UTF8);
        var exported = await reader.ReadToEndAsync();
        Assert.Contains("山谷书稿·修订", exported, StringComparison.Ordinal);
        Assert.Contains("书稿已彻底改写的第一段。", exported, StringComparison.Ordinal);
        Assert.Contains("原笔第一段。", exported, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A50_A51_A53_ManuscriptSearchRange_MultiEditSingleCard_ProvenanceMonotonicity_AndAntiDowngrade()
    {
        var services = new BuiltinServices(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        await center.StartAsync();

        var (wbKey, shiyeKey) = await InstallBundledAsync(center, services);
        var wbOpen = await center.OpenAsync(wbKey);

        // Seed a manuscript with 1 volume containing 2 human paragraphs (including CJK Extension B surrogate pair 𠀀).
        var shiyeOpen = await center.OpenAsync(shiyeKey);
        var page = center.AttendWiring(shiyeKey, shiyeOpen.Generation, shiyeOpen.Token, _ => { });
        string msId, volId, p1Id, p2Id;
        long rev;
        try
        {
            rev = (await center.CallWorkerAsync(page, "state", Elem(new { from = 0 }))).GetProperty("revision").GetInt64();
            var created = await center.CallWorkerAsync(page, "createManuscript", Elem(new
            {
                title = "灯下试稿", author = "著者", summary = "测试来源标记与读写接口", coverColor = "qingliu", revision = rev
            }));
            rev = created.GetProperty("revision").GetInt64();
            msId = created.GetProperty("manuscript").GetProperty("id").GetString()!;
            var msInfo = await center.CallWorkerAsync(page, "manuscript", Elem(new { manuscriptId = msId, from = 0 }));
            volId = msInfo.GetProperty("volumes")[0].GetProperty("id").GetString()!;

            var initParas = JsonSerializer.Serialize(new
            {
                paragraphs = new[]
                {
                    new { id = (string?)null, text = "第一段人写含生僻字𠀀检索词。", originOp = "new", sourceIds = Array.Empty<string>(), userEdited = false },
                    new { id = (string?)null, text = "第二段原封不动。", originOp = "new", sourceIds = Array.Empty<string>(), userEdited = false }
                }
            });
            var saved = await center.CallWorkerAsync(page, "saveVolume", Elem(new
            {
                manuscriptId = msId, volumeId = volId, title = "第一卷",
                chunk = initParas, offset = 0, total = initParas.Length, commit = true, revision = rev
            }));
            rev = saved.GetProperty("revision").GetInt64();
            var vol = await center.CallWorkerAsync(page, "volume", Elem(new { manuscriptId = msId, volumeId = volId, from = 0 }));
            p1Id = vol.GetProperty("paragraphs")[0].GetProperty("id").GetString()!;
            p2Id = vol.GetProperty("paragraphs")[1].GetProperty("id").GetString()!;
        }
        finally
        {
            center.LeaveWiring(page);
        }

        // 1. Verify #336 read/search/code-point range on the manuscript container!
        var containers = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "listContainers", Elem(new { }));
        Assert.Contains(containers.GetProperty("containers").EnumerateArray(), c => c.GetProperty("id").GetString() == msId);

        var searchRes = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "search",
            Elem(new { containerId = msId, query = "𠀀检索词" }));
        var hit = Assert.Single(searchRes.GetProperty("hits").EnumerateArray());
        Assert.Equal(volId, hit.GetProperty("itemId").GetString());
        Assert.Equal("secret", searchRes.GetProperty("sensitivity").GetString());

        // Code-point slice around surrogate pair 𠀀 (index 9 in code points) never splits surrogate pair!
        var ranged = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "readItem",
            Elem(new { containerId = msId, itemId = volId, start = 9, end = 13 }));
        Assert.Equal("𠀀检索词", ranged.GetProperty("item").GetProperty("body").GetString());
        var volDigest0 = ranged.GetProperty("digest").GetString()!;

        // 2. Agent proposes TWO edits to the SAME volume in ONE turn: edit p1 + append p3 -> merged into ONE diff card!
        const string editP1Only = "第一段经模型润色含生僻字𠀀检索词。\n\n第二段原封不动。";
        const string appendP3Only = "第一段人写含生僻字𠀀检索词。\n\n第二段原封不动。\n\n第三段由模型补写的新内容。";
        var model = new StubModel(turn =>
        {
            if (turn.Messages.Any(m => m.Role == "tool")) return Comp("已合并提交差异卡。");
            return Comp("",
                new ToolCall("m1", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = msId, mode = "update", itemId = volId, expectedDigest = volDigest0,
                    title = "第一卷", body = editP1Only
                })),
                new ToolCall("m2", "propose_resource_write", JsonSerializer.Serialize(new
                {
                    containerId = msId, mode = "update", itemId = volId, expectedDigest = volDigest0,
                    title = "第一卷", body = appendP3Only
                })));
        });

        var bridge = new HostResourceBridge(center, wbKey, wbOpen.Generation);
        await using var desk = new AgentDesk(
            new DeskBinding("ai.longe.workbench@" + wbKey, Path.Combine(home, "desk-ms"), wbOpen.Generation,
                new string('d', 64), ["sessions@1", "agent@1"], "", (a, _) => { a(); return Task.CompletedTask; })
            { ExternalResources = bridge },
            [model], workspaceTools: false);

        var sid = Guid.NewGuid().ToString("N");
        desk.Invoke("create", Elem(new { session = sid, tutorial = true }), false);
        var provs = AsJson(desk.Invoke("resourceWriteProviders", Elem(new { session = sid }), true));
        var prov = provs.GetProperty("providers")[0];
        var listed = AsJson(await desk.ResourceWriteContainersHostAsync(
            Elem(new { session = sid, providerKey = prov.GetProperty("appKey").GetString(), stamp = prov.GetProperty("stamp").GetString() }), default));
        desk.Invoke("resourceWriteGrant", Elem(new
        {
            session = sid, providerKey = prov.GetProperty("appKey").GetString(),
            choice = listed.GetProperty("choice").GetString(),
            resourceId = msId, resourceLabel = "灯下试稿", executor = "longe"
        }), true);

        async Task SubmitTurnAsync(string prompt)
        {
            var s0 = AsJson(desk.Invoke("snapshot", Elem(new { session = sid, after = 0 }), false));
            desk.Invoke("draft", Elem(new { session = sid, version = s0.GetProperty("draftVersion").GetInt64(), text = prompt }), false);
            var s1 = AsJson(desk.Invoke("snapshot", Elem(new { session = sid, after = 0 }), false));
            desk.Invoke("submit", Elem(new
            {
                session = sid, request = Guid.NewGuid().ToString("N"),
                expected = s1.GetProperty("seq").GetInt64(),
                draftVersion = s1.GetProperty("draftVersion").GetInt64(),
                revision = s1.GetProperty("revision").GetString(),
                model = "practice", text = prompt
            }), false);
            for (var i = 0; i < 200; i++)
            {
                if (!AsJson(desk.Invoke("snapshot", Elem(new { session = sid, after = 0 }), false)).GetProperty("busy").GetBoolean()) return;
                await Task.Delay(30);
            }
            throw new TimeoutException("Turn did not settle.");
        }

        await SubmitTurnAsync("润色第一段并补写第三段");
        var rwState = AsJson(desk.Invoke("resourceWriteState", Elem(new { session = sid }), false));
        Assert.Equal(1, rwState.GetProperty("pendingCount").GetInt32());
        var card = Assert.Single(rwState.GetProperty("cards").EnumerateArray());
        Assert.Equal(2, card.GetProperty("mergedEdits").GetInt32());
        var cardId = card.GetProperty("cardId").GetString()!;

        // Reject first: verify zero mutation to text AND provenance on disk!
        var rejected = AsJson(await desk.ResourceWriteDecideHostAsync(Elem(new { session = sid, cardId, accept = false }), default));
        Assert.Equal("rejected", rejected.GetProperty("status").GetString());
        var readAfterReject = await center.CallResourceWiringAsync(wbKey, wbOpen.Generation, shiyeKey, "readItem",
            Elem(new { containerId = msId, itemId = volId }));
        Assert.Equal(volDigest0, readAfterReject.GetProperty("digest").GetString());

        // Propose again and ACCEPT!
        await SubmitTurnAsync("再提一次供我接受");
        var cards2 = AsJson(desk.Invoke("resourceWriteState", Elem(new { session = sid }), false)).GetProperty("cards");
        var card2Id = cards2[1].GetProperty("cardId").GetString()!;
        Assert.Equal(2, cards2[1].GetProperty("mergedEdits").GetInt32());
        var accepted = AsJson(await desk.ResourceWriteDecideHostAsync(AcceptInput(desk, sid, card2Id), default));
        Assert.True(accepted.GetProperty("ok").GetBoolean());
        Assert.Equal("applied", accepted.GetProperty("status").GetString());

        // 3. Verify authoritative provenance on real Shiye disk after acceptance + user edit + split + merge + anti-downgrade!
        shiyeOpen = await center.OpenAsync(shiyeKey);
        page = center.AttendWiring(shiyeKey, shiyeOpen.Generation, shiyeOpen.Token, _ => { });
        try
        {
            var volAfter = await center.CallWorkerAsync(page, "volume", Elem(new { manuscriptId = msId, volumeId = volId, from = 0 }));
            rev = volAfter.GetProperty("revision").GetInt64();
            var ps = volAfter.GetProperty("paragraphs");
            Assert.Equal(3, ps.GetArrayLength());
            Assert.Equal(p1Id, ps[0].GetProperty("id").GetString());
            Assert.Equal("model_edited", ps[0].GetProperty("provenance").GetString());
            Assert.Equal(p2Id, ps[1].GetProperty("id").GetString());
            Assert.Equal("human", ps[1].GetProperty("provenance").GetString());
            var p3Id = ps[2].GetProperty("id").GetString()!;
            Assert.StartsWith("p_", p3Id, StringComparison.Ordinal);
            Assert.Equal("model", ps[2].GetProperty("provenance").GetString());

            // User edits 1 character in p3 (model) -> model_edited!
            var p1Text = ps[0].GetProperty("text").GetString()!;
            var p2Text = ps[1].GetProperty("text").GetString()!;
            var p3Edited = "第三段由模型补写的新内容！";
            var editPayload = JsonSerializer.Serialize(new
            {
                paragraphs = new[]
                {
                    new { id = p1Id, text = p1Text, originOp = "edit", sourceIds = new[] { p1Id }, userEdited = false },
                    new { id = p2Id, text = p2Text, originOp = "edit", sourceIds = new[] { p2Id }, userEdited = false },
                    new { id = p3Id, text = p3Edited, originOp = "edit", sourceIds = new[] { p3Id }, userEdited = true }
                }
            });
            rev = (await center.CallWorkerAsync(page, "saveVolume", Elem(new
            {
                manuscriptId = msId, volumeId = volId, title = "第一卷",
                chunk = editPayload, offset = 0, total = editPayload.Length, commit = true, revision = rev
            }))).GetProperty("revision").GetInt64();
            var volEdited = await center.CallWorkerAsync(page, "volume", Elem(new { manuscriptId = msId, volumeId = volId, from = 0 }));
            Assert.Equal("model_edited", volEdited.GetProperty("paragraphs")[2].GetProperty("provenance").GetString());

            // Split p3 (model_edited) into 2 paragraphs -> BOTH are model_edited (neither is human)!
            var splitPayload = JsonSerializer.Serialize(new
            {
                paragraphs = new[]
                {
                    new { id = (string?)p1Id, text = p1Text, originOp = "edit", sourceIds = new[] { p1Id }, userEdited = false },
                    new { id = (string?)p2Id, text = p2Text, originOp = "edit", sourceIds = new[] { p2Id }, userEdited = false },
                    new { id = (string?)p3Id, text = "第三段由模型补写", originOp = "split", sourceIds = new[] { p3Id }, userEdited = false },
                    new { id = (string?)null, text = "的新内容！", originOp = "split", sourceIds = new[] { p3Id }, userEdited = false }
                }
            });
            rev = (await center.CallWorkerAsync(page, "saveVolume", Elem(new
            {
                manuscriptId = msId, volumeId = volId, title = "第一卷",
                chunk = splitPayload, offset = 0, total = splitPayload.Length, commit = true, revision = rev
            }))).GetProperty("revision").GetInt64();
            var volSplit = await center.CallWorkerAsync(page, "volume", Elem(new { manuscriptId = msId, volumeId = volId, from = 0 }));
            var splitPs = volSplit.GetProperty("paragraphs");
            Assert.Equal(4, splitPs.GetArrayLength());
            Assert.Equal("model_edited", splitPs[2].GetProperty("provenance").GetString());
            Assert.Equal("model_edited", splitPs[3].GetProperty("provenance").GetString());
            var p4Id = splitPs[3].GetProperty("id").GetString()!;

            // Merge human (p2) + model_edited (p3) -> model_edited (never human)!
            // Also try spoofing originOp="new" on existing p4Id -> worker MUST NOT downgrade p4 to human!
            var mergeAndSpoofPayload = JsonSerializer.Serialize(new
            {
                paragraphs = new[]
                {
                    new { id = p1Id, text = p1Text, originOp = "edit", sourceIds = new[] { p1Id }, userEdited = false },
                    new { id = p2Id, text = "第二段原封不动。第三段由模型补写", originOp = "merge", sourceIds = new[] { p2Id, p3Id }, userEdited = false },
                    new { id = p4Id, text = "企图洗白成人类段落", originOp = "new", sourceIds = Array.Empty<string>(), userEdited = false }
                }
            });
            rev = (await center.CallWorkerAsync(page, "saveVolume", Elem(new
            {
                manuscriptId = msId, volumeId = volId, title = "第一卷",
                chunk = mergeAndSpoofPayload, offset = 0, total = mergeAndSpoofPayload.Length, commit = true, revision = rev
            }))).GetProperty("revision").GetInt64();
            var volFinal = await center.CallWorkerAsync(page, "volume", Elem(new { manuscriptId = msId, volumeId = volId, from = 0 }));
            var finalPs = volFinal.GetProperty("paragraphs");
            Assert.Equal("model_edited", finalPs[1].GetProperty("provenance").GetString());
            Assert.Equal("model_edited", finalPs[2].GetProperty("provenance").GetString()); // Anti-downgrade held!
        }
        finally
        {
            center.LeaveWiring(page);
        }
    }

    [Fact]
    public async Task SavingKeepsTheParagraphFormAndNeverGuessesHuman()
    {
        var services = new BuiltinServices(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        await center.StartAsync();
        var (_, shiyeKey) = await InstallBundledAsync(center, services);
        var open = await center.OpenAsync(shiyeKey);
        var page = center.AttendWiring(shiyeKey, open.Generation, open.Token, _ => { });
        try
        {
            async Task<JsonElement> Ask(string operation, object input) => await center.CallWorkerAsync(page, operation, Elem(input));
            async Task<long> Revision() => (await Ask("state", new { from = 0 })).GetProperty("revision").GetInt64();
            async Task Save(string ms, string vol, object payload)
            {
                var text = JsonSerializer.Serialize(payload);
                await Ask("saveVolume", new
                {
                    manuscriptId = ms, volumeId = vol, title = "卷", chunk = text, offset = 0, total = text.Length,
                    commit = true, revision = await Revision()
                });
            }
            async Task<(string Id, string Text, string From)[]> Read(string ms, string vol) =>
                [.. (await Ask("volume", new { manuscriptId = ms, volumeId = vol, from = 0 })).GetProperty("paragraphs").EnumerateArray()
                    .Select(p => (p.GetProperty("id").GetString()!, p.GetProperty("text").GetString()!, p.GetProperty("provenance").GetString()!))];
            string DiskFile(string id) => Directory.EnumerateFiles(home, id + ".json", SearchOption.AllDirectories).Single();

            // A note taken from a conversation, and one the model wrote through an accepted proposal.
            var bookId = (await Ask("createBook", new { name = "来源", revision = await Revision() })).GetProperty("book").GetProperty("id").GetString()!;
            foreach (var body in new[] { "【问题】\n茶怎么煎？\n\n【回答】\n先候汤，再投茶。\n\n水沸三次即止。", "模型新建的一条。" })
                await Ask("saveNote", new { bookId, title = "条", chunk = body, offset = 0, total = body.Length, commit = true, revision = await Revision() });
            var bookFile = DiskFile(bookId);
            var disk = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(bookFile))!;
            disk["notes"]![0]!["capture"] = System.Text.Json.Nodes.JsonNode.Parse("""
                {"callerIdentity":"a","dedupeKey":"k","entries":[{"role":"question","text":"茶怎么煎？"},{"role":"answer","text":"先候汤，再投茶。\n\n水沸三次即止。"}]}
                """);
            disk["notes"]![1]!["provenance"] = "model";
            File.WriteAllText(bookFile, disk.ToJsonString());

            var ms = (await Ask("copyBookToManuscript", new { bookId, revision = await Revision() })).GetProperty("manuscript").GetProperty("id").GetString()!;
            var vols = (await Ask("manuscript", new { manuscriptId = ms, from = 0 })).GetProperty("volumes");
            var first = vols[0].GetProperty("id").GetString()!;
            var copied = await Read(ms, first);
            Assert.Equal(["human", "model", "model"], copied.Select(p => p.From));
            Assert.Equal(["model"], (await Read(ms, vols[1].GetProperty("id").GetString()!)).Select(p => p.From));

            // A blank line inside a paragraph makes it two, so the stored form equals the text the model reads.
            await Save(ms, first, new
            {
                paragraphs = new object[]
                {
                    new { id = (string?)null, text = "人写一。\n\n人写二。\n", originOp = "paste", sourceIds = Array.Empty<string>(), userEdited = false },
                    new { id = copied[1].Id, text = copied[1].Text + "\n\n添一段。", originOp = "edit", sourceIds = new[] { copied[1].Id }, userEdited = true },
                    new { id = (string?)null, text = "说来自一段已不存在的。", originOp = "edit", sourceIds = new[] { "p_gone" }, userEdited = false }
                }
            });
            var saved = await Read(ms, first);
            Assert.Equal(["人写一。", "人写二。", copied[1].Text, "添一段。", "说来自一段已不存在的。"], saved.Select(p => p.Text));
            Assert.Equal(["human", "human", "model_edited", "model_edited", "model_edited"], saved.Select(p => p.From));
            Assert.Equal(copied[1].Id, saved[2].Id);
            Assert.Equal(5, saved.Select(p => p.Id).Distinct().Count());

            // Kept as a new volume after a conflict: sources are looked up in the volume they came from.
            var other = (await Ask("createVolume", new { manuscriptId = ms, title = "另存", revision = await Revision() })).GetProperty("volume").GetProperty("id").GetString()!;
            await Save(ms, other, new
            {
                sourceVolumeId = first,
                paragraphs = saved.Take(3).Select(p => new { id = (string?)null, text = p.Text, originOp = "edit", sourceIds = new[] { p.Id }, userEdited = false })
            });
            Assert.Equal(["human", "human", "model_edited"], (await Read(ms, other)).Select(p => p.From));

            // An unreadable mark is damage, not human writing, and the file is left as it is.
            var msFile = DiskFile(ms);
            File.WriteAllText(msFile, File.ReadAllText(msFile).Replace("\"model_edited\"", "\"modle\"", StringComparison.Ordinal));
            var damaged = File.ReadAllText(msFile);
            Assert.Contains("modle", damaged, StringComparison.Ordinal);
            var refusal = await Record.ExceptionAsync(async () =>
            {
                var reply = await Ask("volume", new { manuscriptId = ms, volumeId = first, from = 0 });
                Assert.False(reply.TryGetProperty("paragraphs", out _));
            });
            Assert.False(refusal is Xunit.Sdk.XunitException, refusal?.Message);
            Assert.Equal(damaged, File.ReadAllText(msFile));
        }
        finally
        {
            center.LeaveWiring(page);
        }
    }
}
