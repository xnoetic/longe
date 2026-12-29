using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent.Core.Ports;

namespace Longe.Agent;

// Memory R-4, D-107 (#283). A retry classification says nothing about delivery.
// Only the adapter can attest that a request was refused before any output.
[JsonConverter(typeof(MemoryDeliveryJson))]
internal enum MemoryDelivery { NotSent, Refused, Uncertain, Received }
internal sealed class MemoryDeliveryJson() : JsonStringEnumConverter<MemoryDelivery>(JsonNamingPolicy.CamelCase, false);

internal static class MemoryDeliveryPolicy
{
    // Formal.MemoryDelivery.resolveLevel. A lost response may have consumed the
    // prompt. Guard its level across restart, without inventing a replay block.
    internal static SensitivityLevel Resolve(SensitivityLevel prior, SensitivityLevel projected, MemoryDelivery outcome) =>
        outcome is MemoryDelivery.NotSent or MemoryDelivery.Refused
            ? prior : SensitivityPolicy.Raise(prior, projected);
}
