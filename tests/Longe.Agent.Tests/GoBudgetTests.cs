using System.Text.Json;
using Longe.Agent;
using static Longe.Agent.Tests.LoopbackGo;

namespace Longe.Agent.Tests;

// W13, S-14. Synthetic permits only. Exercise every slot at its declared maximum.
// The job identity is private to the ledger. Switching A to B cannot buy another run.
public sealed partial class GoContractTests
{
    private static GoPermit Permit(string stage,string model,string session,bool rechecked=true)=>
        new(Wire.Id(),session,new(model,.15m,model==GoClient.First ? .6m : .5m,
                model==GoClient.First ? 2 : 1,model==GoClient.First ? 100 : 60,1000000,130000),
            "go",new(17,20,22,DateTimeOffset.UtcNow.AddMinutes(8)),GoLimit.For(stage),1,
            DateTimeOffset.UtcNow.AddMinutes(8),rechecked);

    private static Usage Full(Charge hold)=>new(hold.ReservedInput,hold.ReservedOutput,
        Allowance:hold.ReservedCost,ListCost:hold.ReservedCost,BillingSource:hold.Plan);

    [Fact]
    public async Task T14_G3_AllEighteenJobsNinetyRequestsAcrossReopens()
    {
        await using var t=new TestSession();
        GoLedger Open()=>new(Path.Combine(t.Root,"allowance"),t.App.Identity,TimeProvider.System);
        var session=Wire.Id();
        var conversation=TestWire.Digest(new {session});
        const string a=GoClient.First,b=GoClient.Second;
        int charges=0;
        var jobs=new HashSet<string>();
        GoPermit Arm(string stage,string model,bool resume=false,bool checkedAgain=true)=>
            Open().Arm(Permit(stage,model,session,checkedAgain),conversation,resume);
        void Pay(GoPermit permit)
        {
            var hold=Open().Reserve(permit,conversation,permit.Limit.Input);
            jobs.Add(hold.Job);
            charges++;
            Assert.Equal("UNSETTLED",Assert.Throws<DeskError>(()=>Open().Reserve(permit,conversation,1)).Code);
            Open().Settle(permit,hold,Full(hold),"settled");
            Assert.Throws<DeskError>(()=>Open().Settle(permit,hold,Full(hold),"settled"));
        }
        Assert.Throws<DeskError>(()=>Arm("smokeB",b));
        Assert.Throws<DeskError>(()=>Arm("smokeA",b));
        Pay(Arm("smokeA",a));
        Assert.Throws<DeskError>(()=>Arm("smokeB",b,checkedAgain:false));
        Pay(Arm("smokeB",b));
        Assert.Throws<DeskError>(()=>Arm("regression",a));
        for (int i=0;i<4;i++)
        {
            var task=Arm("task",i==3 ? b : a);
            Assert.Throws<DeskError>(()=>Open().Arm(Permit("task",i==3 ? a : b,session),conversation,false));
            for(int j=0;j<4;j++) Pay(task);
            Assert.Throws<DeskError>(()=>Pay(task));
        }
        Assert.Throws<DeskError>(()=>Arm("task",b));
        Assert.Throws<DeskError>(()=>Arm("regression",b,true));
        for(int seed=0;seed<3;seed++)
        {
            foreach(var model in new[]{a,b,a})
            {
                var single=Arm("regression",model);
                for(int call=0;call<6;call++) Pay(single);
                Assert.Throws<DeskError>(()=>Pay(single));
            }
            var start=Arm("regression",a);
            for(int call=0;call<3;call++) Pay(start);
            Assert.Throws<DeskError>(()=>Open().Arm(Permit("regression",b,Wire.Id()),"other",true));
            Assert.Throws<DeskError>(()=>Arm("regression",a,true));
            var finish=Arm("regression",b,true);
            Assert.Equal(start.Id,finish.Id);
            for(int call=0;call<3;call++) Pay(finish);
            Assert.Throws<DeskError>(()=>Pay(finish));
        }
        Assert.Equal(18,jobs.Count);
        Assert.Equal(90,charges);
        Assert.Throws<DeskError>(()=>Arm("regression",a));
        var totals=JsonSerializer.SerializeToElement(Open().Summary(),TestWire.Json);
        Assert.Equal(90,totals.GetProperty("requests").GetInt32());
        Assert.Equal(659456,totals.GetProperty("input").GetInt32());
        Assert.Equal(164864,totals.GetProperty("output").GetInt32());
        Assert.InRange(totals.GetProperty("points").GetDecimal(),.01m,1m);
        Assert.False(totals.GetProperty("blocked").GetBoolean());
    }

