using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>Per-assembly inputs supplied to dynamic prompt sections.</summary>
public sealed class PromptAssemblyContext
{
    private readonly ReadOnlyCollection<ToolSchemaSnapshot> _tools;

    /// <summary>Creates inputs for one prompt assembly.</summary>
    /// <param name="scope">Visibility scope, or <see langword="null"/> for global providers only.</param>
    /// <param name="tools">Detached model-visible tool schemas for this request.</param>
    /// <param name="cancellation">Cancellation for this assembly only.</param>
    /// <param name="catalogLease">
    /// Exact request-owned tool catalog lease that supplied <paramref name="tools"/>; consumers
    /// may derive sealed subsets but must not dispose it.
    /// </param>
    public PromptAssemblyContext(
        AgentPipelineScope? scope = null,
        IEnumerable<ToolSchemaSnapshot>? tools = null,
        CancellationToken cancellation = default,
        IToolCatalogLease? catalogLease = null)
        : this(
            scope,
            tools,
            cancellation,
            catalogLease,
            invocationContext: null,
            requestIdentity: null)
    {
    }

    internal PromptAssemblyContext(
        AgentPipelineScope? scope,
        IEnumerable<ToolSchemaSnapshot>? tools,
        CancellationToken cancellation,
        IToolCatalogLease? catalogLease,
        ToolInvocationContext? invocationContext,
        ToolRequestIdentity? requestIdentity)
    {
        if ((invocationContext is null) != (requestIdentity is null))
        {
            throw new ArgumentException(
                "Invocation context and request identity must be supplied together。",
                nameof(invocationContext));
        }

        if (catalogLease is not null
            && (catalogLease.IsDisposed
                || !ReferenceEquals(catalogLease.Scope, scope)))
        {
            throw new ArgumentException(
                "Prompt catalog lease must be live and owned by the exact assembly scope.",
                nameof(catalogLease));
        }

        if (invocationContext is not null
            && (catalogLease is null
                || !invocationContext.IsBoundTo(
                    catalogLease,
                    scope,
                    catalogLease.Owner,
                    requestIdentity!)))
        {
            throw new ArgumentException(
                "Prompt invocation context must match the exact catalog lease、scope、owner and request。",
                nameof(invocationContext));
        }

        Scope = scope;
        _tools = Array.AsReadOnly((tools ?? []).Select(CloneTool).ToArray());
        Cancellation = cancellation;
        CatalogLease = catalogLease;
        InvocationContext = invocationContext;
        RequestIdentity = requestIdentity;
    }

    /// <summary>Gets the visibility scope used for provider resolution.</summary>
    public AgentPipelineScope? Scope { get; }

    /// <summary>在步骤准备前捕获的路由与推理强度。独立组装提示词时可缺席。</summary>
    public ModelSelection? ModelSelection { get; internal init; }

    /// <summary>Gets detached model-visible tool schemas.</summary>
    public IReadOnlyList<ToolSchemaSnapshot> Tools => _tools;

    /// <summary>Gets cancellation for this assembly.</summary>
    public CancellationToken Cancellation { get; }

    /// <summary>
    /// Gets the exact request-owned catalog lease behind <see cref="Tools"/>, when supplied by the
    /// request assembler. Prompt consumers may seal subsets but must not dispose this lease.
    /// </summary>
    public IToolCatalogLease? CatalogLease { get; }

    /// <summary>Gets the exact trusted context later attached to tool calls for this request。</summary>
    public ToolInvocationContext? InvocationContext { get; }

    internal ToolRequestIdentity? RequestIdentity { get; }

    private static ToolSchemaSnapshot CloneTool(ToolSchemaSnapshot tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return new(tool.Name, tool.Description, tool.Parameters, tool.Output);
    }
}

/// <summary>
/// Shared names of composition-replaceable prompt sections（对应上游导出的
/// <c>PERSONA_PREFIX_SECTION</c>/<c>PERSONA_SUFFIX_SECTION</c>）。agent-scoped 同名注册遮蔽
/// 全局段——preset 与 subagent child persona 都靠这两个名字生效而不是叠加。
/// </summary>
public static class PromptSectionNames
{
    /// <summary>Deployment persona prefix section name, rendered before first-party guidance.</summary>
    public const string PersonaPrefix = "deployment:persona-prefix";

