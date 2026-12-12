namespace Longe.Core;

/// <summary>S-4. A request describes exactly the artifact shown in the original view.</summary>
public sealed record Command(string RequestId, string Action, long Revision, long Generation, string? Digest);

public sealed record Receipt(
    string Actor, string RequestId, string Fingerprint, string Action, string Phase, string Code,
    string? TargetVersion, string? Digest, long Generation, long Revision);

public sealed record Offer(string Action, bool Allowed, string Code, string? TargetVersion, string? Digest);
public sealed record DataSummary(bool Readable, bool Saved);
public sealed record HostState(
    string State, string View, string? Version, long? Generation, long? Revision,
    string Publisher, string Fingerprint, string? Digest, DataSummary Data,
    IReadOnlyList<Offer> Actions, string? Diagnostic, int ReceiptCount, Receipt? Latest, Receipt? Pending);

public sealed record DraftEdit(string Text, long Revision, long Generation);
public sealed record WorkbenchView(string Html, string Version, long Generation, Draft Draft);

public sealed class HostError(string code, int httpStatus = 409) : Exception(code)
{
    public string Code { get; } = code;
    public int HttpStatus { get; } = httpStatus;
}
