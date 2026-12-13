using Cordis.Supervision;

namespace Cordis.Supervision.Tests;

public sealed class LifecycleIncidentLogTests
{
    [Fact]
    public void Service_incident_log_uses_detached_identity_without_parsing_source()
    {
        var state = LifecycleIncidentLog.CreateState(Incident());
        var fields = state.ToDictionary(pair => pair.Key, pair => pair.Value);

        Assert.Equal(LifecycleSeverity.Faulted, fields["Severity"]);
        Assert.Equal("opaque lifecycle label", fields["Source"]);
        Assert.Equal("Example.Contracts.IClock#scope73", fields["Identity"]);
        Assert.Equal("Example.Contracts.IClock#scope73", fields["Service"]);
        Assert.Equal(73L, fields["Generation"]);
        Assert.Equal("service cleanup failed", fields["Summary"]);
        Assert.DoesNotContain("Fiber", fields.Keys);
        Assert.DoesNotContain("UpdateId", fields.Keys);
    }

    private static LifecycleIncident Incident()
        => new()
        {
            Seq = 7,
            Timestamp = new DateTimeOffset(2026, 9, 4, 12, 0, 0, TimeSpan.Zero),
            Severity = LifecycleSeverity.Faulted,
            Source = "opaque lifecycle label",
            Summary = "service cleanup failed",
            ServiceId = "Example.Contracts.IClock#scope73",
            ServiceGeneration = 73,
            CorrelationId = "service-dispose-73",
            Recoverability = "fenced",
            RequiredAction = "rebuild",
        };
}
