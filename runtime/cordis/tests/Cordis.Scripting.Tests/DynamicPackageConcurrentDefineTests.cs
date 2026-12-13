using System.Collections.Concurrent;
using Cordis;
using Cordis.Scripting;

namespace Cordis.Scripting.Tests;

/// <summary>
/// #1080：<see cref="DynamicPackageRegistry.Define"/> 锁外编译 + 锁内复核提交的三阶段并发契约测试。
/// </summary>
public class DynamicPackageConcurrentDefineTests
{
    private static string ProbeSource(string className, int value) => $$"""
        using Cordis.Scripting.Tests;

        public sealed class {{className}} : Cordis.Plugin
        {
            protected override void Apply(Cordis.Context context)
                => context.Provide<IProbeValue>(new Val({{value}}));

            private sealed class Val(int value) : IProbeValue
            {
                public int Value => value;
            }
        }
        """;

    [Fact]
    public async Task ConcurrentDefine_SameOwner_AllocatesContiguousUniqueVersions_AndRetiresValidationArtifacts()
    {
        await using var ctx = new Context();
        await using var registry = new DynamicPackageRegistry((_, script) => ValueTask.FromResult(ctx.Plugin(script.CreatePlugin())));

        const int concurrency = 6;
        using var startGate = new ManualResetEventSlim(false);
        using var ready = new CountdownEvent(concurrency);

        var sources = Enumerable.Range(1, concurrency)
            .Select(index => ProbeSource($"ConcurrentPlugin_{index}", index * 10))
            .ToArray();

        var defineTasks = sources
            .Select(source => Task.Run(() =>
            {
                ready.Signal();
                startGate.Wait();
                return (Version: registry.Define("pkg.concurrent", source, "owner-1", "agent-1"), Source: source);
            }))
            .ToArray();

        ready.Wait();
        startGate.Set();

        var outcomes = await Task.WhenAll(defineTasks);
        var allocatedVersions = outcomes.Select(item => item.Version).OrderBy(v => v).ToArray();

        Assert.Equal([1, 2, 3, 4, 5, 6], allocatedVersions);

        // 每个分配的版本号对应的不可变源码记录与调用方提交的源码一一对应。
        foreach (var (version, expectedSource) in outcomes)
        {
            var recorded = registry.GetVersion("pkg.concurrent", version);
            Assert.NotNull(recorded);
            Assert.Equal(version, recorded.Version);
            Assert.Equal(expectedSource, recorded.ServerSource);
        }

        var metadata = Assert.Single(registry.Metadata());
        Assert.Equal("pkg.concurrent", metadata.PluginId);
        Assert.Equal("owner-1", metadata.OwnerKey);
        Assert.Equal("agent-1", metadata.AgentId);
        Assert.Equal([1, 2, 3, 4, 5, 6], metadata.Versions);
        Assert.Equal(6, metadata.NextVersion);

        var snapshot = Assert.Single(registry.List());
        Assert.Equal("pkg.concurrent", snapshot.PluginId);
        Assert.Equal(DynamicPackagePhase.Defined, snapshot.Phase);
        Assert.NotNull(snapshot.Next);
        Assert.Equal(6, snapshot.Next.Version);

        // 所有锁外验证编译的临时 ALC 均已同步请求卸载并登记到 RetiredAssemblies。
        Assert.Equal(
            concurrency,
            registry.RetiredAssemblies.Count(artifact => artifact.PackageId == "pkg.concurrent"));
    }

    [Fact]
    public async Task ConcurrentFirstDefine_DistinctOwners_SingleWinnerLocksOwnership_LoserThrowsUnauthorized()
    {
        await using var ctx = new Context();
        await using var registry = new DynamicPackageRegistry((_, script) => ValueTask.FromResult(ctx.Plugin(script.CreatePlugin())));

        using var startGate = new ManualResetEventSlim(false);
        using var ready = new CountdownEvent(2);

        var owners = new[] { "owner-alpha", "owner-beta" };
        var tasks = owners
            .Select((owner, idx) => Task.Run(() =>
            {
                ready.Signal();
                startGate.Wait();
                try
                {
                    var version = registry.Define("pkg.owner-race", ProbeSource($"OwnerRace_{idx}", idx + 1), owner);
                    return (Owner: owner, Version: (int?)version, Error: (Exception?)null);
                }
                catch (Exception ex)
                {
                    return (Owner: owner, Version: (int?)null, Error: ex);
                }
            }))
            .ToArray();

        ready.Wait();
        startGate.Set();

        var results = await Task.WhenAll(tasks);

        var winner = Assert.Single(results, r => r.Version is not null);
        var loser = Assert.Single(results, r => r.Error is not null);

        Assert.Equal(1, winner.Version);
        Assert.IsType<UnauthorizedAccessException>(loser.Error);

        var metadata = Assert.Single(registry.Metadata());
        Assert.Equal(winner.Owner, metadata.OwnerKey);
        Assert.Equal([1], metadata.Versions);
        Assert.Null(registry.GetVersion("pkg.owner-race", 2));

        // 胜出 owner 后续可继续追加 v2，败北 owner 在 Phase 1 预检即被拒绝。
        Assert.Equal(2, registry.Define("pkg.owner-race", ProbeSource("OwnerWinnerV2", 99), winner.Owner));
        Assert.Throws<UnauthorizedAccessException>(
            () => registry.Define("pkg.owner-race", ProbeSource("OwnerLoserRetry", 100), loser.Owner));
    }

    [Fact]
    public async Task ConcurrentReaders_ObserveMonotonicDenseSnapshotsDuringConcurrentDefines()
    {
        await using var ctx = new Context();
        await using var registry = new DynamicPackageRegistry((_, script) => ValueTask.FromResult(ctx.Plugin(script.CreatePlugin())));

        var writersDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readerErrors = new ConcurrentQueue<Exception>();

        var readerTask = Task.Run(() =>
        {
            while (!writersDone.Task.IsCompleted)
            {
                try
                {
                    var states = registry.List();
                    foreach (var state in states)
                    {
                        if (state.Next is { } next)
                        {
                            Assert.True(next.Version >= 1);
                        }
                    }

                    var metadataList = registry.Metadata();
                    foreach (var meta in metadataList)
                    {
                        Assert.Equal(Enumerable.Range(1, meta.Versions.Count), meta.Versions);
                    }
                }
                catch (Exception ex)
                {
                    readerErrors.Enqueue(ex);
                    break;
                }
            }
        });

        try
        {
            var writerTasks = Enumerable.Range(1, 4)
                .Select(i => Task.Run(() =>
                    registry.Define("pkg.read-while-define", ProbeSource($"ReadRace_{i}", i), "owner-read")))
                .ToArray();
            var versions = await Task.WhenAll(writerTasks);
            Assert.Equal([1, 2, 3, 4], versions.OrderBy(v => v).ToArray());
        }
        finally
        {
            writersDone.TrySetResult();
        }

        await readerTask;
        Assert.Empty(readerErrors);
    }

    [Fact]
    public async Task Define_AfterDispose_FailsFastInPhase1WithoutCompiling()
    {
        await using var ctx = new Context();
        var registry = new DynamicPackageRegistry((_, script) => ValueTask.FromResult(ctx.Plugin(script.CreatePlugin())));
        await registry.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(
            () => registry.Define("pkg.disposed", ProbeSource("NeverCompiled", 1), "owner-1"));
        Assert.Empty(registry.RetiredAssemblies);
    }
}
