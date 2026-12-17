using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>
/// The LLM service seam: an <see cref="IChatClient"/> registered in the
/// Cordis registry under this marker type. Consumers depend on
/// <c>ILlmClient</c> (and on this assembly only); providers — DeepSeek today,
/// any OpenAI-compatible or first-party adapter later — register themselves
/// under it, so a preset swaps the implementation without touching consumers.
/// </summary>
public interface ILlmClient : IChatClient
{
}
