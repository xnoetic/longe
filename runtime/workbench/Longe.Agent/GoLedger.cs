using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

// W10/W13. Only an explicit check can supply a live catalogue and three usage windows.
// Store percentage points, not dollars pooled across two models with different plan denominators.
internal sealed record GoPrice(string Model,decimal Input,decimal Output,decimal Factor,decimal Monthly,int Capacity,int MaxOutput)
{
    internal decimal Reserve(int input,int output)=>(input*Input+output*Output)*Factor/1_000_000m;
}

internal sealed record GoWindows(int Rolling,int Weekly,int Monthly,DateTimeOffset ValidUntil)
{
    internal void Require(decimal additional,DateTimeOffset now)
    {
        // The endpoint rounds to whole percentages and may lag the last response.
        if (now>=ValidUntil || additional<=0 || Rolling+1+additional*5>=100 ||
            Weekly+1+additional*2>=100 || Monthly+1+additional>=100) throw new DeskError("USAGE_LIMIT");
    }
}

internal sealed record GoLimit(string Stage,int Jobs,int Requests,int Input,int Output)
{
    internal static GoLimit For(string stage)=>stage switch
    {
        "smokeA" or "smokeB"=>new(stage,1,1,2048,512),
        "task"=>new(stage,4,4,4096,1024),
        "regression"=>new(stage,12,6,8192,2048),
        "normal"=>new(stage,12,6,8192,2048),
        _=>throw new DeskError("BUDGET")
    };
}

internal sealed record GoPermit(string Id,string Session,GoPrice Price,string Plan,GoWindows Windows,
    GoLimit Limit,decimal Cap,DateTimeOffset Until,bool Rechecked);
internal sealed record Charge(string Id,string Job,string Stage,string Model,string Plan,string Conversation,
    int ReservedInput,int ReservedOutput,decimal ReservedCost,decimal ReservedPoints,
    Usage? Actual=null,decimal? Points=null,string State="pending");
internal sealed record Charging(int Version,string Owner,Charge[] Rows);

internal sealed class GoLedger(string root,string owner,TimeProvider clock)
{
    private readonly string directory=Wire.Absolute(root);
    private string FileName=>Path.Combine(directory,"meter.json");
    private sealed record Checked(Charging Data,string Digest);
    private Charging Read()
    {
        if (LocalPathProbe.InspectKind(FileName)==null) return new(1,owner,[]);
        var value=JsonSerializer.Deserialize<Checked>(Wire.Read(FileName,1024*1024),Wire.Json);
        if (value?.Data?.Version!=1 || value.Data.Owner!=owner || value.Data.Rows==null ||
            value.Digest!=Wire.Digest(value.Data)) throw new DeskError("LEDGER");
        return value.Data;
    }
    private void Save(Charging data)=>Wire.Write(FileName,
        JsonSerializer.SerializeToUtf8Bytes(new Checked(data,Wire.Digest(data)),Wire.Json));
    private FileStream Own()
    {
        OwnerOnlyPath.EnsureDirectory(directory);
        return OwnerOnlyPath.OpenExclusiveLease(Path.Combine(directory,"meter.lock"));
    }

    internal void RequireSettled()
    {
        if (Read().Rows.Any(x=>x.State is "pending" or "blocked")) throw new DeskError("UNSETTLED");
    }
    internal object Summary()
    {
        var rows=Read().Rows;
        return new {requests=rows.Length,
            input=rows.Sum(x=>x.Actual?.Input ?? x.ReservedInput),
            output=rows.Sum(x=>x.Actual?.Output ?? x.ReservedOutput),
            points=rows.Sum(x=>x.Points ?? x.ReservedPoints),
            blocked=rows.Any(x=>x.State is "pending" or "blocked"),last=rows.LastOrDefault()};
    }

    internal Charge Reserve(GoPermit permit,string conversation,int estimated)
    {
        using var lease=Own();
        var book=Read();
        var rows=book.Rows;
        if (rows.Any(x=>x.State is "pending" or "blocked")) throw new DeskError("UNSETTLED");
        var now=clock.GetUtcNow();
        var price=permit.Price;
        var limit=permit.Limit;
        if (now>=permit.Until || permit.Cap is <=0 or >1 || estimated<=0 || estimated>limit.Input ||
            price.Monthly<=0 || price.MaxOutput<limit.Output || estimated+limit.Output>price.Capacity)
            throw new DeskError("BUDGET");
        if (limit.Stage=="smokeA" && price.Model!=GoClient.First ||
            limit.Stage=="smokeB" && price.Model!=GoClient.Second ||
            limit.Stage is "smokeB" or "task" or "regression" && !rows.Any(x=>x.Stage=="smokeA" && x.State=="settled") ||
            limit.Stage is "task" or "regression" && !rows.Any(x=>x.Stage=="smokeB" && x.State=="settled") ||
            limit.Stage=="regression" && rows.Where(x=>x.Stage=="task" && x.State=="settled")
                .Select(x=>x.Job).Distinct().Count()<4) throw new DeskError("STAGE");
        var cost=price.Reserve(estimated,limit.Output);
        var points=100m*cost/price.Monthly;
        var batch=rows.Where(x=>(x.Stage=="normal")==(limit.Stage=="normal")).ToArray();
        var stage=batch.Where(x=>x.Stage==limit.Stage).ToArray();
        var spent=rows.Sum(x=>x.Points ?? x.ReservedPoints);
        var tokens=batch.Sum(x=>(x.Actual?.Input ?? x.ReservedInput)+(x.Actual?.Output ?? x.ReservedOutput));
        var count=stage.Count(x=>x.Job==permit.Id);
        var jobs=stage.Select(x=>x.Job).Append(permit.Id).Distinct().Count();
        if (jobs>limit.Jobs || count>=limit.Requests || batch.Length>=90 ||
            tokens+estimated+limit.Output>824320 || spent+points>permit.Cap ||
            !permit.Rechecked && (spent>=permit.Cap*.80m || tokens>=824320*.80m || batch.Length>=72 ||
                count>=limit.Requests*.80m)) throw new DeskError("BUDGET");
        permit.Windows.Require(spent+points,now);
        var hold=new Charge(Wire.Id(),permit.Id,limit.Stage,price.Model,permit.Plan,conversation,
            estimated,limit.Output,cost,points);
        Save(book with { Rows=[..rows,hold] });
        return hold;
    }

    internal void Settle(GoPermit permit,Charge hold,Usage usage,string state)
    {
        using var lease=Own();
        var book=Read();
        if (book.Rows.LastOrDefault()!=hold || hold.State!="pending" || hold.Job!=permit.Id)
            throw new DeskError("UNSETTLED");
        if (usage.Input<1 || usage.Output<0 || usage.Input>hold.ReservedInput ||
            usage.Output>hold.ReservedOutput || usage.BillingSource!=permit.Plan || usage.ListCost==null ||
            usage.ListCost>hold.ReservedCost || usage.Allowance==null || usage.Allowance>hold.ReservedCost ||
            usage.Write1h+usage.Write5m>0) throw new DeskError("BILLING");
        var points=usage.Allowance.Value*100m/permit.Price.Monthly;
        if (points>hold.ReservedPoints) throw new DeskError("BILLING");
        book.Rows[^1]=hold with {Actual=usage,Points=points,State=state};
        Save(book);
    }
}
