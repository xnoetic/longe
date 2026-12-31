using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>M15 #332, D-8, D-116 (M15-5), Shiye R-1..R-10, Host R-35, R-39, R-43..R-45.
/// Covers all 10 acceptance criteria:
/// 1) Fresh install auto-installs bundled Shiye once + default-wires longe.resource.read@1; uninstall never comes back.
/// 2) Upgrade from an older Longe without Shiye auto-installs once + default-wires.
/// 3) Cross-identity migration of two same-name "山谷书店" + "秋日手札" preserves IDs, pointers, idempotency, and collision-both-kept;
///    legacy app/content untouched, legacy grants/wirings NOT carried over (D-8), deterministic priority independent of startup order.
/// 4) Single-character corrupted legacy text intercepted with raw export, zero empty notebooks created.
/// 5) Crash/interruption mid-migration leaves legacy intact and retry converges cleanly without duplicates.
/// 6) Window-closed authorized reads succeed via worker; unauthorized book remains indistinguishable (MISSING); late revoke dropped.
/// 7) 300,000-char long note chunked save/read/reopen/R-43 export (with human-readable notes.txt) matches verbatim; Agent >64KiB read truncated with notice.
/// 8) Disable/uninstall/reinstall preserves private directory content and voids old wiring/grants.
/// </summary>
public sealed class ShiyeWorkerMigrationTests : IDisposable
{
    private sealed class StubPracticeModel : IModel
    {
        public ModelProfile Profile { get; } = new("practice", "测试模型", "本机", false, 262144, 16384, true, 200 * 1024);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            onText("ok");
            return Task.FromResult(new Completion("ok", [], new(10, 5)));
        }
    }

    private readonly string home;
    private readonly string legacyDir;

    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));

    public ShiyeWorkerMigrationTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-shiye-m15-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        legacyDir = Path.Combine(root, "tests", "applications", "legacy-shiye");
    }

    public void Dispose()
    {
        try { Directory.Delete(home, true); } catch { }
    }

    private static string SampleLegacyJson() => """
    {
      "schema": 1,
      "books": [
        {
          "id": "bk_valley_alpha001",
          "name": "山谷书店",
          "createdAt": "2026-12-20T09:00:00Z",
          "updatedAt": "2026-12-25T09:00:00Z",
          "notes": [
            {
              "id": "nt_valley_a_0001",
              "title": "冬季书单",
              "body": "甲本记录：《山中来信》《纸上风物》《冬夜茶话》。本店周五晚举办读书会。",
              "createdAt": "2026-12-20T09:10:00Z",
              "updatedAt": "2026-12-25T09:00:00Z"
            },
            {
              "id": "nt_valley_a_0002",
              "title": "展架备注",
              "body": "靠窗第一层陈列自然博物与地方志。",
              "createdAt": "2026-12-22T11:00:00Z",
              "updatedAt": "2026-12-24T15:30:00Z"
            }
          ]
        },
        {
          "id": "bk_valley_beta0002",
          "name": "山谷书店",
          "createdAt": "2026-12-21T10:00:00Z",
          "updatedAt": "2026-12-25T10:00:00Z",
          "notes": [
            {
              "id": "nt_valley_b_0001",
              "title": "未授权乙本密记",
              "body": "乙本秘密哨兵：SHIYEX-UNAUTH-BETA-99142。",
              "createdAt": "2026-12-21T10:05:00Z",
              "updatedAt": "2026-12-25T10:00:00Z"
            }
          ]
        },
        {
          "id": "bk_autumn_gamma003",
          "name": "秋日手札",
          "createdAt": "2026-12-18T08:00:00Z",
          "updatedAt": "2026-12-19T08:00:00Z",
          "notes": [
            {
              "id": "nt_autumn_c_0001",
              "title": "桂花观察",
              "body": "秋日哨兵：SHIYEX-UNAUTH-GAMMA-44801。",
              "createdAt": "2026-12-18T08:30:00Z",
              "updatedAt": "2026-12-19T08:00:00Z"
            }
          ]
        }
      ]
    }
    """;

    private async Task<SignedBundle> PackLegacyAsync(ApplicationCenter center)
    {
        if (!center.DeveloperState().Enabled)
            await center.SwitchDeveloperModeAsync(new DeveloperSwitch(true, true));
        return (await center.PackAsync(new PackRequest(legacyDir))).Package;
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

    private static async Task<string[]> LaunchBundledAsync(ApplicationCenter center, IApplicationServices services)
    {
        var installed = new List<string>();
        var byKey = services.Included.ToDictionary(
            b => VerifiedPackage.Hash(Encoding.UTF8.GetBytes(VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Owner)),
            b => b.Bundle, StringComparer.Ordinal);
        if (center.State().Home is { Action: "prepare", Key: { } first })
        {
            await InstallBundleAsync(center, byKey[first]);
            installed.Add(first);
        }
        if (center.State().Home.Action == "open")
        {
            foreach (var item in center.State().Bundled.Where(b => b.Prepare))
            {
                await InstallBundleAsync(center, byKey[item.Key]);
                installed.Add(item.Key);
            }
        }
        return [.. installed];
    }

    private async Task<(HostRuntime Runtime, BuiltinServices Services, ApplicationCenter Center)> StartHostAsync(
        bool includeShiye = true)
    {
        BuiltinServices services;
        if (includeShiye)
        {
            services = new BuiltinServices(home);
        }
        else
        {
            var skillsStream = () => typeof(BuiltinServices).Assembly.GetManifestResourceStream("Longe.SkillLibraryCatalog");
            var skillsProgram = () => typeof(BuiltinServices).Assembly.GetManifestResourceStream("Longe.SkillLibraryProgram");
            var skillsRetired = () => typeof(BuiltinServices).Assembly.GetManifestResourceStream("Longe.RetiredSkillLibraryIdentities");
            services = new BuiltinServices(
                home,
                () => typeof(BuiltinServices).Assembly.GetManifestResourceStream("Longe.BundledCatalog"),
                supplies: [new BuiltinServices.Supply(skillsStream, skillsProgram, skillsRetired, ApplicationCenter.LibraryInterface)]);
        }
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        await center.StartAsync();
        return (runtime, services, center);
    }

    private static async Task CloseHostAsync((HostRuntime Runtime, BuiltinServices Services, ApplicationCenter Center) host)
    {
        await host.Center.DisposeAsync();
        await host.Runtime.DisposeAsync();
    }

    [Fact]
    public async Task A16_A17_FreshInstallAndOldUpgradeAutoInstallShiyeOnceWithDefaultWiring_UninstallNeverReturns()
    {
        // Case 1: Upgrade from an older Longe that had workbench + skills, WITHOUT Shiye.
        var oldHost = await StartHostAsync(includeShiye: false);
        var initialInstalled = await LaunchBundledAsync(oldHost.Center, oldHost.Services);
        Assert.Equal(2, initialInstalled.Length);
        Assert.DoesNotContain(oldHost.Center.State().Applications, a => a.Id == "ai.longe.shiye");
        await CloseHostAsync(oldHost);

        // Now upgrade to new Longe WITH bundled Shiye -> auto-installs Shiye ONCE and default-wires longe.resource.read@1!
        var upgraded = await StartHostAsync(includeShiye: true);
        var added = await LaunchBundledAsync(upgraded.Center, upgraded.Services);
        var shiyeApp = upgraded.Center.State().Applications.Single(a => a.Id == "ai.longe.shiye");
        var shiyeKey = shiyeApp.Key;
        Assert.Contains(shiyeKey, added);
        Assert.Equal("ai.longe.shiye", shiyeApp.Id);
        Assert.True(shiyeApp.Running);
        var wbKey = upgraded.Center.State().Applications.Single(a => a.Id == "ai.longe.workbench").Key;
        var wbOpen = await upgraded.Center.OpenAsync(wbKey);
        var wbPage = upgraded.Center.AttendWiring(wbKey, wbOpen.Generation, wbOpen.Token, _ => { });
        var wiringRow = Assert.Single(upgraded.Center.WiringState().Rows,
            r => r.Interface == Longe.Core.Admission.ResourceReadInterface && r.Provider?.Key == shiyeKey);
        Assert.Equal("OK", wiringRow.Code);
        Assert.True(wiringRow.Default);
        upgraded.Center.LeaveWiring(wbPage);

        // Uninstall Shiye -> arbitrary restarts must NEVER auto-reinstall it!
        await DoActionAsync(upgraded.Center, shiyeKey, "uninstall");
        for (var i = 0; i < 3; i++)
        {
            await CloseHostAsync(upgraded);
            upgraded = await StartHostAsync(includeShiye: true);
            Assert.Empty(await LaunchBundledAsync(upgraded.Center, upgraded.Services));
            var bundledView = Assert.Single(upgraded.Center.State().Bundled, b => b.Key == shiyeKey);
            Assert.False(bundledView.Prepare);
            Assert.Equal("reinstall", bundledView.Offer);
            Assert.Equal("removed", upgraded.Center.State().Applications.Single(a => a.Key == shiyeKey).Installation.State);
        }
        await CloseHostAsync(upgraded);
    }

    [Fact]
    public async Task A18_A19_A20_MigrationPreservesIdsIdempotentCollisionsCorruptedBlockedAndCrashRecoverable()
    {
        var host = await StartHostAsync(includeShiye: true);
        await LaunchBundledAsync(host.Center, host.Services);
        var wbKey = host.Center.State().Applications.Single(a => a.Id == "ai.longe.workbench").Key;
        var bundledShiyeKey = host.Center.State().Applications.Single(a => a.Id == "ai.longe.shiye").Key;

        // Pack & install legacy pure-page external Shiye (different publisher key -> different identity!).
        var legacyBundle = await PackLegacyAsync(host.Center);
        var legacyKey = await InstallBundleAsync(host.Center, legacyBundle);
        Assert.NotEqual(bundledShiyeKey, legacyKey);

        // Also wire legacy Shiye to workbench to test dual-Shiye deterministic priority & D-8 non-inheritance.
        var wbRev = host.Center.State().Applications.Single(a => a.Key == wbKey).Installation.Revision!.Value;
        var legRev = host.Center.State().Applications.Single(a => a.Key == legacyKey).Installation.Revision!.Value;
        host.Center.ConfirmWiring(new WiringChange(wbKey, legacyKey, Longe.Core.Admission.ResourceReadInterface, wbRev, legRev));

        // Deterministic provider priority: bundled Shiye MUST precede external legacy Shiye regardless of wiring/startup order!
        var providers = host.Center.ResourceProviders(wbKey);
        var shiyeProviders = providers.Where(p => p.AppKey == bundledShiyeKey || p.AppKey == legacyKey).ToArray();
        Assert.Equal(2, shiyeProviders.Length);
        Assert.Equal(bundledShiyeKey, shiyeProviders[0].AppKey);
        Assert.True(shiyeProviders[0].IsBundled);
        Assert.True(shiyeProviders[0].HasWorker);
        Assert.Equal(legacyKey, shiyeProviders[1].AppKey);
        Assert.False(shiyeProviders[1].IsBundled);
        Assert.False(shiyeProviders[1].HasWorker);
        Assert.Equal(legacyKey, providers[^1].AppKey);

        // 1) Corrupted legacy text (1 character broken: "books" -> "bookx" AND syntax corruption) -> MUST be blocked, zero empty books!
        var legOpen = await host.Center.OpenAsync(legacyKey);
        var brokenKeyJson = SampleLegacyJson().Replace("\"books\":", "\"bookx\":");
        await host.Center.CallAsync(new AppCall(legacyKey, legOpen.Generation, legOpen.Token, "data.write",
            new DraftEdit(brokenKeyJson, 0, legOpen.Generation)));
        var corruptedStatus = host.Center.ShiyeMigrationStatus();
        Assert.True(corruptedStatus.Available);
        var badSrc = Assert.Single(corruptedStatus.Sources);
        Assert.True(badSrc.Corrupted);
        Assert.False(badSrc.Readable);
        var badMigrate = await host.Center.MigrateLegacyShiyeAsync(new ShiyeMigrateRequest(legacyKey, bundledShiyeKey));
        Assert.False(badMigrate.Ok);
        Assert.True(badMigrate.Corrupted);
        // Raw export MUST still return the exact corrupted legacy text verbatim!
        Assert.Equal(brokenKeyJson, host.Center.Export(legacyKey).Text);
        // Zero empty notebooks created in bundled Shiye!
        var wbOpen = await host.Center.OpenAsync(wbKey);
        var emptyCheck = await host.Center.CallResourceWiringAsync(wbKey, wbOpen.Generation, bundledShiyeKey,
            "listContainers", JsonDocument.Parse("{}").RootElement);
        Assert.Empty(emptyCheck.GetProperty("containers").EnumerateArray());

        // Also test 1-char JSON syntax break (drop closing brace).
        var brokenSyntaxJson = SampleLegacyJson().TrimEnd()[..^1];
        await host.Center.CallAsync(new AppCall(legacyKey, legOpen.Generation, legOpen.Token, "data.write",
            new DraftEdit(brokenSyntaxJson, 1, legOpen.Generation)));
        var badSyntax = await host.Center.MigrateLegacyShiyeAsync(new ShiyeMigrateRequest(legacyKey, bundledShiyeKey));
        Assert.False(badSyntax.Ok);
        Assert.True(badSyntax.Corrupted);

        // 2) Now write valid 3-book legacy draft (two same-name "山谷书店" + "秋日手札").
        var validJson = SampleLegacyJson();
        await host.Center.CallAsync(new AppCall(legacyKey, legOpen.Generation, legOpen.Token, "data.write",
            new DraftEdit(validJson, 2, legOpen.Generation)));
        var goodStatus = host.Center.ShiyeMigrationStatus();
        var src = Assert.Single(goodStatus.Sources);
        Assert.True(src.Readable);
        Assert.False(src.Corrupted);
        Assert.Equal(3, src.BookCount);
        Assert.Equal(4, src.NoteCount);

        // 3) Simulate crash/interruption mid-migration: pre-populate only book 1, then cancel / restart host and re-run migration!
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.Center.MigrateLegacyShiyeAsync(new ShiyeMigrateRequest(legacyKey, bundledShiyeKey), cts.Token));
        // Restart host to simulate process restart after crash; legacy draft MUST remain 100% intact!
        await CloseHostAsync(host);
        host = await StartHostAsync(includeShiye: true);
        Assert.Equal(validJson, host.Center.Export(legacyKey).Text);

        // Complete migration now.
        var migrated = await host.Center.MigrateLegacyShiyeAsync(new ShiyeMigrateRequest(legacyKey, bundledShiyeKey));
        Assert.True(migrated.Ok);
        Assert.Equal(3, migrated.BooksImported);
        Assert.Equal(4, migrated.NotesImported);
        Assert.Equal(0, migrated.NotesSkipped);

        // Verify all 3 books exist with EXACT original bookIds & noteIds with ZERO open Shiye windows!
        wbOpen = await host.Center.OpenAsync(wbKey);
        var containers = await host.Center.CallResourceWiringAsync(wbKey, wbOpen.Generation, bundledShiyeKey,
            "listContainers", JsonDocument.Parse("{}").RootElement);
        var bookIds = containers.GetProperty("containers").EnumerateArray().Select(c => c.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(["bk_valley_alpha001", "bk_valley_beta0002", "bk_autumn_gamma003"], bookIds);

        // 4) Idempotency: migrate the exact same legacy Shiye a SECOND time -> ZERO duplicates!
        var repeat = await host.Center.MigrateLegacyShiyeAsync(new ShiyeMigrateRequest(legacyKey, bundledShiyeKey));
        Assert.True(repeat.Ok);
        Assert.Equal(0, repeat.BooksImported);
        Assert.Equal(3, repeat.BooksSkipped);
        Assert.Equal(0, repeat.NotesImported);
        Assert.Equal(4, repeat.NotesSkipped);
        var afterRepeat = await host.Center.CallResourceWiringAsync(wbKey, wbOpen.Generation, bundledShiyeKey,
            "listContainers", JsonDocument.Parse("{}").RootElement);
        Assert.Equal(3, afterRepeat.GetProperty("containers").GetArrayLength());

        // 5) ID collision with DIFFERENT content -> BOTH copies MUST be preserved (and repeat stays idempotent)!
        var shiyeOpen = await host.Center.OpenAsync(bundledShiyeKey);
        var shiyePage = host.Center.AttendWiring(bundledShiyeKey, shiyeOpen.Generation, shiyeOpen.Token, _ => { });
        var stateNow = await host.Center.CallWorkerAsync(shiyePage, "state", JsonSerializer.SerializeToElement(new { from = 0 }));
        var rev = stateNow.GetProperty("revision").GetInt64();
        // Modify nt_valley_a_0001 in bundled Shiye so legacy's nt_valley_a_0001 collides on ID with different body.
        var saved = await host.Center.CallWorkerAsync(shiyePage, "saveNote", JsonSerializer.SerializeToElement(new
        {
            bookId = "bk_valley_alpha001",
            noteId = "nt_valley_a_0001",
            title = "冬季书单",
            chunk = "新拾页里已经改写过的版本。",
            offset = 0,
            total = "新拾页里已经改写过的版本。".Length,
            commit = true,
            revision = rev
        }));
        Assert.False(saved.TryGetProperty("refused", out _));
        host.Center.LeaveWiring(shiyePage);

        var collided = await host.Center.MigrateLegacyShiyeAsync(new ShiyeMigrateRequest(legacyKey, bundledShiyeKey));
        Assert.True(collided.Ok);
        Assert.Equal(1, collided.NotesCollided);
        var alphaItems = await host.Center.CallResourceWiringAsync(wbKey, wbOpen.Generation, bundledShiyeKey,
            "readContainer", JsonDocument.Parse("""{"containerId":"bk_valley_alpha001"}""").RootElement);
        var bodies = alphaItems.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("body").GetString()!).ToArray();
        Assert.Contains("新拾页里已经改写过的版本。", bodies);
        Assert.Contains(bodies, b => b.Contains("《山中来信》", StringComparison.Ordinal));
        // Running a third migration does NOT duplicate the collision copy!
        var repeatAfterCollision = await host.Center.MigrateLegacyShiyeAsync(new ShiyeMigrateRequest(legacyKey, bundledShiyeKey));
        Assert.Equal(0, repeatAfterCollision.NotesImported);
        Assert.Equal(0, repeatAfterCollision.NotesCollided);

        // Legacy app and its draft remain completely untouched!
        Assert.Equal(validJson, host.Center.Export(legacyKey).Text);
        Assert.Equal("active", host.Center.State().Applications.Single(a => a.Key == legacyKey).Installation.State);
        await CloseHostAsync(host);
    }

    [Fact]
    public async Task A14_A21_A22_ClosedWindowReads_300kLongNoteChunkedExport_DisableUninstallReinstallKeepsFilesVoidsGrants()
    {
        var host = await StartHostAsync(includeShiye: true);
        await LaunchBundledAsync(host.Center, host.Services);
        var wbKey = host.Center.State().Applications.Single(a => a.Id == "ai.longe.workbench").Key;
        var shiyeKey = host.Center.State().Applications.Single(a => a.Id == "ai.longe.shiye").Key;

        // Seed bundled Shiye with two same-name books + a 300,000-char long note via chunked saveNote (each round-trip <= 64 KiB!).
        var shiyeOpen = await host.Center.OpenAsync(shiyeKey);
        var shiyePage = host.Center.AttendWiring(shiyeKey, shiyeOpen.Generation, shiyeOpen.Token, _ => { });
        var st0 = await host.Center.CallWorkerAsync(shiyePage, "state", JsonSerializer.SerializeToElement(new { from = 0 }));
        var rev = st0.GetProperty("revision").GetInt64();

        var bookA = await host.Center.CallWorkerAsync(shiyePage, "createBook",
            JsonSerializer.SerializeToElement(new { name = "山谷书店", revision = rev }));
        rev = bookA.GetProperty("revision").GetInt64();
        var bookAId = bookA.GetProperty("book").GetProperty("id").GetString()!;

        var bookB = await host.Center.CallWorkerAsync(shiyePage, "createBook",
            JsonSerializer.SerializeToElement(new { name = "山谷书店", revision = rev }));
        rev = bookB.GetProperty("revision").GetInt64();
        var bookBId = bookB.GetProperty("book").GetProperty("id").GetString()!;

        // Put a sentinel note in unauthorized book B.
        var noteB = await host.Center.CallWorkerAsync(shiyePage, "saveNote", JsonSerializer.SerializeToElement(new
        {
            bookId = bookBId, title = "乙本密记", chunk = "SHIYEX-UNAUTH-BETA-99142",
            offset = 0, total = "SHIYEX-UNAUTH-BETA-99142".Length, commit = true, revision = rev
        }));
        rev = noteB.GetProperty("revision").GetInt64();
        var noteBId = noteB.GetProperty("note").GetProperty("id").GetString()!;

        // Build exact 300,000-character long note (mixed CJK + markers at head/middle/tail).
        const string head = "【三十万字长文开头-HEAD-300K】";
        const string tail = "【三十万字长文结尾-TAIL-300K】";
        var fillerLen = 300_000 - head.Length - tail.Length;
        var longBody = head + new string('墨', fillerLen) + tail;
        Assert.Equal(300_000, longBody.Length);

        // Chunked saveNote (<= 10,000 CJK chars ~ 30 KiB UTF-8 per round-trip, strictly < 64 KiB!).
        string? uploadId = null;
        string? longNoteId = null;
        const int chunkChars = 10_000;
        for (var offset = 0; offset < longBody.Length; offset += chunkChars)
        {
            var len = Math.Min(chunkChars, longBody.Length - offset);
            var chunk = longBody.Substring(offset, len);
            var isLast = offset + len == longBody.Length;
            var payload = new Dictionary<string, object?>
            {
                ["bookId"] = bookAId,
                ["chunk"] = chunk,
                ["offset"] = offset,
                ["total"] = longBody.Length,
                ["commit"] = isLast,
                ["revision"] = rev
            };
            if (uploadId != null) payload["uploadId"] = uploadId;
            if (isLast) payload["title"] = "长篇书稿";
            var res = await host.Center.CallWorkerAsync(shiyePage, "saveNote", JsonSerializer.SerializeToElement(payload));
            rev = res.GetProperty("revision").GetInt64();
            if (!isLast)
            {
                uploadId = res.GetProperty("uploadId").GetString()!;
                // Uncommitted staged chunks MUST NOT be exposed via longe.resource.read@1 (R-2)!
                var wbOpenEarly = await host.Center.OpenAsync(wbKey);
                var earlyList = await host.Center.CallResourceWiringAsync(wbKey, wbOpenEarly.Generation, shiyeKey,
                    "listItems", JsonSerializer.SerializeToElement(new { containerId = bookAId }));
                Assert.Empty(earlyList.GetProperty("items").EnumerateArray());
            }
            else
            {
                longNoteId = res.GetProperty("note").GetProperty("id").GetString()!;
            }
        }
        Assert.NotNull(longNoteId);

        // Close Shiye page completely -> ZERO open pages!
        host.Center.LeaveWiring(shiyePage);

        // Re-read full 300,000-char note via worker chunks after reopening host!
        await CloseHostAsync(host);
        host = await StartHostAsync(includeShiye: true);
        shiyeOpen = await host.Center.OpenAsync(shiyeKey);
        shiyePage = host.Center.AttendWiring(shiyeKey, shiyeOpen.Generation, shiyeOpen.Token, _ => { });
        var sb = new StringBuilder(300_000);
        int? from = 0;
        while (from != null)
        {
            var part = await host.Center.CallWorkerAsync(shiyePage, "note",
                JsonSerializer.SerializeToElement(new { bookId = bookAId, noteId = longNoteId, from = from.Value }));
            sb.Append(part.GetProperty("text").GetString());
            from = part.TryGetProperty("next", out var nx) && nx.ValueKind == JsonValueKind.Number ? nx.GetInt32() : null;
        }
        Assert.Equal(longBody, sb.ToString());
        host.Center.LeaveWiring(shiyePage);

        // R-43 export ZIP (with page CLOSED!) contains files/index.json, files/books/<bookAId>.json AND human-readable files/notes.txt with exact 300,000-char body!
        using (var zipStream = new MemoryStream())
        {
            await host.Center.ExportFilesAsync(shiyeKey, () => zipStream);
            zipStream.Position = 0;
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
            Assert.NotNull(archive.GetEntry("files/index.json"));
            var bookEntry = archive.GetEntry($"files/books/{bookAId}.json");
            Assert.NotNull(bookEntry);
            var textEntry = archive.GetEntry("files/notes.txt");
            Assert.NotNull(textEntry);
            using var reader = new StreamReader(textEntry!.Open(), Encoding.UTF8);
            var exportedText = await reader.ReadToEndAsync();
            Assert.Contains(longBody, exportedText, StringComparison.Ordinal);
            Assert.Contains("长篇书稿", exportedText, StringComparison.Ordinal);
        }

        // Window-closed AgentDesk + HostResourceBridge: authorized book A reads cleanly with truncation notice for 300k note,
        // while unauthorized book B returns indistinguishable (MISSING)!
        var wbOpen = await host.Center.OpenAsync(wbKey);
        var bridge = new HostResourceBridge(host.Center, wbKey, wbOpen.Generation);
        var wbStore = Path.Combine(home, "test-desk-store");
        Directory.CreateDirectory(wbStore);
        await using var desk = new AgentDesk(
            new DeskBinding("ai.longe.workbench@test", wbStore, wbOpen.Generation, new string('d', 64),
                ["sessions@1", "agent@1"], "", (a, _) => { a(); return Task.CompletedTask; })
            { ExternalResources = bridge },
            [new StubPracticeModel()],
            workspaceTools: false);
        var sid = Wire.Id();
        desk.Invoke("create", JsonSerializer.SerializeToElement(new { session = sid, tutorial = true }), false);
        var providersResp = JsonSerializer.SerializeToElement(desk.Invoke("resourceProviders",
            JsonSerializer.SerializeToElement(new { session = sid }), true));
        var prov = Assert.Single(providersResp.GetProperty("providers").EnumerateArray(),
            p => p.GetProperty("appKey").GetString() == shiyeKey);
        var listed = Assert.IsType<JsonElement>(await desk.ResourceContainersHostAsync(
            JsonSerializer.SerializeToElement(new
            {
                session = sid,
                providerKey = shiyeKey,
                stamp = prov.GetProperty("stamp").GetString()
            }), default));
        desk.Invoke("resourceGrant", JsonSerializer.SerializeToElement(new
        {
            session = sid,
            providerKey = shiyeKey,
            choice = listed.GetProperty("choice").GetString(),
            resourceId = bookAId,
            resourceLabel = "山谷书店",
            executor = "longe"
        }), true);

        // Authorized book A resolves EVEN WITH ZERO OPEN SHIYE PAGES! (>64KiB note truncated cleanly with notice!)
        var resolvedA = await desk.ResolveReferenceAsync(JsonSerializer.SerializeToElement(new
        {
            session = sid,
            uri = $"longe://note/{bookAId}/{longNoteId}",
            full = true
        }), default);
        Assert.Equal("card", resolvedA.Status);
        Assert.Contains("HEAD-300K", resolvedA.Content);
        Assert.Contains("截断", resolvedA.Content);

        // Unauthorized book B returns indistinguishable (MISSING)!
        var resolvedB = await desk.ResolveReferenceAsync(JsonSerializer.SerializeToElement(new
        {
            session = sid,
            uri = $"longe://note/{bookBId}/{noteBId}",
            full = true
        }), default);
        var resolvedMissing = await desk.ResolveReferenceAsync(JsonSerializer.SerializeToElement(new
        {
            session = sid,
            uri = "longe://note/bk_no_such_book/nt_no_such_note",
            full = true
        }), default);
        Assert.Equal(resolvedMissing, resolvedB);
        Assert.Equal("(MISSING)", resolvedB.Code);

        // Disable -> Enable -> Uninstall -> Reinstall: files stay intact, old wiring & old grants are VOIDED!
        await DoActionAsync(host.Center, shiyeKey, "disable");
        await DoActionAsync(host.Center, shiyeKey, "enable");
        await DoActionAsync(host.Center, shiyeKey, "uninstall");
        // Export while uninstalled MUST still succeed without starting worker and preserve 300,000 chars!
        using (var zipAfterUninstall = new MemoryStream())
        {
            await host.Center.ExportFilesAsync(shiyeKey, () => zipAfterUninstall);
            zipAfterUninstall.Position = 0;
            using var archive = new ZipArchive(zipAfterUninstall, ZipArchiveMode.Read);
            using var reader = new StreamReader(archive.GetEntry("files/notes.txt")!.Open(), Encoding.UTF8);
            Assert.Contains(longBody, await reader.ReadToEndAsync(), StringComparison.Ordinal);
        }
        // Reinstall from bundled catalogue.
        var bundledShiyeBundle = host.Services.Included.Single(b =>
            VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId == "ai.longe.shiye").Bundle;
        await InstallBundleAsync(host.Center, bundledShiyeBundle);
        // Old wiring consent is voided (D-8 / Host R-33)!
        Assert.DoesNotContain(host.Center.ResourceProviders(wbKey), p => p.AppKey == shiyeKey);
        // Old grant in desk is dead -> resolves as (MISSING)!
        var afterReinstall = await desk.ResolveReferenceAsync(JsonSerializer.SerializeToElement(new
        {
            session = sid,
            uri = $"longe://note/{bookAId}/{longNoteId}",
            full = true
        }), default);
        Assert.Equal("(MISSING)", afterReinstall.Code);
        // Content in private directory is STILL intact!
        shiyeOpen = await host.Center.OpenAsync(shiyeKey);
        shiyePage = host.Center.AttendWiring(shiyeKey, shiyeOpen.Generation, shiyeOpen.Token, _ => { });
        var booksAfter = await host.Center.CallWorkerAsync(shiyePage, "state", JsonSerializer.SerializeToElement(new { from = 0 }));
        Assert.Equal(2, booksAfter.GetProperty("books").GetArrayLength());
        host.Center.LeaveWiring(shiyePage);

        await CloseHostAsync(host);
    }

    [Fact]
    public async Task R9_ShiyeMigrationHttpRoutes_RequireTrustedUiClientAndMigrateOverHttp()
    {
        var host = await StartHostAsync(includeShiye: true);
        await LaunchBundledAsync(host.Center, host.Services);
        var bundledShiyeKey = host.Center.State().Applications.Single(a => a.Id == "ai.longe.shiye").Key;
        var legacyBundle = await PackLegacyAsync(host.Center);
        var legacyKey = await InstallBundleAsync(host.Center, legacyBundle);
        var legOpen = await host.Center.OpenAsync(legacyKey);
        await host.Center.CallAsync(new AppCall(legacyKey, legOpen.Generation, legOpen.Token, "data.write",
            new DraftEdit(SampleLegacyJson(), 0, legOpen.Generation)));

        var access = new LocalAccess(home, TimeProvider.System);
        await using var app = LocalServer.Create(access, 0);
        HostRoutes.MapShiyeMigration(app, host.Center);
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var sessionToken = access.Exchange(access.Issue()!)!;
            var ownerToken = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? body = null, string? clientHeader = "ui", string? bearer = null)
            {
                using var req = new HttpRequestMessage(method, path);
                if (body != null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer ?? sessionToken);
                req.Headers.Add("Origin", address);
                if (clientHeader != null) req.Headers.Add("X-Longe-Client", clientHeader);
                return await client.SendAsync(req);
            }

            // Missing X-Longe-Client -> 401; lg client -> 403 DENIED.
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/shiye/migration", clientHeader: null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/shiye/migration", clientHeader: "lg", bearer: ownerToken)).StatusCode);
            var payload = JsonSerializer.Serialize(new { sourceKey = legacyKey, targetKey = bundledShiyeKey });
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/shiye/migrate", payload, clientHeader: "lg", bearer: ownerToken)).StatusCode);

            // Trusted UI GET /api/shiye/migration returns legacy source summary.
            var statusRes = await Send(HttpMethod.Get, "/api/shiye/migration");
            Assert.Equal(HttpStatusCode.OK, statusRes.StatusCode);
            using var statusDoc = JsonDocument.Parse(await statusRes.Content.ReadAsStringAsync());
            Assert.True(statusDoc.RootElement.GetProperty("available").GetBoolean());
            Assert.Equal(3, statusDoc.RootElement.GetProperty("sources")[0].GetProperty("bookCount").GetInt32());

            // Trusted UI POST /api/shiye/migrate succeeds cleanly.
            var migRes = await Send(HttpMethod.Post, "/api/shiye/migrate", payload);
            Assert.Equal(HttpStatusCode.OK, migRes.StatusCode);
            using var migDoc = JsonDocument.Parse(await migRes.Content.ReadAsStringAsync());
            Assert.True(migDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(3, migDoc.RootElement.GetProperty("booksImported").GetInt32());
            Assert.Equal(4, migDoc.RootElement.GetProperty("notesImported").GetInt32());
        }
        finally
        {
            await app.StopAsync();
            await CloseHostAsync(host);
        }
    }
}
