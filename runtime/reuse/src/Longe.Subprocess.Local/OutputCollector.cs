using Longe.Subprocess;

namespace Longe.Subprocess.Local;

/// <summary>Bounded in-memory tail with optional full-stream spill.</summary>
internal sealed class OutputCollector : ISubprocessOutputReader, IDisposable
{
    private readonly object _gate = new();
    private readonly List<byte[]> _chunks = [];
    private readonly int _maxBytes;
    private readonly int? _spillMaxBytes;
    private readonly string _label;
    private readonly string? _spillDirectory;
    private readonly Action<Exception, string> _onFailure;
    private readonly Func<string, Stream>? _openSpill;
    private int _bytes;
    private long _total;
    private Stream? _spill;
    private string? _spillPath;
    private bool _spillDisabled;

    /// <param name="spillDirectory">调用方提供的 spill 目录（上游 <c>SpillOptions.dir</c>）；缺省走 <see cref="EnsureSpillDirectory"/>。</param>
    /// <param name="onFailure">spill open/append 失败时的一次性报告通道（上游 <c>SpillOptions.onFailure</c>）；缺省回落 stderr。</param>
    /// <param name="openSpill">测试注入点：替代默认 <see cref="FileStream"/> 打开，复现 open/append 失败。</param>
    public OutputCollector(
        int maxBytes,
        int? spillMaxBytes,
        string label,
        string? spillDirectory = null,
        Action<Exception, string>? onFailure = null,
        Func<string, Stream>? openSpill = null)
    {
        _maxBytes = maxBytes;
        _spillMaxBytes = spillMaxBytes;
        _label = label;
        _spillDisabled = spillMaxBytes is null;
        _spillDirectory = spillDirectory;
        _onFailure = onFailure ?? ReportSpillFailureToStderr;
        _openSpill = openSpill;
    }

    public void Push(ReadOnlySpan<byte> chunk)
    {
        lock (_gate)
        {
            _total += chunk.Length;
            var overflows = _bytes + chunk.Length > _maxBytes;
            if (!_spillDisabled && (overflows || _spill is not null))
            {
                Spill(chunk);
            }

            var copy = chunk.ToArray();
            _chunks.Add(copy);
            _bytes += copy.Length;
            while (_bytes > _maxBytes)
            {
                var head = _chunks[0];
                var excess = _bytes - _maxBytes;
                if (head.Length <= excess)
                {
                    _chunks.RemoveAt(0);
                    _bytes -= head.Length;
                }
                else
                {
                    var kept = new byte[head.Length - excess];
                    Buffer.BlockCopy(head, excess, kept, 0, kept.Length);
                    _chunks[0] = kept;
                    _bytes -= excess;
                }
            }

            if (_total > _bytes)
            {
                TrimLeadingContinuationBytes();
            }
        }
    }

    public SubprocessOutputRead ReadFrom(long fromByte)
    {
        lock (_gate)
        {
            if (fromByte >= _total)
            {
                return new(string.Empty, _total, lossy: false, _spillPath);
            }

            var windowStart = _total - _bytes;
            var buffer = Concat();
            var lossy = fromByte < windowStart;
            var span = lossy
                ? buffer.AsSpan()
                : buffer.AsSpan((int)Math.Max(0, fromByte - windowStart));
            var complete = TrimTrailingPartialUtf8(span);
            var heldBack = span.Length - complete.Length;
            return new(System.Text.Encoding.UTF8.GetString(complete), _total - heldBack, lossy, _spillPath);
        }
    }

    private void TrimLeadingContinuationBytes()
    {
        var trimmed = 0;
        while (trimmed < 3 && _chunks.Count > 0)
        {
            var head = _chunks[0];
            var i = 0;
            while (i < head.Length && trimmed < 3 && (head[i] & 0xC0) == 0x80)
            {
                i++;
                trimmed++;
            }

            if (i == 0)
            {
                break;
            }

            _bytes -= i;
            if (i == head.Length)
            {
                _chunks.RemoveAt(0);
            }
            else
            {
                var kept = new byte[head.Length - i];
                Buffer.BlockCopy(head, i, kept, 0, kept.Length);
                _chunks[0] = kept;
                break;
            }
        }
    }

