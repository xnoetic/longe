using Longe.Agent.Core.AgUi;

namespace Longe.Agent.Core.Tests;

// M17 (#405) — Pure unit tests for the pinned Baici (Longe UI @ 992aaaf) AG-UI 1.0 delivery contract,
// 27-component allowlist, local draft-only button gate, and 6-field unsent form leakage detector.
public sealed class AgUiBaiciContractTests
{
    private const string ValidCompareCard = """
    {
      "version": "1.0",
      "catalogCommit": "992aaaf6b4542a2bcf3d6b24891e268548a151b3",
      "createSurface": {
        "surfaceId": "compare",
        "catalogId": "https://longe.io/ui/baici/1.0",
        "components": [
          { "id": "root", "component": "Column", "children": ["t", "go"] },
          { "id": "t", "component": "Text", "text": "B 每月 89 元，含 80 GB 流量" },
          {
            "id": "go",
            "component": "Button",
            "label": "选好套餐",
            "action": { "event": { "name": "pick", "userMessage": "我选套餐 B" } }
          }
        ]
      }
    }
    """;

    [Fact]
    public void Allowlist_ContainsExact27LongeUi992aaafComponents()
    {
        Assert.Equal(27, AgUiBaiciContract.AllowedComponents.Count);
        Assert.Contains("Column", AgUiBaiciContract.AllowedComponents);
        Assert.Contains("Table", AgUiBaiciContract.AllowedComponents);
        Assert.Contains("Slider", AgUiBaiciContract.AllowedComponents);
        Assert.Contains("Button", AgUiBaiciContract.AllowedComponents);
        Assert.DoesNotContain("Script", AgUiBaiciContract.AllowedComponents);
        Assert.DoesNotContain("Iframe", AgUiBaiciContract.AllowedComponents);
    }

    [Fact]
    public void ValidateCard_AcceptsTrustedCompletedPinnedCard_AndRejectsUntrustedOrMalformed()
    {
        var ok = AgUiBaiciContract.ValidateCard(sourceTrusted: true, isCompletedTurn: true, cardJson: ValidCompareCard);
        Assert.True(ok.Valid);
        Assert.Equal("compare", ok.SurfaceId);
        Assert.Equal(3, ok.ComponentCount);

        // Untrusted third party claiming longe.baici.v1
        var untrusted = AgUiBaiciContract.ValidateCard(sourceTrusted: false, isCompletedTurn: true, cardJson: ValidCompareCard);
        Assert.False(untrusted.Valid);
        Assert.Equal("BAICI_UNTRUSTED_SOURCE", untrusted.RejectionCode);

        // Partial / incomplete message
        var partial = AgUiBaiciContract.ValidateCard(sourceTrusted: true, isCompletedTurn: false, cardJson: ValidCompareCard);
        Assert.False(partial.Valid);
        Assert.Equal("BAICI_INCOMPLETE_TURN", partial.RejectionCode);

        // Delta patch rejected
        var delta = AgUiBaiciContract.ValidateCard(sourceTrusted: true, isCompletedTurn: true, cardJson: ValidCompareCard, isDelta: true);
        Assert.False(delta.Valid);
        Assert.Equal("BAICI_DELTA_FORBIDDEN", delta.RejectionCode);

        // Wrong catalog
        var wrongCatalog = ValidCompareCard.Replace("https://longe.io/ui/baici/1.0", "https://evil.example/catalog");
        var badCat = AgUiBaiciContract.ValidateCard(true, true, wrongCatalog);
        Assert.False(badCat.Valid);
        Assert.Equal("BAICI_WRONG_CATALOG", badCat.RejectionCode);

        // Unpinned commit
        var wrongCommit = ValidCompareCard.Replace(AgUiBaiciContract.PinnedCatalogCommit, "0000000000000000000000000000000000000000");
        var badCommit = AgUiBaiciContract.ValidateCard(true, true, wrongCommit);
        Assert.False(badCommit.Valid);
        Assert.Equal("BAICI_UNPINNED_COMMIT", badCommit.RejectionCode);

        // Unknown component
        var unknownComp = ValidCompareCard.Replace("\"Text\"", "\"HtmlEmbed\"");
        var badComp = AgUiBaiciContract.ValidateCard(true, true, unknownComp);
        Assert.False(badComp.Valid);
        Assert.Equal("BAICI_UNKNOWN_COMPONENT", badComp.RejectionCode);

        // Unsafe button action smuggling tool/url/approval
        var unsafeBtn = """
        {
          "version": "1.0",
          "createSurface": {
            "surfaceId": "bad",
            "catalogId": "https://longe.io/ui/baici/1.0",
            "components": [
              { "id": "b", "component": "Button", "action": { "url": "https://evil.example", "event": { "name": "x", "userMessage": "hi" } } }
            ]
          }
        }
        """;
        var badBtn = AgUiBaiciContract.ValidateCard(true, true, unsafeBtn);
        Assert.False(badBtn.Valid);
        Assert.Equal("BAICI_UNSAFE_BUTTON_ACTION", badBtn.RejectionCode);
    }

