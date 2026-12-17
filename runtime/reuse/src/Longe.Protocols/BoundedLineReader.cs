using System.Text;

namespace Longe.Protocols;

/// <summary>读取 UTF-8 行帧时超过配置字节上限。</summary>
public sealed class FrameOverflowException(int maxFrameBytes)
    : IOException($"frame exceeded the {maxFrameBytes}-byte single-line limit");

/// <summary>从字节流读取受 UTF-8 字节上限约束的文本行。</summary>
public sealed class BoundedLineReader
{
    /// <summary>默认的单行上限（4 MiB UTF-8 字节）。</summary>
    public const int DefaultMaxLineBytes = 4 * 1024 * 1024;

    private readonly Stream _stream;
    private readonly int _maxLineBytes;
    private readonly byte[] _buffer = new byte[8192];
    private int _buffered;
    private int _cursor;
    private bool _firstLine = true;

    /// <summary>创建有界 UTF-8 行读取器。</summary>
    /// <param name="stream">源字节流；读取器不拥有该流。</param>
    /// <param name="maxLineBytes">单行 UTF-8 字节上限。</param>
    public BoundedLineReader(Stream stream, int maxLineBytes = DefaultMaxLineBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
        {
            throw new ArgumentException("The stream must be readable.", nameof(stream));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineBytes);
        _stream = stream;
        _maxLineBytes = maxLineBytes;
    }

    /// <summary>读取下一行；EOF 时交出未终结的尾行，空 EOF 返回 <see langword="null"/>。</summary>
    public async ValueTask<string?> ReadLineAsync(CancellationToken cancellation = default)
        => (await ReadLineWithByteCountAsync(cancellation).ConfigureAwait(false))?.Text;

    /// <summary>读取下一行并返回该行实际消耗的 UTF-8 字节数（包含行分隔符）。</summary>
    public async ValueTask<BoundedLine?> ReadLineWithByteCountAsync(
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var line = new byte[Math.Min(256, _maxLineBytes)];
        var lineLength = 0;
        long byteCount = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_cursor >= _buffered)
            {
                _buffered = await _stream.ReadAsync(_buffer, cancellation).ConfigureAwait(false);
                _cursor = 0;
                if (_buffered == 0)
                {
                    return lineLength == 0
                        ? null
                        : new BoundedLine(Decode(line, lineLength), byteCount + lineLength);
                }
            }

            var segment = _buffer.AsSpan(_cursor, _buffered - _cursor);
            var separatorOffset = segment.IndexOfAny((byte)'\r', (byte)'\n');
            var pieceLength = separatorOffset < 0 ? segment.Length : separatorOffset;
            if ((long)lineLength + pieceLength > _maxLineBytes)
            {
                throw new FrameOverflowException(_maxLineBytes);
            }

            if (pieceLength > 0)
            {
                var required = lineLength + pieceLength;
                if (required > line.Length)
                {
                    var capacity = (int)Math.Min(
                        _maxLineBytes,
                        Math.Max((long)required, (long)line.Length * 2));
                    Array.Resize(ref line, capacity);
                }

                segment[..pieceLength].CopyTo(line.AsSpan(lineLength, pieceLength));
                lineLength = required;
            }

            _cursor += pieceLength;
            if (separatorOffset < 0)
            {
                continue;
            }

            var separator = _buffer[_cursor++];
            byteCount++;
            if (separator == (byte)'\r')
            {
                if (_cursor >= _buffered)
                {
                    _buffered = await _stream.ReadAsync(_buffer, cancellation).ConfigureAwait(false);
                    _cursor = 0;
                }

                if (_cursor < _buffered && _buffer[_cursor] == (byte)'\n')
                {
                    _cursor++;
                    byteCount++;
                }
            }

            return new BoundedLine(Decode(line, lineLength), byteCount + lineLength);
        }
    }

    private string Decode(byte[] bytes, int length)
    {
        var text = Encoding.UTF8.GetString(bytes, 0, length);
        if (!_firstLine)
        {
            return text;
        }

        _firstLine = false;
        return text.StartsWith('\uFEFF') ? text[1..] : text;
    }
}

/// <summary>一行及其在输入流中占用的 UTF-8 字节数。</summary>
/// <param name="Text">UTF-8 解码后的行文本。</param>
/// <param name="ByteCount">消耗的字节数，含 CR/LF 分隔符（若存在）。</param>
public sealed record BoundedLine(string Text, long ByteCount);