    /// <summary>Deployment persona suffix section name, rendered after first-party guidance.</summary>
    public const string PersonaSuffix = "deployment:persona-suffix";
}

/// <summary>One named ordered prompt contribution.</summary>
public sealed class PromptSection
{
    private readonly Func<PromptAssemblyContext, string> _resolveText;
    private readonly Func<PromptAssemblyContext, ValueTask<string>>? _resolveTextAsync;

    /// <summary>Creates a static prompt contribution.</summary>
    /// <param name="name">Stable source name. The newest visible registration wins.</param>
    /// <param name="order">Ascending render order.</param>
    /// <param name="text">Static section text.</param>
    /// <param name="complete">Whether this section owns the complete prompt.</param>
    /// <param name="interpolate">Whether prompt-variable interpolation applies; false preserves literal text.</param>
    public PromptSection(
        string name,
        int order,
        string text,
        bool complete = false,
        bool interpolate = true)
        : this(name, order, _ => text, complete, interpolate)
    {
        ArgumentNullException.ThrowIfNull(text);
    }

    /// <summary>Creates a contribution resolved for every assembly.</summary>
    /// <param name="name">Stable source name. The newest visible registration wins.</param>
    /// <param name="order">Ascending render order.</param>
    /// <param name="resolveText">Resolver invoked only when this contribution is visible.</param>
    /// <param name="complete">Whether this section owns the complete prompt.</param>
    /// <param name="interpolate">Whether prompt-variable interpolation applies; false preserves literal text.</param>
    public PromptSection(
        string name,
        int order,
        Func<PromptAssemblyContext, string> resolveText,
        bool complete = false,
        bool interpolate = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _resolveText = resolveText ?? throw new ArgumentNullException(nameof(resolveText));
        Name = name;
        Order = order;
        Complete = complete;
        Interpolate = interpolate;
    }

    /// <summary>创建在每次组装时异步读取权威状态的 prompt 段落。</summary>
    /// <param name="name">Stable source name. The newest visible registration wins.</param>
    /// <param name="order">Ascending render order.</param>
    /// <param name="resolveText">Async resolver invoked only when this contribution is visible.</param>
    /// <param name="complete">Whether this section owns the complete prompt.</param>
    /// <param name="interpolate">Whether prompt-variable interpolation applies.</param>
    public PromptSection(
        string name,
        int order,
        Func<PromptAssemblyContext, ValueTask<string>> resolveText,
        bool complete = false,
        bool interpolate = true)
        : this(name, order, string.Empty, complete, interpolate)
    {
        _resolveTextAsync = resolveText ?? throw new ArgumentNullException(nameof(resolveText));
    }

    /// <summary>替换同名来源时的通知。空串表示不发通知，缺省使用内建提示。</summary>
    public string? Replacement { get; init; }

    /// <summary>最后一个同名来源注销后发出的非空通知。</summary>
    public string? Retirement { get; init; }

    /// <summary>同名注册按可见作用域和注册时间遮蔽。</summary>
    public string Name { get; }

    /// <summary>Gets the ascending render order.</summary>
    public int Order { get; }

    /// <summary>Gets whether this contribution owns the complete prompt.</summary>
    public bool Complete { get; }

    /// <summary>
    /// Gets whether prompt-variable interpolation applies to this section（dsh
    /// <c>PromptSection.interpolate</c>，默认 <see langword="true"/>）。当前渲染管线不做
    /// 变量插值，本标志随快照透传、供未来插值 pass 与文档读者判定字面 <c>{{…}}</c> 归属。
    /// </summary>
    public bool Interpolate { get; }

    /// <summary>Resolves this section for one assembly.</summary>
    /// <param name="context">The current assembly inputs.</param>
    /// <returns>Resolved model-visible text.</returns>
    public string ResolveText(PromptAssemblyContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_resolveTextAsync is not null)
        {
            throw new InvalidOperationException(
                $"Prompt section '{Name}' requires ResolveTextAsync.");
        }

