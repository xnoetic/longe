using Longe.Protocols;

namespace Longe.Llm;

/// <summary>One parsed server-sent-event frame.</summary>
/// <param name="Event">The <c>event:</c> field, or <c>null</c> when absent (the default message event).</param>
/// <param name="Data">All <c>data:</c> lines of the frame joined with <c>\n</c>.</param>
public sealed record SseEvent(string? Event, string Data);

/// <summary>
/// Incremental server-sent-events parser (the transport half of OpenAI-style
/// streaming APIs). Frames are delimited by blank lines; <c>event:</c>,
/// <c>data:</c> and comment lines (<c>:…</c>) per the SSE spec, <c>id:</c> and
/// <c>retry:</c> ignored. Handles CRLF and events split across reads.
/// </summary>
public static class SseParser
{
    /// <summary>Parses a byte stream into SSE frames as they arrive.</summary>
    /// <param name="stream">The UTF-8 SSE byte stream.</param>
    /// <param name="cancellation">Caller cancellation.</param>
    /// <param name="idleTimeout">Optional maximum wait for each next line.</param>
    /// <param name="maxEventBytes">可选的每个事件 UTF-8 字节上限，包含字段行与分隔符。</param>
    /// <returns>The completed SSE frames in transport order.</returns>
    public static async IAsyncEnumerable<SseEvent> ParseAsync(
        Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellation = default,
        TimeSpan? idleTimeout = null,
        int? maxEventBytes = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (idleTimeout is not null && idleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(idleTimeout));
        }

        if (maxEventBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEventBytes));
        }

        using var reader = new SseLineReader(stream, maxEventBytes);
        string? eventName = null;
        var data = new List<string>();
        long eventBytes = 0;

        while (await reader.ReadLineAsync(cancellation, idleTimeout).ConfigureAwait(false) is { } line)
        {
            if (maxEventBytes is { } maxBytes)
            {
                if (line.ByteCount > maxBytes - eventBytes)
                {
                    throw new FrameOverflowException(maxBytes);
                }

                eventBytes += line.ByteCount;
            }

            if (line.Text.Length == 0)
            {
                // Blank line: dispatch the accumulated frame.
                if (data.Count > 0)
                {
                    yield return new SseEvent(eventName, string.Join("\n", data));
                }

                eventName = null;
                data.Clear();
                eventBytes = 0;
                continue;
            }

            if (line.Text[0] == ':')
            {
                continue; // comment / keepalive
            }

            var colon = line.Text.IndexOf(':');
            var field = colon < 0 ? line.Text : line.Text[..colon];
            // Per the SSE spec a single leading space after the colon is
            // removed; further spaces are payload.
            var value = colon < 0 ? "" : line.Text[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }

            switch (field)
            {
                case "event":
                    eventName = value;
                    break;
                case "data":
                    data.Add(value);
                    break;
                    // "id" and "retry" carry no meaning for chat streaming; ignore.
            }
        }

        // EOF before the blank-line delimiter leaves the final event incomplete.
    }

    private readonly record struct SseLine(string Text, long ByteCount);

    private sealed class SseLineReader : IDisposable
    {
        private readonly BoundedLineReader? _bounded;
        private readonly StreamReader? _unbounded;

        public SseLineReader(Stream stream, int? maxEventBytes)
        {
            if (maxEventBytes is { } maxBytes)
            {
                _bounded = new BoundedLineReader(stream, maxBytes);
            }
            else
            {
                _unbounded = new StreamReader(stream, leaveOpen: true);
            }
        }

        public async ValueTask<SseLine?> ReadLineAsync(CancellationToken cancellation, TimeSpan? idleTimeout)
        {
            if (idleTimeout is null)
            {
                return await ReadCoreAsync(cancellation).ConfigureAwait(false);
            }

            using var idleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            idleCancellation.CancelAfter(idleTimeout.Value);
            try
            {
                return await ReadCoreAsync(idleCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error)
                when (!cancellation.IsCancellationRequested && idleCancellation.IsCancellationRequested)
            {
                throw new TimeoutException($"SSE stream was idle for {idleTimeout.Value.TotalMilliseconds:g} ms.", error);
            }
        }

        private async ValueTask<SseLine?> ReadCoreAsync(CancellationToken cancellation)
        {
            if (_bounded is not null)
            {
                var line = await _bounded.ReadLineWithByteCountAsync(cancellation).ConfigureAwait(false);
                return line is null ? null : new SseLine(line.Text, line.ByteCount);
            }

#if NET10_0_OR_GREATER
            var text = await _unbounded!.ReadLineAsync(cancellation).ConfigureAwait(false);
#else
            var text = await _unbounded!.ReadLineAsync().WaitAsync(cancellation).ConfigureAwait(false);
#endif
            return text is null ? null : new SseLine(text, 0);
        }

        public void Dispose() => _unbounded?.Dispose();
    }
}