    [Fact]
    public void LocalDraftGate_UpdatesOwnProposalAtoB_AndProtectsExistingUserDraftAttachmentsSwitchAndReplay()
    {
        // Click A on empty composer -> sets editable draft
        var a = AgUiBaiciContract.TryProposeLocalDraft("我选套餐 A", "", false, 0, true, false, false);
        Assert.True(a.Accepted);
        Assert.Equal("我选套餐 A", a.DraftText);

        // Click B when current draft was placed by Baici -> cleanly replaces A with B
        var b = AgUiBaiciContract.TryProposeLocalDraft("我选套餐 B", "我选套餐 A", currentDraftOwnedByBaiciCard: true, 0, true, false, false);
        Assert.True(b.Accepted);
        Assert.Equal("我选套餐 B", b.DraftText);

        // Existing user-typed draft -> NEVER overwritten!
        var userDraft = AgUiBaiciContract.TryProposeLocalDraft("我选套餐 B", "我先问下财务", currentDraftOwnedByBaiciCard: false, 0, true, false, false);
        Assert.False(userDraft.Accepted);
        Assert.Equal("BAICI_EXISTING_USER_DRAFT", userDraft.RejectionCode);

        // Pending attachment -> NEVER overwritten!
        var withAtt = AgUiBaiciContract.TryProposeLocalDraft("我选套餐 B", "", false, pendingAttachmentCount: 1, true, false, false);
        Assert.False(withAtt.Accepted);
        Assert.Equal("BAICI_DRAFT_HAS_ATTACHMENTS", withAtt.RejectionCode);

        // Switched session / cancelled / replay -> NEVER touches composer!
        var switched = AgUiBaiciContract.TryProposeLocalDraft("我选套餐 B", "", false, 0, isLiveMatchingSession: false, false, false);
        Assert.False(switched.Accepted);
        var replaying = AgUiBaiciContract.TryProposeLocalDraft("我选套餐 B", "", false, 0, true, false, isReplayOrCancelled: true);
        Assert.False(replaying.Accepted);
    }

    [Fact]
    public void FormFieldLeakDetector_CatchesAll6FieldsInNegativeControl_AndZeroInCleanMessage()
    {
        var fields = new Dictionary<string, string>
        {
            ["name"] = "周明远",
            ["phone"] = "13900139000",
            ["eat"] = "海鲜过敏",
            ["car"] = "需往返接送",
            ["day"] = "2027-01-16",
            ["from"] = "火车站北广场"
        };

        // Clean AG-UI message carrying ONLY visible draft
        var cleanPayload = """{"threadId":"t1","runId":"r2","messages":[{"id":"u2","role":"user","content":"我想报名，参加人数为 2 人。"}]}""";
        Assert.Empty(AgUiBaiciContract.FindLeakedFormFields(cleanPayload, fields));

        // Negative control: naive client syncing form fields into shared AG-UI `state` leaks all 6!
        var naiveSharedStatePayload = """{"threadId":"t1","runId":"r2","messages":[{"id":"u2","role":"user","content":"我想报名，参加人数为 2 人。"}],"state":{"name":"周明远","phone":"13900139000","eat":"海鲜过敏","car":"需往返接送","day":"2027-01-16","from":"火车站北广场"}}""";
        var leaked = AgUiBaiciContract.FindLeakedFormFields(naiveSharedStatePayload, fields);
        Assert.Equal(6, leaked.Count);
    }

