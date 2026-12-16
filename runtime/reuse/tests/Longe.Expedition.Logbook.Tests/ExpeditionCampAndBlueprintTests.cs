using System.Text.Json;
using Longe.Expedition.Definitions;
using Longe.Storage;
using Longe.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace Longe.Expedition.Logbook.Tests;

public sealed class ExpeditionCampAndBlueprintTests
{
    [Fact]
    public async Task LayoutSync_ValidatesV2_Enforces256KiBCap_CarriesConflictHostMetadata_AndRetainsLast5History()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-17T08:00:00Z"));
        await using var backend = new InMemoryQuarantineStorageBackend();
        await using var hub = new StorageHub();
        hub.RegisterBackend("main", backend);

        using var store = new ExpeditionCampStore(hub, new ExpeditionLogbookOptions { TimeProvider = clock });

        Assert.Null(await store.GetLayoutAsync("expedition"));

        // Invalid version (v1) rejected.
        var badVersion = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
            store.PutLayoutAsync("expedition", ExpeditionTestEvents.ParseJson("""{ "version": 1, "decor": [] }"""), null, "win-a").AsTask());
        Assert.Equal(ExpeditionErrorCodes.LayoutInvalid, badVersion.Code);

        // Dangerous script field rejected.
        var scriptLayout = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
            store.PutLayoutAsync("expedition", ExpeditionTestEvents.ParseJson("""{ "version": 2, "script": "alert(1)" }"""), null, "win-a").AsTask());
        Assert.Equal(ExpeditionErrorCodes.LayoutInvalid, scriptLayout.Code);

        // Over 256 KiB rejected with LayoutTooLarge.
        string hugePad = new('x', (256 * 1024) + 128);
        JsonElement oversized = ExpeditionTestEvents.ParseJson($$"""{ "version": 2, "note": "{{hugePad}}" }""");
        var tooLarge = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
            store.PutLayoutAsync("expedition", oversized, null, "win-a").AsTask());
        Assert.Equal(ExpeditionErrorCodes.LayoutTooLarge, tooLarge.Code);

        // Create rev 1, then update 6 more times -> 7 total revisions, History capped at 5.
        ExpeditionLayoutRecord current = await store.PutLayoutAsync(
            "expedition",
            ExpeditionTestEvents.ParseJson("""{ "version": 2, "decor": [{ "id": "d0", "x": 1, "y": 2 }] }"""),
            expectedRevision: null,
            updatedBy: "desktop-1");
        Assert.Equal(1, current.Revision);
        Assert.Empty(current.History);

        for (int rev = 2; rev <= 7; rev++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            current = await store.PutLayoutAsync(
                "expedition",
                ExpeditionTestEvents.ParseJson($$"""{ "version": 2, "decor": [{ "id": "d{{rev}}", "x": {{rev}}, "y": 2 }] }"""),
                expectedRevision: rev - 1,
                updatedBy: $"web-{rev}");
        }

        Assert.Equal(7, current.Revision);
        Assert.Equal(5, current.History.Count);
        Assert.Equal(6, current.History[0].Revision);
        Assert.Equal(2, current.History[^1].Revision);

        // CAS mismatch returns host revision, updatedAt, updatedBy in RemoteDetails.
        var conflict = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
            store.PutLayoutAsync(
                "expedition",
                ExpeditionTestEvents.ParseJson("""{ "version": 2, "decor": [] }"""),
                expectedRevision: 3,
                updatedBy: "stale-tab").AsTask());
        Assert.Equal(ExpeditionErrorCodes.LayoutConflict, conflict.Code);
        Assert.NotNull(conflict.RemoteDetails);
        Assert.Equal(7L, conflict.RemoteDetails!["revision"]!.GetValue<long>());
        Assert.Equal("web-7", conflict.RemoteDetails["updatedBy"]!.GetValue<string>());
        Assert.NotNull(conflict.RemoteDetails["updatedAt"]);
    }

    [Fact]
    public async Task PlayerPreferences_ReturnsDefaults_ValidatesFields_AndEnforcesCas()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-17T08:00:00Z"));
        await using var backend = new InMemoryQuarantineStorageBackend();
        await using var hub = new StorageHub();
        hub.RegisterBackend("main", backend);

        using var store = new ExpeditionCampStore(hub, new ExpeditionLogbookOptions { TimeProvider = clock });

        ExpeditionPlayerRecord def = await store.GetPlayerAsync("display");
        Assert.Equal(0, def.Revision);
        Assert.Equal(ExpeditionShowPreferences.Default, def.Preferences);

        var badLevel = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
            store.PutPlayerAsync("display", new ExpeditionShowPreferences("ultra", false, "on", 50), null).AsTask());
        Assert.Equal(ExpeditionErrorCodes.PlayerInvalid, badLevel.Code);

        var badVol = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
            store.PutPlayerAsync("display", new ExpeditionShowPreferences("reduced", true, "off", 101), null).AsTask());
        Assert.Equal(ExpeditionErrorCodes.PlayerInvalid, badVol.Code);

        ExpeditionPlayerRecord r1 = await store.PutPlayerAsync("display", new ExpeditionShowPreferences("reduced", true, "off", 25), expectedRevision: 0);
        Assert.Equal(1, r1.Revision);

        var conflict = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
            store.PutPlayerAsync("display", new ExpeditionShowPreferences("full", false, "on", 80), expectedRevision: null).AsTask());
        Assert.Equal(ExpeditionErrorCodes.PlayerConflict, conflict.Code);
    }

    [Fact]
    public void BlueprintValidator_EnforcesClosedSchema_44Parts_5Anchors_Outline_AndRejectsAllExecutableOrUnknownFields()
    {
        // Valid blueprint passes.
        Assert.True(BlueprintValidator.Validate(ExpeditionTestEvents.CreateValidBlueprintJson()).Ok);

        // Verify exact catalog counts.
        Assert.Equal(44, BlueprintValidator.ApprovedParts.Count);
        Assert.Equal(5, BlueprintValidator.ApprovedAnchors.Count);

        // Every single approved part and anchor validates cleanly.
        foreach (string part in BlueprintValidator.ApprovedParts)
        {
            Assert.True(BlueprintValidator.Validate(ExpeditionTestEvents.CreateValidBlueprintJson(part: part)).Ok);
        }

        foreach (string anchor in BlueprintValidator.ApprovedAnchors)
        {
            Assert.True(BlueprintValidator.Validate(ExpeditionTestEvents.CreateValidBlueprintJson(anchor: anchor)).Ok);
        }

        // Unknown / executable fields fail with "unknown-field".
        foreach (string badField in new[] { "script", "html", "url", "eval", "code", "onClick", "extraCustom" })
        {
            JsonElement bad = ExpeditionTestEvents.ParseJson($$"""
            {
              "schema": "longe.expedition.blueprint/v1",
              "id": "com.example.bad",
              "kind": "building",
              "name": "Bad",
              "{{badField}}": "evil",
              "placement": { "anchor": "plaza", "w": 2, "h": 2 }
            }
            """);
            ExpeditionBlueprintValidationResult res = BlueprintValidator.Validate(bad);
            Assert.False(res.Ok);
            Assert.Contains(res.Errors, e => e.Code == "unknown-field");
        }

        // Unknown part, unknown anchor, > 32 parts, > 4 fields, javascript href.
        ExpeditionBlueprintValidationResult unknownPart = BlueprintValidator.Validate(
            ExpeditionTestEvents.CreateValidBlueprintJson(part: "wall/diamond"));
        Assert.Contains(unknownPart.Errors, e => e.Code == "unknown-part");

        ExpeditionBlueprintValidationResult unknownAnchor = BlueprintValidator.Validate(
            ExpeditionTestEvents.CreateValidBlueprintJson(anchor: "moon-base"));
        Assert.Contains(unknownAnchor.Errors, e => e.Code == "unknown-anchor");

        JsonElement tooLargePixel = ExpeditionTestEvents.ParseJson("""
        {
          "schema": "longe.expedition.blueprint/v1",
          "id": "com.example.bigpixel",
          "kind": "pet",
          "name": "Big",
          "pixel": { "w": 49, "h": 1, "rows": [] },
          "placement": { "anchor": "plaza", "w": 1, "h": 1 }
        }
        """);
        Assert.Contains(BlueprintValidator.Validate(tooLargePixel).Errors, e => e.Code == "pixel-too-large");

        JsonElement mismatchRows = ExpeditionTestEvents.ParseJson("""
        {
          "schema": "longe.expedition.blueprint/v1",
          "id": "com.example.badrow",
          "kind": "pet",
          "name": "BadRow",
          "pixel": { "w": 3, "h": 2, "rows": ["KKK", "KK"] },
          "placement": { "anchor": "plaza", "w": 1, "h": 1 }
        }
        """);
        Assert.Contains(BlueprintValidator.Validate(mismatchRows).Errors, e => e.Code == "row-width-mismatch");

        JsonElement badPalette = ExpeditionTestEvents.ParseJson("""
        {
          "schema": "longe.expedition.blueprint/v1",
          "id": "com.example.badpal",
          "kind": "pet",
          "name": "BadPal",
          "pixel": { "w": 3, "h": 3, "rows": ["KKK", "K?K", "KKK"] },
          "placement": { "anchor": "plaza", "w": 1, "h": 1 }
        }
        """);
        Assert.Contains(BlueprintValidator.Validate(badPalette).Errors, e => e.Code == "palette-violation");

        // Lowercase 'k' touching transparent '.' violates 4-neighbor dark outline check.
        JsonElement missingOutline = ExpeditionTestEvents.ParseJson("""
        {
          "schema": "longe.expedition.blueprint/v1",
          "id": "com.example.nooutline",
          "kind": "pet",
          "name": "NoOutline",
          "pixel": {
            "w": 4,
            "h": 4,
            "rows": [
              ".KK.",
              ".rrK",
              ".KK.",
              "...."
            ]
          },
          "placement": { "anchor": "plaza", "w": 1, "h": 1 }
        }
        """);
        Assert.Contains(BlueprintValidator.Validate(missingOutline).Errors, e => e.Code == "missing-outline");

        JsonElement badHref = ExpeditionTestEvents.ParseJson("""
        {
          "schema": "longe.expedition.blueprint/v1",
          "id": "com.example.badhref",
          "kind": "building",
          "name": "BadHref",
          "placement": { "anchor": "plaza", "w": 2, "h": 2 },
          "external": { "label": "Run", "href": "javascript:alert(1)" }
        }
        """);
        Assert.Contains(BlueprintValidator.Validate(badHref).Errors, e => e.Code == "invalid-external-url");
    }

    [Fact]
    public async Task OfficialTemplates_LoadAndValidate6Builtins_RejectTamperedDigest_AndMergeTemplateSources()
    {
        await using var backend = new InMemoryQuarantineStorageBackend();
        await using var hub = new StorageHub();
        hub.RegisterBackend("main", backend);

        var (extDoc, _) = BlueprintValidator.NormalizeAndHash(
            ExpeditionTestEvents.CreateValidBlueprintJson(id: "org.partner.alchemy-hut", name: "炼金小屋"));
        var extSource = new FakeTemplateSource([
            new ExpeditionBlueprintTemplateEntry(
                "org.partner.alchemy-hut",
                "org.partner.pack",
                new string('a', 64),
                extDoc),
        ]);

        using var store = new ExpeditionCampStore(hub, templateSources: [extSource]);
        IReadOnlyList<ExpeditionBlueprintTemplateEntry> templates = await store.ListTemplatesAsync();

        Assert.Equal(7, templates.Count);
        Assert.Equal(6, templates.Count(t => t.PackageId == "builtin"));
        foreach (ExpeditionBlueprintTemplateEntry entry in templates)
        {
            Assert.True(BlueprintValidator.ValidateDocument(entry.Document).Ok);
        }

        // Copy builtin templates to temp directory and tamper 1 byte -> TemplateDigestMismatch!
        string tempDir = OwnerOnlyTempDirectory.Create("longe-exp-tpl-");
        try
        {
            string sourceDir = Path.Combine(AppContext.BaseDirectory, "blueprints", "builtin");
            foreach (string file in Directory.EnumerateFiles(sourceDir))
            {
                File.Copy(file, Path.Combine(tempDir, Path.GetFileName(file)));
            }

            string tamperedFile = Path.Combine(tempDir, "ci-tower.json");
            await File.AppendAllTextAsync(tamperedFile, " ");

            using var tamperedStore = new ExpeditionCampStore(
                hub,
                new ExpeditionLogbookOptions { BuiltinTemplatesDirectory = tempDir });

            var digestError = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
                tamperedStore.ListTemplatesAsync().AsTask());
            Assert.Equal(ExpeditionErrorCodes.TemplateDigestMismatch, digestError.Code);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConstructionProposals_ValidateBeforeStorage_RateLimit3Per60s_Idempotent_AcceptUpdateHistory10_AndPruneRejectedAfter30Days()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-17T08:00:00Z"));
        await using var backend = new InMemoryQuarantineStorageBackend();
        await using var hub = new StorageHub();
        hub.RegisterBackend("main", backend);

        using var store = new ExpeditionCampStore(hub, new ExpeditionLogbookOptions { TimeProvider = clock });

        // Invalid submission rejects cleanly without writing any proposal or blueprint.
        ExpeditionBlueprintSubmitResult invalidRes = await store.SubmitProposalAsync(
            "sess-p1",
            ExpeditionTestEvents.ParseJson("""{ "schema": "longe.expedition.blueprint/v1", "id": "BAD_ID", "script": "nope" }"""));
        Assert.Equal("rejected-invalid", invalidRes.Status);
        Assert.Null(invalidRes.RequestId);
        Assert.Empty(await store.ListProposalsAsync());

        // Valid proposal lands ONLY as pending in expedition-construction, NOT in expedition-blueprints!
        JsonElement bp1 = ExpeditionTestEvents.CreateValidBlueprintJson(id: "com.camp.forge", name: "铁匠铺 v1");
        ExpeditionBlueprintSubmitResult sub1 = await store.SubmitProposalAsync("sess-p1", bp1, requestId: "req-1");
        Assert.Equal("req-1", sub1.RequestId);
        Assert.Equal("pending-review", sub1.Status);
        Assert.Null(await store.GetBlueprintAsync("com.camp.forge"));

        // Repeat identical (requestId, normalizedHash) succeeds idempotently without consuming rate limit.
        ExpeditionBlueprintSubmitResult dupSame = await store.SubmitProposalAsync("sess-p1", bp1, requestId: "req-1");
        Assert.Equal("req-1", dupSame.RequestId);

        // Reusing same requestId with DIFFERENT payload fails with ProposalConflict!
        JsonElement bpOther = ExpeditionTestEvents.CreateValidBlueprintJson(id: "com.camp.forge", name: "铁匠铺篡改");
        var conflict = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
            store.SubmitProposalAsync("sess-p1", bpOther, requestId: "req-1").AsTask());
        Assert.Equal(ExpeditionErrorCodes.ProposalConflict, conflict.Code);

        // Submit 2 more proposals (total 3 in 60s), then 4th triggers ProposalRateLimited!
        await store.SubmitProposalAsync("sess-p1", ExpeditionTestEvents.CreateValidBlueprintJson(id: "com.camp.well", name: "水井"), "req-2");
        await store.SubmitProposalAsync("sess-p1", ExpeditionTestEvents.CreateValidBlueprintJson(id: "com.camp.gate", name: "南门"), "req-3");
        var rateLimited = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
            store.SubmitProposalAsync("sess-p1", ExpeditionTestEvents.CreateValidBlueprintJson(id: "com.camp.barn", name: "粮仓"), "req-4").AsTask());
        Assert.Equal(ExpeditionErrorCodes.ProposalRateLimited, rateLimited.Code);

        // Advance clock 61s -> rate window resets!
        clock.Advance(TimeSpan.FromSeconds(61));
        await store.SubmitProposalAsync("sess-p1", ExpeditionTestEvents.CreateValidBlueprintJson(id: "com.camp.barn", name: "粮仓"), "req-4");

        // Accept req-1 -> Confirmed revision 1; repeated Accept is idempotent.
        ExpeditionBlueprintRecord? landed1 = await store.AcceptProposalAsync("req-1");
        Assert.NotNull(landed1);
        Assert.Equal(ExpeditionBlueprintStatus.Confirmed, landed1!.Status);
        Assert.Equal(1, landed1.Revision);

        ExpeditionBlueprintRecord? landed1Again = await store.AcceptProposalAsync("req-1");
        Assert.Equal(1, landed1Again!.Revision);

        // 12 updates on com.camp.forge -> History capped at last 10 snapshots!
        for (int u = 2; u <= 13; u++)
        {
            clock.Advance(TimeSpan.FromMinutes(2));
            string updateReqId = $"req-upd-{u}";
            await store.SubmitProposalAsync(
                "sess-p1",
                ExpeditionTestEvents.ParseJson($$"""
                {
                  "action": "update",
                  "targetBlueprintId": "com.camp.forge",
                  "blueprint": {
                    "schema": "longe.expedition.blueprint/v1",
                    "id": "com.camp.forge",
                    "kind": "building",
                    "name": "铁匠铺 v{{u}}",
                    "parts": [{ "part": "wall/stone", "x": 0, "y": 0, "w": 2, "h": 2 }],
                    "placement": { "anchor": "plaza", "w": 2, "h": 2 }
                  }
                }
                """),
                updateReqId);
            await store.AcceptProposalAsync(updateReqId);
        }

        ExpeditionBlueprintRecord? updatedForge = await store.GetBlueprintAsync("com.camp.forge");
        Assert.NotNull(updatedForge);
        Assert.Equal(13, updatedForge!.Revision);
        Assert.Equal(10, updatedForge.History.Count);
        Assert.Equal(12, updatedForge.History[0].Revision);
        Assert.Equal(3, updatedForge.History[^1].Revision);

        // Retire blueprint -> Retired with history kept.
        ExpeditionBlueprintRecord retired = await store.RetireBlueprintAsync("com.camp.forge");
        Assert.Equal(ExpeditionBlueprintStatus.Retired, retired.Status);
        Assert.Equal(14, retired.Revision);

        // Reject req-2 -> terminal Rejected with 30-day expiry; prune before 30d keeps it, after 30d removes it.
        ExpeditionConstructionProposal rejected = await store.RejectProposalAsync("req-2");
        Assert.Equal(ExpeditionConstructionProposalStatus.Rejected, rejected.Status);
        Assert.NotNull(rejected.ExpiresAt);

        await Assert.ThrowsAsync<ExpeditionDomainException>(() => store.AcceptProposalAsync("req-2").AsTask());

        clock.Advance(TimeSpan.FromDays(29));
        Assert.Equal(0, await store.PruneExpiredRejectedAsync());
        Assert.Contains(await store.ListProposalsAsync(), p => p.RequestId == "req-2");

        clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(1, await store.PruneExpiredRejectedAsync());
        Assert.DoesNotContain(await store.ListProposalsAsync(), p => p.RequestId == "req-2");
    }

    [Fact]
    public void BlueprintValidator_EnforcesSizeRuleCaps_FieldRequirements_AndToolFamilyWhitelist()
    {
        // Reject > 16 rules
        string manyRules = string.Join(",", Enumerable.Range(0, 17).Select(i => $$"""{ "kind": "tool-name", "value": "tool_{{i}}" }"""));
        JsonElement tooManyRules = ExpeditionTestEvents.ParseJson($$"""
        {
          "schema": "longe.expedition.blueprint/v1",
          "id": "com.example.manyrules",
          "kind": "building",
          "name": "Rules",
          "placement": { "anchor": "plaza", "w": 2, "h": 2 },
          "rules": [{{manyRules}}]
        }
        """);
        Assert.Contains(BlueprintValidator.Validate(tooManyRules).Errors, e => e.Code == "too-many-rules");

        // Reject invalid tool-family ("git"), missing component, null order, invalid jsonPath, duplicate field key, userinfo in href
        JsonElement strictErrors = ExpeditionTestEvents.ParseJson("""
        {
          "schema": "longe.expedition.blueprint/v1",
          "id": "com.example.strict",
          "kind": "building",
          "name": "Strict",
          "placement": { "anchor": "plaza", "w": 2, "h": 2 },
          "external": { "label": "View", "href": "https://user:pass@example.com/" },
          "fields": [
            { "key": "dup", "jsonPath": "$..secret", "order": null },
            { "key": "dup", "jsonPath": "$.ok", "component": "number", "order": 1 }
          ],
          "rules": [
            { "kind": "tool-family", "value": "git" }
          ]
        }
        """);
        var errs = BlueprintValidator.Validate(strictErrors).Errors;
        Assert.Contains(errs, e => e.Code == "invalid-external-url");
        Assert.Contains(errs, e => e.Code == "invalid-field-path");
        Assert.Contains(errs, e => e.Code == "invalid-field-component");
        Assert.Contains(errs, e => e.Code == "invalid-field-order");
        Assert.Contains(errs, e => e.Code == "invalid-field-key");
        Assert.Contains(errs, e => e.Code == "invalid-rule-value");
    }

    [Fact]
    public async Task CampStore_EnforcesAcceptPreconditions_CrashRecoveryIdempotency_ZonesLayout_AndTemplateSourceIsolation()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-17T08:00:00Z"));
        await using var backend = new InMemoryQuarantineStorageBackend();
        await using var hub = new StorageHub();
        hub.RegisterBackend("main", backend);

        var brokenSource = new BrokenTemplateSource();
        await using var store = new ExpeditionCampStore(hub, new ExpeditionLogbookOptions { TimeProvider = clock }, templateSources: [brokenSource]);

        // 1. Broken external template source MUST NOT block 6 official builtin templates!
        var templates = await store.ListTemplatesAsync();
        Assert.Equal(6, templates.Count(t => t.PackageId == "builtin"));

        // 2. Layout supports "zones" and validates panX/panY/zoom bounds.
        var savedLayout = await store.PutLayoutAsync(
            "expedition",
            ExpeditionTestEvents.ParseJson("""{ "version": 2, "panX": 120.5, "panY": -40, "zoom": 1.5, "zones": [{ "id": "z1", "x": 0, "y": 0, "w": 4, "h": 4 }] }"""),
            expectedRevision: null,
            updatedBy: "ui-user");
        Assert.Equal(1, savedLayout.Revision);

        var badZoom = await Assert.ThrowsAsync<ExpeditionDomainException>(() =>
            store.PutLayoutAsync("expedition", ExpeditionTestEvents.ParseJson("""{ "version": 2, "zoom": 25.0 }"""), expectedRevision: 1, updatedBy: "ui-user").AsTask());
        Assert.Equal(ExpeditionErrorCodes.LayoutInvalid, badZoom.Code);

        // 3. Accept preconditions & crash-recovery idempotency via LastAppliedProposalId.
        var crashStorage = new ExpeditionStorage(hub, new ExpeditionLogbookOptions());
        await store.SubmitProposalAsync("s-crash", ExpeditionTestEvents.CreateValidBlueprintJson(id: "com.camp.crash", name: "Crash Test"), "req-crash");
        var (doc, _) = BlueprintValidator.NormalizeAndHash(ExpeditionTestEvents.CreateValidBlueprintJson(id: "com.camp.crash", name: "Crash Test"));
        await crashStorage.Blueprints.PutRecordAsync(
            ExpeditionStorage.BlueprintRecordKey("com.camp.crash"),
            new ExpeditionStoredBlueprintRecord
            {
                Id = "com.camp.crash",
                Status = ExpeditionBlueprintStatus.Confirmed,
                Revision = 1,
                UpdatedAt = clock.GetUtcNow(),
                Document = doc,
                LastAppliedProposalId = "req-crash",
            },
            new StorageExpectation(null));

        var recovered = await store.AcceptProposalAsync("req-crash");
        Assert.NotNull(recovered);
        Assert.Equal(1, recovered!.Revision);
        Assert.Contains(await store.ListProposalsAsync(), p => p.RequestId == "req-crash" && p.Status == ExpeditionConstructionProposalStatus.Accepted);

        // Duplicate create on existing confirmed blueprint throws BlueprintConflict!
        await store.SubmitProposalAsync("s-crash", ExpeditionTestEvents.CreateValidBlueprintJson(id: "com.camp.crash", name: "Duplicate Create"), "req-dup-create");
        var dupCreate = await Assert.ThrowsAsync<ExpeditionDomainException>(() => store.AcceptProposalAsync("req-dup-create").AsTask());
        Assert.Equal(ExpeditionErrorCodes.BlueprintConflict, dupCreate.Code);
    }

    private sealed class BrokenTemplateSource : IExpeditionTemplateSource
    {
        public ValueTask<IReadOnlyList<ExpeditionBlueprintTemplateEntry>> GetTemplatesAsync(CancellationToken cancellation = default)
            => throw new InvalidOperationException("Simulated third-party plugin failure.");
    }
}
