using System.Collections.Frozen;

namespace Longe.Agent.Core.Ports;

// D-88, R-1, R-10. Port 6: Operation Origin & Permission Whitelist Port.
// Replaces the single desktop `trusted` boolean gate with an explicit, default-deny per-actor whitelist
// separating AccountDataPlane, TenantAdminPlane, and DesktopHostOnly operations.

public enum OperationActorKind
{
    AccountDataPlane = 0,
    TenantAdminPlane = 1,
    DesktopHostOnly = 2,
    RemoteViewer = 3,
    RemoteOperator = 4
}

public enum AgentOperationKind
{
    // Data-plane owner operations (23)
    SessionCreate,
    SessionList,
    SessionSearch,
    SessionRead,
    SessionExport,
    SessionSubmitTurn,
    SessionStop,
    SessionSaveDraft,
    SessionFork,
    SessionArchive,
    AttachmentUpload,
    AttachmentRead,
    AttachmentErase,
    DecisionApproveOrReject,
    InterviewAnswer,
    ColdReviewTrigger,
    SelectLogicalModelAlias,
    MemoryList,
    MemoryWrite,
    MemoryDelete,
    MemoryExport,
    RoutineManageOwn,
    PersonalMcpManageOwn,

    // Tenant-admin control-plane operations (10)
    AdminProfileManage,
    AdminSystemPromptPublish,
    AdminSkillCatalogManage,
    AdminModelPoolManage,
    AdminSecretWrite,
    AdminEnterpriseMcpManage,
    AdminBoundarySwitchManage,
    AdminAccountSuspendOrRestore,
    AdminAccountOffboard,
    AdminAuditRead,

    // Desktop-host-only operations (5)
    DesktopProjectDirectoryGrant,
    DesktopLocalStorageMaintenance,
    DesktopTerminalAccess,
    DesktopProviderLocalEdit,
    DesktopSecretLocalEdit
}

public sealed record OperationAuthorizationDecision(
    bool Allowed,
    OperationActorKind Actor,
    AgentOperationKind Operation,
    string ReasonCode,
    string? Detail = null);

/// <summary>
/// Port 6: Default-deny operation whitelist authorizer (R-1, R-10).
/// </summary>
public interface IOperationAuthorizer
{
    OperationAuthorizationDecision Authorize(OperationActorKind actor, AgentOperationKind operation);
    bool IsAllowed(OperationActorKind actor, AgentOperationKind operation);
    IReadOnlySet<AgentOperationKind> AllowedOperationsFor(OperationActorKind actor);
}

/// <summary>
/// Canonical default-deny whitelist separating AccountDataPlane, TenantAdminPlane, and DesktopHostOnly (R-1, R-10).
/// </summary>
public sealed class DefaultOperationWhitelistAuthorizer : IOperationAuthorizer
{
    public static readonly DefaultOperationWhitelistAuthorizer Instance = new();

    private static readonly FrozenSet<AgentOperationKind> AccountDataPlaneAllowed = new[]
    {
        AgentOperationKind.SessionCreate,
        AgentOperationKind.SessionList,
        AgentOperationKind.SessionSearch,
        AgentOperationKind.SessionRead,
        AgentOperationKind.SessionExport,
        AgentOperationKind.SessionSubmitTurn,
        AgentOperationKind.SessionStop,
        AgentOperationKind.SessionSaveDraft,
        AgentOperationKind.SessionFork,
        AgentOperationKind.SessionArchive,
        AgentOperationKind.AttachmentUpload,
        AgentOperationKind.AttachmentRead,
        AgentOperationKind.AttachmentErase,
        AgentOperationKind.DecisionApproveOrReject,
        AgentOperationKind.InterviewAnswer,
        AgentOperationKind.ColdReviewTrigger,
        AgentOperationKind.SelectLogicalModelAlias,
        AgentOperationKind.MemoryList,
        AgentOperationKind.MemoryWrite,
        AgentOperationKind.MemoryDelete,
        AgentOperationKind.MemoryExport,
        AgentOperationKind.RoutineManageOwn,
        AgentOperationKind.PersonalMcpManageOwn
    }.ToFrozenSet();

    // R-10: Tenant admins manage tenant configuration, accounts, and sanitized audit metadata ONLY.
    // User session content and personal memory reads are strictly excluded.
    private static readonly FrozenSet<AgentOperationKind> TenantAdminPlaneAllowed = new[]
    {
        AgentOperationKind.AdminProfileManage,
        AgentOperationKind.AdminSystemPromptPublish,
        AgentOperationKind.AdminSkillCatalogManage,
        AgentOperationKind.AdminModelPoolManage,
        AgentOperationKind.AdminSecretWrite,
        AgentOperationKind.AdminEnterpriseMcpManage,
        AgentOperationKind.AdminBoundarySwitchManage,
        AgentOperationKind.AdminAccountSuspendOrRestore,
        AgentOperationKind.AdminAccountOffboard,
        AgentOperationKind.AdminAuditRead
    }.ToFrozenSet();

