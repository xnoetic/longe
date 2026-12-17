using System.Text.Json;
using Longe.Metaphysics.Contracts;

namespace Longe.Metaphysics.Contracts.Tests;

public sealed class ContractTests
{
    [Fact]
    public void Contracts_have_no_Cordis_or_Longe_execution_dependencies()
    {
        Assert.DoesNotContain(typeof(BirthProfile).Assembly.GetReferencedAssemblies(), assembly =>
            assembly.Name!.StartsWith("Cordis", StringComparison.Ordinal)
            || assembly.Name.StartsWith("Longe.", StringComparison.Ordinal));
    }

    [Fact]
    public void Source_generated_shape_roundtrips_explicit_precision_and_lunar_source()
    {
        var input = new BirthProfile(2023, 2, 1, "Asia/Shanghai",
            BirthCalendar.Lunar, IsLeapMonth: true, Hour: 9, Precision: BirthPrecision.Minute, Longitude: 120m);
        var json = JsonSerializer.Serialize(input, MetaphysicsJsonContext.Default.BirthProfile);
        Assert.Equal(input, JsonSerializer.Deserialize(json, MetaphysicsJsonContext.Default.BirthProfile));
        Assert.Contains("\"calendar\":\"Lunar\"", json);
        Assert.Contains("\"isLeapMonth\":true", json);
        Assert.Equal(json, JsonSerializer.Serialize(input, MetaphysicsJsonContext.Default.BirthProfile));
    }

    [Theory]
    [InlineData("{\"year\":2024,\"month\":2,\"day\":10}")]
    [InlineData("{\"year\":2024,\"month\":2,\"day\":10,\"timeZone\":\"Asia/Shanghai\",\"guess\":true}")]
    public void Missing_required_or_unknown_input_fields_are_rejected(string json)
        => Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize(json, MetaphysicsJsonContext.Default.BirthProfile));

    [Fact]
    public void Incidental_record_formatting_redacts_private_input()
    {
        var input = new BirthProfile(2001, 3, 9, "Asia/Shanghai", Longitude: 123.456m);
        var normalized = new NormalizedBirthProfile(input, new DateOnly(2001, 3, 9), "Asia/Shanghai",
            null, null, null, null);
        Assert.Equal("BirthProfile { redacted }", input.ToString());
        Assert.Equal("NormalizedBirthProfile { redacted }", normalized.ToString());
        Assert.DoesNotContain("Birth", string.Join(",", typeof(BaziChart).GetProperties().Select(property => property.Name)));
        Assert.DoesNotContain(typeof(ZiweiChart).GetProperties(), property => property.PropertyType == typeof(LunarDate));
        Assert.DoesNotContain(typeof(ExplanationRequest).GetProperties(), property =>
            property.PropertyType == typeof(BirthProfile) || property.PropertyType == typeof(CalendarFacts));
    }
}
