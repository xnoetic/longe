using System.Threading.Channels;

namespace Longe.Terminal;

/// <summary>
/// S-45. One shell and everything it started in its own terminal session. Ending it signals that
/// session only, found by session number, never by name.
/// </summary>
internal sealed class TerminalProcess
{
    private const int MaxPending=1024*1024;
    private readonly Action<ReadOnlySpan<byte>> output;
    private readonly TimeSpan grace;
    private readonly int master;
    private readonly Lock gate=new();
    private readonly Channel<byte[]> input=Channel.CreateUnbounded<byte[]>(new() {SingleReader=true});
    private readonly Thread reader,waiter;
    private readonly Task writer;
    private readonly TaskCompletionSource<int?> finished=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long pending;
    private volatile bool stopping;
    private bool reaped,gone,closing;

    internal int Pid { get; }
    /// <summary>Completes after the shell is reaped, its session is empty and its last output was delivered.</summary>
    internal Task<int?> Finished=>finished.Task;

    internal TerminalProcess(string shell,IReadOnlyList<string> args,IReadOnlyDictionary<string,string> env,
        string directory,int cols,int rows,Action<ReadOnlySpan<byte>> onOutput,TimeSpan? patience=null)
    {
        output=onOutput;
        grace=patience ?? TimeSpan.FromSeconds(1);
        var spawned=PosixPty.Spawn(shell,args,env,directory,cols,rows);
        master=spawned.Master;
        Pid=spawned.Pid;
        reader=new Thread(ReadLoop) {IsBackground=true,Name="terminal-read"};
        waiter=new Thread(WaitLoop) {IsBackground=true,Name="terminal-wait"};
        reader.Start();
        writer=Task.Run(WriteLoop);
        waiter.Start();
    }

    /// <summary>False when the program has not read the last mebibyte, or the terminal ended.</summary>
    internal bool Write(byte[] data)
    {
        if (stopping) return false;
        if (Interlocked.Add(ref pending,data.Length)>MaxPending || !input.Writer.TryWrite(data))
        {
            Interlocked.Add(ref pending,-data.Length);
            return false;
        }
        return true;
    }

    internal void Resize(int cols,int rows)
    {
        lock (gate) if (!gone) PosixPty.Resize(master,cols,rows);
    }

    /// <summary>The shell is at its prompt and nothing else runs in this session.</summary>
    internal bool Idle()
    {
        lock (gate) return !gone && !reaped && PosixPty.Foreground(master)==Pid && PosixPty.Members(Pid).Length==0;
    }

    internal Task CloseAsync()
    {
        lock (gate)
        {
            if (closing) return Finished;
            closing=true;
            if (!reaped)
            {
                PosixPty.Signal(Pid,PosixPty.SigHup);
                PosixPty.SignalLeader(Pid,PosixPty.SigHup);
            }
        }
        _=Task.Run(async()=>
        {
            await Task.WhenAny(Finished,Task.Delay(grace)).ConfigureAwait(false);
            lock (gate)
                if (!reaped)
                {
                    PosixPty.Signal(Pid,PosixPty.SigKill);
                    PosixPty.SignalLeader(Pid,PosixPty.SigKill);
                }
        });
        return Finished;
    }

    private void ReadLoop()
    {
        var buffer=new byte[32*1024];
        var quiet=0;
        while (true)
        {
            var n=PosixPty.Read(master,buffer,stopping ? 50 : 500);
            if (n is > 0) { output(buffer.AsSpan(0,n.Value)); quiet=0; continue; }
            if (n==0) return;
            // A process that left the session may still hold the terminal open. Do not wait for it.
            if (stopping && ++quiet>=4) return;
        }
    }

    private async Task WriteLoop()
    {
        await foreach (var data in input.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            for (var at=0;at<data.Length && !stopping;)
            {
                var n=PosixPty.Write(master,data.AsSpan(at),100);
                if (n<0) return;
                at+=n;
            }
            Interlocked.Add(ref pending,-data.Length);
        }
    }

    private void WaitLoop()
    {
        int? code=null;
        try
        {
            PosixPty.WaitForExit(Pid);
            // The unreaped leader keeps the session number, so the search below cannot hit a stranger.
            PosixPty.Signal(Pid,PosixPty.SigHup);
            var started=Environment.TickCount64;
            while (PosixPty.Members(Pid).Length>0)
            {
                var waited=Environment.TickCount64-started;
                if (waited>grace.TotalMilliseconds+3000) break;
                if (waited>grace.TotalMilliseconds) PosixPty.Signal(Pid,PosixPty.SigKill);
                Thread.Sleep(20);
            }
            lock (gate)
            {
                code=PosixPty.Reap(Pid);
                reaped=true;
            }
            stopping=true;
            input.Writer.TryComplete();
            reader.Join();
            writer.Wait();
        }
        finally
        {
            lock (gate)
            {
                gone=true;
                PosixPty.Close(master);
            }
            finished.TrySetResult(code);
        }
    }
}
