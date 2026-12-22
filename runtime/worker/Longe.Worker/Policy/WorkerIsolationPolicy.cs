namespace Longe.Worker.Policy;

// D-88, D-90 Q2, R-1, R-10, S-1, S-3, S-5, A-1, A-3, A-5, A-14.
// Deterministic isolation and authorization policy matching `formal/Formal/WorkerIsolation.lean` 1:1.

/// <summary>Worker R-1 §1. Unforgeable authenticated data-plane principal.</summary>
public sealed record WorkerPrincipal(
    string TenantId,
    string ClientAppId,
    string AccountId,
    long AuthGeneration);

/// <summary>Worker R-1 §3–§4. Target session or personal memory resource ownership tuple.</summary>
public sealed record WorkerTargetResource(
    string TenantId,
    string OriginClientAppId,
    string AccountId);

/// <summary>Worker R-1 §4–§5. Closed set of 13 data-plane operations on sessions and personal memory.</summary>
public enum WorkerDataOp
{
    SessionRead = 0,
    SessionList = 1,
    SessionSearch = 2,
    SessionExport = 3,
    SessionWrite = 4,
    DraftWrite = 5,
    AttachmentMutate = 6,
    SessionFork = 7,
    SessionStop = 8,
    CardApprove = 9,
    ColdReview = 10,
    MemoryRead = 11,
    MemoryWrite = 12
}

/// <summary>Worker R-1 §4. Data-plane access decision outcome.</summary>
public enum WorkerDataAccessResult
{
    Allow = 0,
    AllowReadOnlyCrossClient = 1,
    Deny = 2
}

/// <summary>Worker R-1 §2. Admin actor role separating tenant-scoped admins from platform ops.</summary>
public enum WorkerAdminKind
{
    TenantAdmin = 0,
    PlatformOps = 1
}

/// <summary>Worker R-1 §2, R-10. Closed set of admin-plane operations.</summary>
public enum WorkerAdminOp
{
    ConfigManage = 0,
    AccountManage = 1,
    ReadUserSessionContent = 2,
    ReadUserMemory = 3
}

/// <summary>Worker R-1 §2, R-10. Binary access decision for admin-plane operations.</summary>
public enum WorkerAdminAccessResult
{
    Allow = 0,
    Deny = 1
}

/// <summary>
/// Worker R-1, R-10, D-90 Q2. Pure deterministic isolation decisions corresponding verbatim to
/// <c>Formal.WorkerIsolation</c> in Lean.
/// </summary>
public static class WorkerIsolationPolicy
{
    /// <summary>
    /// Worker R-1 §4, D-90 Q2. Only session read/list/search/export are eligible for controlled
    /// cross-client read-only access when <c>crossClientSessionRead</c> is enabled.
    /// Personal memory ops and all session mutations are NEVER eligible.
    /// </summary>
    public static bool IsSessionReadOp(WorkerDataOp op) => op is
        WorkerDataOp.SessionRead or
        WorkerDataOp.SessionList or
        WorkerDataOp.SessionSearch or
        WorkerDataOp.SessionExport;

    /// <summary>
    /// Worker R-1, D-90 Q2. Exact equivalent of <c>Formal.WorkerIsolation.checkDataAccess</c>.
    /// </summary>
    public static WorkerDataAccessResult CheckDataAccess(
        WorkerPrincipal principal,
        WorkerTargetResource target,
        WorkerDataOp op,
        bool accountActive,
        long currentAuthGen,
        bool crossClientSessionRead)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(target);

        if (!accountActive)
            return WorkerDataAccessResult.Deny;
        if (principal.AuthGeneration != currentAuthGen)
            return WorkerDataAccessResult.Deny;
        if (!string.Equals(principal.TenantId, target.TenantId, StringComparison.Ordinal))
            return WorkerDataAccessResult.Deny;
        if (!string.Equals(principal.AccountId, target.AccountId, StringComparison.Ordinal))
            return WorkerDataAccessResult.Deny;
        if (string.Equals(principal.ClientAppId, target.OriginClientAppId, StringComparison.Ordinal))
            return WorkerDataAccessResult.Allow;
        if (IsSessionReadOp(op) && crossClientSessionRead)
            return WorkerDataAccessResult.AllowReadOnlyCrossClient;

        return WorkerDataAccessResult.Deny;
    }

    /// <summary>
    /// Worker R-1 §2, R-10. Exact equivalent of <c>Formal.WorkerIsolation.checkAdminAccess</c>.
    /// </summary>
    public static WorkerAdminAccessResult CheckAdminAccess(
        WorkerAdminKind kind,
        string actorTenant,
        string targetTenant,
        WorkerAdminOp op)
    {
        return op switch
        {
            WorkerAdminOp.ReadUserSessionContent or WorkerAdminOp.ReadUserMemory =>
                WorkerAdminAccessResult.Deny,
            WorkerAdminOp.ConfigManage or WorkerAdminOp.AccountManage =>
                kind switch
                {
                    WorkerAdminKind.TenantAdmin =>
                        string.Equals(actorTenant, targetTenant, StringComparison.Ordinal)
                            ? WorkerAdminAccessResult.Allow
                            : WorkerAdminAccessResult.Deny,
                    WorkerAdminKind.PlatformOps => WorkerAdminAccessResult.Allow,
                    _ => WorkerAdminAccessResult.Deny
                },
            _ => WorkerAdminAccessResult.Deny
        };
    }
}
