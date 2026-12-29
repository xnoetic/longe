using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;
using Xunit;

namespace Longe.Host.Tests;

/// <summary>#239. Generated serializer metadata keeps the bytes and tolerance of the reflection-based format.</summary>
public sealed class JsonContractTests
{
    private enum Probe { FirstValue, SecondValue }

    public static TheoryData<string, string, string> Contexts() => new()
    {
        { typeof(CoreDigest).Assembly.GetName().Name!, "Longe.Agent.Core.AgentCoreJsonContext", "Strict" },
        { typeof(CoreDigest).Assembly.GetName().Name!, "Longe.Agent.Core.AgentCoreJsonContext", "Stored" },
        { "Longe.Agent", "Longe.Agent.AgentJsonContext", "Strict" },
        { "Longe.Core", "Longe.Core.CoreJsonContext", "Strict" },
        { "Longe.Host", "Longe.Host.HostJsonContext", "Strict" },
        { "Longe.Host", "Longe.Host.HostJsonContext", "Pipe" },
    };

    [Theory, MemberData(nameof(Contexts))]
    public void EveryReachableEnumKeepsItsStringForm(string assembly, string typeName, string instance)
    {
        var type = Assembly.Load(assembly).GetType(typeName, true)!;
        const BindingFlags statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var context = (JsonSerializerContext)(type.GetProperty(instance, statics)?.GetValue(null) ?? type.GetField(instance, statics)!.GetValue(null)!);
        var pending = new Stack<Type>(type.GetCustomAttributesData()
            .Where(x => x.AttributeType == typeof(JsonSerializableAttribute)).Select(x => (Type)x.ConstructorArguments[0].Value!));
        var seen = new HashSet<Type>();
        var numeric = new SortedSet<string>(StringComparer.Ordinal);
        while (pending.TryPop(out var next))
        {
            if (!seen.Add(next) || context.GetTypeInfo(next) is not { } info) continue;
            if (info.ElementType is { } element) pending.Push(element);
            if (next.IsEnum && Enum.GetValues(next).Length > 0 &&
                !JsonSerializer.Serialize(Enum.GetValues(next).GetValue(0), info).StartsWith('"')) numeric.Add(next.FullName!);
            foreach (var property in info.Properties)
            {
                if (property.CustomConverter is not null) continue;
                pending.Push(Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType);
            }
        }
        Assert.NotEmpty(seen);
        Assert.Empty(numeric);
    }

    [Fact]
    public void ReflectionDigestStillHashesEnumNames() =>
        Assert.Equal(CoreDigest.Sha256Hex("{\"mode\":\"secondValue\",\"count\":2}"),
            CoreDigest.ObjectSha256(new { Mode = Probe.SecondValue, Count = 2, Missing = (string?)null }));

    [Fact]
    public void StoredReceiptIgnoresFieldsFromACompatibleProducer()
    {
        const BindingFlags statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var context = typeof(CoreDigest).Assembly.GetType("Longe.Agent.Core.AgentCoreJsonContext", true)!;
        var stored = (JsonSerializerContext)context.GetField("Stored", statics)!.GetValue(null)!;
        var info = stored.GetTypeInfo(typeof(CoreTurnResult))!;
        var question = stored.GetTypeInfo(typeof(List<CoreInterviewQuestion>))!;
        Assert.NotNull(JsonSerializer.Deserialize("{\"futureField\":true}", info));
        Assert.NotNull(JsonSerializer.Deserialize("[{\"futureField\":true}]", question));
    }

    [Fact]
    public void ShellFrameIgnoresAdditiveFields()
    {
        var frame = JsonSerializer.Deserialize("{\"id\":\"1\",\"kind\":\"event\",\"event\":\"x\",\"futureField\":1}", HostJsonContext.Pipe.PipeFrame);
        Assert.Equal("event", frame!.Kind);
        Assert.Equal("{\"id\":\"1\",\"kind\":\"event\",\"event\":\"x\"}", JsonSerializer.Serialize(frame, HostJsonContext.Pipe.PipeFrame));
    }
}