        return _resolveText(context) ?? throw new InvalidOperationException(
            $"Prompt section '{Name}' returned null text.");
    }

    /// <summary>按组装上下文异步解析段落；同步贡献沿用原有解析语义。</summary>
    /// <param name="context">The current assembly inputs, including cancellation.</param>
    /// <returns>Resolved model-visible text.</returns>
    public async ValueTask<string> ResolveTextAsync(PromptAssemblyContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Cancellation.ThrowIfCancellationRequested();
        var text = _resolveTextAsync is null
            ? ResolveText(context)
            : await _resolveTextAsync(context).ConfigureAwait(false);
        context.Cancellation.ThrowIfCancellationRequested();
        return text ?? throw new InvalidOperationException(
            $"Prompt section '{Name}' returned null text.");
    }
}

/// <summary>One resolved prompt contribution in an assembly snapshot.</summary>
public sealed class PromptSectionSnapshot
{
    /// <summary>Creates a resolved prompt section.</summary>
    /// <param name="name">The contributing registration name.</param>
    /// <param name="text">Resolved model-visible text.</param>
    /// <param name="interpolate">Whether prompt-variable interpolation applies; false preserves literal text.</param>
    public PromptSectionSnapshot(string name, string text, bool interpolate = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(text);
        Name = name;
        Text = text;
        Interpolate = interpolate;
    }

    /// <summary>来源的排序键，变更后即使文本相同也须重新准入。</summary>
    public int Order { get; init; }

    /// <summary>来源替换通知。</summary>
    public string? Replacement { get; init; }

    /// <summary>来源退役通知。</summary>
    public string? Retirement { get; init; }

    /// <summary>Gets the contributing registration name.</summary>
    public string Name { get; }

    /// <summary>Gets the resolved model-visible text.</summary>
    public string Text { get; }

    /// <summary>Gets whether prompt-variable interpolation applies to this section.</summary>
    public bool Interpolate { get; }
}

/// <summary>Detached model-visible function schema.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ToolSchemaSnapshot
{
    private readonly JsonElement _parameters;
    private readonly JsonElement? _output;

    /// <summary>Creates a detached tool declaration.</summary>
    /// <param name="name">Model-visible function name.</param>
    /// <param name="description">Model-visible function description.</param>
    /// <param name="parameters">JSON Schema describing function arguments.</param>
    /// <param name="output">Optional JSON Schema describing the structured result.</param>
    public ToolSchemaSnapshot(
        string name,
        string description,
        JsonElement parameters,
        JsonElement? output = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(description);
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Tool parameters must be a JSON object.", nameof(parameters));
        }

        Name = name;
        Description = description;
        _parameters = parameters.Clone();
        _output = output?.Clone();
    }

    /// <summary>Gets the model-visible function name.</summary>
    public string Name { get; }

    /// <summary>Gets the model-visible function description.</summary>
    public string Description { get; }

    /// <summary>Gets a detached JSON Schema describing function arguments.</summary>
    public JsonElement Parameters => _parameters.Clone();

    /// <summary>Gets the detached structured-result schema, when declared.</summary>
    public JsonElement? Output => _output?.Clone();
}

/// <summary>Immutable resolved prompt and tool-schema assembly.</summary>
public sealed class PromptAssemblySnapshot
{
    private readonly ReadOnlyCollection<PromptSectionSnapshot> _sections;
    private readonly ReadOnlyCollection<ToolSchemaSnapshot> _tools;
    private readonly ReadOnlyCollection<PromptContextSnapshot> _contexts;
    private readonly ReadOnlyCollection<PromptContextProvider> _dynamicContextProviders;

