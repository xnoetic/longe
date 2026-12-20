using Longe.LocalStorage;

namespace Longe.OfficeToPdf;

/// <summary>
/// 上游 <c>OfficeToPdf</c> provider 的移植：一个 provider 生命周期拥有全部
/// 转换器槽位、排队调用与临时文件。<see cref="Generation"/> 随引擎、字体或
/// 转换配置替换而变化。
/// </summary>
/// <remarks>
/// 引擎经 <c>IOfficeConverter</c> 工厂缝接入；缺省工厂对齐 vendored
/// <c>libreoffice-kit</c> 桩的行为——直接以 <c>unavailable</c> 失败（上游
/// vendored 构建里 createConverter 同样只有这条路径）。
/// </remarks>
public sealed class OfficeToPdfProvider : IOfficeToPdf, IAsyncDisposable
{
    /// <summary>引擎工厂：给定冻结的转换器选项，产出一条可复用引擎槽位。</summary>
    public delegate ValueTask<IOfficeConverter> ConverterFactory(OfficeConverterOptions options, CancellationToken cancellation);

    private sealed class Slot
    {
        internal bool Busy;
        internal Task<IOfficeConverter>? Converter;
    }

    private readonly OfficeToPdfOptions _config;
    private readonly string _scratchBaseDirectory;
    private readonly OfficeConverterOptions _options;
    private readonly ConverterFactory _converterFactory;
    private readonly List<Slot> _slots = new();
    private readonly ConversionQueue _queue;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _remoteLifetime = new();
    private readonly HashSet<Task> _remoteRequests = new();

    /// <summary>以部署配置与可选引擎工厂构造。</summary>
    public OfficeToPdfProvider(OfficeToPdfOptions config, ConverterFactory? converterFactory = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.Validate();
        _scratchBaseDirectory = ValidateScratchBaseDirectory(config.ScratchBaseDirectory);
        _config = config;
        _options = config.ToConverterOptions();
        _converterFactory = converterFactory ?? UnavailableConverterFactory;
        _queue = new ConversionQueue(config, Generation, ConvertBytesAsync);
    }

    /// <summary>本次 provider 生命周期：引擎、字体或转换配置替换时变化（上游 randomUUID）。</summary>
    public string Generation { get; } = Guid.NewGuid().ToString();

    /// <summary>
    /// 校验宿主显式传入的私有临时根目录：拒绝空值、空白与相对路径，不回退到
    /// <c>LONGE_HOME</c>、<c>~/.longe</c> 或系统临时目录，也不展开环境变量（#122）。
    /// </summary>
    private static string ValidateScratchBaseDirectory(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            throw new ArgumentException("scratchBaseDirectory must be explicitly configured.", nameof(OfficeToPdfOptions.ScratchBaseDirectory));
        }

        if (!string.Equals(configured, configured.Trim(), StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(configured))
        {
            throw new ArgumentException("scratchBaseDirectory must be an absolute path.", nameof(OfficeToPdfOptions.ScratchBaseDirectory));
        }

        return configured;
    }

    /// <summary>缺省引擎缝：对齐 vendored kit 桩——永远以 <c>unavailable</c> 拒绝。</summary>
    internal static ValueTask<IOfficeConverter> UnavailableConverterFactory(
        OfficeConverterOptions options, CancellationToken cancellation)
        => throw new OfficeConverterException(
            OfficeToPdfErrorCodes.Unavailable,
            "libreoffice-kit 'createConverter' is not available in this build");

    /// <summary>
    /// 上游 <c>convert(request, signal)</c>：不改源、不写 Session 事件的 Office→PDF 转换；
    /// 调用方取消与 provider 释放都会中止在飞工作。
    /// </summary>
    public ValueTask<OfficeToPdfResult> ConvertAsync(OfficeToPdfRequest request, CancellationToken cancellation)
        => _queue.ReadAsync(request, cancellation);

