using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>M15-11 (#339 Part 2), Host R-94, Shiye S-26 / R-21 / R-22, Workbench S-98 / R-65.
/// End-to-end tests with real <see cref="ApplicationCenter"/>, real bundled <c>Longe.Shiye.Worker</c>,
/// real <see cref="AgentDesk"/>, real OAuth2+PKCE login, and an in-process loopback Dengxia mock server.</summary>
public sealed class ShiyeTypesetTests : IDisposable
{
    private readonly string home;
    private static readonly WorkerLimits Quick = new(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3));

    public ShiyeTypesetTests()
    {
        home = Path.Combine(Path.GetTempPath(), "longe-typeset-host-" + Guid.NewGuid().ToString("N"));
        DevelopmentProfile.InitializeHost(home);
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(true, []));
    }

    public void Dispose()
    {
        try { Directory.Delete(home, true); } catch { }
    }

    private sealed class MockDengxiaServer : IAsyncDisposable
    {
        private readonly WebApplication app;
        public string Origin { get; private set; } = "";
        public int FormatRequests { get; private set; }
        public int CheckRequests { get; private set; }
        public string ActiveSubject { get; set; } = "user-alpha";
        public string ActiveDisplayName { get; set; } = "甲作者";
        public string FormatVersion { get; set; } = "2026-12-29-test-v1";
        public int RateLimit { get; set; } = 60;
        public Func<int, Task>? OnCheck { get; set; }
        public string? CheckReply { get; set; }
        private readonly Dictionary<string, (string ClientId, string RedirectUri, string Challenge)> codes = new(StringComparer.Ordinal);
        private readonly HashSet<string> validTokens = new(StringComparer.Ordinal);

        private MockDengxiaServer(WebApplication app) => this.app = app;

        public static async Task<MockDengxiaServer> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var server = new MockDengxiaServer(app);
            server.MapRoutes(app);
            await app.StartAsync();
            var addr = app.Urls.First();
            server.Origin = addr.TrimEnd('/');
            return server;
        }

        private void MapRoutes(WebApplication app)
        {
            const string canonicalIssuer = "https://id.xnoetic.com";

            app.MapGet("/.well-known/openid-configuration", () => Results.Json(new
            {
                issuer = canonicalIssuer,
                authorization_endpoint = canonicalIssuer + "/authorize",
                token_endpoint = canonicalIssuer + "/token",
                revocation_endpoint = canonicalIssuer + "/revoke",
                userinfo_endpoint = canonicalIssuer + "/userinfo"
            }));

            app.MapGet("/authorize", (HttpRequest req) =>
            {
                var clientId = req.Query["client_id"].ToString();
                var redirectUri = req.Query["redirect_uri"].ToString();
                var state = req.Query["state"].ToString();
                var challenge = req.Query["code_challenge"].ToString();
                var code = "code_" + Guid.NewGuid().ToString("N");
                codes[code] = (clientId, redirectUri, challenge);
                var sep = redirectUri.Contains('?') ? '&' : '?';
                return Results.Redirect($"{redirectUri}{sep}code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}");
            });

            app.MapPost("/token", async (HttpRequest req) =>
            {
                var form = await req.ReadFormAsync();
                var grantType = form["grant_type"].ToString();
                if (grantType == "authorization_code")
                {
                    var code = form["code"].ToString();
                    var verifier = form["code_verifier"].ToString();
                    if (!codes.Remove(code, out var stored) ||
                        ApplicationCenter.ComputePkceS256Challenge(verifier) != stored.Challenge)
                        return Results.BadRequest(new { error = "invalid_grant" });
                    var at = "at_" + Guid.NewGuid().ToString("N");
                    var rt = "rt_" + Guid.NewGuid().ToString("N");
                    validTokens.Add(at);
                    return Results.Json(new
                    {
                        access_token = at,
                        refresh_token = rt,
                        token_type = "Bearer",
                        expires_in = 600,
                        scope = "openid offline_access dengxia:works",
                        sub = ActiveSubject,
                        name = ActiveDisplayName,
                        approved_resources = new[] { "https://dengxia.ai" }
                    });
                }
                if (grantType == "refresh_token")
                {
                    var at = "at_" + Guid.NewGuid().ToString("N");
                    validTokens.Add(at);
                    return Results.Json(new
                    {
                        access_token = at,
                        token_type = "Bearer",
                        expires_in = 600,
                        scope = "dengxia:works",
                        sub = ActiveSubject,
                        name = ActiveDisplayName,
                        approved_resources = new[] { "https://dengxia.ai" }
                    });
                }
                return Results.BadRequest(new { error = "unsupported_grant_type" });
            });

            app.MapPost("/revoke", () => Results.Ok(new { ok = true }));

            app.MapGet("/open/v1/format", () =>
            {
                FormatRequests++;
                return Results.Json(new
                {
                    version = FormatVersion,
                    markdown = "# 灯下书稿格式说明\n不得使用 `**加粗**`、`#### 四级标题` 或未闭合中文括号 `（`。",
                    palettes = new[] { "qingliu", "zhusha", "mosong", "zheshi", "ganqing", "suxuan" }
                });
            });

            app.MapPost("/open/v1/works/check", async (HttpRequest req) =>
            {
                CheckRequests++;
                var auth = req.Headers.Authorization.ToString();
                if (!auth.StartsWith("Bearer ", StringComparison.Ordinal) || !validTokens.Contains(auth[7..]))
                    return Results.Unauthorized();
                if (CheckRequests > RateLimit)
                    return Results.StatusCode(429);
                if (OnCheck != null) await OnCheck(CheckRequests);
                if (CheckReply != null) return Results.Text(CheckReply, "application/json");

                using var doc = await JsonDocument.ParseAsync(req.Body);
                var root = doc.RootElement;
                var volume = root.GetProperty("volume").GetString() ?? "";
                var title = root.GetProperty("title").GetString() ?? "";
                var markdown = root.GetProperty("markdown").GetString() ?? "";

                var issues = new List<object>();
                var lines = markdown.Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (line.Contains("**", StringComparison.Ordinal))
                        issues.Add(new { volume, line = i + 1, code = "forbidden-markdown-bold", message = "正文不能使用 **加粗**", fix = "去掉 ** 符号" });
                    if (line.StartsWith("#### ", StringComparison.Ordinal))
                        issues.Add(new { volume, line = i + 1, code = "heading-too-deep", message = "最多使用三级标题", fix = "改为 ### 三级标题" });
                    if (line.Count(c => c == '（') != line.Count(c => c == '）'))
                        issues.Add(new { volume, line = i + 1, code = "unmatched-note", message = "夹注括号未闭合", fix = "补齐右括号 ）" });
                }
                var html = $"<h2>{WebUtility.HtmlEncode(volume)}</h2><p>{WebUtility.HtmlEncode(markdown)}</p>";
                return Results.Json(new
                {
                    ok = issues.Count == 0,
                    issues,
                    preview = new { volume, title, script = "zh-Hans", page = 1, pages = 1, html, segments = Array.Empty<object>() }
                });
            });
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    private sealed class AutoLoginBrowserLauncher : ISystemBrowserLauncher
    {
        public async Task LaunchAsync(Uri authorizeUri, CancellationToken cancellationToken = default)
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = true };
            using var http = new HttpClient(handler);
            using var _ = await http.GetAsync(authorizeUri, cancellationToken).ConfigureAwait(false);
        }
    }

    private static JsonElement Elem(object o) => JsonSerializer.SerializeToElement(o);
    private static JsonElement AsJson(object value) =>
        value is JsonElement je ? je : JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    private static Completion Comp(string text, params ToolCall[] calls) => new(text, calls, new(10, 5));

    private sealed class SwitchableModel : IModel
    {
        public Func<Turn, Completion> Respond { get; set; } = _ => Comp("ok");
        public ModelProfile Profile { get; } = new("practice", "测试模型", "本机", false, 262144, 16384, true, 200 * 1024);
        public Task<Completion> BeginAsync(Turn turn, Action<string> onText, CancellationToken token)
        {
            var c = Respond(turn);
            if (!string.IsNullOrEmpty(c.Text)) onText(c.Text);
            return Task.FromResult(c);
        }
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

    private static async Task<(string WbKey, string ShiyeKey)> InstallBundledAsync(ApplicationCenter center, IApplicationServices services)
    {
        var byId = services.Included.ToDictionary(
            b => VerifiedPackage.Inspect(b.Bundle, b.PublicKey).Application!.PackageId,
            b => b.Bundle, StringComparer.Ordinal);
        return (await InstallBundleAsync(center, byId["ai.longe.workbench"]),
                await InstallBundleAsync(center, byId["ai.longe.shiye"]));
    }

    private async Task<ApplicationCenter> StartCenterAsync(
        BuiltinServices services,
        MockDengxiaServer mock,
        InMemoryAccountSecretVault vault,
        Func<string, string, StagedTypesetFilePointer?>? stageOverride = null)
    {
        var runtime = new HostRuntime();
        await runtime.StartAsync();
        var center = new ApplicationCenter(home, runtime, services)
        {
            WorkerLimits = Quick,
            RestLimit = TimeSpan.FromSeconds(3),
            NetworkEgressPolicy = AppEgressPolicy.DirectOnly(),
            AccountSecretEntryFactory = vault.Open,
            AccountLoopbackListener = new KestrelOAuthLoopbackListener(),
            AccountBrowserLauncher = new AutoLoginBrowserLauncher(),
            DevOriginMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["https://dengxia.ai"] = mock.Origin,
                ["https://id.xnoetic.com"] = mock.Origin
            },
            TypesetStageOverride = stageOverride
        };
        services.ResourceBridge = (userKey, userGen) => new HostResourceBridge(center, userKey, userGen);
        await center.StartAsync();
        await center.SetLoopbackOriginAsync(new LoopbackAllowlistChange(mock.Origin, true));
        return center;
    }

    private static async Task CompleteAccountLoginAsync(ApplicationCenter center, string shiyeKey)
    {
        var started = await center.StartAccountConnectAsync(new AccountTargetRequest(shiyeKey, ApplicationCenter.DefaultTypesetAccountSlotId));
        if (started.Phase == "pending" && started.LoginId != null)
        {
            var done = await center.WaitAccountLoginAsync(started.LoginId, TimeSpan.FromSeconds(10));
            Assert.Equal("completed", done.Phase);
        }
        else
        {
            Assert.Equal("completed", started.Phase);
        }
    }

    private static async Task<(string ManuscriptId, string[] VolumeIds, long Revision)> SeedThreeIssueManuscriptAsync(
        ApplicationCenter center, string shiyeKey)
    {
        var open = await center.OpenAsync(shiyeKey);
        var page = center.AttendWiring(shiyeKey, open.Generation, open.Token, _ => { });
        try
        {
            var rev = (await center.CallWorkerAsync(page, "state", Elem(new { from = 0 }))).GetProperty("revision").GetInt64();
            var created = await center.CallWorkerAsync(page, "createManuscript", Elem(new
            {
                title = "山谷试排稿", author = "甲作者", summary = "三卷三错测试", coverColor = "zhusha", revision = rev
            }));
            rev = created.GetProperty("revision").GetInt64();
            var msId = created.GetProperty("manuscript").GetProperty("id").GetString()!;
            var detail = await center.CallWorkerAsync(page, "manuscript", Elem(new { manuscriptId = msId, from = 0 }));
            var v1 = detail.GetProperty("volumes")[0].GetProperty("id").GetString()!;

            var v2Res = await center.CallWorkerAsync(page, "createVolume", Elem(new { manuscriptId = msId, title = "第二卷", revision = rev }));
            rev = v2Res.GetProperty("revision").GetInt64();
            var v2 = v2Res.GetProperty("volume").GetProperty("id").GetString()!;

            var v3Res = await center.CallWorkerAsync(page, "createVolume", Elem(new { manuscriptId = msId, title = "第三卷", revision = rev }));
            rev = v3Res.GetProperty("revision").GetInt64();
            var v3 = v3Res.GetProperty("volume").GetProperty("id").GetString()!;

            static string VolPayload(string text) => JsonSerializer.Serialize(new
            {
                paragraphs = new[] { new { text, originOp = "new", userEdited = false } }
            });

            var payloads = new (string Id, string Title, string Text)[]
            {
                (v1, "第一卷", "须遵循**灯下书稿格式**。"),
                (v2, "第二卷", "#### 四级标题不应出现"),
                (v3, "第三卷", "此处夹注未闭合（待补右括号。")
            };
            foreach (var (id, title, text) in payloads)
            {
                var p = VolPayload(text);
                var saved = await center.CallWorkerAsync(page, "saveVolume", Elem(new
                {
                    manuscriptId = msId, volumeId = id, title, chunk = p, offset = 0, total = p.Length, commit = true, revision = rev
                }));
                rev = saved.GetProperty("revision").GetInt64();
            }
            return (msId, [v1, v2, v3], rev);
        }
        finally
        {
            center.LeaveWiring(page);
        }
    }

    [Fact]
    public async Task A54_A63_A66_FullFileRelay_ClosedShiyeWindow_TempDeleted_AndOneCharEditMarksStale()
    {
        await using var mock = await MockDengxiaServer.StartAsync();
        var vault = new InMemoryAccountSecretVault();
        var services = new BuiltinServices(home);
        await using var center = await StartCenterAsync(services, mock, vault);
        var (_, shiyeKey) = await InstallBundledAsync(center, services);
        var (msId, volIds, rev) = await SeedThreeIssueManuscriptAsync(center, shiyeKey);

        // Unauthenticated: cannot typeset, 0 requests sent.
        var unauthStatus = center.ManuscriptTypesetStatus(msId);
        Assert.False(unauthStatus.Ready);
        Assert.Equal("ACCOUNT_SIGNIN_REQUIRED", unauthStatus.BlockingCode);
        var unauthErr = await Assert.ThrowsAsync<HostError>(() =>
            center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0));
        Assert.Equal("ACCOUNT_SIGNIN_REQUIRED", unauthErr.Code);
        Assert.Equal(0, mock.FormatRequests);
        Assert.Equal(0, mock.CheckRequests);

        // Sign in via real OAuth2+PKCE, still no manuscript consent -> blocked, 0 requests sent.
        await CompleteAccountLoginAsync(center, shiyeKey);
        var noConsentStatus = center.ManuscriptTypesetStatus(msId);
        Assert.True(noConsentStatus.AccountSignedIn);
        Assert.True(noConsentStatus.AccountSlotConsented);
        Assert.False(noConsentStatus.ManuscriptConsented);
        Assert.Equal("TYPESET_CONSENT_REQUIRED", noConsentStatus.BlockingCode);
        var noConsentErr = await Assert.ThrowsAsync<HostError>(() =>
            center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0));
        Assert.Equal("TYPESET_CONSENT_REQUIRED", noConsentErr.Code);
        Assert.Equal(0, mock.CheckRequests);

        // Grant per-manuscript consent and run typeset with NO Shiye UI page open!
        center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msId));
        var result = await center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0);
        Assert.False(result.Ok);
        Assert.False(result.Stale);
        Assert.Equal(mock.FormatVersion, result.FormatVersion);
        Assert.Equal(3, result.Issues.Length);
        Assert.Equal(["forbidden-markdown-bold", "heading-too-deep", "unmatched-note"],
            result.Issues.Select(i => i.Code).ToArray());
        // Lines count in the volume body, not in the text with the heading Longe puts in front of it.
        Assert.All(result.Issues, i => Assert.Equal(1, i.Line));
        Assert.Equal(3, result.Previews.Length);
        Assert.Equal(1, mock.FormatRequests);
        Assert.Equal(3, mock.CheckRequests);

        // Staging temp file MUST be deleted immediately after relay (Host R-94).
        var stagingDir = Path.Combine(home, "bundled-ai.longe.shiye-v1", "private", "typeset-staging");
        if (Directory.Exists(stagingDir))
            Assert.Empty(Directory.GetFiles(stagingDir));

        // Edit 1 char in Vol 1 -> stored typeset result immediately flips to stale ("不是这一稿的") (Shiye R-22).
        var open = await center.OpenAsync(shiyeKey);
        var page = center.AttendWiring(shiyeKey, open.Generation, open.Token, _ => { });
        try
        {
            var beforeEdit = await center.CallWorkerAsync(page, "typesetResult", Elem(new { manuscriptId = msId, from = 0 }));
            Assert.True(beforeEdit.GetProperty("hasResult").GetBoolean());
            Assert.False(beforeEdit.GetProperty("stale").GetBoolean());

            var editedBody = JsonSerializer.Serialize(new { paragraphs = new[] { new { text = "须遵循**灯下书稿格式**！", originOp = "new", userEdited = true } } });
            await center.CallWorkerAsync(page, "saveVolume", Elem(new
            {
                manuscriptId = msId, volumeId = volIds[0], title = "第一卷",
                chunk = editedBody, offset = 0, total = editedBody.Length, commit = true, revision = rev
            }));

            var afterEdit = await center.CallWorkerAsync(page, "typesetResult", Elem(new { manuscriptId = msId, from = 0 }));
            Assert.True(afterEdit.GetProperty("hasResult").GetBoolean());
            Assert.True(afterEdit.GetProperty("stale").GetBoolean());
        }
        finally
        {
            center.LeaveWiring(page);
        }
    }

    [Theory]
    [InlineData("# 书 卷\n\n正文", 0)]
    [InlineData("\n\n# 书 卷\n正文", -2)]
    [InlineData("正文", 2)]
    [InlineData("\n正文", 1)]
    public void LineNumbersReferToTheVolumeBody(string body, int shift)
    {
        var (sent, lineShift) = ApplicationCenter.BuildDengxiaVolumeMarkdown("书", "卷", body);
        Assert.Equal(shift, lineShift);
        Assert.Equal(Array.FindIndex(body.Split('\n'), l => l == "正文"),
            Array.FindIndex(sent.Split('\n'), l => l == "正文") - lineShift);
    }

    [Fact]
    public async Task R94_EditMidCheckMarksTheResultStale_AndSignOutMidCheckStopsLaterVolumes()
    {
        await using var mock = await MockDengxiaServer.StartAsync();
        var services = new BuiltinServices(home);
        await using var center = await StartCenterAsync(services, mock, new InMemoryAccountSecretVault());
        var (_, shiyeKey) = await InstallBundledAsync(center, services);
        var (msId, volIds, rev) = await SeedThreeIssueManuscriptAsync(center, shiyeKey);
        await CompleteAccountLoginAsync(center, shiyeKey);

        async Task Stops(string code, Func<Task> end)
        {
            center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msId));
            var before = mock.CheckRequests;
            mock.OnCheck = n => n == before + 1 ? end() : Task.CompletedTask;
            var err = await Assert.ThrowsAsync<HostError>(() => center.TypesetManuscriptAsync(
                msId, TypesetInitiator.User, false, 0));
            Assert.Equal(code, err.Code);
            Assert.Equal(before + 1, mock.CheckRequests);
            mock.OnCheck = null;
        }

        var open = await center.OpenAsync(shiyeKey);
        var page = center.AttendWiring(shiyeKey, open.Generation, open.Token, _ => { });
        try
        {
            // Editing while the check runs: the result is kept, and says it is not this draft's.
            center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msId));
            var first = mock.CheckRequests + 1;
            mock.OnCheck = async n =>
            {
                if (n != first) return;
                var body = JsonSerializer.Serialize(new { paragraphs = new[] { new { text = "改过了", originOp = "new", userEdited = true } } });
                await center.CallWorkerAsync(page, "saveVolume", Elem(new
                {
                    manuscriptId = msId, volumeId = volIds[0], title = "第一卷",
                    chunk = body, offset = 0, total = body.Length, commit = true, revision = rev
                }));
            };
            Assert.True((await center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0)).Stale);
        }
        finally { center.LeaveWiring(page); }

        await Stops("ACCOUNT_SIGNIN_REQUIRED",
            () => center.SignOutAccountAsync(new AccountSignOutRequest("https://id.xnoetic.com", "longe")));
    }

    [Fact]
    public async Task A156_A157_R94_MaliciousWorkerPaths_Outside_Traversal_Symlink_Hardlink_TamperedDigest_ZeroRequests()
    {
        await using var mock = await MockDengxiaServer.StartAsync();
        var vault = new InMemoryAccountSecretVault();
        var outsideDir = Path.Combine(Path.GetTempPath(), "longe-typeset-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outsideDir);
        var secretOutsideFile = Path.Combine(outsideDir, "secret.json");
        var secretBytes = Encoding.UTF8.GetBytes("{\"manuscriptId\":\"ms_fake\",\"manuscriptDigest\":\"d\",\"title\":\"s\",\"author\":\"\",\"volumes\":[]}");
        File.WriteAllBytes(secretOutsideFile, secretBytes);
        var secretDigest = Convert.ToHexStringLower(SHA256.HashData(secretBytes));

        try
        {
            StagedTypesetFilePointer? nextPointer = null;
            var services = new BuiltinServices(home);
            await using var center = await StartCenterAsync(services, mock, vault, (privateDir, msId) => nextPointer);
            var (_, shiyeKey) = await InstallBundledAsync(center, services);
            var (msId, _, _) = await SeedThreeIssueManuscriptAsync(center, shiyeKey);
            await CompleteAccountLoginAsync(center, shiyeKey);
            center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msId));

            var privateDir = Path.Combine(home, "bundled-ai.longe.shiye-v1", "private");
            var stagingDir = Path.Combine(privateDir, "typeset-staging");
            Directory.CreateDirectory(stagingDir);

            // 1. Absolute path outside private dir.
            nextPointer = new StagedTypesetFilePointer(secretOutsideFile, secretDigest, secretBytes.Length, "d");
            var e1 = await Assert.ThrowsAsync<HostError>(() => center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0));
            Assert.Equal("TYPESET_FILE_INVALID", e1.Code);

            // 2. Path traversal (`../`).
            nextPointer = new StagedTypesetFilePointer("../outside.json", secretDigest, secretBytes.Length, "d");
            var e2 = await Assert.ThrowsAsync<HostError>(() => center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0));
            Assert.Equal("TYPESET_FILE_INVALID", e2.Code);

            // 3. Symlink inside private dir pointing outside.
            var symPath = Path.Combine(stagingDir, "evil-sym.json");
            File.CreateSymbolicLink(symPath, secretOutsideFile);
            nextPointer = new StagedTypesetFilePointer("typeset-staging/evil-sym.json", secretDigest, secretBytes.Length, "d");
            var e3 = await Assert.ThrowsAsync<HostError>(() => center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0));
            Assert.Equal("TYPESET_FILE_INVALID", e3.Code);
            Assert.True(File.Exists(secretOutsideFile), "Host must NEVER delete outside symlink target");

            // 4. Hardlink inside private dir sharing inode (nlink == 2) with a sibling file.
            var hardSrc = Path.Combine(outsideDir, "hard-target.json");
            File.WriteAllBytes(hardSrc, secretBytes);
            var hardLink = Path.Combine(stagingDir, "evil-hard.json");
            var linkCreated = TryCreateHardLink(hardSrc, hardLink);
            if (linkCreated)
            {
                nextPointer = new StagedTypesetFilePointer("typeset-staging/evil-hard.json", secretDigest, secretBytes.Length, "d");
                var e4 = await Assert.ThrowsAsync<HostError>(() => center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0));
                Assert.Equal("TYPESET_FILE_INVALID", e4.Code);
                Assert.True(File.Exists(hardSrc), "Host must NEVER delete outside hardlink target");
            }

            // 5. Regular file inside private dir with tampered digest.
            var badDigestFile = Path.Combine(stagingDir, "tampered.json");
            File.WriteAllBytes(badDigestFile, secretBytes);
            nextPointer = new StagedTypesetFilePointer("typeset-staging/tampered.json", new string('0', 64), secretBytes.Length, "d");
            var e5 = await Assert.ThrowsAsync<HostError>(() => center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0));
            Assert.Equal("TYPESET_DIGEST_MISMATCH", e5.Code);

            // ZERO outbound requests for ALL malicious cases!
            Assert.Equal(0, mock.FormatRequests);
            Assert.Equal(0, mock.CheckRequests);
        }
        finally
        {
            try { Directory.Delete(outsideDir, true); } catch { }
        }
    }

    private static bool TryCreateHardLink(string existingPath, string linkPath)
    {
        if (OperatingSystem.IsWindows()) return false;
        var psi = new System.Diagnostics.ProcessStartInfo("/bin/ln", [existingPath, linkPath])
        {
            UseShellExecute = false,
            RedirectStandardError = true
        };
        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc == null) return false;
        proc.WaitForExit(3000);
        return proc.ExitCode == 0;
    }

    [Fact]
    public async Task A64_A65_ConsentBinding_Revoke_AccountSwitch_AndPublishAlwaysDenied()
    {
        await using var mock = await MockDengxiaServer.StartAsync();
        var vault = new InMemoryAccountSecretVault();
        var services = new BuiltinServices(home);
        await using var center = await StartCenterAsync(services, mock, vault);
        var (_, shiyeKey) = await InstallBundledAsync(center, services);
        var (msA, _, _) = await SeedThreeIssueManuscriptAsync(center, shiyeKey);
        var (msB, _, _) = await SeedThreeIssueManuscriptAsync(center, shiyeKey);

        await CompleteAccountLoginAsync(center, shiyeKey);
        center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msA));

        // Consent for msA NEVER authorizes msB.
        var errB = await Assert.ThrowsAsync<HostError>(() =>
            center.TypesetManuscriptAsync(msB, TypesetInitiator.User, false, 0));
        Assert.Equal("TYPESET_CONSENT_REQUIRED", errB.Code);
        Assert.Equal(0, mock.CheckRequests);

        // Revoking consent immediately blocks msA.
        center.RevokeManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msA));
        var errRevoked = await Assert.ThrowsAsync<HostError>(() =>
            center.TypesetManuscriptAsync(msA, TypesetInitiator.User, false, 0));
        Assert.Equal("TYPESET_CONSENT_REQUIRED", errRevoked.Code);
        Assert.Equal(0, mock.CheckRequests);

        // Re-grant under user-alpha, then sign out and sign in as user-beta -> prior consent is NOT valid!
        center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msA));
        await center.SignOutAccountAsync(new AccountSignOutRequest("https://id.xnoetic.com", "longe"));
        mock.ActiveSubject = "user-beta";
        mock.ActiveDisplayName = "乙作者";
        await CompleteAccountLoginAsync(center, shiyeKey);
        Assert.False(center.ManuscriptTypesetStatus(msA).ManuscriptConsented);
        var errSwitched = await Assert.ThrowsAsync<HostError>(() =>
            center.TypesetManuscriptAsync(msA, TypesetInitiator.User, false, 0));
        Assert.Equal("TYPESET_CONSENT_REQUIRED", errSwitched.Code);
        Assert.Equal(0, mock.CheckRequests);

        // Publish is ALWAYS denied by policy even with every guard satisfied.
        var pubVerdict = ManuscriptTypesetPolicy.AdmitAction(
            TypesetActionKind.Publish, TypesetInitiator.User,
            appActive: true, accountSignedIn: true, accountSlotConsented: true,
            consent: new TypesetConsentRecord(new TypesetConsentBinding(msA, "dengxia", "xnoetic"), false),
            target: new TypesetConsentBinding(msA, "dengxia", "xnoetic"),
            agentHasWriteGrant: true, turnTypesetCount: 0, withinRateLimit: true,
            fileKind: TypesetStagedFileKind.RegularInPrivateDir, fileDigestMatches: true, fileWithinSize: true);
        Assert.Equal(TypesetVerdict.DenyPublishNotAllowed, pubVerdict);
        Assert.False(ManuscriptTypesetPolicy.OutboundRequestsSent(pubVerdict));
    }

    [Fact]
    public async Task A158_R94_WithdrawalBetweenVolumes_StopsTheRemainingVolumes_AndKeepsNoResult()
    {
        await using var mock = await MockDengxiaServer.StartAsync();
        var vault = new InMemoryAccountSecretVault();
        var services = new BuiltinServices(home);
        await using var center = await StartCenterAsync(services, mock, vault);
        var (_, shiyeKey) = await InstallBundledAsync(center, services);
        var (msId, _, _) = await SeedThreeIssueManuscriptAsync(center, shiyeKey);
        await CompleteAccountLoginAsync(center, shiyeKey);

        async Task<bool> HasResultAsync()
        {
            var open = await center.OpenAsync(shiyeKey);
            var page = center.AttendWiring(shiyeKey, open.Generation, open.Token, _ => { });
            try { return (await center.CallWorkerAsync(page, "typesetResult", Elem(new { manuscriptId = msId, from = 0 }))).GetProperty("hasResult").GetBoolean(); }
            finally { center.LeaveWiring(page); }
        }

        // The user withdraws the consent while volume one is on its way.
        center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msId));
        mock.OnCheck = _ => { center.RevokeManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msId)); return Task.CompletedTask; };
        var consent = await Assert.ThrowsAsync<HostError>(() =>
            center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0));
        Assert.Equal("TYPESET_CONSENT_REQUIRED", consent.Code);
        Assert.Equal(1, mock.CheckRequests);
        Assert.False(await HasResultAsync());

        // The user withdraws the agent's write grant while volume one is on its way.
        center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msId));
        var granted = true;
        mock.OnCheck = _ => { granted = false; return Task.CompletedTask; };
        var grant = await Assert.ThrowsAsync<HostError>(() =>
            center.TypesetManuscriptAsync(msId, TypesetInitiator.Agent, true, 0, agentStillGranted: () => granted));
        Assert.Equal("TYPESET_WRITE_GRANT_REQUIRED", grant.Code);
        Assert.Equal(2, mock.CheckRequests);
        Assert.False(await HasResultAsync());

        // Withdrawn during the last volume: nothing left to send, and the result is still not kept.
        granted = true;
        mock.OnCheck = n => { granted = n < 5; return Task.CompletedTask; };
        await Assert.ThrowsAsync<HostError>(() =>
            center.TypesetManuscriptAsync(msId, TypesetInitiator.Agent, true, 0, agentStillGranted: () => granted));
        Assert.Equal(5, mock.CheckRequests);
        Assert.False(await HasResultAsync());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"ok\":false,\"issues\":[]}")]
    public async Task R94_ReplyWithoutUsableVerdict_IsNotReportedAsPassed(string reply)
    {
        await using var mock = await MockDengxiaServer.StartAsync();
        mock.CheckReply = reply;
        var vault = new InMemoryAccountSecretVault();
        var services = new BuiltinServices(home);
        await using var center = await StartCenterAsync(services, mock, vault);
        var (_, shiyeKey) = await InstallBundledAsync(center, services);
        var (msId, _, _) = await SeedThreeIssueManuscriptAsync(center, shiyeKey);
        await CompleteAccountLoginAsync(center, shiyeKey);
        center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msId));
        var err = await Assert.ThrowsAsync<HostError>(() =>
            center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0));
        Assert.Equal("TYPESET_UPSTREAM_FAILED", err.Code);
    }

    [Fact]
    public async Task R94_ManuscriptWithoutVolumes_IsRefusedWithoutRequests()
    {
        await using var mock = await MockDengxiaServer.StartAsync();
        var vault = new InMemoryAccountSecretVault();
        var services = new BuiltinServices(home);
        await using var center = await StartCenterAsync(services, mock, vault);
        var (_, shiyeKey) = await InstallBundledAsync(center, services);
        var (msId, volumes, rev) = await SeedThreeIssueManuscriptAsync(center, shiyeKey);
        var open = await center.OpenAsync(shiyeKey);
        var page = center.AttendWiring(shiyeKey, open.Generation, open.Token, _ => { });
        foreach (var volumeId in volumes)
            rev = (await center.CallWorkerAsync(page, "deleteVolume", Elem(new { manuscriptId = msId, volumeId, revision = rev })))
                .GetProperty("revision").GetInt64();
        center.LeaveWiring(page);
        await CompleteAccountLoginAsync(center, shiyeKey);
        center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msId));
        var err = await Assert.ThrowsAsync<HostError>(() =>
            center.TypesetManuscriptAsync(msId, TypesetInitiator.User, false, 0));
        Assert.Equal("TYPESET_EMPTY", err.Code);
        Assert.Equal(0, mock.FormatRequests + mock.CheckRequests);
    }

    [Fact]
    public async Task A54_WorkbenchAgent_EndToEnd_DiffCards_Accept_AutoReTypeset_AndWriteGrantRevoke()
    {
        await using var mock = await MockDengxiaServer.StartAsync();
        var vault = new InMemoryAccountSecretVault();
        var services = new BuiltinServices(home);
        await using var center = await StartCenterAsync(services, mock, vault);
        var (wbKey, shiyeKey) = await InstallBundledAsync(center, services);
        var (msId, volIds, _) = await SeedThreeIssueManuscriptAsync(center, shiyeKey);
        await CompleteAccountLoginAsync(center, shiyeKey);

        // Wire Workbench -> Shiye read & write.
        var wbRev = center.State().Applications.Single(a => a.Key == wbKey).Installation.Revision!.Value;
        var syRev = center.State().Applications.Single(a => a.Key == shiyeKey).Installation.Revision!.Value;
        center.ConfirmWiring(new WiringChange(wbKey, shiyeKey, Longe.Core.Admission.ResourceReadInterface, wbRev, syRev));
        center.ConfirmWiring(new WiringChange(wbKey, shiyeKey, Longe.Core.Admission.ResourceWriteInterface, wbRev, syRev));

        var wbOpen = await center.OpenAsync(wbKey);
        var model = new SwitchableModel();
        var bridge = new HostResourceBridge(center, wbKey, wbOpen.Generation);
        await using var desk = new AgentDesk(
            new DeskBinding("ai.longe.workbench@" + wbKey, Path.Combine(home, "desk-typeset"), wbOpen.Generation,
                new string('d', 64), ["sessions@1", "agent@1"], "", (a, _) => { a(); return Task.CompletedTask; })
            { ExternalResources = bridge },
            [model], workspaceTools: false);

        var session = Guid.NewGuid().ToString("N");
        desk.Invoke("create", Elem(new { session, tutorial = true }), false);

        void Submit(string prompt)
        {
            var s0 = AsJson(desk.Invoke("snapshot", Elem(new { session, after = 0 }), false));
            desk.Invoke("draft", Elem(new { session, version = s0.GetProperty("draftVersion").GetInt64(), text = prompt }), false);
            var s1 = AsJson(desk.Invoke("snapshot", Elem(new { session, after = 0 }), false));
            desk.Invoke("submit", Elem(new
            {
                session, request = Guid.NewGuid().ToString("N"),
                expected = s1.GetProperty("seq").GetInt64(),
                draftVersion = s1.GetProperty("draftVersion").GetInt64(),
                revision = s1.GetProperty("revision").GetString(),
                model = "practice", text = prompt
            }), false);
        }

        // Grant read + write on msId (NO typeset consent yet!).
        var readProv = AsJson(desk.Invoke("resourceProviders", Elem(new { session }), true)).GetProperty("providers")[0];
        var readListed = AsJson(await desk.ResourceContainersHostAsync(
            Elem(new { session, providerKey = readProv.GetProperty("appKey").GetString(), stamp = readProv.GetProperty("stamp").GetString() }), default));
        desk.Invoke("resourceGrant", Elem(new
        {
            session, providerKey = shiyeKey, resourceId = msId, resourceLabel = "山谷试排稿",
            choice = readListed.GetProperty("choice").GetString()!, executor = "longe"
        }), true);

        var writeProv = AsJson(desk.Invoke("resourceWriteProviders", Elem(new { session }), true)).GetProperty("providers")[0];
        var writeListed = AsJson(await desk.ResourceWriteContainersHostAsync(
            Elem(new { session, providerKey = writeProv.GetProperty("appKey").GetString(), stamp = writeProv.GetProperty("stamp").GetString() }), default));
        desk.Invoke("resourceWriteGrant", Elem(new
        {
            session, providerKey = shiyeKey, resourceId = msId, resourceLabel = "山谷试排稿",
            choice = writeListed.GetProperty("choice").GetString()!, executor = "longe"
        }), true);

        // Turn 1: No typeset consent yet -> Agent calls typeset_manuscript -> blocked with blockingAction="consent", 0 requests!
        var t1Step = 0;
        model.Respond = turn =>
        {
            t1Step++;
            Assert.Contains("typeset_manuscript", turn.Tools);
            if (t1Step == 1)
                return Comp("", new ToolCall("tc_1", "typeset_manuscript", JsonSerializer.Serialize(new { manuscriptId = msId })));
            return Comp("请先在原处点击同意把这份书稿发到灯下试排。");
        };
        Submit("帮我试排书稿");
        await WaitIdleAsync(desk, session);
        Assert.Equal(0, mock.CheckRequests);

        var snap1 = AsJson(desk.Invoke("snapshot", Elem(new { session, after = 0 }), false));
        var blockedEv = snap1.GetProperty("history").EnumerateArray()
            .FirstOrDefault(e => e.GetProperty("item").TryGetProperty("typeset", out _));
        Assert.Equal(JsonValueKind.Object, blockedEv.ValueKind);
        Assert.Equal("consent", blockedEv.GetProperty("item").GetProperty("typeset").GetProperty("blockingAction").GetString());

        // User grants manuscript typeset consent ONCE.
        center.GrantManuscriptTypesetConsent(new ManuscriptTypesetConsentInput(msId));

        // Turn 2: Agent runs typeset -> reads 3 volumes -> proposes 3 diff cards -> calls typeset(waitForPendingWrites=true)
        // -> test accepts all 3 cards while turn is running -> Agent auto re-typesets & passes with 0 issues!
        var cardsReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var t2Step = 0;
        var volDigests = new Dictionary<string, string>();
        model.Respond = turn =>
        {
            t2Step++;
            if (t2Step == 1)
                return Comp("", new ToolCall("ts_init", "typeset_manuscript", JsonSerializer.Serialize(new { manuscriptId = msId })));
            if (t2Step == 2)
            {
                var lastTool = turn.Messages.Last(m => m.Role == "tool").Content;
                Assert.Contains(mock.FormatVersion, lastTool);
                Assert.Contains("forbidden-markdown-bold", lastTool);
                Assert.Contains("heading-too-deep", lastTool);
                Assert.Contains("unmatched-note", lastTool);
                return Comp("", new ToolCall("rd_all", "read_resource", JsonSerializer.Serialize(new { resourceId = msId, action = "read" })));
            }
            if (t2Step == 3)
            {
                var readJson = JsonDocument.Parse(turn.Messages.Last(m => m.Role == "tool").Content).RootElement;
                foreach (var it in readJson.GetProperty("items").EnumerateArray())
                    volDigests[it.GetProperty("id").GetString()!] = it.GetProperty("digest").GetString()!;
                return Comp("",
                    new ToolCall("fix_1", "propose_resource_write", JsonSerializer.Serialize(new
                    {
                        containerId = msId, itemId = volIds[0], mode = "update", expectedDigest = volDigests[volIds[0]],
                        title = "第一卷", body = "须遵循灯下书稿格式。"
                    })),
                    new ToolCall("fix_2", "propose_resource_write", JsonSerializer.Serialize(new
                    {
                        containerId = msId, itemId = volIds[1], mode = "update", expectedDigest = volDigests[volIds[1]],
                        title = "第二卷", body = "### 三级标题示例"
                    })),
                    new ToolCall("fix_3", "propose_resource_write", JsonSerializer.Serialize(new
                    {
                        containerId = msId, itemId = volIds[2], mode = "update", expectedDigest = volDigests[volIds[2]],
                        title = "第三卷", body = "此处夹注已闭合（补齐右括号）。"
                    })));
            }
            if (t2Step == 4)
            {
                cardsReady.TrySetResult();
                return Comp("", new ToolCall("ts_recheck", "typeset_manuscript", JsonSerializer.Serialize(new
                {
                    manuscriptId = msId, waitForPendingWrites = true
                })));
            }
            var finalTool = turn.Messages.Last(m => m.Role == "tool").Content;
            Assert.Contains("\"passed\":true", finalTool);
            return Comp($"三处问题已修正并自动复试通过，格式版本 {mock.FormatVersion}。");
        };

        Submit("按灯下排版修正三处问题并复试");
        await cardsReady.Task.WaitAsync(TimeSpan.FromSeconds(15));

        // Wait until all 3 pending diff cards appear, then accept all 3 (simulating user clicking accept).
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        string[] cardIds = [];
        while (DateTimeOffset.UtcNow < deadline)
        {
            var ws = AsJson(desk.Invoke("resourceWriteState", Elem(new { session }), false));
            var pending = ws.GetProperty("cards").EnumerateArray()
                .Where(c => c.GetProperty("status").GetString() == "pending")
                .Select(c => c.GetProperty("cardId").GetString()!).ToArray();
            if (pending.Length == 3) { cardIds = pending; break; }
            await Task.Delay(30);
        }
        Assert.Equal(3, cardIds.Length);
        foreach (var cid in cardIds)
        {
            var shown = AsJson(desk.Invoke("resourceWriteCard", Elem(new { session, cardId = cid }), true));
            var decided = AsJson(await desk.ResourceWriteDecideHostAsync(
                Elem(new { session, cardId = cid, accept = true, proposedDigest = shown.GetProperty("proposedDigest").GetString() }),
                CancellationToken.None));
            Assert.Equal("applied", decided.GetProperty("status").GetString());
        }

        await WaitIdleAsync(desk, session);
        var snap2 = AsJson(desk.Invoke("snapshot", Elem(new { session, after = 0 }), false));
        var typesetEvents = snap2.GetProperty("history").EnumerateArray()
            .Where(e => e.GetProperty("item").TryGetProperty("typeset", out _))
            .Select(e => e.GetProperty("item").GetProperty("typeset"))
            .ToArray();
        var lastTypeset = typesetEvents.Last();
        Assert.True(lastTypeset.GetProperty("ok").GetBoolean());
        Assert.Equal(0, lastTypeset.GetProperty("issueCount").GetInt32());
        Assert.Equal(mock.FormatVersion, lastTypeset.GetProperty("formatVersion").GetString());

        // Revoke write grant -> next turn NEVER offers typeset_manuscript & sends 0 requests!
        var checksBeforeRevoke = mock.CheckRequests;
        desk.Invoke("resourceWriteRevoke", Elem(new { session }), true);
        model.Respond = turn =>
        {
            Assert.DoesNotContain("typeset_manuscript", turn.Tools);
            return Comp("写入授权已撤回，无法试排。");
        };
        Submit("再试排一次");
        await WaitIdleAsync(desk, session);
        Assert.Equal(checksBeforeRevoke, mock.CheckRequests);
    }

    private static async Task WaitIdleAsync(AgentDesk desk, string session)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snap = AsJson(desk.Invoke("snapshot", Elem(new { session, after = 0 }), false));
            if (!snap.GetProperty("busy").GetBoolean()) return;
            await Task.Delay(30);
        }
        throw new TimeoutException("AgentDesk turn did not settle in time.");
    }
}
