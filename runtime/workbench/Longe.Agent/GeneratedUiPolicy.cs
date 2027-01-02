namespace Longe.Agent;

// R-68, S-100, S-101. Formal.Workbench.GeneratedUi. No model reply may grant itself a tool.
internal enum GeneratedUiDecision { Discard, Draw, Repair, Text }

internal static class GeneratedUiPolicy
{
    internal static bool Offer(bool desktop, bool builtin, bool dialogue, bool answer) =>
        desktop && builtin && dialogue && answer;

    internal static GeneratedUiDecision Decide(bool live, bool valid, bool retried, bool budget) =>
        !live ? GeneratedUiDecision.Discard :
        valid ? GeneratedUiDecision.Draw :
        !retried && budget ? GeneratedUiDecision.Repair : GeneratedUiDecision.Text;
}
