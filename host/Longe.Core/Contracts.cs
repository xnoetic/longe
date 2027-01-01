namespace Longe.Core;

/// <summary>S-4. A request describes exactly the artifact shown in the original view.</summary>
public sealed record Command(string RequestId, string Action, long Revision, long Generation, string? Digest);

public sealed record Receipt(
    string Actor, string RequestId, string Fingerprint, string Action, string Phase, string Code,
    string? TargetVersion, string? Digest, long Generation, long Revision,
    // R-13, R-25. Why a startup re-check moved the application to repair. Only on damage receipts.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Reason = null,
    // R-15, D-74 second point. The data version of the content an uninstall leaves. Only on uninstall receipts.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? Data = null,
    // R-34. The wirings this install took over, as committed with it. Only on install and reinstall receipts.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    WiringConsent[]? Takeover = null);

public sealed record Offer(string Action, bool Allowed, string Code, string? TargetVersion, string? Digest,
    // R-6, M4 code table. The itemized reason behind a refusal, shared by the screen and lg why.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    object? Detail = null);
public sealed record DataSummary(bool Readable, bool Saved);
public sealed record HostState(
    string State, string View, string? Version, long? Generation, long? Revision,
    string Publisher, string Fingerprint, string? Digest, DataSummary Data,
    IReadOnlyList<Offer> Actions, string? Diagnostic, int ReceiptCount, Receipt? Latest, Receipt? Pending);

public sealed record DraftEdit(string Text, long Revision, long Generation);

// D-127, R-103. Host-isolated per-application temporary UI scratchpad (never written to browser storage,
// never mixed into formal content.json or R-43 export archives).
// A-189. ExpectedRevision is the last revision this page read or wrote. Null means it saw an empty slot.
public sealed record AppScratchpadRequest(string Key, long Generation, string Token, string Operation,
    string? Payload = null, string? ExpectedRevision = null);
public sealed record AppScratchpadStored(string Identity, string Payload, DateTimeOffset UpdatedAt, string? Revision = null);
public sealed record AppScratchpadResult(bool Exists, string? Payload, DateTimeOffset? UpdatedAt,
    bool Corrupted = false, string? Revision = null);

public sealed record IncompatibleContractDetail(
    [property: System.Text.Json.Serialization.JsonPropertyName("required")] string? Required,
    [property: System.Text.Json.Serialization.JsonPropertyName("supported")] string[] Supported);
public sealed record DeveloperModeRefusalDetail(
    [property: System.Text.Json.Serialization.JsonPropertyName("developerMode")] bool DeveloperMode);
public sealed record DataVersionChangedDetail(
    [property: System.Text.Json.Serialization.JsonPropertyName("current")] int? Current,
    [property: System.Text.Json.Serialization.JsonPropertyName("candidate")] int Candidate);

public sealed class HostError(string code, int httpStatus = 409, object? detail = null) : Exception(code)
{
    public string Code { get; } = code;
    public int HttpStatus { get; } = httpStatus;
    /// <summary>R-6, M4 code table. The itemized reason the UI and lg why explain; null when the code says it all.</summary>
    public object? Detail { get; } = detail;
}
