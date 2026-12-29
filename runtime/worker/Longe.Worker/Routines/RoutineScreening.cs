using Longe.Agent.Core.Security;
using Longe.Worker.Storage;

namespace Longe.Worker.Routines;

/// <summary>R-14. A schedule confirmation cannot confirm a credential or approve a later tool response.</summary>
internal static class RoutineScreening
{
    internal const string PromptBlocked = "例行包含疑似机密，未获准运行。请删除或脱敏后重新设置。";

    internal static ScreeningResult Outbound(WorkerRoutineRecord routine) =>
        CredentialPhishingScreener.ScreenOutboundShapes($"{routine.Name}\n{routine.PromptText}\n{routine.PrecheckToolName}");

    internal static ScreeningResult Inbound(string? text) =>
        Policy.ToolResponseScreening.Check(text, checkSecrets: true);
}
