namespace Longe.Worker.AgUi;

// M17 (#400, #405, #407) — Worker R-15..R-18.
// Optional AG-UI 1.0 protocol entry settings. Strictly disabled by default so existing Worker deployments
// and embedded workbenches keep their exact behavior unless an operator opts in.
public sealed class WorkerAgUiOptions
{
    /// <summary>R-15 §1: Must be explicitly enabled; default false (returns 503 AGUI_DISABLED).</summary>
    public bool Enabled { get; set; }

    /// <summary>R-18 / #405: Optional trusted Baici activity delivery (default false for first-batch read-only).</summary>
    public bool AllowBaiciActivity { get; set; }

    /// <summary>R-18: Authoritative trusted source identifier emitted on Longe-originated Baici activity frames.</summary>
    public string TrustedBaiciSourceId { get; set; } = "longe.worker.agui";

    /// <summary>R-17: Default expiry window for AG-UI `ask_user` interrupts.</summary>
    public TimeSpan InterviewInterruptTtl { get; set; } = TimeSpan.FromMinutes(30);
}
