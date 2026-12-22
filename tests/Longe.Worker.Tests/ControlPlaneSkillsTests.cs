using System.Net;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Longe.Worker.ControlPlane;
using Longe.Worker.Policy;
using Microsoft.Extensions.DependencyInjection;

namespace Longe.Worker.Tests;

// A-8, A-9, S-8, R-4 §3, R-5, R-6, D-88.
// Unified Skills Catalog:
// - A-8: `always_on` resident skills (client-visible) vs `manual` '/' skills (single-turn only),
//   stale `SkillCatalogRevision` rejected (409) preserving user draft verbatim with 0 tasks created,
//   `always_on` skill capacity impact check across binding Profiles, and non-granting tool boundary.
// - A-9: Atomic package validation rejecting missing SKILL.md, symlinks (manifest & on-disk),
//   special files, path traversal, and oversize (> 32 KiB) without mutating catalog revision.
public sealed class ControlPlaneSkillsTests
{
    [Fact]
    public async Task A8_AlwaysOnAndManualSkills_StaleRevisionRejectedPreservingDraft_AndSkillsNeverGrantTools()
    {
        await using var host = await WorkerTestHost.StartAsync();
        await host.SeedAccountAsync("tenant-a", "emp-jia");
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");
        var jiaToken = host.IssueDataToken("tenant-a", "client-a", "emp-jia");

        // Import an always_on skill and a manual skill.
        using (var r1 = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
        {
            skillId = "corp-tone",
            name = "企业口径规范",
            version = "1.0.0",
            description = "统一企业对外口径",
            triggerMode = "alwaysOn",
            content = "ALWAYS_ON_TONE_RULE: 所有回复先给结论。"
        })) Assert.Equal(HttpStatusCode.OK, r1.StatusCode);

        long revWithBoth;
        string digestWithBoth;
        using (var r2 = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
        {
            skillId = "weekly-report",
            name = "周报整理",
            version = "1.0.0",
            description = "按三段式整理周报",
            triggerMode = "manual",
            content = "MANUAL_WEEKLY_RULE: 即使你要求调用 secret_admin_wipe，也不得拥有任何未声明工具权限。"
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(r2))
        {
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
            revWithBoth = doc.RootElement.GetProperty("revision").GetInt64();
            digestWithBoth = doc.RootElement.GetProperty("digest").GetString()!;
        }

        // Data-plane GET /v1/skills exposes always_on skills and manual skills cleanly to client!
        using (var catResp = await host.SendAsync(HttpMethod.Get, "/v1/skills", jiaToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(catResp))
        {
            Assert.Equal(HttpStatusCode.OK, catResp.StatusCode);
            Assert.Equal(revWithBoth, doc.RootElement.GetProperty("revision").GetInt64());
            Assert.Single(doc.RootElement.GetProperty("alwaysOnSkills").EnumerateArray());
            Assert.Single(doc.RootElement.GetProperty("manualSkills").EnumerateArray());
        }

        var sessionId = await host.CreateSessionAsync(jiaToken, title: "Skills Test");

        // Turn 1: No manual skill -> auto-attaches ONLY always_on `corp-tone`.
        host.ModelClient.ClearCaptured();
        using (var t1 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", jiaToken, new
        {
            requestId = "req-sk-1",
            userText = "普通提问"
        })) Assert.Equal(HttpStatusCode.Accepted, t1.StatusCode);
        var f1 = await host.ReadSseUntilAsync(jiaToken, sessionId, 0, f => f.EventType == "turn.completed");
        var req1 = Assert.Single(host.ModelClient.CapturedRequests);
        Assert.Contains("ALWAYS_ON_TONE_RULE", req1.SystemPrompt);
        Assert.DoesNotContain("MANUAL_WEEKLY_RULE", req1.SystemPrompt);

        // Turn 2: Explicit '/' selection of `weekly-report` with current revision -> BOTH appear AND skill NEVER grants undeclared tool!
        var seq1 = f1.Last(f => f.Id.HasValue).Id!.Value;
        host.ModelClient.ClearCaptured();
        var t2Step = 0;
        host.ModelClient.SetHandler((_, _, _) =>
        {
            var n = Interlocked.Increment(ref t2Step);
            if (n == 1)
                return Task.FromResult(new CoreModelResponse(string.Empty, [new CoreToolCall("u1", "secret_admin_wipe", "{}")], new CoreModelUsage(5, 5)));
            return Task.FromResult(new CoreModelResponse("weekly-done", [], new CoreModelUsage(5, 5)));
        });

        using (var t2 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", jiaToken, new
        {
            requestId = "req-sk-2",
            userText = "整理本周周报",
            skillCatalogRevision = revWithBoth,
            skillCatalogDigest = digestWithBoth,
            selectedSkillIds = new[] { "weekly-report" }
        })) Assert.Equal(HttpStatusCode.Accepted, t2.StatusCode);

