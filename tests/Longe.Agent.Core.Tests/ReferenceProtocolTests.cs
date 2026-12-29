using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.References;

namespace Longe.Agent.Core.Tests;

// #228, Host R-56..R-60, A-102..A-105. Parity vector tests against contracts/reference-parser-vectors.json
// plus card limits, watermark monotonicity, rearview public-four-column redaction, and single-writer slotId checks.
public sealed class ReferenceProtocolTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "contracts", "reference-parser-vectors.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Could not locate contracts/reference-parser-vectors.json");
    }

    private static (JsonDocument Doc, ReferenceRegistry Extended) LoadFixture()
    {
        var path = Path.Combine(RepoRoot(), "contracts", "reference-parser-vectors.json");
        var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var exts = doc.RootElement.GetProperty("extensions").EnumerateArray().Select(e =>
            new ReferenceKindSpec(
                e.GetProperty("kind").GetString()!,
                e.GetProperty("label").GetString()!,
                $"longe://{e.GetProperty("kind").GetString()}/",
                Enum.Parse<ReferenceScope>(e.GetProperty("scope").GetString()!, ignoreCase: true),
                e.GetProperty("modelHint").GetString()!,
                BuiltIn: false,
                AllowItemPath: e.TryGetProperty("allowItemPath", out var aip) && aip.GetBoolean(),
                RequireItemPath: e.TryGetProperty("requireItemPath", out var rip) && rip.GetBoolean(),
                AllowSpanSuffix: e.TryGetProperty("allowSpanSuffix", out var ass) && ass.GetBoolean()));
        return (doc, ReferenceRegistry.Default.WithExtensions(exts));
    }

    [Fact]
    public void SharedParserVectorsMatchCSharp_R56_A102()
    {
        var (doc, extended) = LoadFixture();
        using (doc)
        {
            foreach (var c in doc.RootElement.GetProperty("uriCases").EnumerateArray())
            {
                var name = c.GetProperty("name").GetString()!;
                var input = c.GetProperty("input").GetString()!;
                var useExt = c.TryGetProperty("useExtensions", out var u) && u.GetBoolean();
                var reg = useExt ? extended : ReferenceRegistry.Default;
                var result = ReferenceParser.ParseUri(input, reg);
                var ok = c.GetProperty("ok").GetBoolean();
                Assert.True(ok == result.Ok, $"{name}: expected ok={ok}, got ok={result.Ok}, err={result.Error}");
                if (ok)
                {
                    Assert.Equal(c.GetProperty("kind").GetString(), result.Reference!.Kind);
                    Assert.Equal(c.GetProperty("id").GetString(), result.Reference.Id);
                    var expectedSlot = c.GetProperty("slotId").ValueKind == JsonValueKind.Null
                        ? null
                        : c.GetProperty("slotId").GetString();
                    Assert.Equal(expectedSlot, result.Reference.SlotId);
                    var expectedItem = c.TryGetProperty("itemId", out var ie) && ie.ValueKind != JsonValueKind.Null
                        ? ie.GetString()
                        : null;
                    Assert.Equal(expectedItem, result.Reference.ItemId);
                    if (c.TryGetProperty("span", out var se) && se.ValueKind != JsonValueKind.Null)
                    {
                        Assert.NotNull(result.Reference.Span);
                        Assert.Equal(se.GetProperty("start").GetInt32(), result.Reference.Span!.Start);
                        Assert.Equal(se.GetProperty("end").GetInt32(), result.Reference.Span.End);
                    }
                    else
                    {
                        Assert.Null(result.Reference.Span);
                    }
                }
                else
                {
                    Assert.Equal(c.GetProperty("error").GetString(), result.Error);
                }
            }

            foreach (var c in doc.RootElement.GetProperty("inlineCases").EnumerateArray())
            {
                var name = c.GetProperty("name").GetString()!;
                var input = c.GetProperty("input").GetString()!;
                var useExt = c.TryGetProperty("useExtensions", out var u) && u.GetBoolean();
                var reg = useExt ? extended : ReferenceRegistry.Default;
                var parsed = ReferenceParser.ParseInline(input, reg);

                var expTokens = c.GetProperty("tokens").EnumerateArray().ToArray();
                Assert.True(expTokens.Length == parsed.Tokens.Count, $"{name}: token count mismatch");
                for (var i = 0; i < expTokens.Length; i++)
                {
                    Assert.Equal(expTokens[i].GetProperty("label").GetString(), parsed.Tokens[i].Label);
                    Assert.Equal(expTokens[i].GetProperty("uri").GetString(), parsed.Tokens[i].Reference.Raw);
                    Assert.Equal(expTokens[i].GetProperty("kind").GetString(), parsed.Tokens[i].Reference.Kind);
                    Assert.Equal(expTokens[i].GetProperty("id").GetString(), parsed.Tokens[i].Reference.Id);
                    var expSlot = expTokens[i].GetProperty("slotId").ValueKind == JsonValueKind.Null
                        ? null
                        : expTokens[i].GetProperty("slotId").GetString();
                    Assert.Equal(expSlot, parsed.Tokens[i].Reference.SlotId);
                    if (expTokens[i].TryGetProperty("itemId", out var expItemEl))
                    {
                        var expItem = expItemEl.ValueKind == JsonValueKind.Null ? null : expItemEl.GetString();
                        Assert.Equal(expItem, parsed.Tokens[i].Reference.ItemId);
                    }
                    if (expTokens[i].TryGetProperty("span", out var expSpanEl))
                    {
                        if (expSpanEl.ValueKind == JsonValueKind.Null)
                            Assert.Null(parsed.Tokens[i].Reference.Span);
                        else
                        {
                            Assert.NotNull(parsed.Tokens[i].Reference.Span);
                            Assert.Equal(expSpanEl.GetProperty("start").GetInt32(), parsed.Tokens[i].Reference.Span!.Start);
                            Assert.Equal(expSpanEl.GetProperty("end").GetInt32(), parsed.Tokens[i].Reference.Span!.End);
                        }
                    }
                }

                var expRejected = c.GetProperty("rejected").EnumerateArray().ToArray();
                Assert.True(expRejected.Length == parsed.Rejected.Count, $"{name}: rejected count mismatch");
                for (var i = 0; i < expRejected.Length; i++)
                    Assert.Equal(expRejected[i].GetProperty("error").GetString(), parsed.Rejected[i].Error);

                var expUnique = c.GetProperty("uniqueUris").EnumerateArray().Select(e => e.GetString()!).ToArray();
                Assert.Equal(expUnique, parsed.UniqueUris);
            }
        }
    }

    [Fact]
    public void LabelCodePointBoundaryHandlesSurrogatePairs_R56()
    {
        var okLabel = string.Concat(Enumerable.Repeat("🔖", 200));
        var tooLongLabel = string.Concat(Enumerable.Repeat("🔖", 201));
        var ok = ReferenceParser.ParseInline($"@[{okLabel}](longe://memory/m1)");
        var bad = ReferenceParser.ParseInline($"@[{tooLongLabel}](longe://memory/m1)");
        Assert.Single(ok.Tokens);
        Assert.Empty(ok.Rejected);
        Assert.Empty(bad.Tokens);
        Assert.Single(bad.Rejected);
        Assert.Equal("LABEL_TOO_LONG", bad.Rejected[0].Error);
    }

    [Fact]
    public void RegistryPreventsOverridingBuiltInRearview_R56()
    {
        var ex = Assert.Throws<ArgumentException>(() => ReferenceRegistry.Default.WithExtensions([
            new ReferenceKindSpec("rearview", "覆盖", "longe://rearview/", ReferenceScope.Global, "bad", BuiltIn: false, PublicOnly: false)
        ]));
        Assert.Contains("rearview", ex.Message);
    }

    [Fact]
    public void ReferencedObjectsEnforcesLimitsWatermarkAndRearviewRedaction_R56_R58_A103()
    {
        var current = Enumerable.Range(1, 30).Select(i => $"longe://memory/cur-{i}").ToArray();
        var prior = Enumerable.Range(1, 20).Select(i => $"longe://memory/old-{i}").ToArray();
        var baseCtx = new ReferenceAccessContext(
            "proj-1", "sess-1", false, SensitivityLevel.Confidential, SensitivityLevel.Public,
            true, WiringAuthState.Active, ProviderRunState.Running, true);

        var longSummary = string.Concat(Enumerable.Repeat("汉😀", 500));
        var block = ReferencePolicy.BuildReferencedObjectsBlock(baseCtx, current, prior, parsed =>
        {
            if (parsed.Id == "cur-2")
                return (baseCtx, new ReferenceTargetObject(true, "memory", "proj-1", "sess-1", false, SensitivityLevel.Secret, "机密", longSummary));
            if (parsed.Id == "cur-3")
                return (baseCtx, new ReferenceTargetObject(true, "memory", "proj-1", "sess-1", false, SensitivityLevel.Confidential, "内部", longSummary));
            return (baseCtx, new ReferenceTargetObject(true, "memory", "proj-1", "sess-1", false, SensitivityLevel.Internal, "笔记", longSummary));
        });

        Assert.Equal(24, block.CurrentCardCount);
        Assert.Equal(16, block.PriorCardCount);
        Assert.Equal(SensitivityLevel.Confidential, block.UpdatedWatermark);
        Assert.StartsWith("<referenced_objects>", block.BlockText);
        Assert.EndsWith("</referenced_objects>", block.BlockText);
        Assert.Equal("(MISSING)", block.Entries[1].Status == ReferenceOutcomeStatus.Missing ? "(MISSING)" : "OK");
        Assert.All(block.Entries, e => Assert.True(e.RenderedLine.EnumerateRunes().Count() <= ReferencePolicy.MaxCardChars));

        // Rearview strictly strips local correlation columns (sessionId, operationId).
        var rvBlock = ReferencePolicy.BuildReferencedObjectsBlock(
            baseCtx, ["longe://rearview/abcdef012345"], [], _ => (
                baseCtx,
                new ReferenceTargetObject(true, "rearview", "other-proj", "other-sess", false, SensitivityLevel.Public,
                    Fields: new Dictionary<string, string>
                    {
                        ["minute"] = "2026-12-25T10:40Z",
                        ["id"] = "abcdef012345",
                        ["chain"] = "app_wire->reference",
                        ["mark"] = "✓",
                        ["sessionId"] = "SECRET-SESSION-999",
                        ["operationId"] = "SECRET-OP-888"
                    },
                    HasLocalCorrelation: true)));
        Assert.DoesNotContain("SECRET-SESSION-999", rvBlock.BlockText);
        Assert.DoesNotContain("SECRET-OP-888", rvBlock.BlockText);
        Assert.Contains("minute=2026-12-25T10:40Z", rvBlock.BlockText);
        Assert.Contains("mark=✓", rvBlock.BlockText);
        // D-110 only covers an explicit reference in this turn. Historical mentions must never enumerate the ledger.
        var replay=ReferencePolicy.BuildReferencedObjectsBlock(
            baseCtx, [], ["longe://rearview/abcdef012345"], _=>throw new InvalidOperationException("implicit lookup"));
        Assert.Empty(replay.Entries);
        Assert.Empty(replay.BlockText);

        var disguised=ReferencePolicy.BuildReferencedObjectsBlock(baseCtx,["longe://rearview/abcdef012345"],[],
            _=>(baseCtx, new ReferenceTargetObject(true,"file",baseCtx.CallerProject,baseCtx.CallerSession,
                false,SensitivityLevel.Public,Summary:"LOCAL-IDENTIFIER-CANARY")));
        Assert.Contains("(MISSING)",disguised.BlockText);
        Assert.DoesNotContain("LOCAL-IDENTIFIER-CANARY",disguised.BlockText);
    }

    [Fact]
    public void ProviderStoppedVsMissingIndistinguishable_R59_A104()
    {
        var unauthClosed = new ReferenceAccessContext("p1", "s1", false, SensitivityLevel.Secret, SensitivityLevel.Public,
            false, WiringAuthState.Active, ProviderRunState.PageClosed, true);
        var revokedClosed = unauthClosed with { HasResourceGrant = true, Wiring = WiringAuthState.Revoked };
        var authClosed = unauthClosed with { HasResourceGrant = true, Wiring = WiringAuthState.Active };
        var existing = new ReferenceTargetObject(true, "memory", "p1", "s1", false, SensitivityLevel.Public, "标题", "秘密摘要");
        var missing = existing with { Exists = false };

        var r1 = ReferencePolicy.Resolve(unauthClosed, existing);
        var r2 = ReferencePolicy.Resolve(unauthClosed, missing);
        var r3 = ReferencePolicy.Resolve(revokedClosed, existing);
        Assert.Equal(r1, r2);
        Assert.Equal(r1, r3);
        Assert.Equal("(MISSING)", r1.Code);

        Assert.Equal(r1, ReferencePolicy.Resolve(authClosed, missing));
        Assert.Equal(r1, ReferencePolicy.Resolve(authClosed with { ModelMaxSensitivity = SensitivityLevel.Public },
            existing with { Sensitivity = SensitivityLevel.Secret }));
        var down = authClosed with { IsPageOnlyProvider = false, ProviderRun = ProviderRunState.WorkerDown };
        Assert.Equal(r1, ReferencePolicy.Resolve(down, missing));
        Assert.Equal(ReferenceOutcomeStatus.ProviderStopped, ReferencePolicy.Resolve(down, existing).Status);
        var rAuth = ReferencePolicy.Resolve(authClosed, existing);
        Assert.Equal(ReferenceOutcomeStatus.ProviderStopped, rAuth.Status);
        Assert.Equal("PROVIDER_STOPPED", rAuth.Code);

        var resp = ReferencePolicy.ToResponse(
            ReferenceParser.ParseUri("longe://memory/m1").Reference!, authClosed, existing);
        Assert.Equal("open", resp.Action);
        Assert.Null(resp.Title);
        Assert.Null(resp.Content);
    }

    [Fact]
    public void SingleWriterSlotIdStableAcrossRetriesAndIsolatedFromFork_R60_A105()
    {
        var slots = ReferenceSlotResolver.ProjectSession("parent-s",
        [
            (1, "accepted", false),
            (2, "retry", false),
            (3, "attemptFailed", false),
            (4, "summary", true),
            (5, "accepted", true)
        ]);
        var combined = slots.Concat(
            ReferenceSlotResolver.ProjectSession("fork-child-s", [(1, "accepted", false), (2, "accepted", false)])).ToArray();

        var hit1 = ReferenceSlotResolver.Resolve("parent-s", 1, combined);
        var hit2 = ReferenceSlotResolver.Resolve("parent-s", 2, combined);
        Assert.NotNull(hit1);
        Assert.Equal(1, hit1!.Seq);
        Assert.Equal("parent-s", hit1.SessionId);
        Assert.NotNull(hit2);
        Assert.Equal(5, hit2!.Seq);
        Assert.Equal("parent-s", hit2.SessionId);
        Assert.Null(ReferenceSlotResolver.Resolve("parent-s", 3, combined));
    }

    [Fact]
    public void DengxiaKindEnforcesPublisherOwnershipAndCodePointSpanSlicing_R87_A144()
    {
        var fp = new string('a', 64);
        var otherFp = new string('b', 64);
        var reg = ReferenceRegistry.WithStandardExtensions(fp);
        Assert.True(reg.TryGet("dengxia", out var spec) && spec is not null);
        Assert.True(spec!.MatchesProvider($"ai.dengxia.reader@{fp}"));
        Assert.False(spec.MatchesProvider($"ai.dengxia.reader@{otherFp}"));
        Assert.False(spec.MatchesProvider($"dev.fake.dengxia@{fp}"));
        Assert.False(ReferenceRegistry.Standard.TryGet("dengxia", out var failClosed) && failClosed!.MatchesProvider($"ai.dengxia.reader@{fp}"));

        // Half-open Unicode code-point slicing preserves surrogate pairs (e.g. CJK Extension B / emoji).
        var text = "甲𠀀乙丙丁";
        Assert.Equal("𠀀乙", ReferenceParser.SliceCodePoints(text, 1, 3));
        Assert.Equal("甲𠀀", ReferenceParser.SliceCodePoints(text, 0, 2));
        Assert.Equal("", ReferenceParser.SliceCodePoints(text, 3, 3));
    }
}
