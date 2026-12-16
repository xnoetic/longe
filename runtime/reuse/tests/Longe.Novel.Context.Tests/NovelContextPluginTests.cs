using CordisContext = Cordis.Context;
using Longe.DurableTasks;
using Longe.Novel.Core;
using Longe.Novel.Context;
using LongePlugins.NovelContext;
using LongePlugins.NovelCore;

namespace Longe.Novel.Context.Tests;

/// <summary>
/// 插件生命周期：依赖齐备才提供、缺模型不伪成功、卸载可 drain、重挂可恢复。
/// </summary>
public sealed class NovelContextPluginTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "novel-context-plugin-" + Guid.NewGuid().ToString("N"));
    private readonly CordisContext _context = new();
    private readonly FakeDurableTasks _tasks = new();
    private readonly FakeDurableTaskRegistry _registry = new();
    private readonly NovelScope _scope = new(NovelScopeDefaults.LocalOwnerId, "longe.novel/test");
    private readonly NovelActor _author = new(NovelActorKind.Human, NovelScopeDefaults.LocalOwnerId);

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try
        {
            await _context.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch
        {
            // best-effort
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<string> SeedBookAsync()
    {
        var store = _context.Require<INovelStore>();
        var book = await store.CreateBookAsync(
            new NovelCreateBookRequest(
                "open-1",
                "插件书",
                InitialDocuments:
                [
                    new NovelInitialDocument(
                        "ch1",
                        NovelDocumentKind.Manuscript,
                        "第一章",
                        [new NovelBlock("c1", "第一章正文", NovelBlockOwnership.Author)]),
                ]),
            _scope,
            _author);
        return book.BookId;
    }

    [Fact]
    public async Task Plugin_ProvidesServicesAndWithdrawsThemOnUnload_ThenRemountWorks()
    {
        var core = _context.Plugin(new NovelCorePlugin(), new NovelCoreOptions { Root = _root });
        await core.AwaitSettledAsync();
        _context.Provide<IDurableTasks>(_tasks);
        _context.Provide<IDurableTaskRegistry>(_registry);
        var bookId = await SeedBookAsync();

        var handle = _context.Plugin(new NovelContextPlugin(new NovelContextOptions()));
        await handle.AwaitSettledAsync();

        // 定义已登记、服务已提供。
        Assert.Contains((NovelProjectionDefinition.KindName, 1), _registry.Definitions.Keys);
        var compiler = _context.Get<INovelContextService>();
        Assert.NotNull(compiler);
        var projection = _context.Get<IBiographyProjectionService>();
        Assert.NotNull(projection);

        // 没挂 ILlmClient：派生显式不可用，且不创建 durable 任务。
        var trigger = await projection!.RequestAsync(
            new NovelProjectionRequest(bookId, "main", "req-1", ["ch1"]),
            _scope,
            new NovelActor(NovelActorKind.Task, "task:novel-projection"));
        Assert.False(trigger.Accepted);
        Assert.Equal(NovelErrorCodes.Unavailable, trigger.Failure!.Code);
        Assert.Empty(_tasks.Creates);

        // 上下文编译本身不需要模型，照常可用（缺索引则显式降级）。
        var snapshot = await _context.Require<INovelStore>().GetSnapshotAsync(bookId, "main", _scope, _author);
        var pack = await compiler!.CompileAsync(
            new NovelContextRequest(snapshot!, NovelContextPurpose.Review, TokenBudget: 4000),
            _scope,
            _author);
        Assert.Equal(NovelContextStatus.Degraded, pack.Status);

        // 卸载：服务与定义一并撤销（注册即回收）。
        await handle.DisposeAsync();
        Assert.Null(_context.Get<INovelContextService>());
        Assert.Null(_context.Get<IBiographyProjectionService>());
        Assert.DoesNotContain((NovelProjectionDefinition.KindName, 1), _registry.Definitions.Keys);

        // 重挂可恢复。
        var remount = _context.Plugin(new NovelContextPlugin(new NovelContextOptions()));
        await remount.AwaitSettledAsync();
        Assert.NotNull(_context.Get<INovelContextService>());
        Assert.Contains((NovelProjectionDefinition.KindName, 1), _registry.Definitions.Keys);
    }

    [Fact]
    public async Task Plugin_WithoutRequiredDependency_DoesNotFakeSuccess()
    {
        // 没有 INovelStore / IDurableTasks：插件不会进入 active（不会提供任何服务）。
        var handle = _context.Plugin(new NovelContextPlugin(new NovelContextOptions()));
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(_context.Get<INovelContextService>());
        Assert.Null(_context.Get<IBiographyProjectionService>());
        Assert.Empty(_registry.Definitions);
    }
}