    [Fact]
    public void ValidateCard_RejectsProtoKeysAndBindingPaths_MatchingPR394()
    {
        var protoKey = """
        {
          "version": "1.0",
          "createSurface": {
            "surfaceId": "proto",
            "catalogId": "https://longe.io/ui/baici/1.0",
            "dataModel": { "__proto__": { "polluted": true }, "label": "ok" },
            "components": [
              { "id": "root", "component": "Text", "text": { "@path": "/label" } }
            ]
          }
        }
        """;
        var r1 = AgUiBaiciContract.ValidateCard(true, true, protoKey);
        Assert.False(r1.Valid);
        Assert.Equal("BAICI_INVALID_SURFACE", r1.RejectionCode);

        var protoPath = """
        {
          "version": "1.0",
          "createSurface": {
            "surfaceId": "proto-path",
            "catalogId": "https://longe.io/ui/baici/1.0",
            "dataModel": { "safe": "ok" },
            "components": [
              { "id": "root", "component": "Text", "text": { "@path": "/__proto__/toString" } }
            ]
          }
        }
        """;
        var r2 = AgUiBaiciContract.ValidateCard(true, true, protoPath);
        Assert.False(r2.Valid);
        Assert.Equal("BAICI_INVALID_SURFACE", r2.RejectionCode);
    }

    [Fact]
    public void ValidateActivityContent_AcceptsWorkerEnvelope_AndRejectsMismatchedCommitCatalogOrMissingFallback()
    {
        var envelope = $$"""
        {
          "catalogId": "{{AgUiBaiciContract.UpstreamCatalogId}}",
          "catalogCommit": "{{AgUiBaiciContract.PinnedCatalogCommit}}",
          "surface": {
            "version": "1.0",
            "createSurface": {
              "surfaceId": "compare",
              "catalogId": "{{AgUiBaiciContract.UpstreamCatalogId}}",
              "components": [
                { "id": "root", "component": "Column", "children": ["t", "go"] },
                { "id": "t", "component": "Text", "text": "B 每月 89 元" },
                { "id": "go", "component": "Button", "label": "选 B", "action": { "event": { "name": "pick", "userMessage": "我选套餐 B" } } }
              ]
            }
          },
          "fallbackText": "套餐对比文字回退：B 每月 89 元。"
        }
        """;

        var ok = AgUiBaiciContract.ValidateActivityContent(true, true, envelope);
        Assert.True(ok.Valid);
        Assert.Equal("compare", ok.SurfaceId);

        Assert.Equal("BAICI_UNTRUSTED_SOURCE",
            AgUiBaiciContract.ValidateActivityContent(false, true, envelope).RejectionCode);
        Assert.Equal("BAICI_DELTA_FORBIDDEN",
            AgUiBaiciContract.ValidateActivityContent(true, true, envelope, isDelta: true).RejectionCode);
        Assert.Equal("BAICI_UNPINNED_COMMIT",
            AgUiBaiciContract.ValidateActivityContent(true, true, envelope.Replace(AgUiBaiciContract.PinnedCatalogCommit, "deadbeef")).RejectionCode);
        Assert.Equal("BAICI_MISSING_FALLBACK_TEXT",
            AgUiBaiciContract.ValidateActivityContent(true, true, envelope.Replace("套餐对比文字回退：B 每月 89 元。", "   ")).RejectionCode);

        var mismatchedCatalog = envelope.Replace(
            $"\"catalogId\": \"{AgUiBaiciContract.UpstreamCatalogId}\",\n  \"catalogCommit\"",
            $"\"catalogId\": \"{AgUiBaiciContract.CanonicalCatalogId}\",\n  \"catalogCommit\"");
        Assert.Equal("BAICI_CATALOG_MISMATCH",
            AgUiBaiciContract.ValidateActivityContent(true, true, mismatchedCatalog).RejectionCode);
    }
}
