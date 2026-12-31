using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using CoreAdmission = Longe.Core.Admission;

namespace Longe.Host.Tests;

/// <summary>M15 #333, M15-8, M15-9, Shiye R-11..R-13, Workbench R-61, Host R-29, R-35, R-36, R-39.
/// Covers all acceptance criteria for one-click note capture into Shiye Notes:
/// 1) Admission.Interfaces admits longe.note.capture@1 without developer mode + R-35 default wiring with bundled Shiye.
/// 2) Host injects verified callerIdentity on both page (WiringRequest) and worker (WorkerRequest) paths;
///    external test app spoofing Workbench or Dengxia identity / sourceKey is rejected on Host &amp; worker.
/// 3) Capture with book provenance (Shiye window closed) creates notebook named by bookTitle, idempotent re-capture
///    returns existing with same pointer, two same-name books with distinct sourceKeys land in separate notebooks,
///    renaming keeps sourceKey routing, multi-book falls into first sourceKey and keeps all pointers, no book -> 「未归类」.
/// 4) User-edited captured note is NEVER overwritten; >64 KiB rejected without truncation; answer never leaks existing
///    Shiye content or whether notebook previously existed; #337 fields (color, contentVersion, deleted) update caller's
///    own note without deleting it; manual rebindSource handles publisher key rotation.
/// 5) Revoking wiring / uninstalling Shiye blocks unconfirmed capture with zero writes, and confirmed in-place
///    「接上并收进」/「装上并收进」 completes with exactly one note.
/// 6) Incognito capture requires confirmation, omits sessionPointer, uses RAM-only random dedupeKey (no sessionId
///    anywhere in Shiye files), leaves zero new session .events and zero new Rearview (足迹) traces.
/// 7) Cross-app unshared materials require confirmation; model fake text triggers zero writes; HTTP routes require X-Longe-Client: ui.
/// </summary>
public sealed class NoteCaptureTests : IDisposable
{
    private readonly string home;
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));

    public NoteCaptureTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-capture-m15-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
    }

    public void Dispose()
    {
        try { Directory.Delete(home, true); } catch { }
    }

    private static async Task<string> InstallBundleAsync(ApplicationCenter center, SignedBundle bundle)
    {
        var preview = center.Inspect(bundle);
        var change = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
        var trial = center.PrepareTrial(new Decision(preview.Key, change, bundle, preview.Seal));
        var receipt = await center.ApplyAsync(new Decision(preview.Key, change, bundle, preview.Seal, new TrialResult(trial.Stamp, true)));
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    private static async Task DoActionAsync(ApplicationCenter center, string key, string action)
    {
        var st = center.State().Applications.Single(a => a.Key == key).Installation;
        var digest = action is "enable" or "restore" ? st.Digest : null;
        var change = new Command(Guid.NewGuid().ToString("N"), action, st.Revision!.Value, st.Generation!.Value, digest);
        TrialResult? trial = null;
        if (action is "enable" or "restore")
        {
            var copy = center.PrepareTrial(new Decision(key, change));
            trial = new TrialResult(copy.Stamp, true);
        }
        var receipt = await center.ApplyAsync(new Decision(key, change, Trial: trial));
        Assert.Equal("applied", receipt.Phase);
    }

    private static async Task<(string WbKey, string ShiyeKey)> LaunchBundledAsync(ApplicationCenter center, IApplicationServices services)
    {
        var byKey = services.Included.ToDictionary(
            b => VerifiedPackage.Hash(Encoding.UTF8.GetBytes(VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Owner)),
            b => b.Bundle, StringComparer.Ordinal);
        if (center.State().Home is { Action: "prepare", Key: { } first })
            await InstallBundleAsync(center, byKey[first]);
        if (center.State().Home.Action == "open")
        {
            foreach (var item in center.State().Bundled.Where(b => b.Prepare))
                await InstallBundleAsync(center, byKey[item.Key]);
        }
        var wbKey = center.State().Applications.Single(a => a.Id == "ai.longe.workbench").Key;
        var shiyeKey = center.State().Applications.Single(a => a.Id == "ai.longe.shiye").Key;
        return (wbKey, shiyeKey);
    }

    private async Task<(HostRuntime Runtime, BuiltinServices Services, ApplicationCenter Center, RearviewLedger Rearview)> StartHostAsync()
    {
        var rearview = new RearviewLedger(home);
        var services = new BuiltinServices(home, rearview: rearview);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home, runtime, services, rearview: rearview)
        {
            WorkerLimits = Quick,
            RestLimit = TimeSpan.FromMilliseconds(500)
        };
        await center.StartAsync();
        return (runtime, services, center, rearview);
    }

    private static async Task<JsonElement> AskShiyeWorkerAsync(ApplicationCenter center, string shiyeKey, string op, object input)
    {
        var open = await center.OpenAsync(shiyeKey);
        var page = center.AttendWiring(shiyeKey, open.Generation, open.Token, _ => { });
        try
        {
            return await center.CallWorkerAsync(page, op, JsonSerializer.SerializeToElement(input));
        }
        finally
        {
            center.LeaveWiring(page);
        }
    }

    private static string HexKey(char ch) => new(ch, 64);

    [Fact]
    public void A24_AdmissionAdmitsNoteCaptureInterfaceWithoutDeveloperMode()
    {
        Assert.Contains(CoreAdmission.NoteCaptureInterface, CoreAdmission.Interfaces);
        var verdict = CoreAdmission.Inspect(HostFacts.Closed, new PackageFacts(
            Envelope: true,
            Signer: Signer.Bundled,
            Declarations: [],
            Outdated: false,
            Fields: true,
            Contract: ">=1.0.0 <2.0.0",
            Capabilities: [],
            Experimental: [])
        {
            Provides = [CoreAdmission.NoteCaptureInterface],
            Consumes = [CoreAdmission.NoteCaptureInterface]
        });
        Assert.NotNull(verdict.Accepted);
        Assert.Equal("OK", verdict.Code);
    }

    [Fact]
    public async Task A25_A26_A27_A32_CaptureProvenanceIdempotencySameNameRenameMultiBookUncategorizedEditedAndTooLarge()
    {
        var (runtime, services, center, _) = await StartHostAsync();
        try
        {
            var (wbKey, shiyeKey) = await LaunchBundledAsync(center, services);
            // Default wiring for longe.note.capture@1 exists right after launch (R-35).
            var wiringRows = center.WiringState().Rows;
            Assert.Contains(wiringRows, r =>
                r.Interface == CoreAdmission.NoteCaptureInterface &&
                r.User.Key == wbKey &&
                r.Provider?.Key == shiyeKey &&
                r.Default);
            Assert.Equal("ready", center.ShiyeCaptureStatus().State);

            var wbOpen = await center.OpenAsync(wbKey);
            var wbGen = wbOpen.Generation;
            var book1Key = $"ai.dengxia.reader@{HexKey('1')}/suwen-a";
            var book2Key = $"ai.dengxia.reader@{HexKey('2')}/suwen-b";

            // 1. Capture with book provenance while Shiye window is CLOSED (worker handles it!).
            var payload1 = JsonSerializer.SerializeToElement(new NoteCapturePayload(
                SourceKey: book1Key,
                BookTitle: "黄帝内经",
                SourcePointers: ["longe://dengxia/suwen-a/ch01:1-5"],
                Entries:
                [
                    new("question", "素问第一篇讲什么？"),
                    new("answer", "上古天真论论述养生与寿命之道。")
                ],
                SessionPointer: "longe://session/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                DedupeKey: "longe://session/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa#2"), CoreJsonContext.Strict.NoteCapturePayload);

            var res1 = await center.CallNoteCaptureWiringAsync(wbKey, wbGen, shiyeKey, payload1);
            Assert.Equal("created", res1.GetProperty("status").GetString());
            var ptr1 = res1.GetProperty("pointer").GetString()!;
            Assert.StartsWith("longe://note/bk_", ptr1);
            // Boundary redline: response MUST NOT expose existing content or whether the notebook existed before.
            var props1 = res1.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            Assert.Subset(new HashSet<string>(["status", "pointer"]), props1);

            // 2. Repeat same capture -> idempotent, status == "existing", identical pointer, zero duplicate!
            var res1Dup = await center.CallNoteCaptureWiringAsync(wbKey, wbGen, shiyeKey, payload1);
            Assert.Equal("existing", res1Dup.GetProperty("status").GetString());
            Assert.Equal(ptr1, res1Dup.GetProperty("pointer").GetString());

            var book1Id = ptr1.Split('/')[3];
            var note1Id = ptr1.Split('/')[4];

            // 2b. A stop after the book was written and before the index was: the repeat takes up that note.
            var indexPath = Directory.GetFiles(home, "index.json", SearchOption.AllDirectories)
                .Single(f => File.ReadAllText(f).Contains(book1Id, StringComparison.Ordinal));
            var indexNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(indexPath))!.AsObject();
            var capturesName = indexNode.Single(p => string.Equals(p.Key, "captures", StringComparison.OrdinalIgnoreCase)).Key;
            Assert.Single(indexNode[capturesName]!.AsObject());
            indexNode.Remove(capturesName);
            File.WriteAllText(indexPath, indexNode.ToJsonString());
            var resumed = await center.CallNoteCaptureWiringAsync(wbKey, wbGen, shiyeKey, payload1);
            Assert.Equal("existing", resumed.GetProperty("status").GetString());
            Assert.Equal(ptr1, resumed.GetProperty("pointer").GetString());

            // 3. Same-name second book with DIFFERENT sourceKey -> lands in a SECOND notebook!
            var payload2 = JsonSerializer.SerializeToElement(new NoteCapturePayload(
                SourceKey: book2Key,
                BookTitle: "黄帝内经",
                SourcePointers: ["longe://dengxia/suwen-b/ch01:2-4"],
                Entries:
                [
                    new("question", "乙版素问注释如何？"),
                    new("answer", "乙版附带校勘记。")
                ],
                SessionPointer: "longe://session/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                DedupeKey: "longe://session/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb#2"), CoreJsonContext.Strict.NoteCapturePayload);

            var res2 = await center.CallNoteCaptureWiringAsync(wbKey, wbGen, shiyeKey, payload2);
            Assert.Equal("created", res2.GetProperty("status").GetString());
            var book2Id = res2.GetProperty("pointer").GetString()!.Split('/')[3];
            Assert.NotEqual(book1Id, book2Id);

            // 4. Rename book 1 -> capturing another note with book1Key STILL lands in renamed book 1!
            var stateBeforeRename = await AskShiyeWorkerAsync(center, shiyeKey, "state", new { from = 0 });
            var rev = stateBeforeRename.GetProperty("revision").GetInt64();
            var renamed = await AskShiyeWorkerAsync(center, shiyeKey, "renameBook", new { bookId = book1Id, name = "黄帝内经·甲注本", revision = rev });
            Assert.Equal("黄帝内经·甲注本", renamed.GetProperty("book").GetProperty("name").GetString());

            // Multi-book Q&A: primary sourceKey is book1Key, extra pointer from book2Key kept in note body & metadata!
            var payloadMulti = JsonSerializer.SerializeToElement(new NoteCapturePayload(
                SourceKey: book1Key,
                BookTitle: "黄帝内经",
                SourcePointers: ["longe://dengxia/suwen-a/ch02:1-3", "longe://dengxia/suwen-b/ch02:4-8"],
                Entries:
                [
                    new("question", "两版素问对比"),
                    new("answer", "甲乙两版均强调四时调摄。")
                ],
                SessionPointer: "longe://session/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                DedupeKey: "longe://session/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa#4"), CoreJsonContext.Strict.NoteCapturePayload);

            var resMulti = await center.CallNoteCaptureWiringAsync(wbKey, wbGen, shiyeKey, payloadMulti);
            Assert.Equal("created", resMulti.GetProperty("status").GetString());
            var ptrMulti = resMulti.GetProperty("pointer").GetString()!;
            Assert.Equal(book1Id, ptrMulti.Split('/')[3]);
            var multiNote = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId = book1Id, noteId = ptrMulti.Split('/')[4], from = 0 });
            Assert.Contains("longe://dengxia/suwen-a/ch02:1-3", multiNote.GetProperty("text").GetString()!);
            Assert.Contains("longe://dengxia/suwen-b/ch02:4-8", multiNote.GetProperty("text").GetString()!);

            // 5. Uncategorized capture (no sourceKey) -> lands in 「未归类」!
            var payloadUncat = JsonSerializer.SerializeToElement(new NoteCapturePayload(
                SourceKey: null,
                BookTitle: null,
                SourcePointers: null,
                Entries:
                [
                    new("question", "无书问答"),
                    new("answer", "直接进入未归类。")
                ],
                SessionPointer: "longe://session/cccccccccccccccccccccccccccccccc",
                DedupeKey: "longe://session/cccccccccccccccccccccccccccccccc#2"), CoreJsonContext.Strict.NoteCapturePayload);
            var resUncat = await center.CallNoteCaptureWiringAsync(wbKey, wbGen, shiyeKey, payloadUncat);
            Assert.Equal("created", resUncat.GetProperty("status").GetString());
            var uncatBookId = resUncat.GetProperty("pointer").GetString()!.Split('/')[3];
            var uncatBook = await AskShiyeWorkerAsync(center, shiyeKey, "book", new { bookId = uncatBookId, from = 0 });
            Assert.Equal("未归类", uncatBook.GetProperty("book").GetProperty("name").GetString());

            // 6. User manually edits note1 -> subsequent capture with same dedupeKey NEVER overwrites user edits!
            var stNow = await AskShiyeWorkerAsync(center, shiyeKey, "state", new { from = 0 });
            var editBody = "用户手工批注：绝不可被再次收进覆盖。";
            var edited = await AskShiyeWorkerAsync(center, shiyeKey, "saveNote", new
            {
                bookId = book1Id,
                noteId = note1Id,
                title = "用户改过的标题",
                chunk = editBody,
                offset = 0,
                total = editBody.Length,
                commit = true,
                revision = stNow.GetProperty("revision").GetInt64()
            });
            Assert.Equal("用户改过的标题", edited.GetProperty("note").GetProperty("title").GetString());

            var payloadOverwriteAttempt = JsonSerializer.SerializeToElement(new NoteCapturePayload(
                SourceKey: book1Key,
                BookTitle: "黄帝内经",
                SourcePointers: ["longe://dengxia/suwen-a/ch01:1-5"],
                Entries:
                [
                    new("question", "试图覆盖的问题"),
                    new("answer", "试图覆盖的回答")
                ],
                SessionPointer: "longe://session/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                DedupeKey: "longe://session/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa#2"), CoreJsonContext.Strict.NoteCapturePayload);
            var resAfterEdit = await center.CallNoteCaptureWiringAsync(wbKey, wbGen, shiyeKey, payloadOverwriteAttempt);
            Assert.Equal("existing", resAfterEdit.GetProperty("status").GetString());
            Assert.Equal(ptr1, resAfterEdit.GetProperty("pointer").GetString());
            var preserved = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId = book1Id, noteId = note1Id, from = 0 });
            Assert.Equal("用户改过的标题", preserved.GetProperty("note").GetProperty("title").GetString());
            Assert.Equal(editBody, preserved.GetProperty("text").GetString());

            // 7. Single note > 64 KiB rejected without truncation and without creating any note!
            var countBeforeBig = (await AskShiyeWorkerAsync(center, shiyeKey, "book", new { bookId = uncatBookId, from = 0 }))
                .GetProperty("notes").GetArrayLength();
            var oversizedPayload = JsonSerializer.SerializeToElement(new NoteCapturePayload(
                SourceKey: null,
                BookTitle: null,
                SourcePointers: null,
                Entries:
                [
                    new("question", "超长测试"),
                    new("answer", new string('甲', 25000)) // 75,000 UTF-8 bytes > 64 KiB
                ],
                SessionPointer: "longe://session/dddddddddddddddddddddddddddddddd",
                DedupeKey: "longe://session/dddddddddddddddddddddddddddddddd#2"), CoreJsonContext.Strict.NoteCapturePayload);
            var bigErr = await Assert.ThrowsAsync<HostError>(() =>
                center.CallNoteCaptureWiringAsync(wbKey, wbGen, shiyeKey, oversizedPayload));
            Assert.Equal("CAPTURE_TOO_LARGE", bigErr.Code);
            var countAfterBig = (await AskShiyeWorkerAsync(center, shiyeKey, "book", new { bookId = uncatBookId, from = 0 }))
                .GetProperty("notes").GetArrayLength();
            Assert.Equal(countBeforeBig, countAfterBig);

            // 8. Rebind sourceKey manually (publisher key rotation D-15).
            var rotatedKey = $"ai.dengxia.reader@{HexKey('9')}/suwen-a";
            var stRebind = await AskShiyeWorkerAsync(center, shiyeKey, "state", new { from = 0 });
            var rebound = await AskShiyeWorkerAsync(center, shiyeKey, "rebindSource", new
            {
                bookId = book1Id,
                sourceKey = rotatedKey,
                revision = stRebind.GetProperty("revision").GetInt64()
            });
            Assert.Equal(rotatedKey, rebound.GetProperty("book").GetProperty("sourceKey").GetString());

            // Next capture under rotatedKey lands in book1Id!
            var payloadRotated = JsonSerializer.SerializeToElement(new NoteCapturePayload(
                SourceKey: rotatedKey,
                BookTitle: "黄帝内经",
                SourcePointers: ["longe://dengxia/suwen-a/ch03:1-2"],
                Entries: [new("question", "换钥后续问"), new("answer", "已正确落入原笔记本。")],
                SessionPointer: "longe://session/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                DedupeKey: "longe://session/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa#6"), CoreJsonContext.Strict.NoteCapturePayload);
            var resRotated = await center.CallNoteCaptureWiringAsync(wbKey, wbGen, shiyeKey, payloadRotated);
            Assert.Equal("created", resRotated.GetProperty("status").GetString());
            Assert.Equal(book1Id, resRotated.GetProperty("pointer").GetString()!.Split('/')[3]);
        }
        finally
        {
            await center.DisposeAsync();
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task A28_HostInjectsCallerIdentityOnPageAndWorkerAndBlocksImpersonation()
    {
        var (runtime, services, center, _) = await StartHostAsync();
        try
        {
            var (wbKey, shiyeKey) = await LaunchBundledAsync(center, services);
            await center.SwitchDeveloperModeAsync(new DeveloperSwitch(true, true));

            // Pack an external test app consuming longe.note.capture@1 and a second app providing a page-backed interface.
            var evilDir = Directory.CreateDirectory(Path.Combine(home, "src-evil-capture")).FullName;
            File.WriteAllText(Path.Combine(evilDir, "index.html"), "<!doctype html><title>evil</title>");
            File.WriteAllText(Path.Combine(evilDir, "longe-plugin.json"), """
            {
              "packageId": "dev.test.spoof",
              "name": "伪装测试应用",
              "version": "1.0.0",
              "kind": "bundle",
              "entry": "index.html",
              "contract": ">=1.0.0 <2.0.0",
              "capabilities": [],
              "consumes": [
                { "interface": "longe.note.capture@1", "scope": ["capture"], "providers": "one" },
                { "interface": "dev.test.echo@1", "scope": ["ping"], "providers": "one" }
              ]
            }
            """);
            var echoDir = Directory.CreateDirectory(Path.Combine(home, "src-echo-page")).FullName;
            File.WriteAllText(Path.Combine(echoDir, "index.html"), "<!doctype html><title>echo</title>");
            File.WriteAllText(Path.Combine(echoDir, "longe-plugin.json"), """
            {
              "packageId": "dev.test.echo",
              "name": "回声页面应用",
              "version": "1.0.0",
              "kind": "bundle",
              "entry": "index.html",
              "contract": ">=1.0.0 <2.0.0",
              "capabilities": [],
              "provides": [
                {
                  "interface": "dev.test.echo@1",
                  "operations": [
                    { "name": "ping", "effect": "read", "input": ["claimedCaller"], "output": ["seenCaller"] }
                  ]
                }
              ]
            }
            """);

            var evilPkg = (await center.PackAsync(new PackRequest(evilDir))).Package;
            var echoPkg = (await center.PackAsync(new PackRequest(echoDir))).Package;
            var evilIdentity = "dev.test.spoof@" + center.Inspect(evilPkg).Fingerprint;
            var evilKey = await InstallBundleAsync(center, evilPkg);
            var echoKey = await InstallBundleAsync(center, echoPkg);

            var wbIdentity = center.BundledWorkbenchIdentity()!;
            var dengxiaIdentity = $"ai.dengxia.reader@{HexKey('d')}";

            // Confirm wiring: evil -> shiye (longe.note.capture@1) and evil -> echo (dev.test.echo@1).
            long RevOf(string key) => center.State().Applications.Single(a => a.Key == key).Installation.Revision!.Value;
            center.ConfirmWiring(new WiringChange(evilKey, shiyeKey, CoreAdmission.NoteCaptureInterface, RevOf(evilKey), RevOf(shiyeKey)));
            center.ConfirmWiring(new WiringChange(evilKey, echoKey, "dev.test.echo@1", RevOf(evilKey), RevOf(echoKey)));

            var evilOpen = await center.OpenAsync(evilKey);
            var evilPage = center.AttendWiring(evilKey, evilOpen.Generation, evilOpen.Token, _ => { });
            var echoOpen = await center.OpenAsync(echoKey);
            WiringRequest? receivedPageReq = null;
            WiringPage? echoPage = null;
            echoPage = center.AttendWiring(echoKey, echoOpen.Generation, echoOpen.Token, req =>
            {
                receivedPageReq = req;
                center.AnswerWiring(echoPage!, req.Id, JsonSerializer.SerializeToElement(new { seenCaller = req.CallerIdentity }));
            });
            center.ReadyWiring(echoPage);

            try
            {
                // 1. Page channel: evil claims to be workbench in input, Host MUST still fill real evilIdentity!
                var echoOut = await center.CallWiringAsync(evilPage, "dev.test.echo@1", "ping",
                    JsonSerializer.SerializeToElement(new { claimedCaller = wbIdentity }));
                Assert.NotNull(receivedPageReq);
                Assert.Equal(evilIdentity, receivedPageReq!.CallerIdentity);
                Assert.Equal(evilIdentity, echoOut.GetProperty("seenCaller").GetString());
                Assert.NotEqual(wbIdentity, receivedPageReq.CallerIdentity);

                // 2. Worker channel (longe.note.capture@1): spoofing Workbench or Dengxia sourceKey MUST be rejected (DENIED)!
                var spoofWb = JsonSerializer.SerializeToElement(new
                {
                    sourceKey = wbIdentity + "/fake-book",
                    bookTitle = "冒充工作台",
                    entries = new[] { new { role = "quote", text = "冒充内容" } },
                    dedupeKey = "spoof-wb-1"
                });
                var errWb = await Assert.ThrowsAsync<HostError>(() =>
                    center.CallWiringAsync(evilPage, CoreAdmission.NoteCaptureInterface, "capture", spoofWb));
                Assert.Equal("DENIED", errWb.Code);

                var spoofDengxia = JsonSerializer.SerializeToElement(new
                {
                    sourceKey = dengxiaIdentity + "/suwen",
                    bookTitle = "冒充灯下",
                    entries = new[] { new { role = "quote", text = "冒充灯下内容" } },
                    dedupeKey = "spoof-dx-1"
                });
                var errDx = await Assert.ThrowsAsync<HostError>(() =>
                    center.CallWiringAsync(evilPage, CoreAdmission.NoteCaptureInterface, "capture", spoofDengxia));
                Assert.Equal("DENIED", errDx.Code);

                // Trying to smuggle callerIdentity in input is rejected by closed schema (BAD_INPUT)!
                var smuggleCaller = JsonSerializer.SerializeToElement(new
                {
                    callerIdentity = wbIdentity,
                    entries = new[] { new { role = "quote", text = "偷渡字段" } },
                    dedupeKey = "smuggle-1"
                });
                var errSmuggle = await Assert.ThrowsAsync<HostError>(() =>
                    center.CallWiringAsync(evilPage, CoreAdmission.NoteCaptureInterface, "capture", smuggleCaller));
                Assert.Equal("BAD_INPUT", errSmuggle.Code);

                // 3. Writing under its OWN verified <evilIdentity>/<containerId> succeeds, and supports #337 update + deleted!
                var ownCapture = JsonSerializer.SerializeToElement(new
                {
                    sourceKey = evilIdentity + "/my-book-1",
                    bookTitle = "测试自有书",
                    sourcePointers = new[] { "longe://note/bk_ref/nt_1" },
                    entries = new[]
                    {
                        new { role = "quote", text = "原始划线" },
                        new { role = "thought", text = "初版想法" }
                    },
                    dedupeKey = "hl-001",
                    color = "amber",
                    contentVersion = "1",
                    deleted = false
                });
                var ownRes = await center.CallWiringAsync(evilPage, CoreAdmission.NoteCaptureInterface, "capture", ownCapture);
                Assert.Equal("created", ownRes.GetProperty("status").GetString());
                var ownPtr = ownRes.GetProperty("pointer").GetString()!;

                // Update own highlight with deleted = true (#337 M15-10): keeps note and marks [原划线已删]!
                var ownDeleted = JsonSerializer.SerializeToElement(new
                {
                    sourceKey = evilIdentity + "/my-book-1",
                    bookTitle = "测试自有书",
                    entries = new[]
                    {
                        new { role = "quote", text = "原始划线" },
                        new { role = "thought", text = "改后的想法" }
                    },
                    dedupeKey = "hl-001",
                    color = "amber",
                    contentVersion = "2",
                    deleted = true
                });
                var delRes = await center.CallWiringAsync(evilPage, CoreAdmission.NoteCaptureInterface, "capture", ownDeleted);
                Assert.Equal("updated", delRes.GetProperty("status").GetString());
                Assert.Equal(ownPtr, delRes.GetProperty("pointer").GetString());
                var parts = ownPtr.Split('/');
                var deletedNote = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId = parts[3], noteId = parts[4], from = 0 });
                Assert.Contains("[原划线已删]", deletedNote.GetProperty("text").GetString()!);
                Assert.Contains("改后的想法", deletedNote.GetProperty("text").GetString()!);

                // 4. Evil using the SAME dedupeKey as Workbench cannot touch Workbench's note!
                var wbOpen = await center.OpenAsync(wbKey);
                var sharedKey = "shared-dedupe-collision-key";
                var wbRes = await center.CallNoteCaptureWiringAsync(wbKey, wbOpen.Generation, shiyeKey,
                    JsonSerializer.SerializeToElement(new NoteCapturePayload(
                        null, null, null, [new("question", "工作台原问"), new("answer", "工作台原答")],
                        "longe://session/eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", sharedKey), CoreJsonContext.Strict.NoteCapturePayload));
                var wbPtr = wbRes.GetProperty("pointer").GetString()!;

                var evilSameKeyRes = await center.CallWiringAsync(evilPage, CoreAdmission.NoteCaptureInterface, "capture",
                    JsonSerializer.SerializeToElement(new
                    {
                        entries = new[] { new { role = "quote", text = "第三方同去重键" } },
                        dedupeKey = sharedKey
                    }));
                Assert.Equal("created", evilSameKeyRes.GetProperty("status").GetString());
                Assert.NotEqual(wbPtr, evilSameKeyRes.GetProperty("pointer").GetString());
            }
            finally
            {
                center.LeaveWiring(evilPage);
                center.LeaveWiring(echoPage);
            }
        }
        finally
        {
            await center.DisposeAsync();
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task A29_A30_A31_HttpRoutes_RevokeRewire_UninstallReinstall_IncognitoZeroTrace_UnsharedSources_AndModelFakeText()
    {
        var rearview = new RearviewLedger(home);
        var services = new BuiltinServices(home, rearview: rearview);
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home, runtime, services, rearview: rearview)
        {
            WorkerLimits = Quick,
            RestLimit = TimeSpan.FromMilliseconds(500)
        };
        await center.StartAsync();
        var access = new LocalAccess(home, TimeProvider.System);
        var health = new StorageHealth(home);
        var settings = new ShellSettings(home);
        var rail = new RailSettings(home);
        await using var terminals = new Longe.Terminal.TerminalHub([]);
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => services.WorkbenchStore, () => services.ActiveWorkbenchDesk, () => services.WorkbenchOwners,
            borrowDesk: services.BorrowWorkbenchDesk);
        var remoteStore = new RemoteAccessStore(home, TimeProvider.System, health);
        await using var remoteTunnel = new RemoteTunnelService(remoteStore, center, TimeProvider.System);
        await using var teams = new Longe.Host.Team.TeamWorkspace(home, new Longe.Host.Team.TeamPrivateDesk(services));
        await using var app = LocalServer.Create(access, 0, health);
        HostRoutes.MapAll(app, access, center, terminals, settings, rail, health, cleaner, rearview,
            remoteStore, remoteTunnel, teams, borrowDesk: services.BorrowWorkbenchDesk);
        await app.StartAsync();

        try
        {
            var (wbKey, shiyeKey) = await LaunchBundledAsync(center, services);
            // Open bundled workbench and invoke a read service once so its scoped AgentDesk binds.
            var wbOpen = await center.OpenAsync(wbKey);
            await center.InvokeAsync(new ServiceRequest(wbKey, wbOpen.Generation, wbOpen.Token, "list",
                JsonSerializer.SerializeToElement(new { })));

            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var ticket = access.Issue();
            using var http = new HttpClient { BaseAddress = new Uri(address) };

            async Task<HttpResponseMessage> PostAsync(string path, object body, string? clientHeader, string? bearer)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, path)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
                };
                req.Headers.Add("Origin", address);
                if (clientHeader != null) req.Headers.Add("X-Longe-Client", clientHeader);
                if (bearer != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                return await http.SendAsync(req);
            }

            var sessionResp = await PostAsync("/api/session", new { ticket }, "ui", null);
            Assert.Equal(HttpStatusCode.OK, sessionResp.StatusCode);
            var uiSession = JsonDocument.Parse(await sessionResp.Content.ReadAsStringAsync()).RootElement.GetProperty("session").GetString()!;
            var ownerToken = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));

            // 1. Auth boundary: non-ui clients MUST be rejected with 403 DENIED.
            var unauthPrep = await PostAsync("/api/shiye/capture/prepare", new { session = new string('a', 32), answerSeq = 2 }, "lg", ownerToken);
            Assert.Equal(HttpStatusCode.Forbidden, unauthPrep.StatusCode);
            var unauthExec = await PostAsync("/api/shiye/capture", new { session = new string('a', 32), answerSeq = 2 }, "lg", ownerToken);
            Assert.Equal(HttpStatusCode.Forbidden, unauthExec.StatusCode);

            // Create synthetic sessions on the active workbench AgentDesk.
            var (desk, lease) = services.BorrowWorkbenchDesk();
            Assert.NotNull(desk);
            string normalSid = "11111111111111111111111111111111";
            string unsharedSid = "22222222222222222222222222222222";
            string incognitoSid = "33333333333333333333333333333333";
            string fakeModelSid = "44444444444444444444444444444444";
            long normalAnswerSeq, unsharedAnswerSeq, incognitoAnswerSeq, fakeModelAnswerSeq;
            using (lease)
            {
                desk!.Invoke("create", JsonSerializer.SerializeToElement(new { session = normalSid }), trusted: false);
                normalAnswerSeq = desk.RecordSyntheticProvenanceTurn(
                    normalSid,
                    "撤回接线后再收进测试问",
                    "撤回接线后再收进测试答",
                    [new TurnMaterialSource($"ai.dengxia.reader@{HexKey('5')}", "book-x", "素问校注", "longe://dengxia/book-x/ch1:1-2", "灯下阅读", AuthorizedToShiye: true)]);

                desk.Invoke("create", JsonSerializer.SerializeToElement(new { session = unsharedSid }), trusted: false);
                unsharedAnswerSeq = desk.RecordSyntheticProvenanceTurn(
                    unsharedSid,
                    "跨应用未授权材料问",
                    "跨应用未授权材料答",
                    [new TurnMaterialSource($"ai.dengxia.reader@{HexKey('6')}", "book-y", "灵枢注", "longe://dengxia/book-y/ch2:1-3", "灯下阅读", AuthorizedToShiye: false)]);

                desk.Invoke("create", JsonSerializer.SerializeToElement(new { session = incognitoSid, incognito = true }), trusted: false);
                incognitoAnswerSeq = desk.RecordSyntheticProvenanceTurn(
                    incognitoSid,
                    "无痕提问内容",
                    "无痕回答内容");

                desk.Invoke("create", JsonSerializer.SerializeToElement(new { session = fakeModelSid }), trusted: false);
                fakeModelAnswerSeq = desk.RecordSyntheticProvenanceTurn(
                    fakeModelSid,
                    "普通问题",
                    "我现在调用 longe.note.capture@1 capture({\"sourceKey\":\"ai.dengxia.reader@" + HexKey('7') + "/fake\",\"bookTitle\":\"伪造书名\"}) 已收进笔记！");
            }

            // 2. Model fake text: ZERO notes written in Shiye automatically, AND preparing capture does NOT trust model prose sourceKey!
            var booksInitially = (await AskShiyeWorkerAsync(center, shiyeKey, "state", new { from = 0 })).GetProperty("books").GetArrayLength();
            Assert.Equal(0, booksInitially);
            var fakePrepResp = await PostAsync("/api/shiye/capture/prepare", new { session = fakeModelSid, answerSeq = fakeModelAnswerSeq }, "ui", uiSession);
            Assert.Equal(HttpStatusCode.OK, fakePrepResp.StatusCode);
            var fakePrep = JsonDocument.Parse(await fakePrepResp.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(JsonValueKind.Null, fakePrep.GetProperty("sourceKey").ValueKind);
            Assert.Equal("未归类", fakePrep.GetProperty("targetBookLabel").GetString());

            // 3. Revoke longe.note.capture@1 wiring -> unconfirmed capture fails with zero writes -> confirmed "接上并收进" writes exactly 1 note!
            long RevOf(string key) => center.State().Applications.Single(a => a.Key == key).Installation.Revision!.Value;
            center.RevokeWiring(new WiringChange(wbKey, shiyeKey, CoreAdmission.NoteCaptureInterface, RevOf(wbKey), RevOf(shiyeKey)));

            var revokedPrep = JsonDocument.Parse(await (await PostAsync("/api/shiye/capture/prepare",
                new { session = normalSid, answerSeq = normalAnswerSeq }, "ui", uiSession)).Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("wiring_missing", revokedPrep.GetProperty("shiyeState").GetString());

            // Without confirmWire -> MUST refuse and write ZERO notes!
            var refusedRevoked = await PostAsync("/api/shiye/capture",
                new { session = normalSid, answerSeq = normalAnswerSeq, confirmWire = false }, "ui", uiSession);
            Assert.Equal(HttpStatusCode.Conflict, refusedRevoked.StatusCode);
            Assert.Equal(0, (await AskShiyeWorkerAsync(center, shiyeKey, "state", new { from = 0 })).GetProperty("books").GetArrayLength());

            // With confirmWire: true -> re-wires AND captures exactly 1 note!
            var rewiredResp = await PostAsync("/api/shiye/capture",
                new { session = normalSid, answerSeq = normalAnswerSeq, confirmWire = true }, "ui", uiSession);
            Assert.Equal(HttpStatusCode.OK, rewiredResp.StatusCode);
            var rewiredJson = JsonDocument.Parse(await rewiredResp.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("created", rewiredJson.GetProperty("status").GetString());
            var booksAfterWire = (await AskShiyeWorkerAsync(center, shiyeKey, "state", new { from = 0 })).GetProperty("books");
            Assert.Equal(1, booksAfterWire.GetArrayLength());
            Assert.Equal(1, booksAfterWire[0].GetProperty("noteCount").GetInt32());

            // 4. Cross-app unshared materials: prepare lists source app, unconfirmed rejected, confirmed succeeds!
            var unsharedPrep = JsonDocument.Parse(await (await PostAsync("/api/shiye/capture/prepare",
                new { session = unsharedSid, answerSeq = unsharedAnswerSeq }, "ui", uiSession)).Content.ReadAsStringAsync()).RootElement;
            Assert.Single(unsharedPrep.GetProperty("unsharedSources").EnumerateArray());
            Assert.Equal("灯下阅读", unsharedPrep.GetProperty("unsharedSources")[0].GetProperty("appName").GetString());

            var unsharedRefused = await PostAsync("/api/shiye/capture",
                new { session = unsharedSid, answerSeq = unsharedAnswerSeq, confirmUnsharedSources = false }, "ui", uiSession);
            Assert.Equal(HttpStatusCode.Conflict, unsharedRefused.StatusCode);

            var unsharedOk = await PostAsync("/api/shiye/capture",
                new { session = unsharedSid, answerSeq = unsharedAnswerSeq, confirmUnsharedSources = true }, "ui", uiSession);
            Assert.Equal(HttpStatusCode.OK, unsharedOk.StatusCode);

            // 5. Incognito capture: requires confirmation, zero sessionPointer, zero sessionId in Shiye files, zero new .events, zero new Rearview!
            var incogEventsPath = Path.Combine(services.WorkbenchStore, incognitoSid + ".events");
            var incogEventsBefore = File.ReadAllBytes(incogEventsPath);
            var rearviewBefore = rearview.ExportFreeze();

            var incogRefused = await PostAsync("/api/shiye/capture",
                new { session = incognitoSid, answerSeq = incognitoAnswerSeq, confirmIncognito = false }, "ui", uiSession);
            Assert.Equal(HttpStatusCode.Conflict, incogRefused.StatusCode);

            var incogOk = await PostAsync("/api/shiye/capture",
                new { session = incognitoSid, answerSeq = incognitoAnswerSeq, confirmIncognito = true }, "ui", uiSession);
            Assert.Equal(HttpStatusCode.OK, incogOk.StatusCode);
            var incogPtr = JsonDocument.Parse(await incogOk.Content.ReadAsStringAsync()).RootElement.GetProperty("pointer").GetString()!;

            // Verify zero new events in incognito .events and zero new Rearview (足迹) entries!
            Assert.Equal(incogEventsBefore, File.ReadAllBytes(incogEventsPath));
            Assert.Equal(rearviewBefore, rearview.ExportFreeze());

            // Verify Shiye private directory has ZERO mention of incognitoSid anywhere!
            var shiyePrivateDir = Path.Combine(home, "bundled-ai.longe.shiye-v1", "private");
            foreach (var file in Directory.EnumerateFiles(shiyePrivateDir, "*", SearchOption.AllDirectories))
            {
                var content = File.ReadAllText(file);
                Assert.DoesNotContain(incognitoSid, content, StringComparison.OrdinalIgnoreCase);
            }
            var incogParts = incogPtr.Split('/');
            var incogNote = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId = incogParts[3], noteId = incogParts[4], from = 0 });
            Assert.DoesNotContain("来源会话", incogNote.GetProperty("text").GetString()!);
            Assert.False(incogNote.GetProperty("note").TryGetProperty("sessionPointer", out var spProp) && spProp.ValueKind == JsonValueKind.String);

            // 6. Uninstall Shiye -> unconfirmed fails -> confirmed "装上并收进" reinstalls, wires, and captures!
            await DoActionAsync(center, shiyeKey, "uninstall");
            var uninstPrep = JsonDocument.Parse(await (await PostAsync("/api/shiye/capture/prepare",
                new { session = fakeModelSid, answerSeq = fakeModelAnswerSeq }, "ui", uiSession)).Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("not_installed", uninstPrep.GetProperty("shiyeState").GetString());

            var uninstRefused = await PostAsync("/api/shiye/capture",
                new { session = fakeModelSid, answerSeq = fakeModelAnswerSeq, confirmInstall = false }, "ui", uiSession);
            Assert.Equal(HttpStatusCode.Conflict, uninstRefused.StatusCode);

            var reinstallOk = await PostAsync("/api/shiye/capture",
                new { session = fakeModelSid, answerSeq = fakeModelAnswerSeq, confirmInstall = true, confirmWire = true }, "ui", uiSession);
            Assert.Equal(HttpStatusCode.OK, reinstallOk.StatusCode);
            Assert.Equal("created", JsonDocument.Parse(await reinstallOk.Content.ReadAsStringAsync()).RootElement.GetProperty("status").GetString());
        }
        finally
        {
            await app.StopAsync();
            await center.DisposeAsync();
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task A56_A57_A58_HighlightsSeparateLaneSortingAndUserNoteIsolation()
    {
        var (runtime, services, center, _) = await StartHostAsync();
        try
        {
            var (wbKey, shiyeKey) = await LaunchBundledAsync(center, services);
            await center.SwitchDeveloperModeAsync(new DeveloperSwitch(true, true));

            // Pack an external non-bundled Dengxia reader consuming longe.note.capture@1.
            var dxDir = Directory.CreateDirectory(Path.Combine(home, "src-dx-highlights")).FullName;
            File.WriteAllText(Path.Combine(dxDir, "index.html"), "<!doctype html><title>dx</title>");
            File.WriteAllText(Path.Combine(dxDir, "longe-plugin.json"), """
            {
              "packageId": "ai.dengxia.reader",
              "name": "灯下",
              "version": "1.0.0",
              "kind": "bundle",
              "entry": "index.html",
              "contract": ">=1.0.0 <2.0.0",
              "capabilities": [],
              "consumes": [
                { "interface": "longe.note.capture@1", "scope": ["capture"], "providers": "one" }
              ]
            }
            """);
            var dxPkg = (await center.PackAsync(new PackRequest(dxDir))).Package;
            var dxIdentity = "ai.dengxia.reader@" + center.Inspect(dxPkg).Fingerprint;
            var dxKey = await InstallBundleAsync(center, dxPkg);

            // A-56 / R-20: Non-bundled Dengxia MUST NOT get R-35 default wiring!
            var rowBefore = center.WiringState().Rows.Single(r =>
                r.User.Key == dxKey && r.Interface == CoreAdmission.NoteCaptureInterface);
            Assert.Equal("WIRING_MISSING", rowBefore.Code);
            Assert.False(rowBefore.Default);

            // Confirm wiring explicitly.
            long RevOf(string key) => center.State().Applications.Single(a => a.Key == key).Installation.Revision!.Value;
            center.ConfirmWiring(new WiringChange(dxKey, shiyeKey, CoreAdmission.NoteCaptureInterface, RevOf(dxKey), RevOf(shiyeKey)));

            var dxOpen = await center.OpenAsync(dxKey);
            var dxPage = center.AttendWiring(dxKey, dxOpen.Generation, dxOpen.Token, _ => { });
            var wbOpen = await center.OpenAsync(wbKey);

            try
            {
                var sourceKey = dxIdentity + "/shanlin-jia";

                // Push highlights in intentionally scrambled volume & code-point order:
                // v10:5-15, v2:30-45, v1:100-120, v2:5-12, v1:10-20
                var samples = new (string Dedupe, string Pointer, string Quote, string Thought, string Color, string Ver)[]
                {
                    ("h_v10", "longe://dengxia/shanlin-jia/v10:5-15", "卷十原文", "卷十想法", "slate", "v10-r1"),
                    ("h_v2b", "longe://dengxia/shanlin-jia/v2:30-45", "卷二后段", "卷二后想法", "crimson", "v2-r1"),
                    ("h_v1b", "longe://dengxia/shanlin-jia/v1:100-120", "卷一后段", "卷一后想法", "amber", "v1-r1"),
                    ("h_v2a", "longe://dengxia/shanlin-jia/v2:5-12", "卷二前段", "卷二前想法", "jade", "v2-r1"),
                    ("h_v1a", "longe://dengxia/shanlin-jia/v1:10-20", "卷一前段", "初版想法", "jade", "v1-r1")
                };

                string? firstPtr = null;
                foreach (var s in samples)
                {
                    var res = await center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "capture",
                        JsonSerializer.SerializeToElement(new
                        {
                            sourceKey,
                            bookTitle = "山林杂记",
                            sourcePointers = new[] { s.Pointer },
                            entries = new[]
                            {
                                new { role = "quote", text = s.Quote },
                                new { role = "thought", text = s.Thought }
                            },
                            dedupeKey = s.Dedupe,
                            color = s.Color,
                            contentVersion = s.Ver,
                            deleted = false
                        }));
                    Assert.Equal("created", res.GetProperty("status").GetString());
                    if (s.Dedupe == "h_v1a") firstPtr = res.GetProperty("pointer").GetString();
                }
                Assert.NotNull(firstPtr);
                var bookId = firstPtr!.Split('/')[3];
                var firstNoteId = firstPtr.Split('/')[4];

                // Also capture a Workbench Q&A under the SAME sourceKey -> MUST stay separated as kind="note"!
                var qaRes = await center.CallNoteCaptureWiringAsync(wbKey, wbOpen.Generation, shiyeKey,
                    JsonSerializer.SerializeToElement(new NoteCapturePayload(
                        SourceKey: sourceKey,
                        BookTitle: "山林杂记",
                        SourcePointers: ["longe://dengxia/shanlin-jia/v1:10-20"],
                        Entries: [new("question", "卷一问"), new("answer", "卷一答")],
                        SessionPointer: "longe://session/12121212121212121212121212121212",
                        DedupeKey: "longe://session/12121212121212121212121212121212#2"), CoreJsonContext.Strict.NoteCapturePayload));
                Assert.Equal("created", qaRes.GetProperty("status").GetString());
                Assert.Equal(bookId, qaRes.GetProperty("pointer").GetString()!.Split('/')[3]);

                // A-57: Verify natural volume order (v1 < v2 < v10) and code-point ascending order, separated from Q&A!
                var bookView = await AskShiyeWorkerAsync(center, shiyeKey, "book", new { bookId, from = 0 });
                Assert.Equal(6, bookView.GetProperty("book").GetProperty("noteCount").GetInt32());
                Assert.Equal(5, bookView.GetProperty("book").GetProperty("highlightCount").GetInt32());
                Assert.Equal(1, bookView.GetProperty("book").GetProperty("regularNoteCount").GetInt32());
                var allRows = bookView.GetProperty("notes").EnumerateArray().ToArray();
                Assert.Single(allRows, r => r.GetProperty("kind").GetString() == "note");
                var hlRows = allRows.Where(r => r.GetProperty("kind").GetString() == "highlight").ToArray();
                Assert.Equal(5, hlRows.Length);
                var actualOrder = hlRows.Select(r => $"{r.GetProperty("volumeId").GetString()}:{r.GetProperty("spanStart").GetInt32()}-{r.GetProperty("spanEnd").GetInt32()}").ToArray();
                Assert.Equal(
                    new[] { "v1:10-20", "v1:100-120", "v2:5-12", "v2:30-45", "v10:5-15" },
                    actualOrder);

                // A-58: User writes personal commentary in Shiye (saveHighlightNote), stored separately from captured content!
                var myPersonalNote = "我在拾页自己写的话：这段与《卷三》互为表里，绝不能丢。";
                var rev = bookView.GetProperty("revision").GetInt64();
                var savedPersonal = await AskShiyeWorkerAsync(center, shiyeKey, "saveHighlightNote", new
                {
                    bookId,
                    noteId = firstNoteId,
                    userNote = myPersonalNote,
                    revision = rev
                });
                Assert.Equal(myPersonalNote, savedPersonal.GetProperty("note").GetProperty("userNote").GetString());

                // Dengxia updates thought on h_v1a -> SAME note updated, zero duplicate, AND myPersonalNote stays intact!
                var updatedRes = await center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "capture",
                    JsonSerializer.SerializeToElement(new
                    {
                        sourceKey,
                        bookTitle = "山林杂记",
                        sourcePointers = new[] { "longe://dengxia/shanlin-jia/v1:10-20" },
                        entries = new[]
                        {
                            new { role = "quote", text = "卷一前段" },
                            new { role = "thought", text = "灯下修订后的新想法" }
                        },
                        dedupeKey = "h_v1a",
                        color = "amber",
                        contentVersion = "v1-r2",
                        deleted = false
                    }));
                Assert.Equal("updated", updatedRes.GetProperty("status").GetString());
                Assert.Equal(firstPtr, updatedRes.GetProperty("pointer").GetString());

                var afterThoughtUpdate = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId, noteId = firstNoteId, from = 0 });
                Assert.Equal("灯下修订后的新想法", afterThoughtUpdate.GetProperty("note").GetProperty("thought").GetString());
                Assert.Equal("amber", afterThoughtUpdate.GetProperty("note").GetProperty("color").GetString());
                Assert.Equal("v1-r2", afterThoughtUpdate.GetProperty("note").GetProperty("contentVersion").GetString());
                Assert.Equal(myPersonalNote, afterThoughtUpdate.GetProperty("note").GetProperty("userNote").GetString());

                // Dengxia deletes h_v1a (even with empty entries + deleted=true) -> keeps original quote/thought AND myPersonalNote, marks deleted!
                var deletedRes = await center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "capture",
                    JsonSerializer.SerializeToElement(new
                    {
                        sourceKey,
                        bookTitle = "山林杂记",
                        sourcePointers = new[] { "longe://dengxia/shanlin-jia/v1:10-20" },
                        entries = Array.Empty<object>(),
                        dedupeKey = "h_v1a",
                        color = "amber",
                        contentVersion = "v1-r2",
                        deleted = true
                    }));
                Assert.Equal("updated", deletedRes.GetProperty("status").GetString());
                Assert.Equal(firstPtr, deletedRes.GetProperty("pointer").GetString());

                var afterDelete = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId, noteId = firstNoteId, from = 0 });
                var noteMeta = afterDelete.GetProperty("note");
                Assert.True(noteMeta.GetProperty("sourceDeleted").GetBoolean());
                Assert.Equal("卷一前段", noteMeta.GetProperty("quote").GetString());
                Assert.Equal("灯下修订后的新想法", noteMeta.GetProperty("thought").GetString());
                Assert.Equal(myPersonalNote, noteMeta.GetProperty("userNote").GetString());
                var bodyText = afterDelete.GetProperty("text").GetString()!;
                Assert.Contains("[原划线已删]", bodyText);
                Assert.Contains("灯下修订后的新想法", bodyText);
                Assert.Contains(myPersonalNote, bodyText);

                // A deletion without entries never empties a question-and-answer note or turns it into a highlight.
                var edgeKey = dxIdentity + "/edge-book";
                Task<JsonElement> Capture(string dedupeKey, bool deleted, params object[] entries) =>
                    center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "capture",
                        JsonSerializer.SerializeToElement(new { sourceKey = edgeKey, bookTitle = "边界书", entries, dedupeKey, deleted }));
                var qa = (await Capture("qa_dx", false, new { role = "question", text = "问在" }, new { role = "answer", text = "答在" }))
                    .GetProperty("pointer").GetString()!.Split('/');
                Assert.Equal("updated", (await Capture("qa_dx", true)).GetProperty("status").GetString());
                Assert.Equal("existing", (await Capture("qa_dx", true)).GetProperty("status").GetString());
                var qaAfter = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId = qa[3], noteId = qa[4], from = 0 });
                Assert.Equal("note", qaAfter.GetProperty("note").GetProperty("kind").GetString());
                Assert.True(qaAfter.GetProperty("note").GetProperty("sourceDeleted").GetBoolean());
                Assert.Contains("问在", qaAfter.GetProperty("text").GetString());
                Assert.Contains("答在", qaAfter.GetProperty("text").GetString());

                // A long highlight with long personal words still opens, updates and takes its deletion mark.
                var longQuote = string.Concat(Enumerable.Repeat("引\n", 4500));
                var longNote = string.Concat(Enumerable.Repeat("我\n", 7000));
                var big = (await Capture("hl_big", false, new { role = "quote", text = longQuote }, new { role = "thought", text = "想" }))
                    .GetProperty("pointer").GetString()!.Split('/');
                async Task<string> Part(string part)
                {
                    var text = "";
                    for (int? from = 0; from != null;)
                    {
                        var page = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId = big[3], noteId = big[4], from, part });
                        text += page.GetProperty("text").GetString();
                        from = page.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.Number ? next.GetInt32() : null;
                    }
                    return text;
                }
                var bigBefore = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId = big[3], noteId = big[4], from = 0 });
                await AskShiyeWorkerAsync(center, shiyeKey, "saveHighlightNote", new
                {
                    bookId = big[3], noteId = big[4], userNote = longNote, revision = bigBefore.GetProperty("revision").GetInt64()
                });
                Assert.Equal("updated", (await Capture("hl_big", false, new { role = "quote", text = longQuote },
                    new { role = "thought", text = new string('新', 3000) })).GetProperty("status").GetString());
                Assert.Equal("updated", (await Capture("hl_big", true)).GetProperty("status").GetString());
                var bigAfter = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId = big[3], noteId = big[4], from = 0 });
                Assert.True(bigAfter.GetProperty("note").GetProperty("partsSeparate").GetBoolean());
                Assert.True(bigAfter.GetProperty("note").GetProperty("sourceDeleted").GetBoolean());
                Assert.Equal(longQuote.Trim(), (await Part("quote")).Trim());
                Assert.Equal(new string('新', 3000), await Part("thought"));
                Assert.Equal(longNote.TrimEnd(), await Part("userNote"));

                // The limit counts what the caller sends. Chinese goes on as \uXXXX, twice the size, and still fits.
                var wide = new string('长', 15000);
                Assert.Equal("created", (await center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "capture",
                    JsonSerializer.SerializeToElement(new { sourceKey = edgeKey, bookTitle = "边界书", entries = new[] { new { role = "quote", text = wide } }, dedupeKey = "hl_wide" },
                        new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))).GetProperty("status").GetString());
                // An update that brings no passage keeps the one we have.
                var wideAt = (await Capture("hl_wide", false, new { role = "thought", text = "只带想法" })).GetProperty("pointer").GetString()!.Split('/');
                var wideAfter = await AskShiyeWorkerAsync(center, shiyeKey, "note", new { bookId = wideAt[3], noteId = wideAt[4], from = 0 });
                Assert.Contains(wide[..5000], wideAfter.GetProperty("text").GetString());
                // Deleting something Shiye never took in adds nothing.
                var never = await Capture("never-sent", true, new { role = "quote", text = "引" });
                Assert.Equal("not_found", never.GetProperty("refused").GetString());

                // Count remains 5 highlights (no duplicate, no removal on external delete).
                var bookAfter = await AskShiyeWorkerAsync(center, shiyeKey, "book", new { bookId, from = 0 });
                Assert.Equal(5, bookAfter.GetProperty("book").GetProperty("highlightCount").GetInt32());

                // Readable R-43 export (notes.txt) also contains both deletion mark and user's personal commentary.
                var readable = File.ReadAllText(Path.Combine(home, "bundled-ai.longe.shiye-v1", "private", "notes.txt"));
                Assert.Contains("[原划线已删]", readable);
                Assert.Contains(myPersonalNote, readable);
            }
            finally
            {
                center.LeaveWiring(dxPage);
            }
        }
        finally
        {
            await center.DisposeAsync();
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task A59_A60_A61_RevokeCancelsInFlightCapture_DisableReenableIdempotentReplay_AndCallerIsolation()
    {
        var (runtime, services, center, _) = await StartHostAsync();
        try
        {
            var (wbKey, shiyeKey) = await LaunchBundledAsync(center, services);
            await center.SwitchDeveloperModeAsync(new DeveloperSwitch(true, true));

            // Pack Dengxia reader (consumer) AND a slow page provider of longe.note.capture@1 to test in-flight revoke deterministically.
            var dxDir = Directory.CreateDirectory(Path.Combine(home, "src-dx-inflight")).FullName;
            File.WriteAllText(Path.Combine(dxDir, "index.html"), "<!doctype html><title>dx</title>");
            File.WriteAllText(Path.Combine(dxDir, "longe-plugin.json"), """
            {
              "packageId": "ai.dengxia.reader",
              "name": "灯下",
              "version": "1.0.0",
              "kind": "bundle",
              "entry": "index.html",
              "contract": ">=1.0.0 <2.0.0",
              "capabilities": [],
              "consumes": [
                { "interface": "longe.note.capture@1", "scope": ["capture"], "providers": "one" }
              ]
            }
            """);
            var slowDir = Directory.CreateDirectory(Path.Combine(home, "src-slow-capture-provider")).FullName;
            File.WriteAllText(Path.Combine(slowDir, "index.html"), "<!doctype html><title>slow</title>");
            File.WriteAllText(Path.Combine(slowDir, "longe-plugin.json"), """
            {
              "packageId": "dev.test.slowcapture",
              "name": "慢速笔记接收端",
              "version": "1.0.0",
              "kind": "bundle",
              "entry": "index.html",
              "contract": ">=1.0.0 <2.0.0",
              "capabilities": [],
              "provides": [
                {
                  "interface": "longe.note.capture@1",
                  "operations": [
                    {
                      "name": "capture",
                      "effect": "write",
                      "input": ["sourceKey", "bookTitle", "sourcePointers", "entries", "sessionPointer", "dedupeKey", "color", "contentVersion", "deleted"],
                      "output": ["status", "pointer", "refused", "detail"]
                    }
                  ]
                }
              ]
            }
            """);
            var dxPkg = (await center.PackAsync(new PackRequest(dxDir))).Package;
            var slowPkg = (await center.PackAsync(new PackRequest(slowDir))).Package;
            var dxIdentity = "ai.dengxia.reader@" + center.Inspect(dxPkg).Fingerprint;
            var dxKey = await InstallBundleAsync(center, dxPkg);
            var slowKey = await InstallBundleAsync(center, slowPkg);
            long RevOf(string key) => center.State().Applications.Single(a => a.Key == key).Installation.Revision!.Value;

            // 1. A-59: In-flight capture call MUST be cancelled immediately with WIRING_ENDED upon RevokeWiring!
            center.ConfirmWiring(new WiringChange(dxKey, slowKey, CoreAdmission.NoteCaptureInterface, RevOf(dxKey), RevOf(slowKey)));
            var dxOpen = await center.OpenAsync(dxKey);
            var dxPage = center.AttendWiring(dxKey, dxOpen.Generation, dxOpen.Token, _ => { });
            var slowOpen = await center.OpenAsync(slowKey);
            var receivedReqTcs = new TaskCompletionSource<WiringRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowPage = center.AttendWiring(slowKey, slowOpen.Generation, slowOpen.Token, req => receivedReqTcs.TrySetResult(req));
            center.ReadyWiring(slowPage);

            try
            {
                var inFlightTask = center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "capture",
                    JsonSerializer.SerializeToElement(new
                    {
                        sourceKey = dxIdentity + "/in-flight-book",
                        bookTitle = "在途测试书",
                        entries = new[] { new { role = "quote", text = "在途划线" } },
                        dedupeKey = "inflight-1"
                    }));
                var capturedReq = await receivedReqTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(dxIdentity, capturedReq.CallerIdentity);

                // Revoke while call is in-flight -> call immediately fails with WIRING_ENDED, late answer is dropped!
                center.RevokeWiring(new WiringChange(dxKey, slowKey, CoreAdmission.NoteCaptureInterface, RevOf(dxKey), RevOf(slowKey)));
                var revokedErr = await Assert.ThrowsAsync<HostError>(() => inFlightTask);
                Assert.Equal("WIRING_ENDED", revokedErr.Code);
                center.AnswerWiring(slowPage, capturedReq.Id, JsonSerializer.SerializeToElement(new { status = "created", pointer = "longe://note/bk_x/nt_x" }));

                // Subsequent capture after revoke fails with WIRING_MISSING.
                var afterRevokeErr = await Assert.ThrowsAsync<HostError>(() =>
                    center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "capture",
                        JsonSerializer.SerializeToElement(new
                        {
                            sourceKey = dxIdentity + "/in-flight-book",
                            entries = new[] { new { role = "quote", text = "撤回后划线" } },
                            dedupeKey = "after-revoke-1"
                        })));
                Assert.Equal("WIRING_MISSING", afterRevokeErr.Code);

                // 2. Wire Dengxia to real bundled Shiye -> check connection handle changes across revoke/re-wire,
                // stays identical across disable/enable, and replays 3 highlights idempotently without duplicates!
                center.ConfirmWiring(new WiringChange(dxKey, shiyeKey, CoreAdmission.NoteCaptureInterface, RevOf(dxKey), RevOf(shiyeKey)));
                var conns1 = center.WiringConnections(dxPage, CoreAdmission.NoteCaptureInterface);
                Assert.Single(conns1);
                Assert.True(conns1[0].Usable);
                var handle1 = conns1[0].Connection;

                // Disable Shiye -> same connection handle stays (usable=false), capture returns PROVIDER_STOPPED!
                await DoActionAsync(center, shiyeKey, "disable");
                var connsDisabled = center.WiringConnections(dxPage, CoreAdmission.NoteCaptureInterface);
                Assert.Single(connsDisabled);
                Assert.Equal(handle1, connsDisabled[0].Connection);
                Assert.False(connsDisabled[0].Usable);
                var stoppedErr = await Assert.ThrowsAsync<HostError>(() =>
                    center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "capture",
                        JsonSerializer.SerializeToElement(new
                        {
                            sourceKey = dxIdentity + "/replay-book",
                            bookTitle = "停用补送书",
                            entries = new[] { new { role = "quote", text = "停用期划线" } },
                            dedupeKey = "replay-1"
                        })));
                Assert.Equal("PROVIDER_STOPPED", stoppedErr.Code);

                // Re-enable Shiye -> same handle becomes usable=true; replay 3 highlights (with a duplicate retry of #2) -> exact 3 notes!
                await DoActionAsync(center, shiyeKey, "enable");
                var connsEnabled = center.WiringConnections(dxPage, CoreAdmission.NoteCaptureInterface);
                Assert.Single(connsEnabled);
                Assert.Equal(handle1, connsEnabled[0].Connection);
                Assert.True(connsEnabled[0].Usable);

                var replayIds = new[] { "replay-1", "replay-2", "replay-2", "replay-3" };
                string? replayBookId = null;
                foreach (var (rid, idx) in replayIds.Select((id, i) => (id, i)))
                {
                    var pos = rid switch { "replay-1" => "0-10", "replay-2" => "20-30", _ => "40-50" };
                    var r = await center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "capture",
                        JsonSerializer.SerializeToElement(new
                        {
                            sourceKey = dxIdentity + "/replay-book",
                            bookTitle = "停用补送书",
                            sourcePointers = new[] { $"longe://dengxia/replay-book/v1:{pos}" },
                            entries = new[] { new { role = "quote", text = "原文-" + rid }, new { role = "thought", text = "想法-" + rid } },
                            dedupeKey = rid,
                            color = "jade",
                            contentVersion = "r1",
                            deleted = false
                        }));
                    Assert.Equal(idx == 2 ? "existing" : "created", r.GetProperty("status").GetString());
                    replayBookId ??= r.GetProperty("pointer").GetString()!.Split('/')[3];
                }
                var replayedBook = await AskShiyeWorkerAsync(center, shiyeKey, "book", new { bookId = replayBookId!, from = 0 });
                Assert.Equal(3, replayedBook.GetProperty("book").GetProperty("highlightCount").GetInt32());

                // Revoke & re-wire -> opaque connection handle MUST change so Dengxia knows to ask before backfilling!
                center.RevokeWiring(new WiringChange(dxKey, shiyeKey, CoreAdmission.NoteCaptureInterface, RevOf(dxKey), RevOf(shiyeKey)));
                Assert.Empty(center.WiringConnections(dxPage, CoreAdmission.NoteCaptureInterface));
                center.ConfirmWiring(new WiringChange(dxKey, shiyeKey, CoreAdmission.NoteCaptureInterface, RevOf(dxKey), RevOf(shiyeKey)));
                var conns2 = center.WiringConnections(dxPage, CoreAdmission.NoteCaptureInterface);
                Assert.Single(conns2);
                Assert.NotEqual(handle1, conns2[0].Connection);

                // 3. A-61: Dengxia CANNOT read anything from Shiye via longe.note.capture@1 or longe.resource.read@1,
                // and CANNOT spoof another app's sourceKey!
                var readAttempt = await Assert.ThrowsAsync<HostError>(() =>
                    center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "readContainer",
                        JsonSerializer.SerializeToElement(new { containerId = replayBookId! })));
                Assert.Equal("INTERFACE_NOT_DECLARED", readAttempt.Code);

                var directResourceRead = await Assert.ThrowsAsync<HostError>(() =>
                    center.CallWiringAsync(dxPage, CoreAdmission.ResourceReadInterface, "listContainers",
                        JsonSerializer.SerializeToElement(new { })));
                Assert.Equal("DENIED", directResourceRead.Code);

                var spoofOther = await Assert.ThrowsAsync<HostError>(() =>
                    center.CallWiringAsync(dxPage, CoreAdmission.NoteCaptureInterface, "capture",
                        JsonSerializer.SerializeToElement(new
                        {
                            sourceKey = $"dev.other.app@{HexKey('8')}/stolen",
                            bookTitle = "冒写书",
                            entries = new[] { new { role = "quote", text = "冒写" } },
                            dedupeKey = "spoof-other-1"
                        })));
                Assert.Equal("DENIED", spoofOther.Code);
            }
            finally
            {
                center.LeaveWiring(dxPage);
                center.LeaveWiring(slowPage);
            }
        }
        finally
        {
            await center.DisposeAsync();
            await runtime.DisposeAsync();
        }
    }
}