    [Theory]
    [InlineData("balance")]
    [InlineData("unknown")]
    [InlineData("overrun")]
    [InlineData("overcount")]
    [InlineData("wrong")]
    public async Task T14_BillingMismatchKeepsOriginalReservation(string mode)
    {
        await using var t=new TestSession();
        var session=Wire.Id();
        var job=Permit("normal",GoClient.First,session);
        GoLedger Open()=>new(Path.Combine(t.Root,"usage"),t.App.Identity,TimeProvider.System);
        var hold=Open().Reserve(job,session,1234);
        var actual=Full(hold);
        var bad=mode switch
        {
            "balance"=>actual with {BillingSource="balance"},
            "unknown"=>actual with {Allowance=null},
            "overrun"=>actual with {Allowance=hold.ReservedCost+.001m},
            "overcount"=>actual with {Input=1235},
            _=>actual with {BillingSource="go-plus"}
        };
        Assert.Equal("BILLING",Assert.Throws<DeskError>(()=>Open().Settle(job,hold,bad,"settled")).Code);
        Assert.Throws<DeskError>(()=>Open().RequireSettled());
        Assert.Equal("UNSETTLED",Assert.Throws<DeskError>(()=>Open().Reserve(job,session,1)).Code);
        var summary=JsonSerializer.SerializeToElement(Open().Summary(),TestWire.Json);
        Assert.Equal(1234,summary.GetProperty("input").GetInt32());
        Assert.Equal(hold.ReservedPoints,summary.GetProperty("points").GetDecimal());
    }

    // R-9, D-26. Closing at the reserved amount keeps every total and never passes a stage.
    [Fact]
    public async Task T14_ClosingAtTheReservedAmountKeepsTotalsAndStageOrder()
    {
        await using var t=new TestSession();
        GoLedger Open()=>new(Path.Combine(t.Root,"closing"),t.App.Identity,TimeProvider.System);
        var session=Wire.Id();
        var conversation=TestWire.Digest(new {session});
        var first=Permit("smokeA",GoClient.First,session);
        var hold=Open().Reserve(first,conversation,2048);
        foreach (var number in new[]{0,2,-1})
            Assert.Equal("STALE",Assert.Throws<DeskError>(()=>Open().CloseAtReserve(number)).Code);
        Assert.Throws<DeskError>(()=>Open().RequireSettled());
        Open().CloseAtReserve(1);
        Open().RequireSettled();
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>Open().CloseAtReserve(1)).Code);
        // A late answer cannot replace the owner's decision.
        Assert.Equal("UNSETTLED",Assert.Throws<DeskError>(()=>Open().Settle(first,hold,Full(hold),"settled")).Code);
        var totals=JsonSerializer.SerializeToElement(Open().Summary(),TestWire.Json);
        Assert.False(totals.GetProperty("blocked").GetBoolean());
        Assert.Equal(2048,totals.GetProperty("input").GetInt32());
        Assert.Equal(512,totals.GetProperty("output").GetInt32());
        Assert.Equal(hold.ReservedPoints,totals.GetProperty("points").GetDecimal());
        var row=totals.GetProperty("attempts")[0];
        Assert.Equal("assumed",row.GetProperty("state").GetString());
        Assert.True(row.GetProperty("missing").GetBoolean());
        Assert.False(row.TryGetProperty("actual",out _));
        Assert.Equal("BUDGET",Assert.Throws<DeskError>(()=>
            Open().Arm(Permit("smokeA",GoClient.First,session),conversation,false)).Code);
        Assert.Equal("STAGE",Assert.Throws<DeskError>(()=>
            Open().Arm(Permit("smokeB",GoClient.Second,session),conversation,false)).Code);
        var normal=Open().Arm(Permit("normal",GoClient.First,session),conversation,false);
        var next=Open().Reserve(normal,conversation,1);
        Open().Settle(normal,next,Full(next),"settled");
        Assert.Equal("STALE",Assert.Throws<DeskError>(()=>Open().CloseAtReserve(2)).Code);
        Assert.Equal("assumed",JsonSerializer.SerializeToElement(Open().Summary(),TestWire.Json)
            .GetProperty("attempts")[0].GetProperty("state").GetString());
    }

    [Fact]
    public async Task T14_OnlySmokeQuestionWithoutToolsOrHandoffIsAdmitted()
    {
        await using var server=new LoopbackGo();
        await using var t=new TestSession();
        await WireUp(t,server,new());
        Assert.Equal("armed",await Configure(t,GoClient.First,stage:"smokeA"));
        t.Grant(write:false,external:true);
        var request=t.Request("只校准，不要发送材料。");
        Assert.Equal("BUDGET",Assert.Throws<DeskError>(()=>t.Call("submit",request)).Code);
        Assert.Equal(request.Text,t.Snapshot().GetProperty("draft").GetString());
        Assert.Empty(t.Notes("accepted"));
        Assert.Empty(t.Notes("dispatch"));
        Assert.Empty(server.Received);
    }
}
