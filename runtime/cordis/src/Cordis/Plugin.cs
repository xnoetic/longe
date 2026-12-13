using System.Reflection;

namespace Cordis;

/// <summary>所属 activation 对子插件初次挂载的成功要求；不改变运行期依赖图语义。</summary>
public enum PluginMountPolicy
{
    /// <summary>在父 activation 发布前加入其 settlement；不允许缺少依赖的 Pending 子挂载。</summary>
    Required,

    /// <summary>可选/reactive 挂载可等待依赖，不阻塞父 activation；失败仍受监督且由 scope 回收。</summary>
    Optional,
}

/// <summary>
/// A Cordis plugin: a unit of behavior mounted onto a context. Everything the
/// plugin registers — services, listeners, timers — must go through the
/// context it receives so it is reclaimed when the plugin is deactivated.
/// </summary>
public interface IPlugin
{
    /// <summary>
    /// Service keys this plugin depends on. The plugin activates once all of
    /// them are present in the registry and deactivates when any disappears.
    /// </summary>
    IReadOnlyList<Type> Inject => Array.Empty<Type>();

    /// <summary>Applies the plugin to the given (forked) context.</summary>
    ValueTask ApplyAsync(Context context);
}

/// <summary>
/// Optional config contract: when a plugin is mounted with a config object via
/// <see cref="Context.Plugin(IPlugin, object?)"/>, it is delivered here before apply.
/// </summary>
public interface IConfigurablePlugin
{
    /// <summary>Accepts the bound configuration before the plugin is applied.</summary>
    void AcceptConfig(object? config);
}

/// <summary>
/// Convenience base class for synchronous plugins. Reads <see cref="InjectAttribute"/>
/// declarations from the concrete type.
/// </summary>
public abstract class Plugin : IPlugin
{
    private IReadOnlyList<Type>? _inject;

    /// <inheritdoc />
    public virtual IReadOnlyList<Type> Inject =>
        _inject ??= GetType().GetCustomAttributes<InjectAttribute>(inherit: true)
            .SelectMany(a => a.Services)
            .Distinct()
            .ToArray();

    /// <summary>Applies the plugin to the given (forked) context.</summary>
    protected abstract void Apply(Context context);

    ValueTask IPlugin.ApplyAsync(Context context)
    {
        Apply(context);
        return default;
    }

    /// <summary>Creates a plugin from a synchronous delegate.</summary>
    public static IPlugin From(Action<Context> apply, params Type[] inject)
        => new DelegatePlugin(inject, ctx =>
        {
            apply(ctx);
            return default;
        });

    /// <summary>Creates a plugin from an asynchronous delegate.</summary>
    public static IPlugin From(Func<Context, ValueTask> apply, params Type[] inject)
        => new DelegatePlugin(inject, apply);

    /// <summary>Creates a plugin from a synchronous delegate that accepts a config object.</summary>
    public static IPlugin From<TConfig>(Action<Context, TConfig?> apply, params Type[] inject)
    {
        DelegatePlugin<TConfig>? self = null;
        self = new DelegatePlugin<TConfig>(inject, ctx =>
        {
            apply(ctx, self!.TypedConfig);
            return default;
        });
        return self;
    }

    private class DelegatePlugin : IPlugin
    {
        private readonly Func<Context, ValueTask> _apply;

        public DelegatePlugin(IReadOnlyList<Type> inject, Func<Context, ValueTask> apply)
        {
            Inject = inject;
            _apply = apply;
        }

        public IReadOnlyList<Type> Inject { get; }

        public ValueTask ApplyAsync(Context context) => _apply(context);
    }

    private sealed class DelegatePlugin<TConfig> : DelegatePlugin, IConfigurablePlugin
    {
        public DelegatePlugin(IReadOnlyList<Type> inject, Func<Context, ValueTask> apply)
            : base(inject, apply)
        {
        }

        public TConfig? TypedConfig { get; private set; }

        public void AcceptConfig(object? config) => TypedConfig = (TConfig?)config;
    }
}
