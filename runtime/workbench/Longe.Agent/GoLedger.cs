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
    Usage? Actual=null,decimal? Points=null,string State="pending",
    DateTimeOffset? ReservedAt=null,long? FirstTextMs=null,long? ElapsedMs=null,string? Error=null,
    string? Role=null,string? AttemptId=null,string? RunId=null,string? ProviderId=null,
    string? ReceiptId=null,string? ArgsDigest=null,string? BudgetState=null);
internal sealed record CrossRoleBudgetCap(string RunId,int MaxRequests,long MaxTokens,
    Dictionary<string,int>? RoleMaxRequests=null,Dictionary<string,long>? RoleMaxTokens=null,
    string Unit="requests_and_tokens",bool FailClosedWhenWatchdogDown=true);
internal sealed record Charging(int Version,string Owner,Charge[] Rows,CrossRoleBudgetCap[]? CrossRoleCaps=null);

internal enum GoChargeState { Pending, Settled, Failed, Assumed, Blocked }

internal static class GoChargeStateRules
{
    internal static bool TryParse(string? value,out GoChargeState state)
    {
        switch (value)
        {
            case "pending": state=GoChargeState.Pending; return true;
            case "settled": state=GoChargeState.Settled; return true;
            case "failed": state=GoChargeState.Failed; return true;
            case "assumed": state=GoChargeState.Assumed; return true;
            case "blocked": state=GoChargeState.Blocked; return true;
            default: state=default; return false;
        }
    }

    internal static bool IsUnsettled(string? state)=>state is "pending" or "blocked";
}

