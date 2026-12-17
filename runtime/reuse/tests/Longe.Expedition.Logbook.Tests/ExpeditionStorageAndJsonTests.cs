using System.Text.Json;
using Longe.Expedition.Definitions;
using Longe.Storage;

namespace Longe.Expedition.Logbook.Tests;

public sealed class ExpeditionStorageAndJsonTests
{
    [Fact]
    public void DomainOptions_AllBindStrictlyToMain_AndRejectOtherBackends()
    {
        var logbookOpts = ExpeditionStorageDomains.LogbookOptions();
        var verdictOpts = ExpeditionStorageDomains.VerdictDomainOptions();
        var ackOpts = ExpeditionStorageDomains.AckDomainOptions();
        var layoutOpts = ExpeditionStorageDomains.LayoutDomainOptions();
        var playerOpts = ExpeditionStorageDomains.PlayerDomainOptions();
        var blueprintOpts = ExpeditionStorageDomains.BlueprintDomainOptions();
        var constructionOpts = ExpeditionStorageDomains.ConstructionDomainOptions();

        Assert.Equal("main", logbookOpts.Backend);
        Assert.Equal("main", verdictOpts.Backend);
        Assert.Equal("main", ackOpts.Backend);
        Assert.Equal("main", layoutOpts.Backend);
        Assert.Equal("main", playerOpts.Backend);
        Assert.Equal("main", blueprintOpts.Backend);
        Assert.Equal("main", constructionOpts.Backend);

        Assert.Equal(StorageDomainKind.DisposableRecords, logbookOpts.Kind);
        Assert.Equal(InvalidRecordPolicy.QuarantineAndSkip, logbookOpts.InvalidRecordPolicy);
        Assert.Equal(StorageDomainKind.DisposableRecords, ackOpts.Kind);
        Assert.Equal(InvalidRecordPolicy.QuarantineAndSkip, ackOpts.InvalidRecordPolicy);

        Assert.Equal(StorageDomainKind.AuthoritativeRecords, verdictOpts.Kind);
        Assert.Equal(InvalidRecordPolicy.FailLoud, verdictOpts.InvalidRecordPolicy);
        Assert.Equal(StorageDomainKind.AuthoritativeRecords, layoutOpts.Kind);
        Assert.Equal(InvalidRecordPolicy.FailLoud, layoutOpts.InvalidRecordPolicy);
        Assert.Equal(StorageDomainKind.AuthoritativeRecords, playerOpts.Kind);
        Assert.Equal(InvalidRecordPolicy.FailLoud, playerOpts.InvalidRecordPolicy);
        Assert.Equal(StorageDomainKind.AuthoritativeRecords, blueprintOpts.Kind);
        Assert.Equal(InvalidRecordPolicy.FailLoud, blueprintOpts.InvalidRecordPolicy);
        Assert.Equal(StorageDomainKind.AuthoritativeRecords, constructionOpts.Kind);
        Assert.Equal(InvalidRecordPolicy.FailLoud, constructionOpts.InvalidRecordPolicy);

        Assert.Throws<ArgumentException>(() => ExpeditionStorageDomains.VerdictDomainOptions("cache"));
        Assert.Throws<ArgumentException>(() => ExpeditionStorageDomains.LayoutDomainOptions("ephemeral"));
    }

    [Fact]
    public void JsonContext_SourceGenRoundtrip_PreservesEnumsAndPayloads()
    {
        ExpeditionVerdictRecord verdict = new("sess-1", ExpeditionVerdictKind.Cleared, "solid run", 2, DateTimeOffset.Parse("2026-11-17T08:00:00Z"));
        string json = JsonSerializer.Serialize(verdict, ExpeditionJsonContext.Default.ExpeditionVerdictRecord);
        ExpeditionVerdictRecord? roundtripped = JsonSerializer.Deserialize(json, ExpeditionJsonContext.Default.ExpeditionVerdictRecord);

        Assert.NotNull(roundtripped);
        Assert.Equal(verdict, roundtripped);
        Assert.Contains("\"cleared\"", json);
    }

    [Fact]
    public void SafeAsciiKey_HashesUppercaseAndMixedCaseKeys_ToAvoidCaseInsensitiveCollisions()
    {
        string lower = ExpeditionStorage.BlueprintRecordKey("foo");
        string upper = ExpeditionStorage.BlueprintRecordKey("Foo");
        Assert.Equal("foo", lower);
        Assert.StartsWith("h:", upper, StringComparison.Ordinal);
        Assert.NotEqual(lower, upper);
    }
}
