namespace Longe.Agent;

// D-98, R-34 (docs/liupei-agent.md §7). Journal deserialization DTOs retained so historical v2
// sessions that recorded covenant cards, snapshots, or delivery cards remain readable without
// tripping Journal's strict schema check ("会话记录损坏"). Desktop no longer writes new loading
// loop snapshots or covenant cards; only triage="nonEntry" is still emitted for attached-table
// seven-topic refusals.

[System.Text.Json.Serialization.JsonConverter(typeof(LiupeiMoveJson))]
internal enum LiupeiMove { Draft, Confirm, Reread, Check, Deliver }
internal sealed class LiupeiMoveJson() : System.Text.Json.Serialization.JsonStringEnumConverter<LiupeiMove>(System.Text.Json.JsonNamingPolicy.CamelCase, false);
internal sealed record LiupeiNext(LiupeiMove Move,string Text,string? Relation=null,string[]? Files=null,string? Contrast=null);

internal sealed record LiupeiRelationView(string Id,string From,string To,string Effect,string Claim,string Status,
    string? Route=null,bool ColdReadUsed=false,string? Text=null);
internal sealed record LiupeiQuoteView(string Id,string Path,int From,int To,bool Stale,string? Digest=null,string? Origin=null);
internal sealed record LiupeiExplanationView(string Id,string Name,bool Live);
internal sealed record LiupeiCovenantView(int Version,string Goal,string[] Scope,string[] Acceptance,
    string[] Protect,int Budget,LiupeiRelationView[] Readings,string? Target=null);
internal sealed record LiupeiBudgetView(int Cap,int Reserve,int UsedExplore,int UsedVerify,bool Converged,int ReserveTriggers);
internal sealed record LiupeiBasisItem(string Kind,string Text,string? Path=null,int From=0,int To=0,string? Route=null,
    string? Digest=null,string? Check=null);
internal sealed record LiupeiCardView(string Badge,string Result,string Next,LiupeiBasisItem[] Basis,string[] Uncertain,
    int Sources);
internal sealed record LiupeiCaseRecord(string Kind,int Version,string Covenant,LiupeiNext? Next=null,string? Reins=null,
    LiupeiBudgetView? Budget=null,LiupeiRelationView[]? Relations=null,LiupeiExplanationView[]? Explanations=null,
    LiupeiCovenantView? Card=null,LiupeiCardView? Delivery=null,string? Triage=null,string[]? Rejected=null,
    string? Kernel=null,LiupeiQuoteView[]? Quotes=null);
