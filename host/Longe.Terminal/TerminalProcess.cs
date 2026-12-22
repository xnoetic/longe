using System.Threading.Channels;

namespace Longe.Terminal;

/// <summary>
/// S-45. One shell and everything it started in its own terminal session. Ending it signals that
/// session only, found by session number, never by name.
/// </summary>
internal sealed class TerminalProcess
{
    private enum ProcessPhase
    {
        Running = 0,
        Closing = 1,
        DrainingSession = 2,
        DrainingIo = 3,
        Closed = 4
    }

    private const int MaxPending=1024*1024;
    private readonly Action<ReadOnlySpan<byte>> output;
    private readonly TimeSpan grace;
    private readonly int master;
    private readonly Lock gate=new();
    private readonly Channel<byte[]> input=Channel.CreateUnbounded<byte[]>(new() {SingleReader=true});
    private readonly CancellationTokenSource killCancel=new();
    private readonly Thread reader,waiter;
    private readonly Task writer;
    private readonly TaskCompletionSource<int?> finished=new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long pending;
    private int phase=(int)ProcessPhase.Running;
    private volatile bool inputClosed;

    private ProcessPhase CurrentPhase=>(ProcessPhase)Volatile.Read(ref phase);
    private bool StoppingIo=>CurrentPhase>=ProcessPhase.DrainingIo;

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

    // Explicit monotonic phase transition under gate: Running -> Closing -> DrainingSession -> DrainingIo -> Closed.
    private bool TryAdvance(ProcessPhase next)
    {
        lock (gate)
        {
            var current=(ProcessPhase)phase;
            if (next<=current) return false;
            Volatile.Write(ref phase,(int)next);
            return true;
        }
    }

    /// <summary>False when the program has not read the last mebibyte, or the terminal ended.</summary>
    internal bool Write(byte[] data)
    {
        if (inputClosed || CurrentPhase>=ProcessPhase.DrainingSession) return false;
        if (Interlocked.Add(ref pending,data.Length)>MaxPending || !input.Writer.TryWrite(data))
        {
            Interlocked.Add(ref pending,-data.Length);
            return false;
        }
        return true;
    }

    internal void Resize(int cols,int rows)
    {
        lock (gate)
            if ((ProcessPhase)phase is ProcessPhase.Running or ProcessPhase.Closing)
                PosixPty.Resize(master,cols,rows);
    }

    /// <summary>The shell is at its prompt and nothing else runs in this session.</summary>
    internal bool Idle()
    {
        lock (gate)
            return (ProcessPhase)phase==ProcessPhase.Running &&
                PosixPty.Foreground(master)==Pid && PosixPty.Members(Pid).Length==0;
    }

    internal Task CloseAsync()
    {
        lock (gate)
        {
            var current=(ProcessPhase)phase;
            if (current!=ProcessPhase.Running) return Finished;
            Volatile.Write(ref phase,(int)ProcessPhase.Closing);
            PosixPty.Signal(Pid,PosixPty.SigHup);
            PosixPty.SignalLeader(Pid,PosixPty.SigHup);
        }
        _=Task.Run(async()=>
        {
            try { await Task.Delay(grace,killCancel.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            lock (gate)
                if ((ProcessPhase)phase is ProcessPhase.Closing or ProcessPhase.DrainingSession)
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
            var draining=StoppingIo;
            var n=PosixPty.Read(master,buffer,draining ? 50 : 500);
            if (n is > 0) { output(buffer.AsSpan(0,n.Value)); quiet=0; continue; }
            if (n==0) return;
            // A process that left the session may still hold the terminal open. Do not wait for it.
            if (draining && ++quiet>=4) return;
        }
    }

    private async Task WriteLoop()
    {
        try
        {
            await foreach (var data in input.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                for (var at=0;at<data.Length && !StoppingIo;)
                {
                    var n=PosixPty.Write(master,data.AsSpan(at),100);
                    if (n<0)
                    {
                        inputClosed=true;
                        input.Writer.TryComplete();
                        return;
                    }
                    at+=n;
                }
                Interlocked.Add(ref pending,-data.Length);
            }
        }
        finally
        {
            inputClosed=true;
            input.Writer.TryComplete();
        }
    }

    private void WaitLoop()
    {
        int? code=null;
        try
        {
            PosixPty.WaitForExit(Pid);
            TryAdvance(ProcessPhase.DrainingSession);
            inputClosed=true;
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
                if ((ProcessPhase)phase<ProcessPhase.DrainingIo)
                    Volatile.Write(ref phase,(int)ProcessPhase.DrainingIo);
            }
        }
        finally
        {
            // Always advance to DrainingIo and join I/O workers before closing the raw master fd.
            TryAdvance(ProcessPhase.DrainingIo);
            inputClosed=true;
            input.Writer.TryComplete();
            try { killCancel.Cancel(); }
            catch (ObjectDisposedException) { }
            if (reader.IsAlive) reader.Join();
            try { writer.GetAwaiter().GetResult(); }
            catch { }
            lock (gate)
            {
                Volatile.Write(ref phase,(int)ProcessPhase.Closed);
                PosixPty.Close(master);
            }
            killCancel.Dispose();
            finished.TrySetResult(code);
        }
    }
}
