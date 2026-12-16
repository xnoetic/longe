using System.Text;
using Longe.Protocols;

namespace Longe.Protocols.Tests;

public sealed class BoundedLineReaderTests
{
    [Fact]
    public async Task Reads_multiple_lines_and_eof_tail_from_one_buffer()
    {
        var reader = Create("one\r\ntwo\nthree");

        Assert.Equal("one", await reader.ReadLineAsync());
        Assert.Equal("two", await reader.ReadLineAsync());
        Assert.Equal("three", await reader.ReadLineAsync());
        Assert.Null(await reader.ReadLineAsync());
    }

    [Fact]
    public async Task Enforces_utf8_byte_limit_at_boundary()
    {
        var exact = new BoundedLineReader(new MemoryStream(Encoding.UTF8.GetBytes("éé")), 4);
        Assert.Equal("éé", await exact.ReadLineAsync());

        var oversized = new BoundedLineReader(new MemoryStream(Encoding.UTF8.GetBytes("ééé")), 4);
        await Assert.ThrowsAsync<FrameOverflowException>(async () => await oversized.ReadLineAsync());
    }

    [Fact]
    public async Task Reports_actual_crlf_byte_count()
    {
        var reader = Create("x\r\n\r\n");
        var first = await reader.ReadLineWithByteCountAsync();
        var second = await reader.ReadLineWithByteCountAsync();

        Assert.Equal(new BoundedLine("x", 3), first);
        Assert.Equal(new BoundedLine("", 2), second);
    }

    [Fact]
    public async Task Honors_pre_cancelled_reads()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Create("line").ReadLineAsync(cancellation.Token));
    }

    [Fact]
    public async Task Pre_cancelled_read_does_not_consume_buffered_leftover()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("first\nsecond\n"));
        var reader = new BoundedLineReader(stream);
        Assert.Equal("first", await reader.ReadLineAsync());

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await reader.ReadLineAsync(cancellation.Token));
        Assert.Equal("second", await reader.ReadLineAsync());
    }

    [Fact]
    public async Task Preserves_split_utf8_and_crlf_across_short_reads()
    {
        var reader = new BoundedLineReader(new ChunkedReadStream(Encoding.UTF8.GetBytes("é\r\nnext"), 1), 16);

        Assert.Equal(new BoundedLine("é", 4), await reader.ReadLineWithByteCountAsync());
        Assert.Equal(new BoundedLine("next", 4), await reader.ReadLineWithByteCountAsync());
    }

    [Fact]
    public async Task Rejects_unterminated_line_as_soon_as_it_exceeds_the_byte_limit()
    {
        var reader = new BoundedLineReader(new ChunkedReadStream(Encoding.UTF8.GetBytes(new string('x', 17)), 3), 16);

        await Assert.ThrowsAsync<FrameOverflowException>(async () => await reader.ReadLineAsync());
    }

    [Fact]
    public async Task Cancels_an_in_flight_read()
    {
        var reader = new BoundedLineReader(new BlockingReadStream());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(10));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await reader.ReadLineAsync(cancellation.Token));
    }

    private sealed class ChunkedReadStream(byte[] content, int chunkSize) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => content.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(Math.Min(chunkSize, buffer.Length), content.Length - _offset);
            content.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return ValueTask.FromResult(count);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
    }

    private static BoundedLineReader Create(string text)
        => new(new MemoryStream(Encoding.UTF8.GetBytes(text)));
}
