using Longe.Expedition.Definitions;

namespace Longe.Expedition.Logbook.Tests;

public sealed class ExpeditionLogbookAndIngestorTests
{
    [Fact]
    public void MedalCatalog_CoversAll17WhitelistSources_IncludingStandaloneSensorOperator()
    {
        var allSources = Enum.GetValues<ExpeditionMedalSource>();
        Assert.Equal(17, allSources.Length);
        Assert.Equal(17, ExpeditionMedalCatalog.All.Count);
        Assert.Equal(17, ExpeditionMedalCatalog.All.Select(d => d.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.True(ExpeditionMedalCatalog.TryGet(ExpeditionMedalSource.SensorAttached, out var sensorMedal));
        Assert.Equal("standalone", sensorMedal.Volume);
    }
}
