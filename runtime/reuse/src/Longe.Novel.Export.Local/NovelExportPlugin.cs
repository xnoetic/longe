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
    /// <summary>导出产物根目录（owner-only）；null = <c>${LONGE_HOME:-~/.longe}/novel-exports</c>。</summary>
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
        if (!string.IsNullOrEmpty(configured))
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured));
        }

        // 复用批次：不读旧 Boot 的 ProfileContext/BootPaths；接入新宿主时由宿主经 configured 传入根目录。
        // headless 无宿主事实时才按文档 env 缺省。
        var fallback = Environment.GetEnvironmentVariable("LONGE_HOME")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".longe");
        return Path.GetFullPath(Path.Combine(fallback, "novel-exports"));
    }
}
