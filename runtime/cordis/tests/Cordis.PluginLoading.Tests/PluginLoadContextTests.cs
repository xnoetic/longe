using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Time.Testing;

namespace Cordis.PluginLoading.Tests;

/// <summary>
/// <see cref="PluginLoadContext"/> / <see cref="PluginAssembly"/> 的加载、共享、冲突、
/// 回收与失败行为断言。每个用例在独立临时目录构造真实 DLL 与 .deps.json。
/// </summary>
public sealed class PluginLoadContextTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("plugin-loading-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string NewPackageDir(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Private_dependency_is_resolved_from_the_package_directory()
    {
        var packageDir = NewPackageDir("private-dep");
        var depPath = Path.Combine(packageDir, "AcmeWidgets.dll");
        var entryPath = Path.Combine(packageDir, "AcmePlugin.dll");

        TestAssemblyBuilder.Compile("AcmeWidgets",
            "namespace Acme { public sealed class Widget { public int Answer => 42; } }", depPath);
        TestAssemblyBuilder.Compile("AcmePlugin",
            "namespace Acme { public sealed class Entry { public int Value() => new Widget().Answer; } }",
            entryPath, depPath);
        TestAssemblyBuilder.WriteDepsJson(Path.Combine(packageDir, "AcmePlugin.deps.json"), "AcmePlugin",
            [("AcmeWidgets.dll", "1.0.0.0", "1.0.0")]);

        var tracker = new RetiredArtifactTracker();
        await using var plugin = await PluginAssembly.LoadAsync(entryPath, "dev.acme.plugin", tracker);

        // 触发对私有依赖的实际解析（instantiate + 调用引用 Widget 的方法）。
        var entryType = plugin.Assembly.GetType("Acme.Entry")!;
        var instance = Activator.CreateInstance(entryType)!;
        var value = (int)entryType.GetMethod("Value")!.Invoke(instance, null)!;
        Assert.Equal(42, value);

        // 依赖程序集在插件 ALC 内，且从包私有目录加载（而非宿主 base 目录）。
        var loaded = plugin.LoadContext.Assemblies.SingleOrDefault(a => a.GetName().Name == "AcmeWidgets");
        Assert.NotNull(loaded);
        Assert.Equal("AcmeWidgets.dll", Path.GetFileName(loaded!.Location));
        // Location 指向的确是本用例包目录内的那个文件（同 leaf 目录名 + 存在）。
        Assert.Equal(Path.GetFileName(packageDir), Path.GetFileName(Path.GetDirectoryName(loaded.Location)!));
        Assert.NotEqual(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar),
            Path.GetDirectoryName(loaded.Location)!.TrimEnd(Path.DirectorySeparatorChar));
    }

    [Fact]
    public async Task Contract_loaded_in_default_context_is_shared_not_reloaded()
    {
        var contractDir = NewPackageDir("contract-host");
        var contractPath = Path.Combine(contractDir, "SharedPluginContract.dll");
        TestAssemblyBuilder.Compile("SharedPluginContract",
            "namespace Shared { public interface IPluginContract { int Rank { get; } } }", contractPath);

        // 契约先进 Default 上下文（模拟宿主已加载的契约程序集，且名字非 Cordis/Longe 前缀 → 走 Load 第 2 分支）。
        var hostContract = AssemblyLoadContext.Default.LoadFromAssemblyPath(contractPath);
        var hostInterface = hostContract.GetType("Shared.IPluginContract")!;

        var packageDir = NewPackageDir("contract-plugin");
        var entryPath = Path.Combine(packageDir, "ContractPlugin.dll");
        TestAssemblyBuilder.Compile("ContractPlugin",
            "namespace Shared { public sealed class Impl : IPluginContract { public int Rank => 7; } }",
            entryPath, contractPath);
        // deps.json 声明 SharedPluginContract 为私有依赖，但因 Default 已加载，Load 必须回落共享。
        File.Copy(contractPath, Path.Combine(packageDir, "SharedPluginContract.dll"));
        TestAssemblyBuilder.WriteDepsJson(Path.Combine(packageDir, "ContractPlugin.deps.json"), "ContractPlugin",
            [("SharedPluginContract.dll", "1.0.0.0", "1.0.0")]);

        var tracker = new RetiredArtifactTracker();
        await using var plugin = await PluginAssembly.LoadAsync(entryPath, "dev.shared.plugin", tracker);

        var implType = plugin.Assembly.GetType("Shared.Impl")!;
        var pluginResolvedInterface = implType.GetInterfaces().Single(i => i.Name == "IPluginContract");

        // 插件侧解析到的接口与宿主 Default 实例同源：Load 对 Default 已加载名返回 null。
        Assert.Same(hostInterface.Assembly, pluginResolvedInterface.Assembly);
        Assert.Same(hostInterface, pluginResolvedInterface);
        Assert.DoesNotContain(plugin.LoadContext.Assemblies, a => a.GetName().Name == "SharedPluginContract");

        // 实例可经宿主契约类型交互，证明共享标识。
        var instance = Activator.CreateInstance(implType)!;
        Assert.True(hostInterface.IsInstanceOfType(instance));
        Assert.Equal(7, (int)hostInterface.GetProperty("Rank")!.GetValue(instance)!);
    }

    [Fact]
    public async Task Host_prefixed_contract_name_falls_back_to_default_not_reloaded()
    {
        // Load 第 1 分支：名字为 Cordis 或宿主显式注入的共享前缀时一律回落 Default 共享——
        // 即便包目录带着同名 DLL 且 deps.json 声明为私有依赖，也不得双份加载，也不误报冲突（#214 / #1080）。
        var contractDir = NewPackageDir("host-prefix-host");
        var contractPath = Path.Combine(contractDir, "AcmeHost.ProbeContract.dll");
        TestAssemblyBuilder.Compile("AcmeHost.ProbeContract",
            "namespace AcmeHost.Probe { public interface IProbe { int Rank { get; } } }", contractPath);

        // 契约先进 Default 上下文（模拟宿主已加载的 AcmeHost.* 契约程序集）。
        var hostContract = AssemblyLoadContext.Default.LoadFromAssemblyPath(contractPath);
        var hostInterface = hostContract.GetType("AcmeHost.Probe.IProbe")!;

        var packageDir = NewPackageDir("host-prefix-plugin");
        var entryPath = Path.Combine(packageDir, "ProbePlugin.dll");
        TestAssemblyBuilder.Compile("ProbePlugin",
            "namespace AcmeHost.Probe { public sealed class ProbeImpl : IProbe { public int Rank => 9; } }",
            entryPath, contractPath);
        // 包目录内带同名 DLL + deps.json 声明，注入的宿主前缀分支仍必须让位给 Default 且不计为私有冲突。
        File.Copy(contractPath, Path.Combine(packageDir, "AcmeHost.ProbeContract.dll"));
        TestAssemblyBuilder.WriteDepsJson(Path.Combine(packageDir, "ProbePlugin.deps.json"), "ProbePlugin",
            [("AcmeHost.ProbeContract.dll", "2.0.0.0", "2.0.0")]);

        var conflicts = new List<PluginDependencyConflict>();
        var tracker = new RetiredArtifactTracker();
        await using var plugin = await PluginAssembly.LoadAsync(
            entryPath, "dev.probe.plugin", tracker, conflicts.Add, hostSharedPrefixes: ["AcmeHost."]);

        var implType = plugin.Assembly.GetType("AcmeHost.Probe.ProbeImpl")!;
        var pluginResolvedInterface = implType.GetInterfaces().Single(i => i.Name == "IProbe");

        // 前缀名回落 Default：插件解析到的就是宿主实例，插件 ALC 内无第二份，且无依赖冲突上报。
        Assert.Empty(conflicts);
        Assert.Same(hostInterface.Assembly, pluginResolvedInterface.Assembly);
        Assert.Same(hostInterface, pluginResolvedInterface);
        Assert.DoesNotContain(
            plugin.LoadContext.Assemblies, a => a.GetName().Name == "AcmeHost.ProbeContract");

        var instance = Activator.CreateInstance(implType)!;
        Assert.True(hostInterface.IsInstanceOfType(instance));
    }

    [Fact]
    public async Task Uninjected_prefix_is_loaded_privately_while_cordis_remains_shared_by_default()
    {
        // Cordis.PluginLoading 不再硬编码特定产品层前缀：未注入前缀的自定义命名空间走包私有加载，
        // 而 Cordis / Cordis.* 始终作为框架前缀自动共享（#1080）。
        Assert.True(PluginLoadContext.IsHostSharedName("Cordis"));
        Assert.True(PluginLoadContext.IsHostSharedName("Cordis.PluginLoading"));
        Assert.False(PluginLoadContext.IsHostSharedName("Longe"));
        Assert.False(PluginLoadContext.IsHostSharedName("Longe.Core.Contracts"));
        Assert.True(PluginLoadContext.IsHostSharedName("Longe", ["Longe"]));
        Assert.True(PluginLoadContext.IsHostSharedName("Longe.Core.Contracts", ["Longe."]));
        Assert.False(PluginLoadContext.IsHostSharedName("Longed.Widget", ["Longe"]));
        Assert.False(PluginLoadContext.IsHostSharedName("Anything", ["", "   ", "."]));

        var packageDir = NewPackageDir("uninjected-prefix");
        var depPath = Path.Combine(packageDir, "VendorHost.PrivateDep.dll");
        var entryPath = Path.Combine(packageDir, "VendorEntry.dll");
        TestAssemblyBuilder.Compile("VendorHost.PrivateDep",
            "namespace VendorHost { public sealed class Helper { public string Tag => \"private\"; } }", depPath);
        TestAssemblyBuilder.Compile("VendorEntry",
            "namespace VendorHost { public sealed class Entry { public string Read() => new Helper().Tag; } }",
            entryPath, depPath);
        TestAssemblyBuilder.WriteDepsJson(Path.Combine(packageDir, "VendorEntry.deps.json"), "VendorEntry",
            [("VendorHost.PrivateDep.dll", "1.0.0.0", "1.0.0")]);

        var tracker = new RetiredArtifactTracker();
        await using var plugin = await PluginAssembly.LoadAsync(entryPath, "dev.vendor.plugin", tracker);

        var entryType = plugin.Assembly.GetType("VendorHost.Entry")!;
        var instance = Activator.CreateInstance(entryType)!;
        Assert.Equal("private", (string)entryType.GetMethod("Read")!.Invoke(instance, null)!);
        Assert.Contains(plugin.LoadContext.Assemblies, a => a.GetName().Name == "VendorHost.PrivateDep");
    }

    [Fact]
    public async Task Host_loaded_dependency_conflict_is_reported_and_not_double_loaded()
    {
        // 确保 YamlDotNet 已在 Default 上下文加载。
        _ = new YamlDotNet.Serialization.SerializerBuilder();
        var hostYaml = AssemblyLoadContext.Default.Assemblies.Single(a => a.GetName().Name == "YamlDotNet");

        var packageDir = NewPackageDir("conflict");
        var entryPath = Path.Combine(packageDir, "ConflictPlugin.dll");
        TestAssemblyBuilder.Compile("ConflictPlugin",
            "namespace Conflict { public sealed class Entry { } }", entryPath);
        // deps.json 声明一个与宿主同名但版本不同的 YamlDotNet。
        TestAssemblyBuilder.WriteDepsJson(Path.Combine(packageDir, "ConflictPlugin.deps.json"), "ConflictPlugin",
            [("YamlDotNet.dll", "1.2.3.4", "1.2.3")]);

        var conflicts = new List<PluginDependencyConflict>();
        var tracker = new RetiredArtifactTracker();
        await using var plugin = await PluginAssembly.LoadAsync(
            entryPath, "dev.conflict.plugin", tracker, conflicts.Add);

        var conflict = Assert.Single(conflicts);
        Assert.Equal("dev.conflict.plugin", conflict.PackageId);
        Assert.Equal("YamlDotNet", conflict.AssemblyName);
        Assert.False(string.IsNullOrEmpty(conflict.HostVersion));
        Assert.Equal("1.2.3.4", conflict.PackageVersion);

        // 无双份：插件 ALC 未加载自己的 YamlDotNet；宿主实例仍是权威。
        Assert.DoesNotContain(plugin.LoadContext.Assemblies, a => a.GetName().Name == "YamlDotNet");
        Assert.Same(hostYaml, AssemblyLoadContext.Default.Assemblies.Single(a => a.GetName().Name == "YamlDotNet"));
    }

    [Fact]
    public async Task Disposed_context_is_reclaimed_and_tracker_records_reclamation()
    {
        var tracker = new RetiredArtifactTracker();
        var (weak, generation) = await LoadDisposeAndWeakReferenceAsync(tracker);

        for (var i = 0; weak.IsAlive && i < 100; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(10);
        }

        Assert.False(weak.IsAlive);
        var record = tracker.Snapshot().Single(r => r.Generation == generation);
        Assert.Equal(RetiredArtifactState.Reclaimed, record.State);
        Assert.Equal("dev.reclaim.plugin", record.PackageId);
    }

    // 独立方法：不让测试帧局部变量钉住 plugin/assembly，卸载断言依赖于此。
    private async Task<(WeakReference LoadContext, long Generation)> LoadDisposeAndWeakReferenceAsync(
        RetiredArtifactTracker tracker)
    {
        var packageDir = NewPackageDir("reclaim");
        var entryPath = Path.Combine(packageDir, "ReclaimPlugin.dll");
        TestAssemblyBuilder.Compile("ReclaimPlugin",
            "namespace Reclaim { public sealed class Entry { } }", entryPath);
        TestAssemblyBuilder.WriteDepsJson(Path.Combine(packageDir, "ReclaimPlugin.deps.json"), "ReclaimPlugin", []);

        var plugin = await PluginAssembly.LoadAsync(entryPath, "dev.reclaim.plugin", tracker);
        var weak = new WeakReference(plugin.LoadContext);
        var generation = plugin.Generation;
        Assert.NotNull(plugin.Assembly.GetType("Reclaim.Entry"));
        await plugin.DisposeAsync();
        return (weak, generation);
    }

    // 故意泄漏的静态持有者，钉住插件类型 → context 无法回收，泄漏应被观测。
    private static Type? _leakedType;

    [Fact]
    public async Task Leaked_context_is_observed_not_silently_reclaimed()
    {
        var tracker = new RetiredArtifactTracker();
        var generation = await LoadDisposeAndLeakAsync(tracker);

        // 尝试回收；因静态字段钉住，应无法回收。
        for (var i = 0; i < 20; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(10);
        }

        var retained = tracker.CheckRetainedContexts(TimeSpan.Zero);
        var record = Assert.Single(retained, r => r.Generation == generation);
        Assert.Equal(RetiredArtifactState.ObservedAlive, record.State);
        Assert.True(record.IsRetained);

        _leakedType = null; // 清理泄漏，避免影响其它用例。
    }

    [Fact]
    public async Task Retained_artifact_grace_window_follows_the_injected_clock()
    {
        var retiredAt = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(retiredAt);
        var tracker = new RetiredArtifactTracker(timeProvider: time);
        var generation = await LoadDisposeAndLeakAsync(tracker);

        for (var i = 0; i < 20; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(10);
        }

        var grace = TimeSpan.FromMinutes(5);
        // 宽限期未满：采样仍报 SampleUnknown，保留告警也不得提前发出。
        var early = tracker.SampleCollectibility(grace);
        Assert.Equal(AlcCollectibilityStatus.SampleUnknown, Assert.Single(early).Status);
        Assert.Empty(tracker.CheckRetainedContexts(grace));

        // 恰好满宽限期：采样窗口已到可判定点（>= 宽限），但保留告警的阈值是严格小于，暂不发出。
        time.Advance(grace);
        var atBoundary = tracker.SampleCollectibility(grace);
        var atBoundarySnapshot = Assert.Single(atBoundary);
        Assert.Equal(AlcCollectibilityStatus.StillAlive, atBoundarySnapshot.Status);
        Assert.Equal(retiredAt, atBoundarySnapshot.RetiredAt);
        Assert.Empty(tracker.CheckRetainedContexts(grace));

        time.Advance(TimeSpan.FromSeconds(1));
        var past = tracker.SampleCollectibility(grace);
        Assert.Equal(AlcCollectibilityStatus.StillAlive, Assert.Single(past).Status);
        var warning = Assert.Single(tracker.CheckRetainedContexts(grace));
        Assert.Equal(generation, warning.Generation);
        Assert.Equal(retiredAt, warning.RetiredAt);
        Assert.Empty(tracker.CheckRetainedContexts(grace)); // 每条记录最多告警一次

        _leakedType = null; // 清理泄漏，避免影响其它用例。
    }

    private async Task<long> LoadDisposeAndLeakAsync(RetiredArtifactTracker tracker)
    {
        var packageDir = NewPackageDir("leak");
        var entryPath = Path.Combine(packageDir, "LeakPlugin.dll");
        TestAssemblyBuilder.Compile("LeakPlugin",
            "namespace Leak { public sealed class Entry { } }", entryPath);
        TestAssemblyBuilder.WriteDepsJson(Path.Combine(packageDir, "LeakPlugin.deps.json"), "LeakPlugin", []);

        var plugin = await PluginAssembly.LoadAsync(entryPath, "dev.leak.plugin", tracker);
        var generation = plugin.Generation;
        // 泄漏：静态字段持有插件类型，使 ALC 无法卸载。
        _leakedType = plugin.Assembly.GetType("Leak.Entry");
        await plugin.DisposeAsync();
        return generation;
    }

    [Fact]
    public async Task Corrupt_entry_bytes_unload_record_and_throw_with_no_residue()
    {
        var packageDir = NewPackageDir("corrupt");
        var entryPath = Path.Combine(packageDir, "CorruptPlugin.dll");
        await File.WriteAllBytesAsync(entryPath, [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07]);
        TestAssemblyBuilder.WriteDepsJson(Path.Combine(packageDir, "CorruptPlugin.deps.json"), "CorruptPlugin", []);

        var tracker = new RetiredArtifactTracker();
        var ex = await Assert.ThrowsAsync<PluginLoadException>(
            () => PluginAssembly.LoadAsync(entryPath, "dev.corrupt.plugin", tracker).AsTask());

        Assert.Contains("dev.corrupt.plugin", ex.Message);

        // 加载失败也已记账（Unload 请求 + 退休记录），generation=1 的记录存在。
        var record = tracker.Snapshot().Single();
        Assert.Equal("dev.corrupt.plugin", record.PackageId);
        Assert.True(record.UnloadRequested);
    }

    // ---- config 实例机制二分:哪一步钉住 collectible ALC ----

    private const string ConfigProbeSource = """
        using System;
        using System.ComponentModel.DataAnnotations;

        namespace Probes
        {
            public sealed class ProbeOptions
            {
                [Required(AllowEmptyStrings = false)] public string Name { get; set; } = "cfg";
            }

            public sealed class ProbePlugin : IDisposable
            {
                public ProbePlugin() { }
                public ProbePlugin(ProbeOptions options) { _ = options; }
                public void Dispose() { }
            }
        }
        """;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RunStepAsync(string dir, int step)
    {
        var entry = Path.Combine(dir, "probe.dll");
        TestAssemblyBuilder.Compile("ConfigProbe", ConfigProbeSource, entry);
        var tracker = new RetiredArtifactTracker();
        var loaded = await PluginAssembly.LoadAsync(entry, "dev.example.cfg", tracker);
        var weak = new WeakReference(loaded.LoadContext);
        var configType = loaded.Assembly.GetType("Probes.ProbeOptions")!;

        switch (step)
        {
            case 0: break; // 仅加载 + GetType
            case 1: _ = System.Activator.CreateInstance(configType); break;
            case 2: _ = configType.GetProperties(BindingFlags.Public | BindingFlags.Instance); break;
            case 3:
                foreach (var p in configType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    _ = Attribute.GetCustomAttributes(p, typeof(ValidationAttribute), inherit: true);
                }

                break;
            case 4:
                var instance4 = System.Activator.CreateInstance(configType)!;
                var ctx4 = new ValidationContext(instance4);
                foreach (var p in configType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    foreach (var a in Attribute.GetCustomAttributes(p, typeof(ValidationAttribute), inherit: true)
                                 .Cast<ValidationAttribute>())
                    {
                        _ = a.GetValidationResult(p.GetValue(instance4), ctx4);
                    }
                }

                break;
            case 5:
                // 模拟 CreatePluginInstance:单 config 参数构造函数 Invoke。
                var pluginType5 = loaded.Assembly.GetType("Probes.ProbePlugin")!;
                var instance5 = System.Activator.CreateInstance(configType)!;
                var ctor5 = pluginType5
                    .GetConstructors()
                    .First(c => c.GetParameters() is [{ } only] && only.ParameterType.IsAssignableFrom(configType));
                var plugin5 = (IDisposable)ctor5.Invoke([instance5]);
                plugin5.Dispose();
                break;
            case 6:
                // 模拟 catalog 工厂委托:Func<object?, object> 持有捕获 Type 的闭包并调用。
                var pluginType6 = loaded.Assembly.GetType("Probes.ProbePlugin")!;
                Func<object?, object> factory6 = config => System.Activator.CreateInstance(
                    pluginType6, config ?? System.Activator.CreateInstance(configType))!;
                var plugin6 = (IDisposable)factory6(null);
                plugin6.Dispose();
                break;
            case 7:
                // 模拟 loader 的 BindConfig:YamlDotNet 反序列化到 collectible config 类型。
                var yaml = "name: hello\n";
                var instance7 = new YamlDotNet.Serialization.DeserializerBuilder()
                    .WithCaseInsensitivePropertyMatching()
                    .Build()
                    .Deserialize(yaml, configType);
                _ = instance7;
                break;
            case 8:
                // 模拟扩展 IValidatableObject.Validate 内部调用宿主 Validator.TryValidateObject:
                // 宿主 DataAnnotations 的进程级缓存(TypeDescriptor/ValidationStore)按 Type 建档。
                var instance8 = System.Activator.CreateInstance(configType)!;
                _ = System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
                    instance8,
                    new ValidationContext(instance8),
                    new List<ValidationResult>(),
                    validateAllProperties: true);
                break;
        }

        await loaded.DisposeAsync();
        return weak;
    }

    private static async Task<bool> ReclaimAsync(WeakReference weak)
    {
        for (var i = 0; i < 60 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(10);
        }

        return !weak.IsAlive;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task Config_reflection_steps_do_not_pin_the_collectible_alc(int step)
    {
        var dir = NewPackageDir("cfg-bisect-" + step);
        var weak = await RunStepAsync(dir, step);
        var reclaimed = await ReclaimAsync(weak);
        Assert.True(reclaimed, $"step {step} pins the collectible ALC");
    }

    /// <summary>
    /// 文档化运行时陷阱:宿主 <c>Validator.TryValidateObject</c> 在 DataAnnotations 的进程级缓存
    /// (TypeDescriptor/ValidationStore)按 Type 建档,对 collectible 类型建档即以强句柄钉住其 ALC。
    /// 这正是 v0.15 E2E 排查到的 guardrails ALC 不回收根因:扩展 config 的
    /// <c>IValidatableObject.Validate</c> 内部回调了宿主 Validator。两个断言语义:
    /// (a) 陷阱存在(钉住)——若未来运行时修复了该缓存,本测试会失败提醒我们放宽扩展侧规避;
    /// (b) 扩展作者必须避免在 collectible 代码里对包内类型调用 Validator/TypeDescriptor
    /// (见 plugin-porting 文档「可收集程序集陷阱」)。
    /// </summary>
    [Fact]
    public async Task Host_validator_process_cache_pins_collectible_alcs_documented_trap()
    {
        var dir = NewPackageDir("validator-trap");
        var weak = await RunStepAsync(dir, 8);
        var reclaimed = await ReclaimAsync(weak);
        Assert.False(reclaimed, "expected the host Validator's process-wide cache to pin the collectible ALC; " +
            "if this now reclaims, the runtime fixed the caching and the extension-side workaround " +
            "(GuardrailsOptions.ValidateMember) plus the author-guide caveat can be revisited");
    }
}
