using System.Text.Json;

namespace Longe.Agent;

// Host R-26, R-27. The Host owns storage health. This package only asks before it begins new work and
// tells the Host which error a write returned. It keeps no state and never measures the disk.
public interface IStorageGate
{
    // A model request the user sent, or the next one of a task that already runs.
    bool AllowsRequest { get; }
    // A retry nobody asked for. Also refused when space is severe (D-82).
    bool AllowsAutomatic { get; }
    // Any other new durable write.
    bool AllowsChange { get; }
    // True when the error says that the disk is full. The Host pauses before this returns.
    bool Report(Exception error,string domain);
}

internal static class StorageRules
{
    internal const string Code="STORAGE_PAUSED";

    // R-27. Reading, exporting, stopping, withdrawing a grant and settling what already happened stay open.
    // Submit and decide check later themselves, after a replay of the same request has been answered.
    internal static bool Begins(string operation,JsonElement input)=>operation switch
    {
        "create" or "fork" or "organize" or "organization" or "draft" or "attach" or "detach" or "erase" or "answer" or "compress" or
            "access" or "practice" or "worktreeChoice" or "project" or "select" or "grant" or "provider" or "credential" or "route" or
            "hostVerify" or "attributeDeviation" or "triageColdReview" or "memorySave" or "liupeiJob" or "liupeiIrreversibleConfirm"=>true,
        "webSettingsChange"=>Action(input)!="revoke",
        "memoryMaintain"=>Action(input)!="export",
        "editor"=>Action(input)!="inspect",
        "suggest"=>Action(input)=="enable",
        _=>false
    };

    private static string? Action(JsonElement input)=>input.ValueKind==JsonValueKind.Object &&
        input.TryGetProperty("action",out var value) && value.ValueKind==JsonValueKind.String ? value.GetString() : null;

    internal static void RequireRequest(this IStorageGate gate) { if (!gate.AllowsRequest) throw new DeskError(Code); }
    internal static void RequireChange(this IStorageGate gate) { if (!gate.AllowsChange) throw new DeskError(Code); }
}

internal sealed class OpenStorage : IStorageGate
{
    internal static readonly OpenStorage Instance=new();
    public bool AllowsRequest=>true;
    public bool AllowsAutomatic=>true;
    public bool AllowsChange=>true;
    public bool Report(Exception error,string domain)=>false;
}
