namespace Longe.Terminal;

/// <summary>
/// S-46. The latest output of one terminal, in memory only. Readers keep their own position. One
/// that falls behind gets the retained screen again instead of an ever longer queue.
/// </summary>
internal sealed class OutputRing(int capacity=1024*1024)
{
    private byte[] data=new byte[Math.Min(capacity,16*1024)];
    private readonly Lock gate=new();
    private long start,end;

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        lock (gate)
        {
            if (bytes.Length>capacity)
            {
                start=end+=bytes.Length-capacity;
                bytes=bytes[^capacity..];
            }
            var length=(int)(end-start);
            if (data.Length<capacity && length+bytes.Length>data.Length)
            {
                var larger=new byte[Math.Min(capacity,Math.Max(data.Length*2,length+bytes.Length))];
                for (var at=start;at<end;at++) larger[at%larger.Length]=data[at%data.Length];
                data=larger;
            }
            foreach (var b in bytes) data[end++%data.Length]=b;
            start=Math.Max(start,end-data.Length);
        }
    }

    /// <summary>Bytes after <paramref name="from"/>. Reset: some were dropped, so start from a clean screen.</summary>
    internal (byte[] Bytes,long Next,bool Reset) Read(long from,int limit)
    {
        lock (gate)
        {
            var reset=from<start;
            var at=reset ? start : from;
            // The oldest retained byte can sit inside a control sequence. Begin at the next line.
            if (reset && start>0)
                for (var i=start;i<Math.Min(end,start+4096);i++)
                    if (data[i%data.Length]==(byte)'\n') { at=i+1; break; }
            var copy=new byte[Math.Min(limit,end-at)];
            for (var i=0;i<copy.Length;i++) copy[i]=data[(at+i)%data.Length];
            return (copy,at+copy.Length,reset);
        }
    }
}