internal sealed class GoLedger(string root,string owner,TimeProvider clock)
{
    private readonly string directory=Wire.Absolute(root);
    private string FileName=>Path.Combine(directory,"meter.json");
    private sealed record Checked(Charging Data,string Digest);
    internal Charging Read()
    {
        if (LocalPathProbe.InspectKind(FileName)==null) return new(1,owner,[]);
        var value=JsonSerializer.Deserialize<Checked>(Wire.Read(FileName,1024*1024),Wire.Json);
        if (value?.Data?.Version!=1 || value.Data.Owner!=owner || value.Data.Rows==null ||
            value.Digest!=Wire.Digest(value.Data)) throw new DeskError("LEDGER");
        foreach (var row in value.Data.Rows)
        {
            if (row==null || !GoChargeStateRules.TryParse(row.State,out var state) ||
                row.ReservedInput<0 || row.ReservedOutput<0 || row.ReservedCost<0 || row.ReservedPoints<0 ||
                state==GoChargeState.Settled && (row.Actual==null || row.Points==null) ||
                state==GoChargeState.Assumed && row.Points==null)
                throw new DeskError("LEDGER");
        }
        return value.Data;
    }
    internal void Save(Charging data)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new Checked(data,Wire.Digest(data)),Wire.Json);
        if (bytes.Length>1024*1024) throw new DeskError("LEDGER");
        Wire.Write(FileName,bytes);
    }
    internal FileStream Own()
    {
        OwnerOnlyPath.EnsureDirectory(directory);
        return OwnerOnlyPath.OpenExclusiveLease(Path.Combine(directory,"meter.lock"));
    }
    internal TimeProvider Clock=>clock;
    internal string Owner=>owner;

    // R-9, D-26. The owner closes one request that never reported its usage at the amount reserved
    // for it. Unknown usage is not counted as zero, and the row never counts as a settled stage result.
    internal void CloseAtReserve(int number)
    {
        using var lease=Own();
        var book=Read();
        if (number<1 || number>book.Rows.Length || book.Rows[number-1] is not { } row ||
            !GoChargeStateRules.IsUnsettled(row.State))
            throw new DeskError("STALE");
        if (row.Role!=null && row.BudgetState!="unknown") throw new DeskError("STALE");
        book.Rows[number-1]=Assumed(row);
        Save(book);
    }

    // CR-5 / D-26. Both views change in the same meter.json replacement under meter.lock.
    internal static Charge Assumed(Charge row)=>row with
    {
        Points=row.ReservedPoints, State="assumed",
        BudgetState=row.Role==null ? null : "assumed"
    };

    internal void RequireSettled()
    {
        if (Read().Rows.Any(x=>GoChargeStateRules.IsUnsettled(x.State))) throw new DeskError("UNSETTLED");
    }
    internal object Summary()
    {
        var all=Read().Rows;
        // CR-5. A share of an M9 token cap is not a Go billing point. Preserve the
        // original human-facing row ordinals and do not expose other providers here.
        var rows=all.Where(row=>row.Role==null).ToArray();
        // W13. Local ordinals distinguish jobs, attempts and conversations. Do not
        // export routing headers, credentials, prompts, application paths or traces.
        var jobs=rows.Select(row=>row.Job).Distinct().ToList();
        var sessions=rows.Select(row=>row.Conversation).Distinct().ToList();
        var attempts=rows.Select(row=>new
        {
            number=Array.IndexOf(all,row)+1,job=jobs.IndexOf(row.Job)+1,conversation=sessions.IndexOf(row.Conversation)+1,
            row.Stage,row.Model,row.Plan,protocol="chat-completions",row.ReservedAt,row.ReservedInput,
            row.ReservedOutput,row.ReservedPoints,row.State,row.Actual,row.Points,row.Error,
            row.FirstTextMs,row.ElapsedMs,missing=row.Actual==null,
            // A settled Go response with a nonzero balance charge is rejected in ReadUsage.
            balanceCost=row.Actual!=null ? (decimal?)0 : null
        }).ToArray();
        return new {requests=rows.Length,attempts,
            input=rows.Sum(x=>x.Actual?.Input ?? x.ReservedInput),
            output=rows.Sum(x=>x.Actual?.Output ?? x.ReservedOutput),
            points=rows.Sum(x=>x.Points ?? x.ReservedPoints),
            blocked=all.Any(x=>GoChargeStateRules.IsUnsettled(x.State))};
    }

    // G1 and G2 advance only after an explicit review. A regression handoff is a
    // fresh consent, but inherits the previous job's request cap across restarts.
    internal GoPermit Arm(GoPermit permit,string conversation,bool resume)
    {
        var rows=Read().Rows;
        var stage=permit.Limit.Stage;
        if (stage is "smokeB" or "task" or "regression" && !permit.Rechecked)
            throw new DeskError("STAGE");
        if (resume)
        {
            var prior=rows.LastOrDefault(x=>x.Role==null);
            if (stage!="regression" || permit.Price.Model!=GoClient.Second ||
                prior is not {Stage:"regression",State:"settled",Model:GoClient.First} ||
                prior.Plan!=permit.Plan || prior.Conversation!=conversation)
                throw new DeskError("STAGE");
            permit=permit with {Id=prior.Job};
        }
        Preview(permit,conversation,1,rows);
        return permit;
    }

    internal void Check(GoPermit permit,string conversation,int estimated) =>
        Preview(permit,conversation,estimated,Read().Rows);

    private Charge Preview(GoPermit permit,string conversation,int estimated,Charge[] rows)
    {
        if (rows.Any(x=>GoChargeStateRules.IsUnsettled(x.State))) throw new DeskError("UNSETTLED");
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
        // R-9, CR-5: Cross-role rows share this exact meter.json/meter.lock ledger; exclude them
        // from Go-only W13 batch stage caps while still blocking on any unsettled row above.
        var goRows=rows.Where(x=>x.Role==null).ToArray();
        var batch=goRows.Where(x=>(x.Stage=="normal")==(limit.Stage=="normal")).ToArray();
        var stage=batch.Where(x=>x.Stage==limit.Stage).ToArray();
        var spent=goRows.Sum(x=>x.Points ?? x.ReservedPoints);
        var inputs=batch.Sum(x=>x.Actual?.Input ?? x.ReservedInput);
        var outputs=batch.Sum(x=>x.Actual?.Output ?? x.ReservedOutput);
        var tokens=inputs+outputs;
        var count=stage.Count(x=>x.Job==permit.Id);
        var jobs=stage.Select(x=>x.Job).Append(permit.Id).Distinct().Count();
        if (limit.Stage=="task" && (stage.Any(row=>row.Conversation!=conversation) ||
            price.Model!=(jobs==4 ? GoClient.Second : GoClient.First))) throw new DeskError("STAGE");
        if (jobs>limit.Jobs || count>=limit.Requests || batch.Length>=90 ||
            inputs+estimated>659456 || outputs+limit.Output>164864 ||
            tokens+estimated+limit.Output>824320 || spent+points>permit.Cap ||
            !permit.Rechecked && (spent>=permit.Cap*.80m || tokens>=824320*.80m || batch.Length>=72 ||
                count>=limit.Requests*.80m)) throw new DeskError("BUDGET");
        permit.Windows.Require(spent+points,now);
        return new Charge(Wire.Id(),permit.Id,limit.Stage,price.Model,permit.Plan,conversation,
            estimated,limit.Output,cost,points,ReservedAt:now);
    }

    internal Charge Reserve(GoPermit permit,string conversation,int estimated)
    {
        using var lease=Own();
        var book=Read();
        var hold=Preview(permit,conversation,estimated,book.Rows);
        Save(book with { Rows=[..book.Rows,hold] });
        return hold;
    }

    internal void Settle(GoPermit permit,Charge hold,Usage usage,string state,
        long? firstTextMs=null,long? elapsedMs=null,string? error=null)
    {
        using var lease=Own();
        var book=Read();
        if (book.Rows.LastOrDefault()!=hold || hold.State!="pending" || hold.Job!=permit.Id)
            throw new DeskError("UNSETTLED");
        if (state is not ("settled" or "failed") || usage.Input<1 || usage.Output<0 ||
            usage.Reasoning<0 || usage.Reasoning>usage.Output || usage.CacheRead<0 || usage.CacheRead>usage.Input ||
            usage.Input>hold.ReservedInput || usage.Allowance<0 || usage.ListCost<0 ||
            usage.Output>hold.ReservedOutput || usage.BillingSource!=permit.Plan || usage.ListCost==null ||
            usage.ListCost>hold.ReservedCost || usage.Allowance==null || usage.Allowance>hold.ReservedCost ||
            usage.Write1h!=0 || usage.Write5m!=0) throw new DeskError("BILLING");
        var points=usage.Allowance.Value*100m/permit.Price.Monthly;
        if (points>hold.ReservedPoints) throw new DeskError("BILLING");
        var safeError=state=="failed" && error is {Length:>0 and <=40} &&
            error.All(c=>c is (>='A' and <='Z') or (>='0' and <='9') or '_') ? error : null;
        book.Rows[^1]=hold with {Actual=usage,Points=points,State=state,FirstTextMs=firstTextMs,
            ElapsedMs=elapsedMs,Error=safeError};
        Save(book);
    }
}