    // Local Desktop Host may execute desktop-host-only controls plus desktop owner actions (preserving local Host behavior).
    private static readonly FrozenSet<AgentOperationKind> DesktopHostOnlyAllowed = AccountDataPlaneAllowed
        .Concat(new[]
        {
            AgentOperationKind.DesktopProjectDirectoryGrant,
            AgentOperationKind.DesktopLocalStorageMaintenance,
            AgentOperationKind.DesktopTerminalAccess,
            AgentOperationKind.DesktopProviderLocalEdit,
            AgentOperationKind.DesktopSecretLocalEdit
        })
        .ToFrozenSet();

    // M18 (D-141, Workbench R-73): RemoteViewer is strictly read-only.
    private static readonly FrozenSet<AgentOperationKind> RemoteViewerAllowed = new[]
    {
        AgentOperationKind.SessionList,
        AgentOperationKind.SessionSearch,
        AgentOperationKind.SessionRead,
        AgentOperationKind.AttachmentRead,
        AgentOperationKind.MemoryList
    }.ToFrozenSet();

    // M18 (D-141, Workbench R-73..R-75): RemoteOperator may drive workbench conversations & bound approvals,
    // never DesktopHostOnly controls (terminal, provider/secret edit, folder grant, local storage) or TenantAdmin.
    private static readonly FrozenSet<AgentOperationKind> RemoteOperatorAllowed = RemoteViewerAllowed
        .Concat(new[]
        {
            AgentOperationKind.SessionCreate,
            AgentOperationKind.SessionFork,
            AgentOperationKind.SessionArchive,
            AgentOperationKind.SessionSaveDraft,
            AgentOperationKind.AttachmentUpload,
            AgentOperationKind.AttachmentErase,
            AgentOperationKind.SessionSubmitTurn,
            AgentOperationKind.SessionStop,
            AgentOperationKind.InterviewAnswer,
            AgentOperationKind.SelectLogicalModelAlias,
            AgentOperationKind.MemoryWrite,
            AgentOperationKind.MemoryDelete,
            AgentOperationKind.DecisionApproveOrReject
        })
        .ToFrozenSet();

    private static readonly FrozenSet<AgentOperationKind> EmptySet = FrozenSet<AgentOperationKind>.Empty;

    public IReadOnlySet<AgentOperationKind> AllowedOperationsFor(OperationActorKind actor) => actor switch
    {
        OperationActorKind.AccountDataPlane => AccountDataPlaneAllowed,
        OperationActorKind.TenantAdminPlane => TenantAdminPlaneAllowed,
        OperationActorKind.DesktopHostOnly => DesktopHostOnlyAllowed,
        OperationActorKind.RemoteViewer => RemoteViewerAllowed,
        OperationActorKind.RemoteOperator => RemoteOperatorAllowed,
        _ => EmptySet
    };

    public bool IsAllowed(OperationActorKind actor, AgentOperationKind operation) =>
        Enum.IsDefined(actor) &&
        Enum.IsDefined(operation) &&
        AllowedOperationsFor(actor).Contains(operation);

    public OperationAuthorizationDecision Authorize(OperationActorKind actor, AgentOperationKind operation)
    {
        if (!Enum.IsDefined(actor))
        {
            return new OperationAuthorizationDecision(
                Allowed: false,
                Actor: actor,
                Operation: operation,
                ReasonCode: "UNKNOWN_ACTOR_DENIED",
                Detail: "未知操作主体平面，默认拒绝（R-1）。");
        }

        if (!Enum.IsDefined(operation))
        {
            return new OperationAuthorizationDecision(
                Allowed: false,
                Actor: actor,
                Operation: operation,
                ReasonCode: "OPERATION_DENIED_DEFAULT",
                Detail: "未列入白名单的操作默认拒绝（R-1）。");
        }

        if (AllowedOperationsFor(actor).Contains(operation))
        {
            return new OperationAuthorizationDecision(
                Allowed: true,
                Actor: actor,
                Operation: operation,
                ReasonCode: "ALLOWED");
        }

        var reason = actor == OperationActorKind.TenantAdminPlane && AccountDataPlaneAllowed.Contains(operation)
            ? "ADMIN_PRIVACY_BOUNDARY_DENIED"
            : "OPERATION_DENIED";

        return new OperationAuthorizationDecision(
            Allowed: false,
            Actor: actor,
            Operation: operation,
            ReasonCode: reason,
            Detail: $"主体平面 {actor} 不允许执行操作 {operation}。");
    }
}