    /// <summary>
    /// 上游 <c>render</c> 的 remote 生命周期外壳：把请求 ct 与 provider 寿命合并成
    /// linked signal，并把在飞请求纳入 <see cref="DisposeAsync"/> 的 allSettled 等待。
    /// </summary>
    public async ValueTask<T> TrackRemoteAsync<T>(
        Func<CancellationToken, ValueTask<T>> body,
        CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _remoteLifetime.Token);
        var task = body(linked.Token).AsTask();
        lock (_gate)
        {
            _remoteRequests.Add(task);
        }

        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _remoteRequests.Remove(task);
            }
        }
    }

    /// <summary>
    /// 上游 effect 的逆序收尾：remoteLifetime abort → queue dispose → 等在飞
    /// render → 逐个释放转换器（失败聚合抛出）。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _remoteLifetime.Cancel();
        await _queue.DisposeAsync().ConfigureAwait(false);
        Task[] pending;
        List<Task<IOfficeConverter>> converters;
        lock (_gate)
        {
            pending = _remoteRequests.ToArray();
            converters = _slots.Select(slot => slot.Converter).Where(task => task is not null).Cast<Task<IOfficeConverter>>().ToList();
        }

        foreach (var task in pending)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // allSettled：单个 render 的失败已由调用方消费。
            }
        }

        var failures = new List<Exception>();
        foreach (var created in converters)
        {
            try
            {
                var converter = await created.ConfigureAwait(false);
                await converter.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                failures.Add(failure);
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException("LibreOffice converter disposal failed.", failures);
        }
    }

    /// <summary>
    /// 上游 <c>convertBytes</c>：空闲槽位复用 → 0600 私有 scratch 写源 →
    /// 引擎渲染 → 有界回读 PDF → scratch 递归删除（先清目录再放槽）。
    /// </summary>
    private async Task<ConversionQueue.ConvertedDocument> ConvertBytesAsync(
        byte[] bytes, string extension, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Slot slot;
        lock (_gate)
        {
            slot = _slots.FirstOrDefault(candidate => !candidate.Busy) ?? AddSlot();
            slot.Busy = true;
        }

        string? directory = null;
        try
        {
            Task<IOfficeConverter> created;
            lock (_gate)
            {
                slot.Converter ??= CreateConverterAsync(slot);
                created = slot.Converter;
            }

            IOfficeConverter converter;
            try
            {
                converter = await created.ConfigureAwait(false);
            }
            catch
            {
                // 工厂失败清槽允许下次重试（上游 catch → delete slot.converter）；
                // 必须在 await 侧做：同步失败的 catch 先于 ??= 赋值执行，
                // 在那里清会被随后写入的 faulted task 覆盖。
                lock (_gate)
                {
                    if (ReferenceEquals(slot.Converter, created))
                    {
                        slot.Converter = null;
                    }
                }

                throw;
            }
            cancellation.ThrowIfCancellationRequested();
            // scratch 必须落在当前 owner 可控的私树根下：OwnerOnlyPath 要求
            // 创建父目录归当前 principal 所有，系统级 /tmp、%TEMP% 在部分宿主
            // （CI、root-owned tmp）上不满足，转换会误报 WrongOwner。
            directory = Path.Combine(
                _scratchBaseDirectory, "longe", "office-to-pdf", Guid.NewGuid().ToString("N"));
            OwnerOnlyPath.EnsureDirectory(directory);
            var inputPath = Path.Combine(directory, $"source.{extension}");
            var outputPath = Path.Combine(directory, "converted.pdf");
            await using (var input = OwnerOnlyPath.OpenFile(
                inputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous))
            {
                await input.WriteAsync(bytes, cancellation).ConfigureAwait(false);
            }

            cancellation.ThrowIfCancellationRequested();
            var rendered = await converter.RenderAsync(inputPath, outputPath, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            byte[] pdf;
            try
            {
                pdf = await ReadPdfAsync(outputPath, _config.MaxOutputBytes, cancellation).ConfigureAwait(false);
            }
            catch (OfficeToPdfException)
            {
                throw;
            }
            catch (Exception cause)
            {
                throw new OfficeToPdfException(
                    OfficeToPdfErrorCodes.InvalidOutput, "The converter PDF could not be read.", cause);
            }

            cancellation.ThrowIfCancellationRequested();
            return new ConversionQueue.ConvertedDocument(pdf, rendered.MissingFonts);
        }
        catch (Exception cause)
        {
            cancellation.ThrowIfCancellationRequested();
            if (cause is OfficeToPdfException)
            {
                throw;
            }

            var code = cause is OfficeConverterException kit ? kit.Code : null;
            switch (code)
            {
                case OfficeToPdfErrorCodes.InputTooLarge:
                case OfficeToPdfErrorCodes.OutputTooLarge:
                case OfficeToPdfErrorCodes.InvalidDocument:
                case OfficeToPdfErrorCodes.UnsupportedFormat:
                case OfficeToPdfErrorCodes.InvalidOutput:
                case OfficeToPdfErrorCodes.Timeout:
                case OfficeToPdfErrorCodes.Unavailable:
                    throw new OfficeToPdfException(code, "LibreOffice conversion failed.", cause);
                default:
                    throw new OfficeToPdfException(
                        OfficeToPdfErrorCodes.Failed, "LibreOffice conversion failed.", cause);
            }
        }
        finally
        {
            try
            {
                if (directory is not null)
                {
                    // 上游 rm -rf：scratch 是我们建的私有目录，树形删除归 OwnerOnlyPath。
                    OwnerOnlyPath.DeletePrivateTree(directory, OwnerOnlyPath.CaptureDirectory(directory));
                }
            }
            finally
            {
                lock (_gate)
                {
                    slot.Busy = false;
                }
            }
        }
    }

    private Slot AddSlot()
    {
        var slot = new Slot();
        _slots.Add(slot);
        return slot;
    }

    /// <summary>上游 <c>createConverter(options)</c> 调用；失败清槽在 await 侧完成（见 ConvertBytesAsync）。</summary>
    private async Task<IOfficeConverter> CreateConverterAsync(Slot slot)
        => await _converterFactory(_options, CancellationToken.None).ConfigureAwait(false);

    /// <summary>
    /// 上游 <c>readPdf</c>：只读 provider 私有目录里有界、常规、未截断的 PDF——
    /// lstat 常规检查与 O_NOFOLLOW 打开由 <see cref="OwnerOnlyPath.OpenReadOnlyFile"/>
    /// 一并承担（非常规项抛出的安全检查在 convertBytes 被包成 invalid-output）。
    /// </summary>
    internal static async Task<byte[]> ReadPdfAsync(string path, long limit, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        await using var file = OwnerOnlyPath.OpenReadOnlyFile(path, FileShare.None);
        var size = file.Length;
        if (size > limit)
        {
            throw new OfficeToPdfException(
                OfficeToPdfErrorCodes.OutputTooLarge, "The converted PDF exceeds maxOutputBytes.");
        }

        var buffer = new byte[size + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            var read = await file.ReadAsync(buffer.AsMemory(length), cancellation).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length += read;
        }

        cancellation.ThrowIfCancellationRequested();
        if (length > limit)
        {
            throw new OfficeToPdfException(
                OfficeToPdfErrorCodes.OutputTooLarge, "The converted PDF exceeds maxOutputBytes.");
        }

        var pdf = buffer.AsSpan(0, length);
        if (length != size || !HasPdfHeader(pdf) || !HasEofTail(pdf))
        {
            throw new OfficeToPdfException(
                OfficeToPdfErrorCodes.InvalidOutput, "The converter did not produce a complete PDF.");
        }

        return pdf.ToArray();
    }

    /// <summary>上游 <c>^%PDF-\d\.\d</c> 前 8 字节检查。</summary>
    private static bool HasPdfHeader(ReadOnlySpan<byte> pdf)
        => pdf.Length >= 8
        && pdf[0] == (byte)'%' && pdf[1] == (byte)'P' && pdf[2] == (byte)'D'
        && pdf[3] == (byte)'F' && pdf[4] == (byte)'-'
        && IsAsciiDigit(pdf[5]) && pdf[6] == (byte)'.' && IsAsciiDigit(pdf[7]);

    /// <summary>上游尾部检查：末 ≤1024 字节 trimEnd 后以 <c>%%EOF</c> 收尾。</summary>
    private static bool HasEofTail(ReadOnlySpan<byte> pdf)
    {
        var tail = pdf.Length > 1024 ? pdf[^1024..] : pdf;
        while (tail.Length > 0 && IsAsciiWhitespace(tail[^1]))
        {
            tail = tail[..^1];
        }

        return tail.Length >= 5
            && tail[^5] == (byte)'%' && tail[^4] == (byte)'%'
            && tail[^3] == (byte)'E' && tail[^2] == (byte)'O' && tail[^1] == (byte)'F';
    }

    private static bool IsAsciiDigit(byte value) => value is >= (byte)'0' and <= (byte)'9';

    private static bool IsAsciiWhitespace(byte value)
        => value is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\v' or (byte)'\f' or (byte)'\r';
}
