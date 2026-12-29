using System.Text.Json.Nodes;
using Longe.Agent.Core.Ports;
using Longe.Worker.Storage;

namespace Longe.Worker.Sessions;

// R-2. The durable entry cursor is independent of the SSE frame number and the
// displayed assistant row. Never infer it from a failed append or a later query.
internal static class WorkerEntryCursor
{
    internal static long? LastCommitted(this WorkerEntryAppendResult result) =>
        result.Committed ? result.Entry?.Seq : null;

    internal static string WithFinalSeq(string payload, long? seq)
    {
        if (seq is not > 0) return payload;
        var obj = JsonNode.Parse(payload)!.AsObject();
        obj["finalSeq"] = seq.Value;
        return obj.ToJsonString(CoreDigest.Json);
    }
}
