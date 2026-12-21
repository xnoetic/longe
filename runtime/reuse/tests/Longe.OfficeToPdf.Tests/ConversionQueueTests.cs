using System.Text.Json;
using Longe.OfficeToPdf;

namespace Longe.OfficeToPdf.Tests;

/// <summary>
/// <see cref="ConversionQueue"/> 的验收：逐条对照上游
/// <c>packages/document/office-to-pdf/tests/queue.spec.ts</c> 的用例。
/// Promise.withResolvers → <see cref="TaskCompletionSource"/>（一律
/// RunContinuationsAsynchronously，避免延续在队列锁内联跑）；AbortController
/// → <see cref="CancellationTokenSource"/>；AbortError → OperationCanceledException。
/// </summary>
public sealed class ConversionQueueTests
{
    private static readonly byte[] Pdf = [37, 80, 68, 70];
    private static readonly ConversionQueue.ConvertedDocument Output = new(Pdf, ["Font"]);

    [Fact]
    public async Task Shares_authorized_source_metadata_before_reading_and_content_across_distinct_source_paths()
    {
        await using var h = new Harness();
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var a = Source("a"); var b = Source("b");
        var first = h.Queue.ReadAsync(a.Request, CancellationToken.None).AsTask();
        await entered.Task;
        var same = h.Queue.ReadAsync(a.Request, CancellationToken.None).AsTask();
        var equalContent = h.Queue.ReadAsync(b.Request, CancellationToken.None).AsTask();
        try
        {
            await WaitForAsync(() => b.ReadCalls == 1);
            Assert.Equal(1, a.ReadCalls);
            Assert.Equal(1, h.ConvertCalls);
        }
        finally
        {
            complete.TrySetResult(Output);
        }

        var results = await Task.WhenAll(first, same, equalContent);
        Assert.Single(results.Select(result => result.CacheKey).Distinct());
        results[0].Pdf[0] = 0;
        Assert.Equal(new byte[] { 37, 80, 68, 70 }, results[1].Pdf);
        Assert.Equal(["Font"], (await h.Queue.ReadAsync(b.Request, CancellationToken.None)).MissingFonts);
        Assert.Equal(1, b.ReadCalls);
    }

