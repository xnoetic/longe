using Cordis;
using Longe.LocalStorage;
using Longe.Novel.Core;
using Longe.Novel.Export;

namespace Longe.Novel.Export.Local;

/// <summary>
/// novel-export 装配插件配置（可被组合 YAML/patch 覆盖）。
/// </summary>
public sealed class NovelExportOptions
{
    /// <summary>导出产物根目录（owner-only）；必须由宿主显式配置为绝对路径，没有缺省。空白或相对路径拒绝启动。</summary>
    public string? Root { get; init; }
}

/// <summary>
/// novel-export 插件：提供完本验收快照与成书导出（TXT/Markdown 原子发布 + 可验证下载 seam）。
/// 必需依赖 = core <see cref="INovelStore"/>；scope 回收时服务随之撤销。
/// </summary>
public class NovelExportPlugin : IPlugin, IConfigurablePlugin
{
    private NovelExportOptions _options = new();

    /// <inheritdoc />
    public IReadOnlyList<Type> Inject { get; } = [typeof(INovelStore)];

    /// <summary>当前配置（测试/诊断用）。</summary>
    public NovelExportOptions Options => _options;

    /// <inheritdoc />
    public void AcceptConfig(object? config)
    {
        if (config is null)
        {
            return;
        }

        if (config is NovelExportOptions options)
        {
            _options = options;
            return;
        }

        throw new ArgumentException(
            $"unexpected novel-export config type {config.GetType().FullName}", nameof(config));
    }

    /// <inheritdoc />
    public ValueTask ApplyAsync(Cordis.Context context)
    {
        var store = context.Require<INovelStore>();
        var root = ResolveRoot(context, _options.Root);
        // 导出根是私有产物目录：直接由 LocalStorage 以 0700 创建（敏感目录的创建 syscall
        // 本身要求 0700），不要先按 umask 建目录再收紧。
        OwnerOnlyPath.EnsureDirectory(root);
        var service = new NovelExportService(store, root);

        var completionRegistration = context.Provide<INovelCompletionService>(service);
        context.Effect(() => completionRegistration.DisposeAsync());
        var exportRegistration = context.Provide<INovelExportService>(service);
        context.Effect(() => exportRegistration.DisposeAsync());
        return ValueTask.CompletedTask;
    }

    private static string ResolveRoot(Cordis.Context context, string? configured)
    {
        // 复用批次：不读旧 Boot 的 ProfileContext/BootPaths，也不回退到 LONGE_HOME 或 ~/.longe。
        // 旧注释已指出只读进程 env 会把导出根写进用户全局目录、破坏隔离；接入新宿主前一律由宿主显式传入根目录。
        // #122：只收绝对路径，环境变量不展开；空白和相对路径会跟着进程的当前工作目录走，一律拒绝。
        if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured))
        {
            throw new InvalidOperationException(
                "novel-export requires an explicit absolute root directory (NovelExportOptions.Root) from the host.");
        }

        return Path.GetFullPath(configured);
    }
}
