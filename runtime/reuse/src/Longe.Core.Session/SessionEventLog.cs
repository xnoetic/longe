using System.Collections;
using Longe.Core;

namespace Longe.Core.Session;

/// <summary>
/// Append-only committed event storage whose prefixes are O(1) immutable snapshots.
/// </summary>
/// <remarks>
/// 事件按固定大小分段存放，分段数组一旦分配就不再搬迁；只有分段目录在增长时换成更大的
/// 副本。已发布的前缀因此永远指向不会被改写的槽位：快照只需捕获目录引用与长度，
/// 不复制事件。写入由所属 <see cref="InMemorySession"/> 的锁串行化；快照在同一锁内
/// 创建，之后可无锁跨线程读取。
/// </remarks>
internal sealed class SessionEventLog
{
    private const int ChunkShift = 10;
    private const int ChunkSize = 1 << ChunkShift;
    private const int ChunkMask = ChunkSize - 1;

    private SessionEvent[][] _chunks = new SessionEvent[4][];
    private long _baseOffset;
    private long _nextOffset;
    private long _baseChunkIndex;

    /// <summary>Gets the number of committed events.</summary>
    public long Count => _nextOffset;

    /// <summary>Gets the first retained absolute position.</summary>
    public long BaseOffset => _baseOffset;

    /// <summary>Gets one committed event by position.</summary>
    public SessionEvent this[long index]
    {
        get
        {
            if (index < _baseOffset || index >= _nextOffset)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return _chunks[checked((int)((index >> ChunkShift) - _baseChunkIndex))][(int)index & ChunkMask]
                ?? throw new InvalidOperationException($"Session event at offset {index} has been released.");
        }
    }

    /// <summary>Appends one committed event at position <see cref="Count"/>.</summary>
    public void Add(SessionEvent item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var chunkIndex = checked((int)((_nextOffset >> ChunkShift) - _baseChunkIndex));
        if (chunkIndex == _chunks.Length)
        {
            // 旧目录仍被既有快照引用：复制分段引用而不是原地扩容。
            var grown = new SessionEvent[Math.Max(4, _chunks.Length * 2)][];
            Array.Copy(_chunks, grown, _chunks.Length);
            _chunks = grown;
        }

        var chunk = _chunks[chunkIndex] ??= new SessionEvent[ChunkSize];
        chunk[(int)_nextOffset & ChunkMask] = item;
        _nextOffset++;
    }

    /// <summary>Captures the immutable range <c>[start, start + count)</c> of the committed prefix.</summary>
    public IReadOnlyList<SessionEvent> Snapshot(long start, int count)
    {
        if (start < _baseOffset)
        {
            throw new InvalidOperationException($"Session history before offset {_baseOffset} has been released.");
        }

        if (count < 0 || start > _nextOffset - count)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        return count == 0
            ? Array.Empty<SessionEvent>()
            : new View(_chunks, _baseChunkIndex, start, count);
    }

    /// <summary>Releases retained references before an absolute durable boundary.</summary>
    public void ReleaseBefore(long nextOffset)
    {
        if (nextOffset < _baseOffset || nextOffset > _nextOffset)
        {
            throw new ArgumentOutOfRangeException(nameof(nextOffset));
        }

        if (nextOffset == _baseOffset)
        {
            return;
        }

        var firstChunk = nextOffset >> ChunkShift;
        var inChunk = (int)nextOffset & ChunkMask;
        var removeChunks = checked((int)Math.Min(_chunks.Length, Math.Max(0, firstChunk - _baseChunkIndex)));
        var replacement = _chunks.Skip(removeChunks).ToArray();
        if (inChunk > 0 && replacement.Length > 0 && replacement[0] is { } existing)
        {
            var retained = (SessionEvent[])existing.Clone();
            Array.Clear(retained, 0, inChunk);
            replacement[0] = retained;
        }

        _chunks = replacement.Length == 0 ? new SessionEvent[4][] : replacement;
        _baseChunkIndex = firstChunk;
        _baseOffset = nextOffset;
    }

    /// <summary>
    /// Immutable window over published chunks. Implements <see cref="IList{T}"/> so LINQ's
    /// indexed fast paths (reverse <c>LastOrDefault</c>, <c>CopyTo</c>-based <c>ToArray</c>) apply.
    /// </summary>
    private sealed class View(SessionEvent[][] chunks, long baseChunkIndex, long start, int count)
        : IReadOnlyList<SessionEvent>, IList<SessionEvent>
    {
        public int Count => count;

        public bool IsReadOnly => true;

        public SessionEvent this[int index]
        {
            get
            {
                if ((uint)index >= (uint)count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                var position = start + index;
                var chunkIndex = checked((int)((position >> ChunkShift) - baseChunkIndex));
                return chunks[chunkIndex][position & ChunkMask]
                    ?? throw new InvalidOperationException($"Session event at offset {position} has been released.");
            }
        }

        SessionEvent IList<SessionEvent>.this[int index]
        {
            get => this[index];
            set => throw ReadOnly();
        }

        public int IndexOf(SessionEvent item)
        {
            for (var index = 0; index < count; index++)
            {
                if (ReferenceEquals(this[index], item))
                {
                    return index;
                }
            }

            return -1;
        }

        public bool Contains(SessionEvent item) => IndexOf(item) >= 0;

        public void CopyTo(SessionEvent[] array, int arrayIndex)
        {
            ArgumentNullException.ThrowIfNull(array);
            ArgumentOutOfRangeException.ThrowIfNegative(arrayIndex);
            if (array.Length - arrayIndex < count)
            {
                throw new ArgumentException("The destination array is too small.", nameof(array));
            }

            var copied = 0;
            while (copied < count)
            {
                var position = start + copied;
                var offset = position & ChunkMask;
                var length = checked((int)Math.Min(ChunkSize - offset, count - copied));
                var chunkIndex = checked((int)((position >> ChunkShift) - baseChunkIndex));
                Array.Copy(chunks[chunkIndex], offset, array, arrayIndex + copied, length);
                copied += length;
            }
        }

        public IEnumerator<SessionEvent> GetEnumerator()
        {
            for (var index = 0; index < count; index++)
            {
                var position = start + index;
                var chunkIndex = checked((int)((position >> ChunkShift) - baseChunkIndex));
                yield return chunks[chunkIndex][position & ChunkMask]
                    ?? throw new InvalidOperationException($"Session event at offset {position} has been released.");
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        void IList<SessionEvent>.Insert(int index, SessionEvent item) => throw ReadOnly();

        void IList<SessionEvent>.RemoveAt(int index) => throw ReadOnly();

        void ICollection<SessionEvent>.Add(SessionEvent item) => throw ReadOnly();

        void ICollection<SessionEvent>.Clear() => throw ReadOnly();

        bool ICollection<SessionEvent>.Remove(SessionEvent item) => throw ReadOnly();

        private static NotSupportedException ReadOnly()
            => new("A session event snapshot is immutable.");
    }
}
