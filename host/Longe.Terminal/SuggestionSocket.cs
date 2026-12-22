using System.Net.Sockets;
using System.Text;

namespace Longe.Terminal;

/// <summary>
/// S-48. How one shell asks for a model suggestion. A Unix socket inside that terminal's owner-only
/// directory: no port, and no access for another account. It takes one command line and returns one
/// continuation. It cannot read the screen, type, open a terminal or change a setting.
/// </summary>
internal sealed class SuggestionSocket : IAsyncDisposable
{
    private enum Lifecycle { Listening, Disposing, Disposed }

    internal const string Name="s";
    private const int MaxLine=16*1024;
    private static readonly UTF8Encoding Utf8=new(false,true);
    private readonly Func<string,CancellationToken,Task<string?>> answer;
    private readonly Socket listener;
    private readonly CancellationTokenSource stop=new();
    private readonly Lock gate=new();
    private readonly Dictionary<long,Task> active=new();
    private readonly Task loop;
    private long serveSeq;
    private Lifecycle lifecycle=Lifecycle.Listening;
    private Task? disposeTask;
    private CancellationTokenSource? latest;

    private SuggestionSocket(Socket bound,Func<string,CancellationToken,Task<string?>> reply)
    {
        listener=bound;
        answer=reply;
        loop=Task.Run(AcceptAsync);
    }

    /// <summary>Null when the path is too long for a socket. The shell then has local suggestions only.</summary>
    internal static SuggestionSocket? Open(string directory,Func<string,CancellationToken,Task<string?>> reply)
    {
        if (OperatingSystem.IsWindows()) return null;
        var path=Path.Combine(directory,Name);
        if (Encoding.UTF8.GetByteCount(path)>100) return null;
        var socket=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            socket.Listen(8);
            return new(socket,reply);
        }
        catch { socket.Dispose(); throw; }
    }

    private async Task AcceptAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            Socket client;
            try { client=await listener.AcceptAsync(stop.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
            // Only the newest line matters. An older request has already lost its place on screen.
            CancellationTokenSource? previous;
            CancellationTokenSource mine;
            long key;
            TaskCompletionSource done;
            lock (gate)
            {
                if (lifecycle!=Lifecycle.Listening)
                {
                    client.Dispose();
                    return;
                }
                mine=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                previous=latest;
                latest=mine;
                key=++serveSeq;
                done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                active[key]=done.Task;
            }
            _=RunServeAsync(key,client,mine,done);
            if (previous!=null)
            {
                try { await previous.CancelAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task RunServeAsync(long key,Socket client,CancellationTokenSource mine,TaskCompletionSource done)
    {
        try { await ServeAsync(client,mine).ConfigureAwait(false); }
        finally
        {
            lock (gate) active.Remove(key);
            done.TrySetResult();
        }
    }

    private async Task ServeAsync(Socket client,CancellationTokenSource mine)
    {
        Task? left=null;
        try
        {
            using (client)
            {
                try
                {
                    using var arrival=CancellationTokenSource.CreateLinkedTokenSource(mine.Token);
                    arrival.CancelAfter(TimeSpan.FromSeconds(2));
                    var buffer=new byte[MaxLine];
                    var size=0;
                    while (Array.IndexOf(buffer,(byte)0,0,size)<0)
                    {
                        if (size==buffer.Length) return;
                        var n=await client.ReceiveAsync(buffer.AsMemory(size),arrival.Token).ConfigureAwait(false);
                        if (n==0) return;
                        size+=n;
                    }
                    var line=Utf8.GetString(buffer,0,Array.IndexOf(buffer,(byte)0));
                    // The shell drops the connection as soon as the next key arrives.
                    left=WatchAsync(client,mine);
                    var text=await answer(line,mine.Token).ConfigureAwait(false);
                    if (!mine.IsCancellationRequested)
                        await client.SendAsync(Utf8.GetBytes((text ?? "")+"\0"),mine.Token).ConfigureAwait(false);
                    client.Shutdown(SocketShutdown.Send);
                    await left.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException or
                    DecoderFallbackException or TimeoutException) { }
            }
            // Client socket is now disposed, so any still-running WatchAsync unblocks immediately.
            try { await mine.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            if (left!=null)
            {
                try { await left.ConfigureAwait(false); }
                catch { }
            }
        }
        finally
        {
            lock (gate) if (ReferenceEquals(latest,mine)) latest=null;
            mine.Dispose();
        }
    }

    private static async Task WatchAsync(Socket client,CancellationTokenSource mine)
    {
        try
        {
            var rest=new byte[64];
            while (await client.ReceiveAsync(rest,mine.Token).ConfigureAwait(false)>0) { }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
        try { await mine.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
    }

    public ValueTask DisposeAsync()
    {
        Task? existing=null;
        TaskCompletionSource? gateTcs=null;
        lock (gate)
        {
            if (lifecycle==Lifecycle.Disposed) return ValueTask.CompletedTask;
            if (lifecycle==Lifecycle.Disposing) existing=disposeTask!;
            else
            {
                lifecycle=Lifecycle.Disposing;
                gateTcs=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                disposeTask=gateTcs.Task;
            }
        }
        if (existing!=null) return new ValueTask(existing);
        return new ValueTask(RunDisposeAsync(gateTcs!));
    }

    private async Task RunDisposeAsync(TaskCompletionSource gateTcs)
    {
        try { await DisposeCoreAsync().ConfigureAwait(false); }
        catch (Exception ex) { gateTcs.TrySetException(ex); throw; }
        gateTcs.TrySetResult();
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await stop.CancelAsync().ConfigureAwait(false);
            listener.Dispose();
            await loop.ConfigureAwait(false);
            Task[] inflight;
            lock (gate) inflight=active.Values.ToArray();
            if (inflight.Length>0) await Task.WhenAll(inflight).ConfigureAwait(false);
        }
        finally
        {
            stop.Dispose();
            lock (gate) lifecycle=Lifecycle.Disposed;
        }
    }
}

/// <summary>bash and fish have no socket of their own, so they start this briefly on Ctrl+G.</summary>
public static class SuggestionClient
{
    public static async Task<int> RunAsync(string directory,Stream input,Stream output)
    {
        try
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var line=new MemoryStream();
            await input.CopyToAsync(line,limit.Token);
            if (line.Length is 0 or >8192) return 0;
            using var socket=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(directory,SuggestionSocket.Name)),limit.Token);
            line.WriteByte(0);
            await socket.SendAsync(line.ToArray(),limit.Token);
            var buffer=new byte[4096];
            int n;
            while ((n=await socket.ReceiveAsync(buffer,limit.Token))>0)
            {
                var end=Array.IndexOf(buffer,(byte)0,0,n);
                await output.WriteAsync(buffer.AsMemory(0,end<0 ? n : end),limit.Token);
                if (end>=0) break;
            }
        }
        // The shell shows whatever this prints. A failure is simply no suggestion.
        catch (Exception e) when (e is OperationCanceledException or SocketException or IOException or ArgumentException) { }
        return 0;
    }
}
