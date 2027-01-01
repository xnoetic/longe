using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Longe.Host.Tests;

// D-127, Host R-103, S-108, A-188..A-191.
// Host-isolated per-application temporary UI scratchpad tests:
// - R-7 lease enforcement (cross-app, stale generation, stopped/disabled app all denied)
// - R-6 pure read never creates directories or files
// - R-27 STORAGE_PAUSED blocks writes while keeping read and explicit clear open
// - R-43 / Export never includes scratchpad bytes; uninstall retains scratchpad for same-identity reinstall
// - R-45 bundled fixed-directory scratchpad (up to 2 MiB) vs general app cap (256 KiB, DRAFT_TOO_LARGE)
// - Symlink safety and D-86 StorageOverview accounting
// - HTTP route POST /api/draft enforces X-Longe-Client: ui and exact 413 DRAFT_TOO_LARGE
public sealed class ScratchpadHostTests : IDisposable
{
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-scratchpad-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly ECDsa author = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public ScratchpadHostTests()
    {
        DevelopmentProfile.InitializeHost(home);
        File.WriteAllBytes(Path.Combine(home, VerifiedPackage.TrustFile), author.ExportSubjectPublicKeyInfo());
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(true, []));
    }

    public void Dispose()
    {
        author.Dispose();
        try { if (Directory.Exists(home)) Directory.Delete(home, recursive: true); } catch { }
    }

    private SignedBundle MakeApp(string id, string[]? scopes = null, ECDsa? signer = null)
    {
        var manifest = new ApplicationManifest("test." + id, id, "1.0.0", "bundle", id + ".html", ">=1.0.0 <2.0.0",
            scopes ?? ["data.read", "data.write"]);
        var json = JsonSerializer.Serialize(manifest, DevelopmentProfile.Json);
        var files = new Dictionary<string, byte[]>
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(json),
            [manifest.Entry] = Encoding.UTF8.GetBytes("<!doctype html><html><body>" + id + "</body></html>")
        };
        var bytes = PluginArtifactArchive.Encode(LocalContentSnapshot.FromFiles(files));
        var sig = (signer ?? author).SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new SignedBundle(json, Convert.ToBase64String(sig), Archive: Convert.ToBase64String(bytes));
    }

    private static async Task<string> InstallAsync(ApplicationCenter center, SignedBundle bundle)
    {
        var preview = center.Inspect(bundle);
        var cmd = new Command(Guid.NewGuid().ToString("N"), preview.Action, preview.Revision, preview.Generation, preview.Digest);
        var decision = new Decision(preview.Key, cmd, bundle, preview.Seal);
        var trial = center.PrepareTrial(decision);
        var receipt = await center.ApplyAsync(decision with { Trial = new TrialResult(trial.Stamp, true) });
        Assert.Equal("applied", receipt.Phase);
        return preview.Key;
    }

    private static async Task ActAsync(ApplicationCenter center, string key, string action)
    {
        var state = center.State().Applications.Single(a => a.Key == key).Installation;
        var offer = state.Actions.Single(o => o.Action == action && o.Allowed);
        var cmd = new Command(Guid.NewGuid().ToString("N"), action, state.Revision ?? 0, state.Generation ?? 0, offer.Digest);
        var decision = new Decision(key, cmd);
        if (action == "enable")
        {
            var trial = center.PrepareTrial(decision);
            decision = decision with { Trial = new TrialResult(trial.Stamp, true) };
        }
        var receipt = await center.ApplyAsync(decision);
        Assert.Equal("applied", receipt.Phase);
    }

    [Fact]
    public async Task R103_ReadWriteClear_IsolatedByIdentityGenerationAndExcludedFromExport()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();

        // App A declares data.read/data.write; App B declares ZERO capabilities — both can use scratchpad.
        var bundleA = MakeApp("alpha");
        var bundleB = MakeApp("beta", scopes: []);
        var keyA = await InstallAsync(center, bundleA);
        var keyB = await InstallAsync(center, bundleB);

        var openA = await center.OpenAsync(keyA);
        var openB = await center.OpenAsync(keyB);

        // R-6: Pure read on fresh app returns Exists=false and creates NO scratchpad file.
        var scratchPathA = Path.Combine(home, "applications", keyA, DevelopmentProfile.Scratchpad);
        var emptyA = await center.ScratchpadAsync(new AppScratchpadRequest(keyA, openA.Generation, openA.Token, "read"));
        Assert.False(emptyA.Exists);
        Assert.Null(emptyA.Payload);
        Assert.False(File.Exists(scratchPathA));

        // Save formal content for A, then write a separate scratchpad draft.
        await center.CallAsync(new AppCall(keyA, openA.Generation, openA.Token, "data.write",
            new DraftEdit("正式第一章", 0, openA.Generation)));
        var draftPayload = "{\"kind\":\"longe.dom.v1\",\"baseRevision\":1,\"fields\":{\"textarea[aria=正文]\":\"未保存草稿第二版\"}}";
        var written = await center.ScratchpadAsync(new AppScratchpadRequest(keyA, openA.Generation, openA.Token, "write", draftPayload));
        Assert.True(written.Exists);
        Assert.Equal(draftPayload, written.Payload);
        Assert.True(File.Exists(scratchPathA));

        // Formal Export(keyA) MUST stay on "正式第一章" with zero scratchpad leakage.
        Assert.Equal("正式第一章", center.Export(keyA).Text);
        Assert.Equal(1, center.Export(keyA).Revision);

        // App B (zero capabilities) can write its own scratchpad, cannot read A's, and cross-app token is DENIED.
        var payloadB = "{\"kind\":\"longe.dom.v1\",\"fields\":{\"#f\":\"B草稿\"}}";
        await center.ScratchpadAsync(new AppScratchpadRequest(keyB, openB.Generation, openB.Token, "write", payloadB));
        var readB = await center.ScratchpadAsync(new AppScratchpadRequest(keyB, openB.Generation, openB.Token, "read"));
        Assert.Equal(payloadB, readB.Payload);

        var crossErr = await Assert.ThrowsAsync<HostError>(() =>
            center.ScratchpadAsync(new AppScratchpadRequest(keyA, openA.Generation, openB.Token, "read")));
        Assert.Equal("DENIED", crossErr.Code);

        // Disable A -> old token immediately DENIED (R-3), scratchpad preserved on disk.
        await ActAsync(center, keyA, "disable");
        var disabledErr = await Assert.ThrowsAsync<HostError>(() =>
            center.ScratchpadAsync(new AppScratchpadRequest(keyA, openA.Generation, openA.Token, "write", "late")));
        Assert.Equal("DENIED", disabledErr.Code);

        // Re-enable A -> new generation reads back prior scratchpad, old generation still DENIED.
        await ActAsync(center, keyA, "enable");
        var openA2 = await center.OpenAsync(keyA);
        Assert.True(openA2.Generation > openA.Generation);
        var staleGenErr = await Assert.ThrowsAsync<HostError>(() =>
            center.ScratchpadAsync(new AppScratchpadRequest(keyA, openA.Generation, openA2.Token, "read")));
        Assert.Equal("DENIED", staleGenErr.Code);

        var recovered = await center.ScratchpadAsync(new AppScratchpadRequest(keyA, openA2.Generation, openA2.Token, "read"));
        Assert.True(recovered.Exists);
        Assert.Equal(draftPayload, recovered.Payload);

        // Uninstall A -> Export still returns only formal "正式第一章"; reinstall same identity retains scratchpad.
        await ActAsync(center, keyA, "uninstall");
        Assert.Equal("正式第一章", center.Export(keyA).Text);
        var keyA3 = await InstallAsync(center, bundleA);
        Assert.Equal(keyA, keyA3);
        var openA3 = await center.OpenAsync(keyA3);
        var afterReinstall = await center.ScratchpadAsync(new AppScratchpadRequest(keyA3, openA3.Generation, openA3.Token, "read"));
        Assert.True(afterReinstall.Exists);
        Assert.Equal(draftPayload, afterReinstall.Payload);

        // Explicit clear deletes the file cleanly.
        Assert.Equal(written.Revision, afterReinstall.Revision);
        var cleared = await center.ScratchpadAsync(new AppScratchpadRequest(keyA3, openA3.Generation, openA3.Token, "clear",
            ExpectedRevision: afterReinstall.Revision));
        Assert.False(cleared.Exists);
        Assert.False(File.Exists(scratchPathA));
    }

    [Fact]
    public async Task R103_StoragePaused_BlocksWrite_AllowsReadAndClear()
    {
        var disk = new StubVolume(freeBytes: 1024L * 1024 * 1024, totalBytes: 10L * 1024 * 1024 * 1024);
        await using var health = new StorageHealth(home, disk);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, storage: health);
        await center.StartAsync();

        var key = await InstallAsync(center, MakeApp("paused-app"));
        var open = await center.OpenAsync(key);
        const string initial = "{\"kind\":\"longe.dom.v1\",\"fields\":{\"#a\":\"暂停前草稿\"}}";
        await center.ScratchpadAsync(new AppScratchpadRequest(key, open.Generation, open.Token, "write", initial));

        // Transition Host storage into STORAGE_PAUSED (R-27).
        disk.FreeBytes = 10 * 1024 * 1024; // 10 MB < 64 MB pause threshold
        health.Probe();
        Assert.True(health.Snapshot.AdmissionPaused);

        var err = await Assert.ThrowsAsync<HostError>(() =>
            center.ScratchpadAsync(new AppScratchpadRequest(key, open.Generation, open.Token, "write", "{\"fields\":{\"#a\":\"新字\"}}")));
        Assert.Equal("STORAGE_PAUSED", err.Code);

        // Existing scratchpad stays intact and readable during pause.
        var kept = await center.ScratchpadAsync(new AppScratchpadRequest(key, open.Generation, open.Token, "read"));
        Assert.True(kept.Exists);
        Assert.Equal(initial, kept.Payload);

        // Explicit clear remains allowed to free space.
        var cleared = await center.ScratchpadAsync(new AppScratchpadRequest(key, open.Generation, open.Token, "clear",
            ExpectedRevision: kept.Revision));
        Assert.False(cleared.Exists);
        Assert.True(health.Snapshot.AdmissionPaused);
    }

    // A-191. One UTF-8 byte can occupy six bytes on disk when JSON-escaped.
    [Fact]
    public async Task R103_GeneralLimitRoundTripsEscapesAndPreservesThePriorDraftOnOverflow()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();
        var key = await InstallAsync(center, MakeApp("limit"));
        var open = await center.OpenAsync(key);
        var payload = new string('<', 256 * 1024 - 3) + "文";
        var request = new AppScratchpadRequest(key, open.Generation, open.Token, "write", payload);
        var written = await center.ScratchpadAsync(request);
        Assert.True(written.Exists);
        var read = request with { Operation = "read", Payload = null };
        Assert.Equal(payload, (await center.ScratchpadAsync(read)).Payload);
        var overflow = await Assert.ThrowsAsync<HostError>(() => center.ScratchpadAsync(request with
            { Payload = payload + "x", ExpectedRevision = written.Revision }));
        Assert.Equal(("DRAFT_TOO_LARGE", 413), (overflow.Code, overflow.HttpStatus));
        Assert.Equal(written, await center.ScratchpadAsync(read));
    }

    // A-189. A second window that opened the same empty slot never owned the first window's draft.
    [Fact]
    public async Task R103_AnotherWindowCannotOverwriteOrClearAnUnseenDraft()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();
        var key = await InstallAsync(center, MakeApp("windows"));
        var first = await center.OpenAsync(key);
        var second = await center.OpenAsync(key);
        var read = new AppScratchpadRequest(key, second.Generation, second.Token, "read");
        Assert.False((await center.ScratchpadAsync(read)).Exists);
        var written = await center.ScratchpadAsync(new(key, first.Generation, first.Token, "write", "甲的草稿"));
        Assert.False(string.IsNullOrEmpty(written.Revision));
        foreach (var attempt in new[] { read with { Operation = "write", Payload = "乙的草稿" }, read with { Operation = "clear" } })
        {
            var conflict = await Assert.ThrowsAsync<HostError>(() => center.ScratchpadAsync(attempt));
            Assert.Equal(("DRAFT_CHANGED", 409), (conflict.Code, conflict.HttpStatus));
            Assert.Equal(written, await center.ScratchpadAsync(read));
        }
    }

    // A-189. Delayed replies and delete/recreate of the same text must not confer ownership.
    [Fact]
    public async Task R103_LateWriteAndClearLoseToNewerRevisionEvenWithIdenticalText()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();
        var key = await InstallAsync(center, MakeApp("revision"));
        var open = await center.OpenAsync(key);
        var write = new AppScratchpadRequest(key, open.Generation, open.Token, "write", "初稿");
        var initial = await center.ScratchpadAsync(write);
        var change = write with { Payload = "另一次修改", ExpectedRevision = initial.Revision };
        var updated = await center.ScratchpadAsync(change);
        Assert.NotEqual(initial.Revision, updated.Revision);
        var staleWrite = await Assert.ThrowsAsync<HostError>(() => center.ScratchpadAsync(change));
        Assert.Equal("DRAFT_CHANGED", staleWrite.Code);

        var clear = new AppScratchpadRequest(key, open.Generation, open.Token, "clear", ExpectedRevision: updated.Revision);
        Assert.False((await center.ScratchpadAsync(clear)).Exists);
        Assert.False((await center.ScratchpadAsync(clear)).Exists);
        var resurrect = await Assert.ThrowsAsync<HostError>(() => center.ScratchpadAsync(change));
        Assert.Equal("DRAFT_CHANGED", resurrect.Code);
        var recreated = await center.ScratchpadAsync(write with { Payload = updated.Payload });
        Assert.NotEqual(updated.Revision, recreated.Revision);
        var staleClear = await Assert.ThrowsAsync<HostError>(() => center.ScratchpadAsync(clear));
        Assert.Equal("DRAFT_CHANGED", staleClear.Code);
        Assert.Equal(recreated, await center.ScratchpadAsync(new(key, open.Generation, open.Token, "read")));
    }

    // R-6, A-189. Reading a pre-revision scratchpad does not migrate it until the next write.
    [Fact]
    public async Task R103_LegacyDraftGetsAStableRevisionWithoutRewritingTheFile()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();
        var key = await InstallAsync(center, MakeApp("legacy"));
        var open = await center.OpenAsync(key);
        var folder = Path.Combine(home, "applications", key);
        var identity = DevelopmentProfile.Load<AppLabel>(folder, "identity.json", 2048).Identity;
        var path = Path.Combine(folder, DevelopmentProfile.Scratchpad);
        var legacy = JsonSerializer.SerializeToUtf8Bytes(new { identity, payload = "旧版", updatedAt = "2026-12-31T10:00:00Z" });
        File.WriteAllBytes(path, legacy);
        var read = new AppScratchpadRequest(key, open.Generation, open.Token, "read");
        var previous = await center.ScratchpadAsync(read);
        Assert.Equal("旧版", previous.Payload);
        Assert.False(string.IsNullOrEmpty(previous.Revision));
        Assert.Equal(previous, await center.ScratchpadAsync(read));
        Assert.Equal(legacy, File.ReadAllBytes(path));

        var updated = await center.ScratchpadAsync(read with
            { Operation = "write", Payload = "续写", ExpectedRevision = previous.Revision });
        Assert.NotEqual(previous.Revision, updated.Revision);
        Assert.Equal(updated, await center.ScratchpadAsync(read));
        Assert.Equal(updated.Revision, DevelopmentProfile.Load<AppScratchpadStored>(folder, DevelopmentProfile.Scratchpad, 4096).Revision);
    }

    // R-103. Bad data is not an empty slot and remains available for recovery.
    [Theory]
    [InlineData("truncated")]
    [InlineData("wrong-owner")]
    [InlineData("invalid-revision")]
    public async Task R103_CorruptionAndOwnerMismatchPreserveOriginalBytes(string fault)
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();
        var key = await InstallAsync(center, MakeApp("damaged"));
        var open = await center.OpenAsync(key);
        var folder = Path.Combine(home, "applications", key);
        var path = Path.Combine(folder, DevelopmentProfile.Scratchpad);
        var write = new AppScratchpadRequest(key, open.Generation, open.Token, "write", "原件");
        var current = await center.ScratchpadAsync(write);
        var stored = DevelopmentProfile.Load<AppScratchpadStored>(folder, DevelopmentProfile.Scratchpad, 4096);
        if (fault == "truncated") File.WriteAllText(path, "{");
        else DevelopmentProfile.Store(folder, DevelopmentProfile.Scratchpad, fault == "wrong-owner"
            ? stored with { Identity = "another" } : stored with { Revision = "" });
        var original = File.ReadAllBytes(path);
        var read = await center.ScratchpadAsync(new(key, open.Generation, open.Token, "read"));
        Assert.True(read.Corrupted);
        Assert.False(read.Exists);
        Assert.Null(read.Payload);
        Assert.Null(read.Revision);
        foreach (var op in new[] { "write", "clear" })
        {
            var request = new AppScratchpadRequest(key, open.Generation, open.Token, op,
                op == "write" ? "新内容" : null, current.Revision);
            var rejected = await Assert.ThrowsAsync<HostError>(() => center.ScratchpadAsync(request));
            Assert.Equal("READ_ONLY", rejected.Code);
            Assert.Equal(original, File.ReadAllBytes(path));
        }
    }

    [Fact]
    public async Task R103_SizeLimitSymlinkRejection_AndStorageOverviewAccounting()
    {
        var disk = new StubVolume(freeBytes: 2L * 1024 * 1024 * 1024, totalBytes: 10L * 1024 * 1024 * 1024);
        await using var health = new StorageHealth(home, disk);
        var settings = new ShellSettings(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, storage: health);
        await center.StartAsync();

        var key = await InstallAsync(center, MakeApp("capped-app"));
        var open = await center.OpenAsync(key);

        // > 256 KiB payload rejected with DRAFT_TOO_LARGE (413) for general app.
        var tooLarge = new string('x', 256 * 1024 + 1);
        var err = await Assert.ThrowsAsync<HostError>(() =>
            center.ScratchpadAsync(new AppScratchpadRequest(key, open.Generation, open.Token, "write", tooLarge)));
        Assert.Equal("DRAFT_TOO_LARGE", err.Code);
        Assert.Equal(413, err.HttpStatus);

        // Valid CJK payload near 200 KiB round-trips cleanly even after \uXXXX JSON expansion on disk.
        var bigCjk = new string('文', 65 * 1024); // ~195 KiB UTF-8, ~390 KiB JSON-escaped on disk
        await center.ScratchpadAsync(new AppScratchpadRequest(key, open.Generation, open.Token, "write", bigCjk));
        var readBack = await center.ScratchpadAsync(new AppScratchpadRequest(key, open.Generation, open.Token, "read"));
        Assert.True(readBack.Exists);
        Assert.Equal(bigCjk, readBack.Payload);

        // StorageCleaner.GetOverview() includes scratchpad.json bytes in TotalBytes & SessionsAndReceiptsBytes.
        var scratchPath = Path.Combine(home, "applications", key, DevelopmentProfile.Scratchpad);
        var scratchLen = new FileInfo(scratchPath).Length;
        await using var cleaner = new StorageCleaner(home, health, settings,
            () => Path.Combine(home, "workbench-sessions-v1"), () => null, () => [], enableAutoTimer: false);
        var ov = cleaner.GetOverview();
        Assert.True(ov.SessionsAndReceiptsBytes >= scratchLen);
        Assert.True(ov.TotalBytes >= scratchLen);

        // Symlink scratchpad.json MUST be flagged Corrupted on read and refused with READ_ONLY on write.
        var outsideFile = Path.Combine(home, "outside.txt");
        File.WriteAllText(outsideFile, "do-not-touch");
        File.Delete(scratchPath);
        File.CreateSymbolicLink(scratchPath, outsideFile);
        var symlinkRead = await center.ScratchpadAsync(new AppScratchpadRequest(key, open.Generation, open.Token, "read"));
        Assert.False(symlinkRead.Exists);
        Assert.True(symlinkRead.Corrupted);
        var symlinkWriteErr = await Assert.ThrowsAsync<HostError>(() =>
            center.ScratchpadAsync(new AppScratchpadRequest(key, open.Generation, open.Token, "write", "overwrite")));
        Assert.Equal("READ_ONLY", symlinkWriteErr.Code);
        Assert.Equal("do-not-touch", File.ReadAllText(outsideFile));
    }

    private static async Task<OpenedApplication> OpenShiyeAsync(ApplicationCenter center, BuiltinServices services)
    {
        var byKey = services.Included.ToDictionary(
            b => VerifiedPackage.Hash(Encoding.UTF8.GetBytes(VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Owner)),
            b => b.Bundle, StringComparer.Ordinal);
        if (center.State().Home is { Action: "prepare", Key: { } first })
            await InstallAsync(center, byKey[first]);
        foreach (var item in center.State().Bundled.Where(b => b.Prepare))
            await InstallAsync(center, byKey[item.Key]);

        return await center.OpenAsync(center.State().Applications.Single(a => a.Id == "ai.longe.shiye").Key);
    }

    [Fact]
    public async Task R103_BundledAppScratchpad_UsesFixedDirAllowsLargeDraftAndExcludedFromExportFiles()
    {
        var services = new BuiltinServices(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick, RestLimit = TimeSpan.FromSeconds(3) };
        await center.StartAsync();
        var openShiye = await OpenShiyeAsync(center, services);
        var shiyeKey = openShiye.Key;

        // Bundled worker app allows > 256 KiB (up to 2 MiB) and writes to fixed R-45 bundled-ai.longe.shiye-v1/scratchpad.json.
        var largeDraft = new string('书', 120 * 1024); // ~360 KiB UTF-8 (> 256 KiB general cap)
        var saved = await center.ScratchpadAsync(new AppScratchpadRequest(shiyeKey, openShiye.Generation, openShiye.Token, "write", largeDraft));
        Assert.True(saved.Exists);
        var fixedScratch = Path.Combine(home, "bundled-ai.longe.shiye-v1", DevelopmentProfile.Scratchpad);
        Assert.True(File.Exists(fixedScratch));

        // Trigger worker private dir creation by calling state, then verify ExportFilesAsync ZIP excludes scratchpad.json.
        var page = center.AttendWiring(shiyeKey, openShiye.Generation, openShiye.Token, _ => { });
        try
        {
            await center.CallWorkerAsync(page, "state", JsonSerializer.SerializeToElement(new { from = 0 }));
        }
        finally { center.LeaveWiring(page); }

        // Create a real file in private dir if needed so ExportFilesAsync produces an archive, and check entries.
        var privateDir = Path.Combine(home, "bundled-ai.longe.shiye-v1", "private");
        Directory.CreateDirectory(privateDir);
        File.WriteAllText(Path.Combine(privateDir, "probe.txt"), "formal");
        using var zipStream = new MemoryStream();
        await center.ExportFilesAsync(shiyeKey, () => zipStream);
        zipStream.Position = 0;
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read);
        Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains(DevelopmentProfile.Scratchpad, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(zip.Entries, e => e.FullName == "files/probe.txt");
    }

    // A-191. Exercise the actual route and its request envelope with a fully escaped 2 MiB draft.
    [Fact]
    public async Task R103_BundledHttpLimitIsMeasuredAfterUnescapingAndPreservesThePreviousDraft()
    {
        var services = new BuiltinServices(home);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime, services) { WorkerLimits = Quick };
        await center.StartAsync();
        var open = await OpenShiyeAsync(center, services);
        var access = new LocalAccess(home, TimeProvider.System);
        await using var app = LocalServer.Create(access, 0);
        HostRoutes.MapScratchpad(app, center);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        http.DefaultRequestHeaders.Add("Origin", address);
        http.DefaultRequestHeaders.Add("X-Longe-Client", "ui");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access.Exchange(access.Issue()!)!);

        Task<HttpResponseMessage> Post(AppScratchpadRequest request) =>
            http.PostAsJsonAsync("/api/draft", request, HostJsonContext.Strict.AppScratchpadRequest);

        var text = new string('&', 2 * 1024 * 1024);
        var write = new AppScratchpadRequest(open.Key, open.Generation, open.Token, "write", text);
        using var accepted = await Post(write);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var saved = await accepted.Content.ReadFromJsonAsync(HostJsonContext.Strict.AppScratchpadResult);
        Assert.NotNull(saved);
        Assert.False(string.IsNullOrEmpty(saved.Revision));
        using var overflow = await Post(write with { Payload = text + "x", ExpectedRevision = saved.Revision });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, overflow.StatusCode);
        Assert.Contains("DRAFT_TOO_LARGE", await overflow.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var read = await Post(new(open.Key, open.Generation, open.Token, "read"));
        var recovered = await read.Content.ReadFromJsonAsync(HostJsonContext.Strict.AppScratchpadResult);
        Assert.NotNull(recovered);
        Assert.Equal(saved.Revision, recovered.Revision);
        Assert.Equal(text, recovered.Payload);
    }

    [Fact]
    public async Task R103_HttpRoute_EnforcesUiClientHeaderAndExactStatusCodes()
    {
        var access = new LocalAccess(home, TimeProvider.System);
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();
        var key = await InstallAsync(center, MakeApp("route-app"));
        var open = await center.OpenAsync(key);

        await using var app = LocalServer.Create(access, 0);
        HostRoutes.MapScratchpad(app, center);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.Single();

        using var http = new HttpClient { BaseAddress = new Uri(address) };
        http.DefaultRequestHeaders.Add("Origin", address);
        var uiToken = access.Exchange(access.Issue()!)!;
        var ownerKey = Encoding.ASCII.GetString(DevelopmentProfile.Read(home, DevelopmentProfile.OwnerKey, 64));

        // lg client is rejected with 403 DENIED.
        using (var lgReq = new HttpRequestMessage(HttpMethod.Post, "/api/draft"))
        {
            lgReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerKey);
            lgReq.Headers.Add("X-Longe-Client", "lg");
            lgReq.Content = new StringContent(JsonSerializer.Serialize(
                new AppScratchpadRequest(key, open.Generation, open.Token, "read"), HostJsonContext.Strict.AppScratchpadRequest),
                Encoding.UTF8, "application/json");
            using var lgResp = await http.SendAsync(lgReq);
            Assert.Equal(HttpStatusCode.Forbidden, lgResp.StatusCode);
        }

        // ui client write & read roundtrip succeeds.
        const string payload = "{\"kind\":\"longe.dom.v1\",\"fields\":{\"#x\":\"hello\"}}";
        using (var writeReq = new HttpRequestMessage(HttpMethod.Post, "/api/draft"))
        {
            writeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            writeReq.Headers.Add("X-Longe-Client", "ui");
            writeReq.Content = new StringContent(JsonSerializer.Serialize(
                new AppScratchpadRequest(key, open.Generation, open.Token, "write", payload), HostJsonContext.Strict.AppScratchpadRequest),
                Encoding.UTF8, "application/json");
            using var writeResp = await http.SendAsync(writeReq);
            Assert.Equal(HttpStatusCode.OK, writeResp.StatusCode);
        }

        using (var readReq = new HttpRequestMessage(HttpMethod.Post, "/api/draft"))
        {
            readReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            readReq.Headers.Add("X-Longe-Client", "ui");
            readReq.Content = new StringContent(JsonSerializer.Serialize(
                new AppScratchpadRequest(key, open.Generation, open.Token, "read"), HostJsonContext.Strict.AppScratchpadRequest),
                Encoding.UTF8, "application/json");
            using var readResp = await http.SendAsync(readReq);
            Assert.Equal(HttpStatusCode.OK, readResp.StatusCode);
            var body = await readResp.Content.ReadAsStringAsync();
            var res = JsonSerializer.Deserialize(body, HostJsonContext.Strict.AppScratchpadResult)!;
            Assert.True(res.Exists);
            Assert.Equal(payload, res.Payload);
        }

        // Oversized payload (> 256 KiB for non-bundled app) returns 413 DRAFT_TOO_LARGE.
        using (var bigReq = new HttpRequestMessage(HttpMethod.Post, "/api/draft"))
        {
            bigReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uiToken);
            bigReq.Headers.Add("X-Longe-Client", "ui");
            bigReq.Content = new StringContent(JsonSerializer.Serialize(
                new AppScratchpadRequest(key, open.Generation, open.Token, "write", new string('a', 300 * 1024)), HostJsonContext.Strict.AppScratchpadRequest),
                Encoding.UTF8, "application/json");
            using var bigResp = await http.SendAsync(bigReq);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigResp.StatusCode);
            Assert.Contains("DRAFT_TOO_LARGE", await bigResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    private sealed class StubVolume(long freeBytes, long totalBytes) : IStorageVolume
    {
        public long FreeBytes { get; set; } = freeBytes;
        public (long Free, long Total)? Measure() => (FreeBytes, totalBytes);
        public void TryWrite()
        {
            if (FreeBytes < 64L * 1024 * 1024) throw new IOException("No space left on device", 28);
        }
    }
}
