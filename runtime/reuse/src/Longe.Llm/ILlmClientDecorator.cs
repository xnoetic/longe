namespace Longe.Llm;

/// <summary>
/// Optional decoration seam for the authoritative <see cref="ILlmClient"/>:
/// providers consult <c>context.Get&lt;ILlmClientDecorator&gt;()</c> at apply
/// time and publish the decorated client as the single <c>ILlmClient</c>
/// registration. Consumers never see a second registration.
/// </summary>
/// <remarks>
/// A decorator that adds observation must be mounted before the LLM provider
/// row in the composition so the provider sees it during apply; mounting it
/// after the provider leaves the published client undecorated and the
/// decorator inert. Decorators must not dispose the borrowed inner client.
/// </remarks>
public interface ILlmClientDecorator
{
    /// <summary>
    /// Returns the client to publish as <see cref="ILlmClient"/>. Returning
    /// <paramref name="inner"/> unchanged is a valid no-op.
    /// </summary>
    /// <param name="inner">The provider-built authoritative client.</param>
    ILlmClient Decorate(ILlmClient inner);
}