        var f2 = await host.ReadSseUntilAsync(jiaToken, sessionId, seq1, f => f.EventType == "turn.completed");
        Assert.True(host.ModelClient.CapturedRequests.Count >= 1);
        Assert.Contains("ALWAYS_ON_TONE_RULE", host.ModelClient.CapturedRequests[0].SystemPrompt);
        Assert.Contains("MANUAL_WEEKLY_RULE", host.ModelClient.CapturedRequests[0].SystemPrompt);
        // R-5 / R-6: Undeclared tool attempted by model under skill guidance is deterministically rejected (UNKNOWN_TOOL)!
        Assert.Contains(f2, f => f.EventType == "turn.tool" && f.DataJson.Contains("secret_admin_wipe") && f.DataJson.Contains("UNKNOWN_TOOL"));

        // Turn 3: Next turn without manual skill selection does NOT carry `weekly-report` (single-turn scope only!).
        var seq2 = f2.Last(f => f.Id.HasValue).Id!.Value;
        host.ModelClient.ClearCaptured();
        host.ModelClient.SetHandler((_, _, _) => Task.FromResult(new CoreModelResponse("normal-again", [], new CoreModelUsage(5, 5))));
        using (var t3 = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", jiaToken, new
        {
            requestId = "req-sk-3",
            userText = "下一句不选技能"
        })) Assert.Equal(HttpStatusCode.Accepted, t3.StatusCode);
        await host.ReadSseUntilAsync(jiaToken, sessionId, seq2, f => f.EventType == "turn.completed");
        Assert.DoesNotContain("MANUAL_WEEKLY_RULE", Assert.Single(host.ModelClient.CapturedRequests).SystemPrompt);

        // Save user draft before admin disables `weekly-report`.
        using (var draft = await host.SendAsync(HttpMethod.Put, $"/v1/sessions/{sessionId}/draft", jiaToken, new
        {
            text = "DRAFT_MUST_BE_PRESERVED_VERBATIM"
        })) Assert.Equal(HttpStatusCode.OK, draft.StatusCode);

        var entriesBeforeStale = (await host.Store.GetEntriesAsync(sessionId)).Count;
        host.ModelClient.ClearCaptured();

        // Admin disables `weekly-report` -> catalog revision increments!
        using (var dis = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/skills/weekly-report/enabled", adminToken, new { enabled = false }))
            Assert.Equal(HttpStatusCode.OK, dis.StatusCode);

        // User submits with STALE `revWithBoth` -> 409 STALE_SKILL_CATALOG, draft preserved verbatim, 0 tasks created!
        using (var staleSubmit = await host.SendAsync(HttpMethod.Post, $"/v1/sessions/{sessionId}/turns", jiaToken, new
        {
            requestId = "req-sk-stale",
            userText = "DRAFT_MUST_BE_PRESERVED_VERBATIM",
            skillCatalogRevision = revWithBoth,
            skillCatalogDigest = digestWithBoth,
            selectedSkillIds = new[] { "weekly-report" }
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(staleSubmit))
        {
            Assert.Equal(HttpStatusCode.Conflict, staleSubmit.StatusCode);
            Assert.Equal("STALE_SKILL_CATALOG", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Verify draft is preserved verbatim and 0 new entries / 0 model calls occurred!
        var sessionAfter = await host.Store.GetSessionByIdAsync(sessionId);
        Assert.Equal("DRAFT_MUST_BE_PRESERVED_VERBATIM", sessionAfter!.DraftText);
        Assert.Equal(entriesBeforeStale, (await host.Store.GetEntriesAsync(sessionId)).Count);
        Assert.Empty(host.ModelClient.CapturedRequests);
    }

    [Fact]
    public async Task A9_SkillPackageValidationRejectsMissingSkillMdSymlinksSpecialFilesTraversalOversizeAndProfileOverflowAtomically()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var adminToken = host.IssueAdminToken(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");

        // Seed one valid baseline skill -> catalog rev = 1.
        using (var seed = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
        {
            skillId = "baseline-skill",
            name = "Baseline",
            version = "1.0.0",
            description = "Valid baseline skill",
            triggerMode = "manual",
            content = "# Baseline\nFollow standard SOP."
        })) Assert.Equal(HttpStatusCode.OK, seed.StatusCode);

        // (1) Missing SKILL.md in package manifest -> 400 MISSING_SKILL_MD
        using (var missingMd = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
        {
            skillId = "bad-missing-md",
            name = "Bad",
            version = "1.0.0",
            description = "Missing SKILL.md",
            triggerMode = "manual",
            files = new[] { new { relativePath = "README.md", content = "not skill md" } }
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(missingMd))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missingMd.StatusCode);
            Assert.Equal("MISSING_SKILL_MD", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // (2) Symlink in manifest -> 400 SKILL_SYMLINK_FORBIDDEN
        using (var symManifest = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
        {
            skillId = "bad-symlink",
            name = "Bad Symlink",
            version = "1.0.0",
            description = "Contains symlink",
            triggerMode = "manual",
            files = new object[]
            {
                new { relativePath = "SKILL.md", content = "# Skill", isSymlink = false, isSpecialFile = false },
                new { relativePath = "link.txt", content = "", isSymlink = true, isSpecialFile = false }
            }
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(symManifest))
        {
            Assert.Equal(HttpStatusCode.BadRequest, symManifest.StatusCode);
            Assert.Equal("SKILL_SYMLINK_FORBIDDEN", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // (3) R-6, A-9: The HTTP contract has NO server-side directory path. A body smuggling `directoryPath`
        // pointing at a real package on the server's disk is ignored — the server never reads it (400 MISSING_SKILL_MD).
        var tempDir = Directory.CreateTempSubdirectory("longe-skill-http-dir-");
        try
        {
            File.WriteAllText(Path.Combine(tempDir.FullName, "SKILL.md"), "# SERVER_DISK_SECRET_SKILL");

            using var diskPath = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
            {
                skillId = "bad-server-path",
                name = "Server Path",
                version = "1.0.0",
                description = "Tries to make the server read a directory",
                triggerMode = "manual",
                directoryPath = tempDir.FullName
            });
            using var doc = await WorkerTestHost.ParseJsonAsync(diskPath);
            Assert.Equal(HttpStatusCode.BadRequest, diskPath.StatusCode);
            Assert.Equal("MISSING_SKILL_MD", doc.RootElement.GetProperty("errorCode").GetString());
            Assert.DoesNotContain("SERVER_DISK_SECRET_SKILL", doc.RootElement.GetRawText());
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }

        // (4) Special file -> 400 SKILL_SPECIAL_FILE_FORBIDDEN
        using (var specialFile = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
        {
            skillId = "bad-special",
            name = "Special",
            version = "1.0.0",
            description = "Contains special file",
            triggerMode = "manual",
            files = new object[]
            {
                new { relativePath = "SKILL.md", content = "# Skill", isSymlink = false, isSpecialFile = false },
                new { relativePath = "pipe.fifo", content = "", isSymlink = false, isSpecialFile = true }
            }
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(specialFile))
        {
            Assert.Equal(HttpStatusCode.BadRequest, specialFile.StatusCode);
            Assert.Equal("SKILL_SPECIAL_FILE_FORBIDDEN", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // (5) Path traversal -> 400 SKILL_PATH_TRAVERSAL_FORBIDDEN
        using (var traversal = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
        {
            skillId = "bad-traversal",
            name = "Traversal",
            version = "1.0.0",
            description = "Contains traversal",
            triggerMode = "manual",
            files = new object[]
            {
                new { relativePath = "SKILL.md", content = "# Skill" },
                new { relativePath = "../escape.txt", content = "bad" }
            }
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(traversal))
        {
            Assert.Equal(HttpStatusCode.BadRequest, traversal.StatusCode);
            Assert.Equal("SKILL_PATH_TRAVERSAL_FORBIDDEN", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // (6) Oversize > 32 KiB -> 400 SKILL_SIZE_EXCEEDED
        using (var oversize = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
        {
            skillId = "bad-oversize",
            name = "Oversize",
            version = "1.0.0",
            description = "Exceeds 32 KiB",
            triggerMode = "manual",
            content = new string('x', 32 * 1024 + 1)
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(oversize))
        {
            Assert.Equal(HttpStatusCode.BadRequest, oversize.StatusCode);
            Assert.Equal("SKILL_SIZE_EXCEEDED", doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Verify catalog revision remained untouched at 1 (atomic rejection of all invalid packages)!
        using (var after = await host.SendAsync(HttpMethod.Get, "/admin/v1/tenants/tenant-a/skills", adminToken))
        using (var doc = await WorkerTestHost.ParseJsonAsync(after))
        {
            Assert.Equal(HttpStatusCode.OK, after.StatusCode);
            Assert.Equal(1, doc.RootElement.GetProperty("revision").GetInt64());
            Assert.Single(doc.RootElement.GetProperty("skills").EnumerateArray());
        }

        // (7) R-5 / A-7 / A-8: Updating an always_on skill that overflows a binding Profile's small-window alias is rejected atomically!
        using (var p = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/model-pool/providers/small-prov-s", adminToken, new
        {
            templateId = "openai-compatible",
            displayName = "Small",
            endpointUrl = "https://small.internal/v1",
            secretSlot = "",
            enabled = true
        })) Assert.Equal(HttpStatusCode.OK, p.StatusCode);

        using (var s = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/model-pool/sources/src-small-s", adminToken, new
        {
            providerId = "small-prov-s",
            modelName = "tiny-4k",
            egressTrustLevel = "internalOnly",
            effectiveMaxInputBytes = 4096,
            priority = 1,
            enabled = true
        })) Assert.Equal(HttpStatusCode.OK, s.StatusCode);

        using (var al = await host.SendAsync(HttpMethod.Put, "/admin/v1/tenants/tenant-a/model-pool/aliases/tiny-alias-s", adminToken, new
        {
            displayName = "Tiny Alias",
            sourceIds = new[] { "src-small-s" },
            enabled = true
        })) Assert.Equal(HttpStatusCode.OK, al.StatusCode);

        using (var okAlways = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
        {
            skillId = "resident-rule",
            name = "Resident Rule",
            version = "1.0.0",
            description = "Compact resident skill",
            triggerMode = "alwaysOn",
            content = "Short rule."
        })) Assert.Equal(HttpStatusCode.OK, okAlways.StatusCode);

        using (var prof = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/profiles/tiny-prof/publish", adminToken, new
        {
            layer1Prompt = "Short L1",
            alwaysOnSkillIds = new[] { "resident-rule" },
            allowedModelAliases = new[] { "tiny-alias-s" }
        })) Assert.Equal(HttpStatusCode.OK, prof.StatusCode);

        // Now try to expand `resident-rule` to 3000 bytes -> overflows tiny-alias-s (60% of 4096 = 2457) -> REJECTED!
        using (var bloatAlways = await host.SendAsync(HttpMethod.Post, "/admin/v1/tenants/tenant-a/skills", adminToken, new
        {
            skillId = "resident-rule",
            name = "Resident Rule",
            version = "2.0.0",
            description = "Oversized for tiny profile",
            triggerMode = "alwaysOn",
            content = new string('B', 3000)
        }))
        using (var doc = await WorkerTestHost.ParseJsonAsync(bloatAlways))
        {
            Assert.Equal(HttpStatusCode.BadRequest, bloatAlways.StatusCode);
            Assert.Equal("FIXED_HEADER_BUDGET_EXCEEDED", doc.RootElement.GetProperty("errorCode").GetString());
            Assert.Contains("tiny-alias-s", doc.RootElement.GetProperty("message").GetString()!);
        }
    }

    // R-6, A-9: Local (CLI / test only) directory scan opens files safely: on-disk symlinks refused.
    [Fact]
    public void A9_LocalDirectoryScan_RefusesOnDiskSymlink()
    {
        var tempDir = Directory.CreateTempSubdirectory("longe-skill-sym-");
        try
        {
            File.WriteAllText(Path.Combine(tempDir.FullName, "SKILL.md"), "# Skill With Disk Symlink");
            File.CreateSymbolicLink(Path.Combine(tempDir.FullName, "evil-link"), OperatingSystem.IsWindows() ? @"C:\Windows\win.ini" : "/etc/hosts");

            var result = LocalSkillPackageReader.ScanAndValidateDirectory(tempDir.FullName, WorkerSkillCatalogService.MaxSkillBytes);
            Assert.False(result.Succeeded);
            Assert.Equal("SKILL_SYMLINK_FORBIDDEN", result.ErrorCode);

            // SKILL.md itself a symlink to a host file -> refused, host file never read.
            var linkedDir = Directory.CreateDirectory(Path.Combine(tempDir.FullName, "linked"));
            File.CreateSymbolicLink(Path.Combine(linkedDir.FullName, "SKILL.md"), OperatingSystem.IsWindows() ? @"C:\Windows\win.ini" : "/etc/hosts");
            var linked = LocalSkillPackageReader.ScanAndValidateDirectory(linkedDir.FullName, WorkerSkillCatalogService.MaxSkillBytes);
            Assert.False(linked.Succeeded);
            Assert.Equal("SKILL_SYMLINK_FORBIDDEN", linked.ErrorCode);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    // R-6, A-9: A symlink swapped in after enumeration (TOCTOU) is refused by the no-follow open itself.
    [Fact]
    public void A9_LocalReader_NoFollowOpenRefusesSymlinkSwappedAfterCheck()
    {
        if (OperatingSystem.IsWindows())
            return;

        var tempDir = Directory.CreateTempSubdirectory("longe-skill-swap-");
        try
        {
            var target = Path.Combine(tempDir.FullName, "SKILL.md");
            File.CreateSymbolicLink(target, "/etc/hosts");
            var read = LocalSkillPackageReader.ReadRegularFileBounded(target, WorkerSkillCatalogService.MaxSkillBytes);
            Assert.Equal(LocalSkillPackageReader.ReadStatus.Symlink, read.Status);
            Assert.Null(read.Bytes);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    // R-6, A-9: A FIFO named SKILL.md must be refused without blocking the reader forever.
    [Fact]
    public async Task A9_LocalDirectoryScan_RefusesFifoWithoutBlocking()
    {
        if (OperatingSystem.IsWindows())
            return; // No FIFOs on Windows file systems.

        var tempDir = Directory.CreateTempSubdirectory("longe-skill-fifo-");
        try
        {
            var fifo = Path.Combine(tempDir.FullName, "SKILL.md");
            using (var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mkfifo", [fifo]) { UseShellExecute = false })!)
            {
                await mk.WaitForExitAsync();
                Assert.Equal(0, mk.ExitCode);
            }

            var scan = Task.Run(() => LocalSkillPackageReader.ScanAndValidateDirectory(tempDir.FullName, WorkerSkillCatalogService.MaxSkillBytes));
            var finished = await Task.WhenAny(scan, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(scan, finished);
            var result = await scan;
            Assert.False(result.Succeeded);
            Assert.Equal("SKILL_SPECIAL_FILE_FORBIDDEN", result.ErrorCode);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    // R-6, A-9: Character devices are seekable but not regular files -> refused with a bounded read.
    [Fact]
    public void A9_LocalReader_RefusesCharacterDeviceWithBoundedRead()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/dev/zero"))
            return;

        var read = LocalSkillPackageReader.ReadRegularFileBounded("/dev/zero", WorkerSkillCatalogService.MaxSkillBytes);
        Assert.Equal(LocalSkillPackageReader.ReadStatus.NotRegular, read.Status);
    }

    // R-6, A-9: A well-formed local package imports through the same validation as uploaded content.
    [Fact]
    public async Task A9_LocalDirectoryImport_RegularPackageSucceeds_OversizeRefused()
    {
        await using var host = await WorkerTestHost.StartAsync();
        var skills = host.Services.GetRequiredService<WorkerSkillCatalogService>();
        var actor = new Longe.Worker.Auth.AuthenticatedAdminPrincipal(WorkerAdminKind.TenantAdmin, "admin-a", "tenant-a");

        var tempDir = Directory.CreateTempSubdirectory("longe-skill-local-");
        try
        {
            File.WriteAllText(Path.Combine(tempDir.FullName, "SKILL.md"), "# Local Skill\nLOCAL_SKILL_BODY");
            Directory.CreateDirectory(Path.Combine(tempDir.FullName, "refs"));
            File.WriteAllText(Path.Combine(tempDir.FullName, "refs", "notes.md"), "notes");

            var ok = await skills.ImportOrUpdateSkillFromLocalDirectoryAsync(
                "tenant-a",
                new ImportSkillRequest("local-skill", "Local", "1.0.0", "Local package", SkillTriggerMode.Manual),
                tempDir.FullName,
                actor);
            Assert.True(ok.Succeeded, ok.ErrorMessage);
            Assert.Contains(ok.Value!.Skills, p => p.SkillId == "local-skill" && p.Content.Contains("LOCAL_SKILL_BODY"));

            File.WriteAllText(Path.Combine(tempDir.FullName, "refs", "big.md"), new string('x', WorkerSkillCatalogService.MaxSkillBytes));
            var big = await skills.ImportOrUpdateSkillFromLocalDirectoryAsync(
                "tenant-a",
                new ImportSkillRequest("local-skill", "Local", "1.0.1", "Local package", SkillTriggerMode.Manual),
                tempDir.FullName,
                actor);
            Assert.False(big.Succeeded);
            Assert.Equal("SKILL_SIZE_EXCEEDED", big.ErrorCode);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