    /// <summary>Creates a detached assembly.</summary>
    /// <param name="sections">Resolved sections in render order.</param>
    /// <param name="tools">Model-visible tool schemas in request order.</param>
    public PromptAssemblySnapshot(
        IEnumerable<PromptSectionSnapshot> sections,
        IEnumerable<ToolSchemaSnapshot> tools,
        IEnumerable<PromptContextSnapshot>? contexts = null,
        IEnumerable<PromptContextProvider>? dynamicContextProviders = null)
    {
        ArgumentNullException.ThrowIfNull(sections);
        ArgumentNullException.ThrowIfNull(tools);
        _sections = Array.AsReadOnly(sections.Select(section =>
        {
            ArgumentNullException.ThrowIfNull(section);
            return new PromptSectionSnapshot(section.Name, section.Text.Trim(), section.Interpolate)
            {
                Order = section.Order,
                Replacement = section.Replacement?.Trim(),
                Retirement = string.IsNullOrWhiteSpace(section.Retirement) ? null : section.Retirement.Trim(),
            };
        }).ToArray());
        _tools = Array.AsReadOnly(tools.Select(tool =>
        {
            ArgumentNullException.ThrowIfNull(tool);
            return new ToolSchemaSnapshot(tool.Name, tool.Description, tool.Parameters, tool.Output);
        }).ToArray());
        _contexts = Array.AsReadOnly((contexts ?? []).Select(context =>
        {
            ArgumentNullException.ThrowIfNull(context);
            return new PromptContextSnapshot(context.Name, context.Text, context.Interpolate, context.IsDynamic);
        }).ToArray());
        _dynamicContextProviders = Array.AsReadOnly((dynamicContextProviders ?? []).ToArray());
        SystemPrompt = string.Join(
            "\n\n",
            _sections.Select(section => section.Text).Where(text => text.Length > 0));
    }

    /// <summary>Gets resolved sections in render order.</summary>
    public IReadOnlyList<PromptSectionSnapshot> Sections => _sections;

    /// <summary>Gets detached model-visible tool schemas.</summary>
    public IReadOnlyList<ToolSchemaSnapshot> Tools => _tools;

    /// <summary>Gets detached user-context contributions, separate from system sections.</summary>
    public IReadOnlyList<PromptContextSnapshot> Contexts => _contexts;

    /// <summary>Gets dynamic providers retained for request-admission refresh.</summary>
    public IReadOnlyList<PromptContextProvider> DynamicContextProviders => _dynamicContextProviders;

    /// <summary>Gets non-empty section text joined by blank lines.</summary>
    public string SystemPrompt { get; }
}

/// <summary>One detached contribution to the model-visible user context.</summary>
public sealed record PromptContextSnapshot(string Name, string Text, bool Interpolate = false, bool IsDynamic = false);

/// <summary>A separately-scoped provider of dynamic user context.</summary>
public sealed class PromptContextProvider
{
    private readonly Func<PromptAssemblyContext, CancellationToken, ValueTask<string>> _resolve;

    /// <summary>Creates a dynamic user-context provider.</summary>
    public PromptContextProvider(
        string name,
        int order,
        Func<PromptAssemblyContext, CancellationToken, ValueTask<string>> resolve,
        bool required = true,
        bool interpolate = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        Order = order;
        _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        Required = required;
        Interpolate = interpolate;
    }

    /// <summary>Gets the stable contribution name.</summary>
    public string Name { get; }

    /// <summary>Gets the ordering value among context contributions.</summary>
    public int Order { get; }

    /// <summary>Gets whether empty resolved content aborts assembly.</summary>
    public bool Required { get; }

    /// <summary>Gets whether the contribution may interpolate.</summary>
    public bool Interpolate { get; }

    /// <summary>Resolves the provider for an assembly context.</summary>
    public async ValueTask<PromptContextSnapshot?> ResolveAsync(PromptAssemblyContext context)
    {
        context.Cancellation.ThrowIfCancellationRequested();
        var text = await _resolve(context, context.Cancellation).ConfigureAwait(false);
        context.Cancellation.ThrowIfCancellationRequested();
        if (Required && string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException($"Required user-context provider '{Name}' returned empty content.");
        }

        return string.IsNullOrWhiteSpace(text)
            ? null
            : new PromptContextSnapshot(Name, text, Interpolate, IsDynamic: true);
    }
}

/// <summary>Wraps one prompt assembly around an explicit continuation.</summary>
/// <param name="assembly">The detached assembly supplied to this listener.</param>
/// <param name="context">The request scope, tool schemas, and cancellation.</param>
/// <param name="next">Continues to the next visible listener or the registry result.</param>
/// <returns>The authoritative detached assembly.</returns>
public delegate ValueTask<PromptAssemblySnapshot> PromptAssemblyListener(
    PromptAssemblySnapshot assembly,
    PromptAssemblyContext context,
    Func<ValueTask<PromptAssemblySnapshot>> next);
