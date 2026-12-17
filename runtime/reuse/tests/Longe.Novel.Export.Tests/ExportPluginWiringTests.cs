using Cordis;
using Longe.Novel.Core;
using Longe.Novel.Export;
using Longe.Novel.Export.Local;
using Longe.Novel.Production;
using LongePlugins.NovelCore;
using LongePlugins.NovelExport;

namespace Longe.Novel.Export.Tests;

/// <summary>
/// novel-export 扩展包的装配验收：真实 Cordis 插件树（core + export 两个包）里
/// 两个服务被提供、指向同一个 provider，且卸载后服务随之撤销。
/// </summary>
public sealed class ExportPluginWiringTests
{
    [Fact]
    public async Task ExtensionEntry_ProvidesCompletionAndExport_AndUnloadsCleanly()
    {
        var home = Path.Combine(
            Path.GetTempPath(), "longe-novel-export-plugin", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        var context = new Cordis.Context();
        try
        {
            var core = context.Plugin(
                new NovelCorePlugin(), new NovelCoreOptions { Root = Path.Combine(home, "novels") });
            await core.Completion;

            var plugin = new NovelExportEntry();
            plugin.AcceptConfig(new NovelExportOptions { Root = Path.Combine(home, "exports") });
            var handle = context.Plugin(plugin);
            await handle.Completion;

            var completion = context.Require<INovelCompletionService>();
            var export = context.Require<INovelExportService>();
            Assert.Same(completion, export);

            // 通过插件提供的服务真的能建快照导出（不是只有类型注册成功）。
            var scope = new NovelScope(NovelScopeDefaults.LocalOwnerId, "longe.novel/export-plugin-tests");
            var caller = new NovelCaller(scope, new NovelActor(NovelActorKind.Human, scope.OwnerId));
            var store = context.Require<INovelStore>();
            var book = await store.CreateBookAsync(
                new NovelCreateBookRequest("open-1", "插件装配验收"), scope, caller.Actor);
            var snapshot = await store.GetSnapshotAsync(book.BookId, "main", scope, caller.Actor);
            var commit = await store.CommitAsync(
                new NovelCommitRequest(
                    "seed",
                    new NovelReadSet([]),
                    new NovelWriteScope(
                        book.BookId, "main", ["chapter-0001"],
                        [NovelWriteOperation.CreateDocument, NovelWriteOperation.ChangeStructure]),
                    [
                        new NovelChange(
                            NovelChangeKind.CreateDocument,
                            DocumentId: "chapter-0001",
                            DocumentKind: NovelDocumentKind.Manuscript,
                            Title: "第一章",
                            ExpectedRevision: 0,
                            InitialBlocks: [new NovelBlock("body", "第一章正文。")]),
                        new NovelChange(
                            NovelChangeKind.EditStructure,
                            Structure: new NovelStructureEdit(
                                "chapter-node-0001", NovelStructureEditKind.Upsert,
                                NovelStructureNodeKind.Chapter, ParentId: null,
                                OrderKey: "000001", Title: "第一章", DocumentId: "chapter-0001")),
                    ],
                    BaseSnapshot: snapshot),
                scope, caller.Actor);
            Assert.Equal(NovelCommitStatus.Committed, commit.Status);

            var frozen = await completion.CreateSnapshotAsync(
                "completion-plugin", caller, book.BookId, "main", []);
            var receipt = await export.ExportAsync(
                caller,
                new ExportRequest(
                    "export-plugin", book.BookId, "main", frozen.SnapshotId, ExportFormat.Txt,
                    new ExportOptions(AllowWorkingDraft: true)));
            Assert.Equal(frozen.SnapshotId, receipt.SnapshotId);
            Assert.EndsWith(".txt", receipt.FileRef, StringComparison.Ordinal);

            // 导出根是私有目录：POSIX 上必须是 0700（与产物 0600 一致）。
            if (!OperatingSystem.IsWindows())
            {
                var rootMode = File.GetUnixFileMode(Path.Combine(home, "exports"));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, rootMode);
            }

            // 卸载 export 插件：服务必须撤销，不能留着指向已销毁 scope 的注册。
            await handle.DisposeAsync();
            Assert.ThrowsAny<Exception>(() => context.Require<INovelExportService>());
            // core 仍在：卸载一个能力不影响另一个。
            Assert.NotNull(context.Require<INovelStore>());
        }
        finally
        {
            await context.DisposeAsync();
            try
            {
                Directory.Delete(home, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
