using Longe.OfficeToPdf;

namespace Longe.OfficeToPdf.Tests;

/// <summary>
/// <see cref="OfficeToPdfProvider"/> 的验收：逐条对照上游
/// <c>packages/document/office-to-pdf/tests/provider.spec.ts</c>。kit 的
/// <c>createConverter</c> 缝对应 <see cref="OfficeToPdfProvider.ConverterFactory"/>；
/// render/dispose 的 vi.fn 对应可编排的 <see cref="FakeConverter"/>。
/// </summary>
public sealed class OfficeToPdfProviderTests
{
    private static readonly byte[] Pdf = "%PDF-1.7\npreview\n%%EOF\n"u8.ToArray();
    private static readonly byte[] Input = [80, 75, 3, 4];
    private static string ScratchRoot => Longe.TestSupport.TestEnvironmentIsolation.Home;

    [Fact]
    public async Task Preserves_the_kit_font_defaults_when_font_configuration_is_omitted()
    {
        var factory = new CountingFactory();
        await using var provider = new OfficeToPdfProvider(new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot }, factory.Create);
        await provider.ConvertAsync(Request(), CancellationToken.None);
        Assert.Null(factory.Options!.FontDirectories);
        Assert.Null(factory.Options.FontFallbacks);
        var empty = new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot, FontDirectories = [], FontFallbacks = [] };
        Assert.Empty(empty.ToConverterOptions().FontDirectories!);
        Assert.Empty(empty.ToConverterOptions().FontFallbacks!);
        Assert.Throws<ArgumentException>(() => new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot, FontDirectories = [""] }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Rejects_invalid_font_preference_groups_before_creating_a_converter(int shape)
    {
        var fontFallbacks = shape switch
        {
            0 => new List<List<string>> { new() },
            1 => new List<List<string>> { new() { "sans-serif" } },
            2 => new List<List<string>> { new() { "sans-serif", "" } },
            _ => new List<List<string>> { new() { "sans-serif", " \t\n " } },
        };
        var factory = new CountingFactory();
        Assert.Throws<ArgumentException>(() => new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot, FontFallbacks = fontFallbacks }));
        Assert.Equal(0, factory.Calls);
    }

    [Fact]
    public async Task Passes_configured_limits_to_the_kit_reuses_the_converter_and_removes_all_scratch_files()
    {
        var options = new OfficeToPdfOptions
        {
            ScratchBaseDirectory = ScratchRoot,
            MaxConcurrentConversions = 1,
            MaxInputBytes = 4,
            MaxOutputBytes = Pdf.Length,
            MaxImageResolution = 144,
            MaxArchiveEntries = 32,
            MaxUncompressedBytes = 4096,
            TimeoutMs = 321,
            FontDirectories = [],
            FontFallbacks = [["sans-serif", "Arial"], ["serif", "Times New Roman"]],
            MaxFontFiles = 12,
            MaxFontFileBytes = 4096,
            MaxLoadedFontBytes = 8192,
        };
        var factory = new CountingFactory();
        var provider = new OfficeToPdfProvider(options, factory.Create);
        var scratch = "";
        factory.Converter.RenderImplementation = async (inputPath, outputPath, signal) =>
        {
            scratch = Path.GetDirectoryName(inputPath)!;
            Assert.Equal(Input, await File.ReadAllBytesAsync(inputPath, signal));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(scratch));
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(inputPath));
            }

            await File.WriteAllBytesAsync(outputPath, Pdf, signal);
            return new OfficeRenderResult(["Missing Serif"]);
        };
        var result = await provider.ConvertAsync(Request(), CancellationToken.None);
        Assert.Equal(Pdf, result.Pdf);
        Assert.Equal(["Missing Serif"], result.MissingFonts);
        Assert.False(Directory.Exists(scratch));
        await provider.ConvertAsync(Request(), CancellationToken.None);
        var captured = factory.Options!;
        Assert.Equal(TimeSpan.FromMilliseconds(321), captured.Timeout);
        Assert.Equal(4, captured.MaxInputBytes);
        Assert.Equal(Pdf.Length, captured.MaxOutputBytes);
        Assert.Equal(144, captured.MaxImageResolution);
        Assert.Equal(32, captured.MaxArchiveEntries);
        Assert.Equal(4096, captured.MaxUncompressedBytes);
        Assert.Equal(12, captured.MaxFontFiles);
        Assert.Equal(4096, captured.MaxFontFileBytes);
        Assert.Equal(8192, captured.MaxLoadedFontBytes);
        Assert.Empty(captured.FontDirectories!);
        Assert.Equal(
            new[] { new[] { "sans-serif", "Arial" }, new[] { "serif", "Times New Roman" } },
            captured.FontFallbacks!.Select(group => group.ToArray()));
        Assert.Equal(1, factory.Calls);
        await provider.DisposeAsync();
        Assert.Equal(1, factory.Converter.DisposeCalls);
        Assert.Equal(Pdf, result.Pdf);
    }

    [Fact]
    public async Task Refuses_an_oversized_input_before_allocating_a_converter()
    {
        var factory = new CountingFactory();
        await using var provider = new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot, MaxInputBytes = 3 }, factory.Create);
        var failure = await Assert.ThrowsAsync<OfficeToPdfException>(
            async () => await provider.ConvertAsync(Request(), CancellationToken.None));
        Assert.Equal("input-too-large", failure.Code);
        Assert.Equal(0, factory.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("directory")]
    [InlineData("not-pdf")]
    [InlineData("incomplete")]
    [InlineData("too-large")]
    public async Task Rejects_bad_kit_output_and_removes_its_directory(string kind)
    {
        var factory = new CountingFactory();
        await using var provider = new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot, MaxOutputBytes = Pdf.Length }, factory.Create);
        var scratch = "";
        factory.Converter.RenderImplementation = async (inputPath, outputPath, signal) =>
        {
            scratch = Path.GetDirectoryName(inputPath)!;
            switch (kind)
            {
                case "directory": Directory.CreateDirectory(outputPath); break;
                case "not-pdf": await File.WriteAllTextAsync(outputPath, "engine diagnostic", signal); break;
                case "incomplete": await File.WriteAllTextAsync(outputPath, "%PDF-1.7\n", signal); break;
                case "too-large":
                    await File.WriteAllBytesAsync(outputPath, Pdf.Concat(Pdf).ToArray(), signal);
                    break;
            }

            return new OfficeRenderResult([]);
        };
        var failure = await Assert.ThrowsAsync<OfficeToPdfException>(
            async () => await provider.ConvertAsync(Request(), CancellationToken.None));
        Assert.Equal(kind == "too-large" ? "output-too-large" : "invalid-output", failure.Code);
        Assert.False(Directory.Exists(scratch));
    }

    [Fact]
    public async Task Retries_initialization_after_a_failed_kit_factory_and_reports_unclassified_errors()
    {
        var factory = new CountingFactory();
        await using var provider = new OfficeToPdfProvider(new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot }, factory.Create);
        factory.Failures.Enqueue(new OfficeConverterException("unavailable", "absent asset"));
        var unavailable = await Assert.ThrowsAsync<OfficeToPdfException>(
            async () => await provider.ConvertAsync(Request(), CancellationToken.None));
        Assert.Equal("unavailable", unavailable.Code);
        var result = await provider.ConvertAsync(Request(), CancellationToken.None);
        Assert.Equal(Pdf, result.Pdf);
        Assert.Equal(["Missing Serif"], result.MissingFonts);
        Assert.Equal(2, factory.Calls);
        factory.Converter.NextFailures.Enqueue(new InvalidOperationException("unexpected engine failure"));
        var failed = await Assert.ThrowsAsync<OfficeToPdfException>(
            async () => await provider.ConvertAsync(Distinct(9), CancellationToken.None));
        Assert.Equal("failed", failed.Code);
    }

    [Theory]
    [InlineData("input-too-large")]
    [InlineData("output-too-large")]
    [InlineData("invalid-document")]
    [InlineData("unsupported-format")]
    [InlineData("invalid-output")]
    [InlineData("timeout")]
    [InlineData("unavailable")]
    public async Task Preserves_the_kit_failure_code_for_the_document_consumer(string code)
    {
        var factory = new CountingFactory();
        await using var provider = new OfficeToPdfProvider(new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot }, factory.Create);
        var cause = new OfficeConverterException(code, "conversion failed");
        factory.Converter.NextFailures.Enqueue(cause);
        var failure = await Assert.ThrowsAsync<OfficeToPdfException>(
            async () => await provider.ConvertAsync(Request(), CancellationToken.None));
        Assert.Equal(code, failure.Code);
        Assert.Same(cause, failure.InnerException);
    }

    [Fact]
    public async Task Cancels_a_queued_caller_without_starting_or_stopping_another_conversion()
    {
        var factory = new CountingFactory();
        await using var provider = new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot, MaxConcurrentConversions = 1 }, factory.Create);
        var entered = Gate<CancellationToken>(); var release = Gate();
        factory.Converter.NextImplementations.Enqueue(async (inputPath, outputPath, signal) =>
        {
            entered.TrySetResult(signal);
            await release.Task;
            await File.WriteAllBytesAsync(outputPath, Pdf, CancellationToken.None);
            return new OfficeRenderResult([]);
        });
        var first = provider.ConvertAsync(Request(), CancellationToken.None).AsTask();
        try
        {
            var activeSignal = await entered.Task;
            var caller = new CancellationTokenSource();
            var second = provider.ConvertAsync(Request(), caller.Token).AsTask();
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
            Assert.Equal(1, factory.Converter.RenderCalls);
            Assert.False(activeSignal.IsCancellationRequested);
        }
        finally
        {
            release.TrySetResult();
            await first;
        }

        Assert.Equal(Pdf, (await provider.ConvertAsync(Request(), CancellationToken.None)).Pdf);
    }

    [Fact]
    public async Task Bounds_active_converters_and_resumes_queued_work_when_a_slot_becomes_free()
    {
        var factory = new CountingFactory();
        await using var provider = new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot, MaxConcurrentConversions = 2 }, factory.Create);
        var both = Gate(); var release = Gate();
        var calls = 0;
        factory.Converter.RenderImplementation = async (inputPath, outputPath, signal) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                both.TrySetResult();
            }

            await release.Task;
            await File.WriteAllBytesAsync(outputPath, Pdf, CancellationToken.None);
            return new OfficeRenderResult([]);
        };
        var work = new[]
        {
            provider.ConvertAsync(Distinct(1), CancellationToken.None).AsTask(),
            provider.ConvertAsync(Distinct(2), CancellationToken.None).AsTask(),
            provider.ConvertAsync(Distinct(3), CancellationToken.None).AsTask(),
        };
        try
        {
            await both.Task;
            Assert.Equal(2, factory.Calls);
            Assert.Equal(2, factory.Converter.RenderCalls);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(work);
        }

        Assert.Equal(3, calls);
        Assert.Equal(2, factory.Calls);
    }

    [Theory]
    [InlineData("caller")]
    [InlineData("provider")]
    public async Task Joins_late_kit_completion_and_scratch_cleanup_after_cancellation(string owner)
    {
        var factory = new CountingFactory();
        var provider = new OfficeToPdfProvider(new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot }, factory.Create);
        var entered = Gate<(CancellationToken Signal, string Scratch)>(); var release = Gate();
        factory.Converter.RenderImplementation = async (inputPath, outputPath, signal) =>
        {
            entered.TrySetResult((signal, Path.GetDirectoryName(inputPath)!));
            await release.Task;
            await File.WriteAllBytesAsync(outputPath, Pdf, CancellationToken.None);
            return new OfficeRenderResult([]);
        };
        var caller = new CancellationTokenSource();
        var work = provider.ConvertAsync(Request(), caller.Token).AsTask();
        var (signal, scratch) = await entered.Task;
        Task? closing = null;
        try
        {
            if (owner == "caller")
            {
                caller.Cancel();
            }
            else
            {
                closing = provider.DisposeAsync().AsTask();
            }

            await WaitForAsync(() => signal.IsCancellationRequested);
            if (owner == "caller")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
            }
            else
            {
                var failure = await Assert.ThrowsAsync<OfficeToPdfException>(() => work);
                Assert.Equal("unavailable", failure.Code);
            }

            Assert.True(Directory.Exists(scratch));
        }
        finally
        {
            release.TrySetResult();
            await Settled(work);
            if (closing is not null)
            {
                await closing;
            }
            else
            {
                await provider.DisposeAsync();
            }
        }

        Assert.False(Directory.Exists(scratch));
        if (owner == "provider")
        {
            Assert.Equal(1, factory.Converter.DisposeCalls);
        }
    }

    [Fact]
    public async Task Joins_initialization_during_disposal_and_never_starts_a_render_after_cancellation()
    {
        var factory = new CountingFactory();
        var provider = new OfficeToPdfProvider(new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot }, factory.Create);
        var entered = Gate(); var release = Gate<IOfficeConverter>();
        factory.CreateImplementation = (options, signal) =>
        {
            entered.TrySetResult();
            return new ValueTask<IOfficeConverter>(release.Task);
        };
        var work = provider.ConvertAsync(Request(), CancellationToken.None).AsTask();
        await entered.Task;
        var closing = provider.DisposeAsync();
        release.TrySetResult(factory.Converter);
        var failure = await Assert.ThrowsAsync<OfficeToPdfException>(() => work);
        Assert.Equal("unavailable", failure.Code);
        await closing;
        Assert.Equal(0, factory.Converter.RenderCalls);
        Assert.Equal(1, factory.Converter.DisposeCalls);
        var after = await Assert.ThrowsAsync<OfficeToPdfException>(
            async () => await provider.ConvertAsync(Request(), CancellationToken.None));
        Assert.Equal("unavailable", after.Code);
    }

    [Fact]
    public async Task Rejects_caller_cancellation_before_allocating_any_conversion_resources()
    {
        var factory = new CountingFactory();
        await using var provider = new OfficeToPdfProvider(new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot }, factory.Create);
        var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await provider.ConvertAsync(Request(), cancelled.Token));
        Assert.Equal(0, factory.Calls);
    }

    [Fact]
    public void Rejects_relative_font_directories_during_provider_configuration()
    {
        var failure = Assert.Throws<ArgumentException>(() => new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot, FontDirectories = ["relative/fonts"] }));
        Assert.Contains("absolute paths", failure.Message);
    }

    [Fact]
    public void Rejects_source_capacity_below_one_permitted_input_before_allocating_a_converter()
    {
        var factory = new CountingFactory();
        var failure = Assert.Throws<ArgumentException>(() => new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot, MaxInputBytes = 4, MaxSourceBytes = 3 }, factory.Create));
        Assert.Contains("maxSourceBytes", failure.Message);
        Assert.Equal(0, factory.Calls);
    }

    [Fact]
    public async Task Joins_every_converter_disposal_before_reporting_an_engine_cleanup_failure()
    {
        var factory = new CountingFactory();
        var provider = new OfficeToPdfProvider(
            new OfficeToPdfOptions { ScratchBaseDirectory = ScratchRoot, MaxConcurrentConversions = 2 }, factory.Create);
        var entered = Gate(); var released = Gate();
        var cleanupEntered = Gate(); var cleanupRelease = Gate();
        var conversions = 0;
        var failed = new InvalidOperationException("engine cleanup failed");
        var second = new FakeConverter();
        var first = new FakeConverter();
        foreach (var converter in new[] { first, second })
        {
            converter.RenderImplementation = async (inputPath, outputPath, signal) =>
            {
                if (Interlocked.Increment(ref conversions) == 2)
                {
                    entered.TrySetResult();
                }

                await released.Task;
                await File.WriteAllBytesAsync(outputPath, Pdf, CancellationToken.None);
                return new OfficeRenderResult([]);
            };
        }

        first.DisposeImplementation = () => throw failed;
        second.DisposeImplementation = async () =>
        {
            cleanupEntered.TrySetResult();
            await cleanupRelease.Task;
        };
        factory.Queue(first, second);
        var work = new[]
        {
            provider.ConvertAsync(Distinct(1), CancellationToken.None).AsTask(),
            provider.ConvertAsync(Distinct(2), CancellationToken.None).AsTask(),
        };
        try
        {
            await entered.Task;
        }
        finally
        {
            released.TrySetResult();
            await Task.WhenAll(work);
        }

        var closing = provider.DisposeAsync().AsTask();
        try
        {
            await cleanupEntered.Task;
            Assert.False(closing.IsCompleted);
        }
        finally
        {
            cleanupRelease.TrySetResult();
            var failure = await Assert.ThrowsAsync<AggregateException>(() => closing);
            Assert.Contains(failure.Flatten().InnerExceptions, inner => inner == failed);
            Assert.Equal(1, first.DisposeCalls);
            Assert.Equal(1, second.DisposeCalls);
        }
    }

    [Fact]
    public async Task ReadPdf_returns_a_complete_bounded_pdf()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "out.pdf");
            await File.WriteAllBytesAsync(path, Pdf);
            Assert.Equal(Pdf, await OfficeToPdfProvider.ReadPdfAsync(path, Pdf.Length, CancellationToken.None));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReadPdf_rejects_non_pdf_truncated_and_over_limit_output()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            // 每种形态用独立文件：OpenReadOnlyFile 会把已开文件收紧为 owner-only，
            // 覆写同一路径在新模式下可能失败，与用例意图无关。
            var path = Path.Combine(directory.FullName, "not-pdf.pdf");
            await File.WriteAllTextAsync(path, "engine diagnostic");
            var invalid = await Assert.ThrowsAsync<OfficeToPdfException>(
                async () => await OfficeToPdfProvider.ReadPdfAsync(path, Pdf.Length, CancellationToken.None));
            Assert.Equal("invalid-output", invalid.Code);
            path = Path.Combine(directory.FullName, "truncated.pdf");
            await File.WriteAllTextAsync(path, "%PDF-1.7\n");
            var truncated = await Assert.ThrowsAsync<OfficeToPdfException>(
                async () => await OfficeToPdfProvider.ReadPdfAsync(path, Pdf.Length, CancellationToken.None));
            Assert.Equal("invalid-output", truncated.Code);
            path = Path.Combine(directory.FullName, "oversized.pdf");
            await File.WriteAllBytesAsync(path, Pdf.Concat(Pdf).ToArray());
            var oversized = await Assert.ThrowsAsync<OfficeToPdfException>(
                async () => await OfficeToPdfProvider.ReadPdfAsync(path, Pdf.Length, CancellationToken.None));
            Assert.Equal("output-too-large", oversized.Code);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static OfficeToPdfRequest Request(string key = "source")
        => new("docx", OfficeToPdfPriority.Foreground, new OfficeToPdfSource(key, "v1", Input.Length,
            (signal, maxBytes) => ValueTask.FromResult(new OfficeSourceRead(Input, "v1"))));

    private static OfficeToPdfRequest Distinct(int index)
        => new("docx", OfficeToPdfPriority.Foreground, new OfficeToPdfSource($"source-{index}", "v1", 4,
            (signal, maxBytes) => ValueTask.FromResult(new OfficeSourceRead([80, 75, 3, (byte)index], "v1"))));

    private static TaskCompletionSource Gate()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> Gate<T>()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Settled(Task task)
    {
        try
        {
            await task;
        }
        catch
        {
            // allSettled：调用方失败由用例断言。
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var index = 0; index < 500; index++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    /// <summary>可编排的 <see cref="IOfficeConverter"/>：默认行为对齐上游 render mock。</summary>
    private sealed class FakeConverter : IOfficeConverter
    {
        internal int RenderCalls;
        internal int DisposeCalls;
        internal Func<string, string, CancellationToken, ValueTask<OfficeRenderResult>>? RenderImplementation;
        internal Func<ValueTask>? DisposeImplementation;
        internal Queue<Func<string, string, CancellationToken, ValueTask<OfficeRenderResult>>> NextImplementations { get; } = new();
        internal Queue<Exception> NextFailures { get; } = new();

        public async ValueTask<OfficeRenderResult> RenderAsync(
            string inputPath, string outputPath, CancellationToken cancellation)
        {
            RenderCalls++;
            if (NextFailures.Count > 0)
            {
                throw NextFailures.Dequeue();
            }

            if (NextImplementations.Count > 0)
            {
                return await NextImplementations.Dequeue()(inputPath, outputPath, cancellation);
            }

            if (RenderImplementation is not null)
            {
                return await RenderImplementation(inputPath, outputPath, cancellation);
            }

            await File.WriteAllBytesAsync(outputPath, Pdf, cancellation);
            return new OfficeRenderResult(["Missing Serif"]);
        }

        public async ValueTask DisposeAsync()
        {
            DisposeCalls++;
            if (DisposeImplementation is not null)
            {
                await DisposeImplementation();
            }
        }
    }

    /// <summary>记数工厂：默认每槽新建同一个 <see cref="FakeConverter"/> 或排队产物。</summary>
    private sealed class CountingFactory
    {
        private readonly Queue<IOfficeConverter> _converters = new();

        internal int Calls { get; private set; }
        internal OfficeConverterOptions? Options { get; private set; }
        internal FakeConverter Converter { get; } = new();
        internal Queue<Exception> Failures { get; } = new();
        internal OfficeToPdfProvider.ConverterFactory? CreateImplementation { get; set; }

        internal void Queue(params IOfficeConverter[] converters)
        {
            foreach (var converter in converters)
            {
                _converters.Enqueue(converter);
            }
        }

        internal async ValueTask<IOfficeConverter> Create(
            OfficeConverterOptions options, CancellationToken cancellation)
        {
            Calls++;
            Options = options;
            if (CreateImplementation is not null)
            {
                return await CreateImplementation(options, cancellation);
            }

            if (Failures.Count > 0)
            {
                throw Failures.Dequeue();
            }

            if (_converters.Count > 0)
            {
                return _converters.Dequeue();
            }

            return Converter;
        }
    }
}
