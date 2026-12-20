namespace Longe.Fs.Local;

/// <summary>
/// 单目标失效监视（上游 <c>fs.watch</c> 同构）：统一监视**父目录**非递归来跟踪目标
/// entry 自身的生死；目录目标再额外挂一个绑目标 inode 的 watcher 收取直接子项事件
/// （FileSystemWatcher 绑的是 inode——Linux inotify wd——只绑自身会在目录删除+重建后
/// 对新 inode 静默死绑；父目录事件在目标重建时按名重建内层 watcher）。
/// 任何事件——含 <see cref="FileSystemWatcher.Error"/> 的缓冲溢出与被监视目录删除——
/// 都折成一次 <c>changed(null)</c> 失效，watcher 不判断事实，由调用方 re-stat 决定帧形状。
/// </summary>
/// <remarks>
/// 建立失败（监视目录不存在、平台不支持）在 <see cref="Open"/> 直接抛出，face 折叠为
/// <c>workspace-file/watch-unsupported</c>；Dispose 后事件止住，已派发未回调的事件被
/// <c>_disposed</c> 门拦下不再回调订阅方。
/// </remarks>
internal sealed class LocalFileSystemTargetWatch : IAsyncDisposable
{
    private readonly Action<Exception?> _changed;
    private readonly string _targetKey;
    private readonly bool _dirTarget;
    private readonly object _gate = new();
    private FileSystemWatcher? _parentWatcher;
    private FileSystemWatcher? _dirWatcher;
    private volatile bool _disposed;

    private LocalFileSystemTargetWatch(string targetKey, bool dirTarget, Action<Exception?> changed)
    {
        _targetKey = targetKey;
        _dirTarget = dirTarget;
        _changed = changed;
    }

    /// <summary>底层 watcher 是否仍在派发事件（测试断言"关闭 generation 后 watcher 被释放"）。</summary>
    internal bool Enabled
        => (_parentWatcher ?? _dirWatcher)?.EnableRaisingEvents ?? false;

    /// <summary>
    /// 为 <paramref name="targetKey"/>（canonical 路径）建监视：父目录 watcher 跟踪目标
    /// entry 的创建/删除/改名；目录目标再挂子项 watcher 绑目标 inode 收直子事件。
    /// 无父目录的根目标只挂子项 watcher（根目录不可删，没有换绑面）。
    /// </summary>
    internal static LocalFileSystemTargetWatch Open(string targetKey, Action<Exception?> changed)
    {
        var isDir = Directory.Exists(targetKey);
        var parent = Path.GetDirectoryName(targetKey);
        if (!isDir && parent is null)
        {
            throw new FsException(FsErrorCodes.NotFound, $"watch target has no parent directory: {targetKey}");
        }

        var watch = new LocalFileSystemTargetWatch(targetKey, isDir, changed);
        if (isDir)
        {
            watch._dirWatcher = watch.OpenDirWatcher();
        }

        if (parent is not null)
        {
            // 父目录 watcher 不做名字 Filter（改名离开目标时事件名是新名，
            // 源头 Filter 会吞掉旧名一侧），统一交给 TouchesSelf 路径过滤。
            var parentWatcher = new FileSystemWatcher(parent)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName
                    | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite
                    | NotifyFilters.Size,
            };
            watch._parentWatcher = parentWatcher;
            parentWatcher.Created += watch.OnParentEvent;
            parentWatcher.Changed += watch.OnParentEvent;
            parentWatcher.Deleted += watch.OnParentEvent;
            parentWatcher.Renamed += watch.OnParentEvent;
            parentWatcher.Error += watch.OnErrorEvent;
            parentWatcher.EnableRaisingEvents = true;
        }

        return watch;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        FileSystemWatcher? parent;
        FileSystemWatcher? dir;
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            parent = _parentWatcher;
            dir = _dirWatcher;
            _parentWatcher = null;
            _dirWatcher = null;
        }

        if (parent is not null)
        {
            parent.EnableRaisingEvents = false;
            parent.Dispose();
        }

        if (dir is not null)
        {
            dir.EnableRaisingEvents = false;
            dir.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private FileSystemWatcher OpenDirWatcher()
    {
        var watcher = new FileSystemWatcher(_targetKey)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName
                | NotifyFilters.DirectoryName
                | NotifyFilters.LastWrite
                | NotifyFilters.Size,
        };
        watcher.Created += OnDirEvent;
        watcher.Changed += OnDirEvent;
        watcher.Deleted += OnDirEvent;
        watcher.Renamed += OnDirEvent;
        watcher.Error += OnErrorEvent;
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    // 父目录事件：文件目标只放行目标路径本身（及改名离开的旧路径）；目录目标在
    // 同一条放行条件上再维护子项 watcher——目标 entry 删除/移出即拆，重建即在。
    private void OnParentEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed || !TouchesSelf(e))
        {
            return;
        }

        if (_dirTarget)
        {
            var gone = e.ChangeType == WatcherChangeTypes.Deleted
                || (e is RenamedEventArgs && !IsSelfPath(e.FullPath));
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                if (gone)
                {
                    _dirWatcher?.Dispose();
                    _dirWatcher = null;
                }
                else if (_dirWatcher is null && Directory.Exists(_targetKey))
                {
                    _dirWatcher = OpenDirWatcher();
                }
            }
        }

        _changed(null);
    }

    /// <summary>事件是否触及目标 entry 本身（新路径或改名旧路径为 <see cref="_targetKey"/>）。</summary>
    private bool TouchesSelf(FileSystemEventArgs e)
        => e.FullPath is { } full && IsSelfPath(full)
            || e is RenamedEventArgs renamed && renamed.OldFullPath is { } old && IsSelfPath(old);

    private bool IsSelfPath(string path)
        => string.Equals(
            Path.TrimEndingDirectorySeparator(path),
            Path.TrimEndingDirectorySeparator(_targetKey),
            StringComparison.Ordinal);

    // 目标目录内的事件：FSEvents 聚合有两类失真要区分——孙项变更（watched/nested/x
    // 折叠上报，目录目标按语义不该报）与被监视目录自身的事件（直接子项增删可能合并
    // 成 watched 本身一条——此时丢事件就是漏报）。只放行「路径本身是目标根或目标的
    // 直接子项」；改名离开目标的旧路径一侧触及目标同样放行（内容减少也是失效）。
    private void OnDirEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.FullPath is { } full && !ReachesTarget(full)
            && (e is not RenamedEventArgs renamed
                || renamed.OldFullPath is not { } old
                || !ReachesTarget(old)))
        {
            return;
        }

        _changed(null);
    }

    /// <summary>路径是否是监视根本身或其直接子项（Ordinal 段比较）。</summary>
    private bool ReachesTarget(string path)
    {
        var trimmedRoot = Path.TrimEndingDirectorySeparator(_targetKey);
        var trimmedFull = Path.TrimEndingDirectorySeparator(path);
        var parent = Path.GetDirectoryName(trimmedFull);
        var isSelf = string.Equals(trimmedFull, trimmedRoot, StringComparison.Ordinal);
        var isDirectChild = parent is not null
            && string.Equals(Path.TrimEndingDirectorySeparator(parent), trimmedRoot, StringComparison.Ordinal);
        return isSelf || isDirectChild;
    }

    // 溢出/被监视目录删除都是"可能丢了事件"——失效一次让调用方 re-stat 兜底，
    // 不把底层错误当业务失败上报。
    private void OnErrorEvent(object sender, ErrorEventArgs e)
    {
        if (!_disposed)
        {
            _changed(null);
        }
    }
}
