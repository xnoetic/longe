using System.Reflection;
using System.Runtime.Loader;
using Cordis;
using Cordis.Scripting;

namespace Cordis.Scripting.Tests;

/// <summary>脚本侧与宿主共享的探针服务契约。</summary>
public interface IContractAssemblyProbe
{
    Assembly Assembly { get; }
}

/// <summary>
/// 共享身份边界回归门（#152）：collectible ALC 下的契约类型共享、脚本 ALC 的装载纪律、
/// 连续替换的可收集性。
/// </summary>
public sealed class SharedIdentityBoundaryTests
{

    private static string ProbeSource(Guid token) => $$"""
        using System.Reflection;
        using Cordis;
        using Cordis.Scripting.Tests;

        public sealed class ProbePlugin{{token.ToString("N")}} : Plugin
        {
            protected override void Apply(Context context)
                => context.Provide<IContractAssemblyProbe>(new Probe(typeof(IContractAssemblyProbe).Assembly));

            private sealed class Probe(Assembly assembly) : IContractAssemblyProbe
            {
                public Assembly Assembly => assembly;
            }
        }
        """;

    [Fact]
    public async Task Two_collectible_script_alcs_see_the_same_contract_type_instance()
    {
        var hostAssembly = typeof(IContractAssemblyProbe).Assembly;
        Assembly? first = null;
        Assembly? second = null;
        for (var round = 0; round < 2; round++)
        {
            await using var context = new Context();
            await using var script = new ScriptCompiler().Compile(ProbeSource(Guid.NewGuid()));
            var handle = context.Plugin(script.CreatePlugin());
            var captured = context.Require<IContractAssemblyProbe>().Assembly;
            if (round == 0) first = captured; else second = captured;
            Assert.Same(hostAssembly, captured);
            await handle.DisposeAsync();
        }

        // 两个独立 collectible ALC 各自加载的脚本副本，看到的契约程序集是同一个实例：
        // 契约程序集由 Default ALC 提供给所有插件 ALC（共享身份边界）。
        Assert.Same(first, second);
    }

    [Fact]
    public void Cordis_scripting_does_not_define_a_custom_assembly_load_context()
    {
        // 脚本 ALC 不覆写 Load/Resolving：所有契约解析回退 Default ALC，
        // 私有解析会破坏跨 ALC 的 Type 身份（服务键失配）。
        var offenders = typeof(ScriptCompiler).Assembly.GetTypes()
            .Where(type => typeof(AssemblyLoadContext).IsAssignableFrom(type))
            .Select(type => type.FullName)
            .ToArray();
        Assert.Empty(offenders);
    }

    [Fact]
    public async Task Repeated_recompiles_keep_the_service_resolvable_and_the_alc_collectible()
    {
        var weakReferences = new List<WeakReference>();
        await using var context = new Context();
        for (var round = 1; round <= 5; round++)
        {
            var script = new ScriptCompiler().Compile(CounterSource(round));
            var handle = context.Plugin(script.CreatePlugin());
            // 同一 service key 在宿主侧始终可解析，且值来自最新一代脚本。
            Assert.Equal(round, context.Require<IScriptCounter>().Value);
            await handle.DisposeAsync();
            await script.DisposeAsync();
            weakReferences.Add(new WeakReference(script));
            // 异步状态机会把局部提升为字段：显式置空才允许 ALC 被回收。
            handle = null;
            script = null;
        }

        foreach (var reference in weakReferences)
        {
            for (var attempt = 0; reference.IsAlive && attempt < 100; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(10);
            }

            Assert.False(reference.IsAlive);
        }
    }

    private static string CounterSource(int value) => $$"""
        using Cordis;
        using Cordis.Scripting.Tests;

        public sealed class CounterPlugin{{value}} : Plugin
        {
            protected override void Apply(Context context)
                => context.Provide<IScriptCounter>(new Counter({{value}}));

            private sealed class Counter(int value) : IScriptCounter
            {
                public int Value => value;
            }
        }
        """;
}