    private static ReadOnlySpan<byte> TrimTrailingPartialUtf8(ReadOnlySpan<byte> bytes)
    {
        var i = bytes.Length - 1;
        while (i >= 0 && (bytes[i] & 0xC0) == 0x80 && bytes.Length - i <= 3)
        {
            i--;
        }

        if (i < 0)
        {
            return bytes;
        }

        var lead = bytes[i];
        var expected = lead < 0x80 ? 1 : lead < 0xE0 ? 2 : lead < 0xF0 ? 3 : lead < 0xF8 ? 4 : 0;
        if (expected == 0)
        {
            return bytes;
        }

        return bytes.Length - i < expected ? bytes[..i] : bytes;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _spill?.Dispose();
            _spill = null;
        }
    }

    /// <summary>
    /// 无日志依赖时的回落报告通道（上游 <c>reportSpillFailureToStderr</c>）。
    /// </summary>
    internal static void ReportSpillFailureToStderr(Exception error, string label)
    {
        try
        {
            Console.Error.Write(
                $"longe-subprocess-local: {label} spill failed; only the in-memory tail is retained: {error}\n");
        }
        catch
        {
            // stderr 不可写时无更低级通道——spill 失败本身不阻断收集。
        }
    }

    /// <summary>
    /// 保护 <see cref="s_spillDirectory"/> 初始化的同步锁。确属进程级 static：确保进程内多线程并发创建 OutputCollector 时只物化一个私有临时溢出目录。
    /// </summary>
    private static readonly object s_dirGate = new();

    /// <summary>
    /// 当前进程专属的溢出目录路径。确属进程级 static 单例说明：
    /// 溢出日志生命周期跨越当前进程内的多个子进程执行；两个平台统一用
    /// <see cref="Directory.CreateTempSubdirectory(string)"/> 生成不可预测随机前缀目录（POSIX 另以
    /// <see cref="File.SetUnixFileMode"/> 严格限定为 0700 仅当前用户 rwx），避免共享固定目录被同机其他用户预建抢占或窥探——
    /// 上游明确拒绝「重建已知名字」（#4919），目录被临时清理器删除时以新随机名重建；
    /// 内部文件以 <see cref="FileMode.CreateNew"/> 结合 0600（仅当前用户 rw）且无符号链接跟随创建，因此作为进程级单例目录是安全且最优的。
    /// </summary>
    private static string? s_spillDirectory;

    /// <summary>
    /// 获取或创建当前进程专用的子进程输出溢出目录。
    /// 以随机名称创建子目录（POSIX 另赋予 0700 权限，仅 owner 可读写执行），
    /// 文件写入时采用 FileMode.CreateNew 与 0600 权限，防止跨用户提权与符号链接劫持。
    /// </summary>
    internal static string EnsureSpillDirectory()
    {
        lock (s_dirGate)
        {
            if (s_spillDirectory is not null && Directory.Exists(s_spillDirectory))
            {
                return s_spillDirectory;
            }

            var dirInfo = Directory.CreateTempSubdirectory("longe-subprocess-");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    dirInfo.FullName,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            s_spillDirectory = dirInfo.FullName;
            return dirInfo.FullName;
        }
    }

    private void Spill(ReadOnlySpan<byte> chunk)
    {
        if (_spillMaxBytes is { } cap && _total > cap)
        {
            DiscardSpill();
            return;
        }

        try
        {
            if (_spill is null)
            {
                var directory = _spillDirectory ?? EnsureSpillDirectory();
                // 路径只在 open 成功后发布：失败的 open（含 CreateNew 撞名/预植文件）
                // 绝不能让 DiscardSpill 删除非本进程创建的路径。
                var path = Path.Combine(
                    directory,
                    $"longe-subprocess-{Environment.ProcessId}-{_label}-{Guid.NewGuid():N}.log");
                _spill = OpenSpill(path);
                _spillPath = path;
                foreach (var prior in _chunks)
                {
                    _spill.Write(prior);
                }
            }

            _spill.Write(chunk);
            _spill.Flush();
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // ENOENT（临时清理器删掉目录）、EACCES/EPERM、EMFILE、ENOSPC 都按
            // best-effort 处理：丢弃并撤回 spill，每 collector 至多报告一次
            //（_spillDisabled 保证），内存 tail 继续字节精确收集，不中断 drain。
            DiscardSpill();
            try
            {
                _onFailure(failure, _label);
            }
            catch (Exception reporterFailure)
            {
                // 报告器也跑在 drain 的 data 回调里：它失败不能变成未捕获异常。
                try
                {
                    Console.Error.Write(
                        $"longe-subprocess-local: spill failure reporter threw: {reporterFailure}\n");
                }
                catch
                {
                }
            }
        }
    }

    private Stream OpenSpill(string path)
    {
        if (_openSpill is not null)
        {
            return _openSpill(path);
        }

        var streamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            Options = FileOptions.SequentialScan,
        };
        if (!OperatingSystem.IsWindows())
        {
            streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        return new FileStream(path, streamOptions);
    }

    private void DiscardSpill()
    {
        _spillDisabled = true;
        var path = _spillPath;
        _spill?.Dispose();
        _spill = null;
        _spillPath = null;
        if (path is not null)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // 失败的 unlink 最多留下 spillMaxBytes 字节，绝不会是无界文件。
            }
        }
    }

    private byte[] Concat()
    {
        var buffer = new byte[_bytes];
        var offset = 0;
        foreach (var chunk in _chunks)
        {
            Buffer.BlockCopy(chunk, 0, buffer, offset, chunk.Length);
            offset += chunk.Length;
        }

        return buffer;
    }
}
