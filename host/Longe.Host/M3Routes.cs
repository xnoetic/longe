using Longe.Agent;
using Longe.Core;

namespace Longe.Host;

// S-28 / R-63 (#46). Trusted Host UI routes only (X-Longe-Client: ui + loopback session auth).
internal static class M3Routes
{
    internal sealed record TransferIdInput(string TransferId);
    internal sealed record TransferRejectInput(string TransferId, string CandidateId, string? Reason = null);
    internal sealed record TransferRecomputeInput(string TransferId, string CandidateId, string Content);

    private static void RequireUi(HttpRequest request)
    {
        if (request.Headers["X-Longe-Client"] != "ui")
            throw new HostError("DENIED", 403);
    }

    internal static void Map(WebApplication app, TimeProvider? clock = null)
    {
        var transfer = new M3TransferService(clock);

        app.MapPost("/api/m3/transfer/preview", (TransferPreviewRequest input, HttpRequest request) =>
        {
            RequireUi(request);
            return Results.Json(transfer.Preview(input), HostJsonContext.Strict.TransferSessionView);
        });
        app.MapGet("/api/m3/transfer/{transferId}", (string transferId, HttpRequest request) =>
        {
            RequireUi(request);
            return Results.Json(transfer.Get(transferId), HostJsonContext.Strict.TransferSessionView);
        });
        app.MapPost("/api/m3/transfer/meaning", (TransferIdInput input, HttpRequest request) =>
        {
            RequireUi(request);
            return Results.Json(transfer.DefineMeaning(input.TransferId), HostJsonContext.Strict.TransferSessionView);
        });
        app.MapPost("/api/m3/transfer/plan", (TransferIdInput input, HttpRequest request) =>
        {
            RequireUi(request);
            return Results.Json(transfer.AcceptPlan(input.TransferId), HostJsonContext.Strict.TransferSessionView);
        });
        app.MapPost("/api/m3/transfer/approve", (TransferApproveRequest input, HttpRequest request) =>
        {
            RequireUi(request);
            return Results.Json(transfer.ApproveCandidate(input), HostJsonContext.Strict.TransferSessionView);
        });
        app.MapPost("/api/m3/transfer/reject", (TransferRejectInput input, HttpRequest request) =>
        {
            RequireUi(request);
            return Results.Json(transfer.RejectCandidate(input.TransferId, input.CandidateId, input.Reason ?? ""), HostJsonContext.Strict.TransferSessionView);
        });
        app.MapPost("/api/m3/transfer/recompute", (TransferRecomputeInput input, HttpRequest request) =>
        {
            RequireUi(request);
            return Results.Json(transfer.RecomputeCandidate(input.TransferId, input.CandidateId, input.Content), HostJsonContext.Strict.TransferSessionView);
        });
        app.MapPost("/api/m3/transfer/verify", (TransferIdInput input, HttpRequest request) =>
        {
            RequireUi(request);
            return Results.Json(transfer.RunVerification(input.TransferId), HostJsonContext.Strict.TransferSessionView);
        });
        app.MapPost("/api/m3/transfer/revoke", (TransferIdInput input, HttpRequest request) =>
        {
            RequireUi(request);
            return Results.Json(transfer.Revoke(input.TransferId), HostJsonContext.Strict.TransferSessionView);
        });
        app.MapPost("/api/m3/transfer/cancel", (TransferIdInput input, HttpRequest request) =>
        {
            RequireUi(request);
            return Results.Json(transfer.Cancel(input.TransferId), HostJsonContext.Strict.TransferSessionView);
        });
    }
}