    [Fact]
    public async Task Continues_queued_work_when_the_first_queued_reader_cancels_immediately_after_admission()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxConcurrentConversions = 1 });
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var first = h.Queue.ReadAsync(Source("active", 1).Request, CancellationToken.None).AsTask();
        await entered.Task;
        var cancelled = new CancellationTokenSource();
        var second = Source("cancelled", 2); var third = Source("later", 3);
        second.ReadImplementation = (signal, maxBytes) =>
        {
            cancelled.Cancel();
            return ValueTask.FromResult(new OfficeSourceRead([2], "v1"));
        };
        var queued = h.Queue.ReadAsync(second.Request, cancelled.Token).AsTask();
        var later = h.Queue.ReadAsync(third.Request, CancellationToken.None).AsTask();
        try
        {
            Assert.Equal(0, second.ReadCalls);
            Assert.Equal(0, third.ReadCalls);
        }
        finally
        {
            complete.TrySetResult(Output);
        }

        await first;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        var resolved = await later;
        Assert.Equal(Output.Pdf, resolved.Pdf);
        Assert.Equal(1, second.ReadCalls);
        Assert.Equal(1, third.ReadCalls);
        Assert.Equal(2, h.ConvertCalls);
    }

    [Fact]
    public async Task Promotes_a_queued_prewarm_when_a_foreground_reader_joins_without_another_source_read()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxConcurrentConversions = 1 });
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var first = h.Queue.ReadAsync(Source("active", 1).Request, CancellationToken.None).AsTask();
        await entered.Task;
        var order = new List<string>();
        var a = Source("a", 2, OfficeToPdfPriority.Background);
        var b = Source("b", 3, OfficeToPdfPriority.Background);
        a.ReadImplementation = (signal, maxBytes) => { order.Add("a"); return ValueTask.FromResult(new OfficeSourceRead([2], "v1")); };
        b.ReadImplementation = (signal, maxBytes) => { order.Add("b"); return ValueTask.FromResult(new OfficeSourceRead([3], "v1")); };
        var backgroundA = h.Queue.ReadAsync(a.Request, CancellationToken.None).AsTask();
        var backgroundB = h.Queue.ReadAsync(b.Request, CancellationToken.None).AsTask();
        var foreground = h.Queue.ReadAsync(b.Request with { Priority = OfficeToPdfPriority.Foreground }, CancellationToken.None).AsTask();
        Assert.Equal(0, a.ReadCalls);
        Assert.Equal(0, b.ReadCalls);
        complete.TrySetResult(Output);
        await Task.WhenAll(first, backgroundA, backgroundB, foreground);
        Assert.Equal(["b", "a"], order);
        Assert.Equal(1, b.ReadCalls);
    }

    [Fact]
    public async Task Evicts_queued_speculation_for_foreground_work_and_bounds_the_metadata_queue()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxConcurrentConversions = 1, MaxQueuedJobs = 1 });
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var first = h.Queue.ReadAsync(Source("active").Request, CancellationToken.None).AsTask();
        await entered.Task;
        var prewarm = Source("prewarm", 2, OfficeToPdfPriority.Background);
        var discarded = h.Queue.ReadAsync(prewarm.Request, CancellationToken.None).AsTask();
        var overflow = Source("background-overflow", 4, OfficeToPdfPriority.Background);
        Assert.Equal("busy", Assert.Throws<OfficeToPdfException>(
            () => { _ = h.Queue.ReadAsync(overflow.Request, CancellationToken.None); }).Code);
        Assert.Equal(0, overflow.ReadCalls);
        var requested = Source("requested", 3);
        var next = h.Queue.ReadAsync(requested.Request, CancellationToken.None).AsTask();
        Assert.Equal("busy", Assert.Throws<OfficeToPdfException>(
            () => { _ = h.Queue.ReadAsync(Source("overflow", 4).Request, CancellationToken.None); }).Code);
        var discardedError = await Assert.ThrowsAsync<OfficeToPdfException>(() => discarded);
        Assert.Equal("busy", discardedError.Code);
        Assert.Equal(0, prewarm.ReadCalls);
        Assert.Equal(0, requested.ReadCalls);
        complete.TrySetResult(Output);
        await Task.WhenAll(first, next);
        Assert.Equal(1, requested.ReadCalls);
    }

    [Fact]
    public async Task Refuses_disabled_prewarming_before_reading_a_source_while_admitting_foreground_work()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxBackgroundConversions = 0 });
        var a = Source("a", 1, OfficeToPdfPriority.Background);
        Assert.Equal("busy", Assert.Throws<OfficeToPdfException>(
            () => { _ = h.Queue.ReadAsync(a.Request, CancellationToken.None); }).Code);
        Assert.Equal(0, a.ReadCalls);
        Assert.Equal(0, h.ConvertCalls);
        await h.Queue.ReadAsync(a.Request with { Priority = OfficeToPdfPriority.Foreground }, CancellationToken.None);
        Assert.Equal(1, a.ReadCalls);
    }

    [Fact]
    public async Task Refuses_disabled_prewarming_joins_and_releases_cancelled_foreground_capacity()
    {
        await using var h = new Harness(new OfficeToPdfOptions
        {
            MaxBackgroundConversions = 0,
            MaxConcurrentConversions = 1,
            MaxQueuedJobs = 1,
            MaxReaders = 5,
        });
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var running = Source("running", 1); var queued = Source("queued", 2); var later = Source("later", 3);
        var foreground = new CancellationTokenSource();
        var pending = new List<Task> { h.Queue.ReadAsync(running.Request, CancellationToken.None).AsTask() };
        try
        {
            await entered.Task;
            pending.Add(h.Queue.ReadAsync(queued.Request, foreground.Token).AsTask());
            foreach (var item in new[] { running, queued })
            {
                Assert.Equal("busy", Assert.Throws<OfficeToPdfException>(
                    () =>
                    {
                        _ = h.Queue.ReadAsync(
                        item.Request with { Priority = OfficeToPdfPriority.Background },
                        CancellationToken.None);
                    }).Code);
            }

            foreground.Cancel();
            var next = h.Queue.ReadAsync(later.Request, CancellationToken.None).AsTask();
            pending.Add(next);
            Assert.Equal(0, queued.ReadCalls);
            Assert.Equal(0, later.ReadCalls);
            complete.TrySetResult(Output);
            Assert.Equal(Output.Pdf, (await next).Pdf);
            var cached = await h.Queue.ReadAsync(
                running.Request with { Priority = OfficeToPdfPriority.Background }, CancellationToken.None);
            Assert.Equal(Output.Pdf, cached.Pdf);
            Assert.Equal(1, running.ReadCalls);
            Assert.Equal(1, later.ReadCalls);
            Assert.Equal(2, h.ConvertCalls);
        }
        finally
        {
            foreground.Cancel();
            complete.TrySetResult(Output);
            await Task.WhenAll(pending.Select(Settled));
        }
    }

    [Fact]
    public async Task Reserves_foreground_capacity_while_limiting_concurrent_prewarming()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxConcurrentConversions = 2, MaxBackgroundConversions = 1 });
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var first = h.Queue.ReadAsync(Source("first", 1, OfficeToPdfPriority.Background).Request, CancellationToken.None).AsTask();
        await entered.Task;
        var second = Source("second", 2, OfficeToPdfPriority.Background);
        var background = h.Queue.ReadAsync(second.Request, CancellationToken.None).AsTask();
        var foreground = Source("foreground", 3);
        await h.Queue.ReadAsync(foreground.Request, CancellationToken.None);
        Assert.Equal(0, second.ReadCalls);
        complete.TrySetResult(Output);
        await Task.WhenAll(first, background);
    }

    [Fact]
    public async Task Holds_reserved_source_capacity_until_canceled_engine_work_actually_settles()
    {
        await using var h = new Harness(new OfficeToPdfOptions
        {
            MaxConcurrentConversions = 2,
            MaxInputBytes = 1,
            MaxSourceBytes = 1,
        });
        var entered = Gate<CancellationToken>(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult(signal);
            return complete.Task;
        });
        var caller = new CancellationTokenSource();
        var firstSource = Source("first"); var nextSource = Source("next", 2);
        var first = h.Queue.ReadAsync(firstSource.Request, caller.Token).AsTask();
        var signal = await entered.Task;
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True(signal.IsCancellationRequested);
        var next = h.Queue.ReadAsync(nextSource.Request, CancellationToken.None).AsTask();
        Assert.Equal(0, nextSource.ReadCalls);
        complete.TrySetResult(Output);
        await next;
        await h.Queue.ReadAsync(firstSource.Request, CancellationToken.None);
        Assert.Equal(2, firstSource.ReadCalls);
    }

    [Fact]
    public async Task Bounds_shared_readers_and_leaves_other_readers_alive_after_cancellation()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxReaders = 2 });
        var entered = Gate<CancellationToken>(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult(signal);
            return complete.Task;
        });
        var a = Source("a"); var caller = new CancellationTokenSource();
        var first = h.Queue.ReadAsync(a.Request, caller.Token).AsTask();
        var signal = await entered.Task;
        var second = h.Queue.ReadAsync(a.Request, CancellationToken.None).AsTask();
        Assert.Equal("busy", Assert.Throws<OfficeToPdfException>(
            () => { _ = h.Queue.ReadAsync(a.Request, CancellationToken.None); }).Code);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(signal.IsCancellationRequested);
        complete.TrySetResult(Output);
        await second;
    }

    [Fact]
    public async Task Keeps_digest_shared_readers_alive_when_the_original_source_reader_leaves()
    {
        await using var h = new Harness();
        var entered = Gate<CancellationToken>(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult(signal);
            return complete.Task;
        });
        var a = Source("a"); var b = Source("b"); var caller = new CancellationTokenSource();
        var first = h.Queue.ReadAsync(a.Request, caller.Token).AsTask();
        var signal = await entered.Task;
        var second = h.Queue.ReadAsync(b.Request, CancellationToken.None).AsTask();
        await WaitForAsync(() => b.ReadCalls == 1);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(signal.IsCancellationRequested);
        complete.TrySetResult(Output);
        await second;
        Assert.Equal(1, h.ConvertCalls);
    }

    [Fact]
    public async Task Rejects_source_version_changes_and_oversized_reads_without_converting_or_retaining_them()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxInputBytes = 2, MaxSourceBytes = 2 });
        var a = Source("a");
        a.NextReads.Enqueue((signal, maxBytes) => ValueTask.FromResult(new OfficeSourceRead([1], "v2")));
        var changed = await Assert.ThrowsAsync<OfficeToPdfException>(
            async () => await h.Queue.ReadAsync(a.Request, CancellationToken.None));
        Assert.Equal("source-changed", changed.Code);
        a.NextReads.Enqueue((signal, maxBytes) => ValueTask.FromResult(new OfficeSourceRead([1, 2], "v1")));
        var oversized = await Assert.ThrowsAsync<OfficeToPdfException>(
            async () => await h.Queue.ReadAsync(a.Request, CancellationToken.None));
        Assert.Equal("input-too-large", oversized.Code);
        Assert.Equal(0, h.ConvertCalls);
        await h.Queue.ReadAsync(a.Request, CancellationToken.None);
        Assert.Equal(3, a.ReadCalls);
        Assert.Equal(1L, a.ReadMaxBytes[0]);
    }

    [Fact]
    public async Task Reserves_the_input_cap_for_an_unknown_stat_size_and_rejects_known_overflow_before_reading()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxInputBytes = 2, MaxSourceBytes = 2 });
        var a = Source("a");
        Assert.Equal("input-too-large", Assert.Throws<OfficeToPdfException>(
            () =>
            {
                _ = h.Queue.ReadAsync(
                a.Request with { Source = a.Request.Source with { Bytes = 3 } },
                CancellationToken.None);
            }).Code);
        Assert.Equal(0, a.ReadCalls);
        await h.Queue.ReadAsync(
            a.Request with { Source = a.Request.Source with { Bytes = null } }, CancellationToken.None);
        Assert.Equal(2L, a.ReadMaxBytes[0]);
    }

    [Fact]
    public async Task Evicts_least_recently_used_content_and_bounds_pre_read_aliases_independently()
    {
        await using var h = new Harness(new OfficeToPdfOptions
        {
            MaxCachedEntries = 2,
            MaxCachedBytes = 8,
            MaxSourceEntries = 1,
        });
        var a = Source("a", 1); var alias = Source("alias", 1); var b = Source("b", 2); var c = Source("c", 3);
        await h.Queue.ReadAsync(a.Request, CancellationToken.None);
        await h.Queue.ReadAsync(alias.Request, CancellationToken.None);
        await h.Queue.ReadAsync(a.Request, CancellationToken.None);
        Assert.Equal(2, a.ReadCalls);
        Assert.Equal(1, h.ConvertCalls);
        await h.Queue.ReadAsync(b.Request, CancellationToken.None);
        await h.Queue.ReadAsync(a.Request, CancellationToken.None);
        await h.Queue.ReadAsync(c.Request, CancellationToken.None);
        await h.Queue.ReadAsync(b.Request, CancellationToken.None);
        Assert.Equal(4, h.ConvertCalls);
    }

    [Fact]
    public async Task Does_not_retain_failures_or_pdfs_above_the_retention_budget()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxCachedBytes = 1 });
        var a = Source("a");
        h.Once.Enqueue((bytes, extension, signal) => Task.FromException<ConversionQueue.ConvertedDocument>(
            new InvalidOperationException("engine failure")));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await h.Queue.ReadAsync(a.Request, CancellationToken.None));
        Assert.Equal("engine failure", failure.Message);
        await h.Queue.ReadAsync(a.Request, CancellationToken.None);
        await h.Queue.ReadAsync(a.Request, CancellationToken.None);
        Assert.Equal(3, h.ConvertCalls);
    }

    [Fact]
    public async Task Evicts_every_alias_of_the_least_recently_used_pdf_while_preserving_other_aliases()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxCachedEntries = 2 });
        var a = Source("a", 1); var alias = Source("alias", 1); var b = Source("b", 2); var c = Source("c", 3);
        await h.Queue.ReadAsync(a.Request, CancellationToken.None);
        await h.Queue.ReadAsync(alias.Request, CancellationToken.None);
        await h.Queue.ReadAsync(b.Request, CancellationToken.None);
        await h.Queue.ReadAsync(c.Request, CancellationToken.None);
        await h.Queue.ReadAsync(b.Request, CancellationToken.None);
        Assert.Equal(1, b.ReadCalls);
        await h.Queue.ReadAsync(a.Request, CancellationToken.None);
        await h.Queue.ReadAsync(alias.Request, CancellationToken.None);
        Assert.Equal(2, a.ReadCalls);
        Assert.Equal(2, alias.ReadCalls);
        Assert.Equal(4, h.ConvertCalls);
    }

    [Fact]
    public async Task Keeps_a_synchronous_abort_replacement_shareable_after_the_old_conversion_settles_late()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxConcurrentConversions = 2 });
        var firstEntered = Gate(); var firstComplete = Gate<ConversionQueue.ConvertedDocument>();
        var replacementEntered = Gate(); var replacementComplete = Gate<ConversionQueue.ConvertedDocument>();
        var replacementSpawned = new TaskCompletionSource<Task<OfficeToPdfResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var a = Source("a"); var caller = new CancellationTokenSource();
        var pending = new List<Task>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            signal.Register(() =>
            {
                var work = h.Queue.ReadAsync(a.Request, CancellationToken.None).AsTask();
                pending.Add(work);
                replacementSpawned.TrySetResult(work);
            });
            firstEntered.TrySetResult();
            return firstComplete.Task;
        });
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            replacementEntered.TrySetResult();
            return replacementComplete.Task;
        });
        var first = h.Queue.ReadAsync(a.Request, caller.Token).AsTask();
        pending.Add(first);
        try
        {
            await firstEntered.Task;
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            var replacement = await replacementSpawned.Task;
            await replacementEntered.Task;
            var next = h.Queue.ReadAsync(Source("next", 2).Request, CancellationToken.None).AsTask();
            pending.Add(next);
            firstComplete.TrySetResult(Output);
            await next;
            var sameSource = h.Queue.ReadAsync(a.Request, CancellationToken.None).AsTask();
            var alias = Source("alias", 1, OfficeToPdfPriority.Background);
            var sameContent = h.Queue.ReadAsync(alias.Request, CancellationToken.None).AsTask();
            pending.Add(sameSource);
            pending.Add(sameContent);
            await WaitForAsync(() => alias.ReadCalls == 1);
            Assert.Equal(2, a.ReadCalls);
            Assert.Equal(3, h.ConvertCalls);
            replacementComplete.TrySetResult(Output);
            var results = await Task.WhenAll(replacement, sameSource, sameContent);
            Assert.Single(results.Select(result => result.CacheKey).Distinct());
        }
        finally
        {
            firstComplete.TrySetResult(Output);
            replacementComplete.TrySetResult(Output);
            await Task.WhenAll(pending.Select(Settled));
        }
    }

    [Fact]
    public async Task Separates_office_extensions_and_converter_generations_in_content_identity()
    {
        await using var h = new Harness();
        var a = Source("a");
        var first = await h.Queue.ReadAsync(a.Request, CancellationToken.None);
        var otherFormat = await h.Queue.ReadAsync(a.Request with { Extension = "pptx" }, CancellationToken.None);
        var other = new ConversionQueue(new OfficeToPdfOptions(), "replacement", h.Convert);
        try
        {
            var replacement = await other.ReadAsync(a.Request, CancellationToken.None);
            Assert.NotEqual(first.CacheKey, otherFormat.CacheKey);
            Assert.NotEqual(first.CacheKey, replacement.CacheKey);
        }
        finally
        {
            await other.DisposeAsync();
        }
    }

    [Fact]
    public async Task Reserves_the_final_reader_admission_for_foreground_interest()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxReaders = 2 });
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var a = Source("a", 1, OfficeToPdfPriority.Background);
        var background = h.Queue.ReadAsync(a.Request, CancellationToken.None).AsTask();
        await entered.Task;
        Assert.Equal("busy", Assert.Throws<OfficeToPdfException>(
            () => { _ = h.Queue.ReadAsync(a.Request, CancellationToken.None); }).Code);
        var foreground = h.Queue.ReadAsync(
            a.Request with { Priority = OfficeToPdfPriority.Foreground }, CancellationToken.None).AsTask();
        complete.TrySetResult(Output);
        await Task.WhenAll(background, foreground);
        Assert.Equal(1, a.ReadCalls);
    }

    [Fact]
    public async Task Serves_ready_pdfs_while_every_outstanding_reader_slot_is_occupied()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxReaders = 1 });
        var cached = Source("cached");
        await h.Queue.ReadAsync(cached.Request, CancellationToken.None);
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var pending = h.Queue.ReadAsync(Source("active", 2).Request, CancellationToken.None).AsTask();
        try
        {
            await entered.Task;
            var served = await h.Queue.ReadAsync(cached.Request, CancellationToken.None);
            Assert.Equal(Output.Pdf, served.Pdf);
            Assert.Equal(1, cached.ReadCalls);
            Assert.Equal(2, h.ConvertCalls);
        }
        finally
        {
            complete.TrySetResult(Output);
            await pending;
        }
    }

    [Fact]
    public async Task Keeps_background_reservations_behind_foreground_work_waiting_for_source_capacity()
    {
        await using var h = new Harness(new OfficeToPdfOptions
        {
            MaxInputBytes = 50,
            MaxSourceBytes = 60,
            MaxConcurrentConversions = 2,
        });
        var running = Source("running", 1); var foreground = Source("foreground", 2);
        var background = Source("background", 3, OfficeToPdfPriority.Background);
        var entered = Gate(); var foregroundEntered = Gate();
        var complete = Gate<ConversionQueue.ConvertedDocument>(); var foregroundComplete = Gate<ConversionQueue.ConvertedDocument>();
        var order = new List<int>();
        h.Implementation = (bytes, signal) =>
        {
            order.Add(bytes[0]);
            if (bytes[0] == 1) { entered.TrySetResult(); return complete.Task; }
            if (bytes[0] == 2) { foregroundEntered.TrySetResult(); return foregroundComplete.Task; }
            return Task.FromResult(Output);
        };
        var first = h.Queue.ReadAsync(
            running.Request with { Source = running.Request.Source with { Bytes = 15 } },
            CancellationToken.None).AsTask();
        await entered.Task;
        var next = h.Queue.ReadAsync(
            foreground.Request with { Source = foreground.Request.Source with { Bytes = 48 } },
            CancellationToken.None).AsTask();
        var speculative = h.Queue.ReadAsync(
            background.Request with { Source = background.Request.Source with { Bytes = 45 } },
            CancellationToken.None).AsTask();
        try
        {
            Assert.Equal(0, foreground.ReadCalls);
            Assert.Equal(0, background.ReadCalls);
            complete.TrySetResult(Output);
            await foregroundEntered.Task;
            Assert.Equal([1, 2], order);
        }
        finally
        {
            complete.TrySetResult(Output);
            foregroundComplete.TrySetResult(Output);
            await Task.WhenAll(new[] { first, next, speculative }.Select(Settled));
        }

        Assert.Equal([1, 2, 3], order);
    }

    [Fact]
    public async Task Starts_eligible_background_work_when_its_queued_foreground_blocker_is_cancelled()
    {
        await using var h = new Harness(new OfficeToPdfOptions
        {
            MaxInputBytes = 50,
            MaxSourceBytes = 60,
            MaxConcurrentConversions = 2,
        });
        var running = Source("running", 1); var foreground = Source("foreground", 2);
        var background = Source("background", 3, OfficeToPdfPriority.Background);
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var first = h.Queue.ReadAsync(
            running.Request with { Source = running.Request.Source with { Bytes = 15 } },
            CancellationToken.None).AsTask();
        var caller = new CancellationTokenSource();
        Task? speculative = null;
        try
        {
            await entered.Task;
            var cancelled = h.Queue.ReadAsync(
                foreground.Request with { Source = foreground.Request.Source with { Bytes = 48 } },
                caller.Token).AsTask();
            speculative = h.Queue.ReadAsync(
                background.Request with { Source = background.Request.Source with { Bytes = 45 } },
                CancellationToken.None).AsTask();
            Assert.Equal(0, background.ReadCalls);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.Equal(0, foreground.ReadCalls);
            await WaitForAsync(() => background.ReadCalls == 1);
            await speculative;
            Assert.Equal(2, h.ConvertCalls);
        }
        finally
        {
            caller.Cancel();
            complete.TrySetResult(Output);
            await Task.WhenAll(new[] { first, speculative ?? Task.CompletedTask }.Select(Settled));
        }
    }

    [Fact]
    public async Task Starts_eligible_background_work_after_a_queued_promotion_loses_its_final_foreground_reader()
    {
        await using var h = new Harness(new OfficeToPdfOptions
        {
            MaxInputBytes = 50,
            MaxSourceBytes = 60,
            MaxConcurrentConversions = 2,
        });
        var running = Source("running", 1); var promoted = Source("promoted", 2, OfficeToPdfPriority.Background);
        var background = Source("background", 3, OfficeToPdfPriority.Background);
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var first = h.Queue.ReadAsync(
            running.Request with { Source = running.Request.Source with { Bytes = 15 } },
            CancellationToken.None).AsTask();
        var callers = new[] { new CancellationTokenSource(), new CancellationTokenSource() };
        var pending = new List<Task> { first };
        try
        {
            await entered.Task;
            var request = promoted.Request with { Source = promoted.Request.Source with { Bytes = 48 } };
            pending.Add(h.Queue.ReadAsync(request, CancellationToken.None).AsTask());
            var cancelled = callers.Select(caller =>
                h.Queue.ReadAsync(request with { Priority = OfficeToPdfPriority.Foreground }, caller.Token).AsTask())
                .ToArray();
            pending.AddRange(cancelled);
            pending.Add(h.Queue.ReadAsync(
                background.Request with { Source = background.Request.Source with { Bytes = 45 } },
                CancellationToken.None).AsTask());
            Assert.Equal(0, background.ReadCalls);
            callers[0].Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled[0]);
            Assert.Equal(0, background.ReadCalls);
            callers[1].Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled[1]);
            Assert.Equal(0, promoted.ReadCalls);
            await WaitForAsync(() => background.ReadCalls == 1);
        }
        finally
        {
            foreach (var caller in callers) caller.Cancel();
            complete.TrySetResult(Output);
            await Task.WhenAll(pending.Select(Settled));
        }
    }

    [Fact]
    public async Task Counts_a_demoted_queued_prewarm_against_background_concurrency_when_it_starts()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxConcurrentConversions = 2, MaxBackgroundConversions = 1 });
        var complete = Gate<ConversionQueue.ConvertedDocument>(); var prewarmComplete = Gate<ConversionQueue.ConvertedDocument>();
        var prewarmEntered = Gate();
        h.Implementation = (bytes, signal) =>
        {
            if (bytes[0] is 1 or 2) return complete.Task;
            if (bytes[0] == 3)
            {
                prewarmEntered.TrySetResult();
                return prewarmComplete.Task;
            }

            return Task.FromResult(Output);
        };
        var first = h.Queue.ReadAsync(Source("first", 1).Request, CancellationToken.None).AsTask();
        var second = h.Queue.ReadAsync(Source("second", 2).Request, CancellationToken.None).AsTask();
        var prewarm = Source("promoted", 3, OfficeToPdfPriority.Background);
        var other = Source("other", 4, OfficeToPdfPriority.Background);
        var warming = h.Queue.ReadAsync(prewarm.Request, CancellationToken.None).AsTask();
        var waiting = h.Queue.ReadAsync(other.Request, CancellationToken.None).AsTask();
        var caller = new CancellationTokenSource();
        var cancelled = h.Queue.ReadAsync(
            prewarm.Request with { Priority = OfficeToPdfPriority.Foreground }, caller.Token).AsTask();
        try
        {
            Assert.Equal(0, prewarm.ReadCalls);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            complete.TrySetResult(Output);
            await prewarmEntered.Task;
            await h.Queue.ReadAsync(Source("foreground", 5).Request, CancellationToken.None);
            Assert.Equal(0, other.ReadCalls);
        }
        finally
        {
            caller.Cancel();
            complete.TrySetResult(Output);
            prewarmComplete.TrySetResult(Output);
            await Task.WhenAll(new[] { first, second, warming, waiting, cancelled }.Select(Settled));
        }
    }

    [Fact]
    public async Task Releases_source_indexes_when_the_last_reader_for_each_digest_shared_path_leaves()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxReaders = 2, MaxSourceEntries = 2 });
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var retained = Source("retained");
        var first = h.Queue.ReadAsync(retained.Request, CancellationToken.None).AsTask();
        await entered.Task;
        var retainedKey = Serialize("retained");
        try
        {
            for (var index = 0; index < 5; index++)
            {
                var alias = Source($"cancelled-{index}");
                var caller = new CancellationTokenSource();
                var joined = h.Queue.ReadAsync(alias.Request, caller.Token).AsTask();
                await WaitForAsync(() => h.Queue.InspectSources(Serialize($"cancelled-{index}")).OwnerSources == 2);
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => joined);
                Assert.Equal(1, h.Queue.InspectSources(retainedKey).IndexCount);
                Assert.Equal(1, h.Queue.InspectSources(retainedKey).OwnerSources);
            }

            Assert.Equal(1, h.ConvertCalls);
        }
        finally
        {
            complete.TrySetResult(Output);
            await first;
        }
    }

    [Fact]
    public async Task Rereads_a_cancelled_source_on_reopen_while_sharing_its_running_or_completed_conversion()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxReaders = 2, MaxSourceEntries = 2 });
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var first = h.Queue.ReadAsync(Source("retained").Request, CancellationToken.None).AsTask();
        var reopened = Source("reopened");
        try
        {
            await entered.Task;
            for (var count = 1; count <= 2; count++)
            {
                var caller = new CancellationTokenSource();
                var cancelled = h.Queue.ReadAsync(reopened.Request, caller.Token).AsTask();
                try
                {
                    await WaitForAsync(() => reopened.ReadCalls == count);
                }
                finally
                {
                    caller.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
                }
            }

            complete.TrySetResult(Output);
            await first;
            await h.Queue.ReadAsync(reopened.Request, CancellationToken.None);
            Assert.Equal(3, reopened.ReadCalls);
            await h.Queue.ReadAsync(reopened.Request, CancellationToken.None);
            Assert.Equal(3, reopened.ReadCalls);
            Assert.Equal(1, h.ConvertCalls);
        }
        finally
        {
            complete.TrySetResult(Output);
            await Settled(first);
        }
    }

    [Fact]
    public async Task Keeps_speculative_admission_occupied_after_promotion_while_allowing_other_foreground_work()
    {
        await using var h = new Harness(new OfficeToPdfOptions { MaxConcurrentConversions = 2, MaxBackgroundConversions = 1 });
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var original = Source("original", 1, OfficeToPdfPriority.Background);
        var waiting = Source("waiting", 2, OfficeToPdfPriority.Background);
        var first = h.Queue.ReadAsync(original.Request, CancellationToken.None).AsTask();
        await entered.Task;
        var promoted = h.Queue.ReadAsync(
            original.Request with { Priority = OfficeToPdfPriority.Foreground }, CancellationToken.None).AsTask();
        var speculative = h.Queue.ReadAsync(waiting.Request, CancellationToken.None).AsTask();
        try
        {
            await h.Queue.ReadAsync(Source("requested", 3).Request, CancellationToken.None);
            Assert.Equal(0, waiting.ReadCalls);
        }
        finally
        {
            complete.TrySetResult(Output);
            await Task.WhenAll(first, promoted, speculative);
        }

        Assert.Equal(1, waiting.ReadCalls);
    }

    [Fact]
    public async Task Classifies_provider_disposal_independently_from_caller_cancellation()
    {
        var h = new Harness();
        var entered = Gate(); var complete = Gate<ConversionQueue.ConvertedDocument>();
        h.Once.Enqueue((bytes, extension, signal) =>
        {
            entered.TrySetResult();
            return complete.Task;
        });
        var pending = h.Queue.ReadAsync(Source("active").Request, CancellationToken.None).AsTask();
        await entered.Task;
        var closing = h.Queue.DisposeAsync();
        try
        {
            var unavailable = await Assert.ThrowsAsync<OfficeToPdfException>(() => pending);
            Assert.Equal("unavailable", unavailable.Code);
            Assert.Equal("unavailable", Assert.Throws<OfficeToPdfException>(
                () => { _ = h.Queue.ReadAsync(Source("later").Request, CancellationToken.None); }).Code);
        }
        finally
        {
            complete.TrySetResult(Output);
            await closing;
        }
    }

    private static string Serialize(string key) => JsonSerializer.Serialize(new[] { key, "v1", "docx" });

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
            // allSettled：单条 pending 的失败由用例自己断言。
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

    private static TestSource Source(
        string key, byte content = 1, OfficeToPdfPriority priority = OfficeToPdfPriority.Foreground)
        => new(key, content, priority);

    /// <summary>上游 <c>source()</c> 的可控源：记 read 次数与 maxBytes 实参，支持一次性/常驻实现。</summary>
    private sealed class TestSource
    {
        private readonly byte _content;

        internal TestSource(string key, byte content, OfficeToPdfPriority priority)
        {
            _content = content;
            Request = new OfficeToPdfRequest("docx", priority, new OfficeToPdfSource(key, "v1", 1, Read));
        }

        internal OfficeToPdfRequest Request { get; }
        internal int ReadCalls { get; private set; }
        internal List<long> ReadMaxBytes { get; } = [];
        internal Func<CancellationToken, long, ValueTask<OfficeSourceRead>>? ReadImplementation { get; set; }
        internal Queue<Func<CancellationToken, long, ValueTask<OfficeSourceRead>>> NextReads { get; } = new();

        private ValueTask<OfficeSourceRead> Read(CancellationToken cancellation, long maxBytes)
        {
            ReadCalls++;
            ReadMaxBytes.Add(maxBytes);
            if (NextReads.Count > 0)
            {
                return NextReads.Dequeue()(cancellation, maxBytes);
            }

            return ReadImplementation?.Invoke(cancellation, maxBytes)
                ?? ValueTask.FromResult(new OfficeSourceRead([_content], "v1"));
        }
    }

    /// <summary>上游 <c>harness()</c>：队列 + 可编排的 convert 委托。</summary>
    private sealed class Harness : IAsyncDisposable
    {
        internal Harness(OfficeToPdfOptions? config = null, string generation = "test")
        {
            Queue = new ConversionQueue(config ?? new OfficeToPdfOptions(), generation, Convert);
        }

        internal ConversionQueue Queue { get; }
        internal int ConvertCalls { get; private set; }
        internal Queue<Func<byte[], string, CancellationToken, Task<ConversionQueue.ConvertedDocument>>> Once { get; } = new();
        internal Func<byte[], CancellationToken, Task<ConversionQueue.ConvertedDocument>>? Implementation { get; set; }

        internal Task<ConversionQueue.ConvertedDocument> Convert(byte[] bytes, string extension, CancellationToken cancellation)
        {
            ConvertCalls++;
            if (Once.Count > 0)
            {
                return Once.Dequeue()(bytes, extension, cancellation);
            }

            return Implementation?.Invoke(bytes, cancellation) ?? Task.FromResult(Output);
        }

        public async ValueTask DisposeAsync() => await Queue.DisposeAsync();
    }
}
