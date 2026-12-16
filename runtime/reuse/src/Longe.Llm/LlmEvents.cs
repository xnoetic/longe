namespace Longe.Llm;

/// <summary>Well-known provider-neutral LLM event names.</summary>
public static class LlmEvents
{
    /// <summary>Around waterfall event name for one immutable streaming dispatch.</summary>
    /// <remarks>Use the typed registration API supplied by the dispatching Agent package.</remarks>
    public const string Stream = "llm/stream";
}
