using System.Threading.Channels;
using Longe.Agent;

namespace Longe.Agent.Tests;

// W08/W12. Drive deadlines by firing the real TimeProvider timer. No elapsed
// wall time decides which action wins a permission, cancellation or retry race.
public sealed class DeadlineTests
{
    private sealed class Timeline : TimeProvider
    {
        private readonly Channel<Slot> pending=Channel.CreateUnbounded<Slot>();
        private long elapsed;
        public override DateTimeOffset GetUtcNow()=>DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref elapsed));
        internal void Advance(TimeSpan delay)=>Interlocked.Add(ref elapsed,delay.Ticks);

        internal sealed class Slot(TimerCallback callback,object? state,TimeSpan due) : ITimer
        {
            private int disposed;
            internal bool Live=>Volatile.Read(ref disposed)==0;
            internal TimeSpan Due=>due;
            public bool Change(TimeSpan _,TimeSpan period)=>throw new NotSupportedException();
            public void Dispose()=>Interlocked.Exchange(ref disposed,1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            internal void Fire()
            {
                if (Interlocked.Exchange(ref disposed,1)==0) callback(state);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback,object? state,TimeSpan due,TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan,period);
            var entry=new Slot(callback,state,due);
            pending.Writer.TryWrite(entry);
            return entry;
        }

        internal async Task<Slot> Next()
        {
            using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var entry=await pending.Reader.ReadAsync(stop.Token);
                if (entry.Live) return entry;
            }
        }
    }

    private sealed class RetryModel : IModel
    {
        internal int Calls;
        public ModelProfile Profile { get; }=new("practice","test","local",false,262144,2048);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            if (++Calls<=5)
            {
                onText("failed attempt "+Calls);
                throw new ModelError("SERVER",true);
            }
            onText("last");
            return Task.FromResult(new Completion("last",[],new(1,1)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task T09_T14_CanStopDuringBackoffWithoutAnotherDispatch(bool cancel)
    {
        var time=new Timeline();
        var driver=new RetryModel();
        await using var t=new TestSession([driver],time:time);
        t.Send();
        for (int i=0;i<5;i++)
        {
            var slot=await time.Next();
            Assert.Equal(i+1,driver.Calls);
            var ms=500<<i;
            Assert.InRange(slot.Due.TotalMilliseconds,ms*.90-1,ms*1.10+1);
            if (cancel)
            {
                t.Call("stop",new StopInput(t.Id,t.Current));
                await t.Wait();
                slot.Fire();
                Assert.Equal(1,driver.Calls);
                Assert.Single(t.Notes("stopped"));
                Assert.Empty(t.Notes("answer"));
                return;
            }
            time.Advance(slot.Due);
            slot.Fire();
        }
        await t.Wait();
        Assert.Equal(6,driver.Calls);
        Assert.Equal(5,t.Notes("retry").Count());
        Assert.Equal(5,t.Notes("attemptFailed").Count());
        Assert.Equal(6,t.Notes("dispatch").Select(e=>e.GetProperty("step").GetString()).Distinct().Count());
        Assert.Equal("last",Assert.Single(t.Notes("answer")).GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("document")]
    [InlineData("late")]
    public async Task T03_ExpiredOrUnansweredApprovalNeverWrites(string where)
    {
        var clock=new Timeline();
        await using var t=new TestSession(time:clock);
        t.Editor("install"); t.Editor("enable"); t.Grant();
        t.Send(write:true);
        var preview=await t.Wait("plan");
        var timer=await clock.Next();
        if (where!="plan")
        {
            t.Decide(preview,true);
            preview=await t.Wait("document");
            timer=await clock.Next();
        }
        clock.Advance(timer.Due);
        if (where=="late")
            Assert.Equal("EXPIRED",Assert.Throws<DeskError>(()=>t.Decide(preview,true)).Code);
        else timer.Fire();
        await t.Wait();
        Assert.Single(t.Notes("failed"));
        Assert.Throws<DeskError>(()=>t.Decide(preview,true));
        Assert.Empty(t.Notes("issuing"));
        Assert.Empty(t.Notes("approved"));
        Assert.False(File.Exists(t.FilePath));
    }

    private sealed class SlowCleanup : IModel
    {
        internal TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ModelProfile Profile { get; }=new("practice","test","local",false,262144,2048);
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        {
            var reply=new TaskCompletionSource<Completion>(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(()=>
            {
                reply.TrySetCanceled(token);
                Release.Task.WaitAsync(TimeSpan.FromSeconds(12)).GetAwaiter().GetResult();
                throw new IOException("fixture cleanup");
            });
            onText("已接收部分内容");
            Started.SetResult();
            return reply.Task;
        }
    }

    [Fact]
    public async Task T09_OnlyHaltAfterCallbackHasActuallyDrained()
    {
        var attempted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver=new SlowCleanup();
        await using var t=new TestSession([driver],logFault:phase=>
        {
            if (phase=="committed:attemptFailed") attempted.SetResult();
        });
        t.Send();
        try
        {
            await driver.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            t.Call("stop",new StopInput(t.Id,t.Current));
            await attempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The canceled model has returned, but its cleanup still owns this session.
            var state=t.Snapshot();
            Assert.True(state.GetProperty("busy").GetBoolean());
            Assert.Equal("stopping",state.GetProperty("phase").GetString());
            var next=t.Request("保留下一条草稿");
            Assert.Equal("BUSY",Assert.Throws<DeskError>(()=>t.Call("submit",next)).Code);
            Assert.Empty(t.Notes("stopped"));
        }
        finally { driver.Release.TrySetResult(); }
        var final=await t.Wait();
        Assert.Equal("stopped",final.GetProperty("phase").GetString());
        Assert.Single(t.Notes("stopped"));
        Assert.Single(t.Notes("stopping"));
        Assert.Equal("保留下一条草稿",final.GetProperty("draft").GetString());
    }
}
