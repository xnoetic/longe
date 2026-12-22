using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Agent.Core.Tests;

// #185, D-88, R-1, R-10. Exhaustive 1:1 whitelist parity verification across EVERY AgentOperationKind
// enum value for all 3 actor planes plus unknown enum casts (default-deny).
public sealed class OperationWhitelistTests
{
    private static readonly AgentOperationKind[] ExpectedDataPlaneOps =
    [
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
    ];

    private static readonly AgentOperationKind[] ExpectedAdminPlaneOps =
    [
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
    ];

    private static readonly AgentOperationKind[] ExpectedDesktopOnlyOps =
    [
        AgentOperationKind.DesktopProjectDirectoryGrant,
        AgentOperationKind.DesktopLocalStorageMaintenance,
        AgentOperationKind.DesktopTerminalAccess,
        AgentOperationKind.DesktopProviderLocalEdit,
        AgentOperationKind.DesktopSecretLocalEdit
    ];

    [Fact]
    public void EveryOperationEnumMemberIsPartitionedCleanlyWithZeroOverlap()
    {
        var allDefined = Enum.GetValues<AgentOperationKind>();
        var combined = ExpectedDataPlaneOps
            .Concat(ExpectedAdminPlaneOps)
            .Concat(ExpectedDesktopOnlyOps)
            .ToArray();

        Assert.Equal(allDefined.Length, combined.Length);
        Assert.Equal(allDefined.Length, combined.Distinct().Count());
        Assert.Equal(allDefined.ToHashSet(), combined.ToHashSet());
    }

    [Fact]
    public void AccountDataPlaneMatchesExactWhitelist_R1()
    {
        var authorizer = DefaultOperationWhitelistAuthorizer.Instance;
        var expected = ExpectedDataPlaneOps.ToHashSet();

        foreach (var op in Enum.GetValues<AgentOperationKind>())
        {
            var shouldAllow = expected.Contains(op);
            var decision = authorizer.Authorize(OperationActorKind.AccountDataPlane, op);
            Assert.Equal(shouldAllow, decision.Allowed);
            Assert.Equal(shouldAllow, authorizer.IsAllowed(OperationActorKind.AccountDataPlane, op));
        }

        // Explicitly confirm admin & desktop-host-only operations are denied.
        Assert.False(authorizer.IsAllowed(OperationActorKind.AccountDataPlane, AgentOperationKind.AdminModelPoolManage));
        Assert.False(authorizer.IsAllowed(OperationActorKind.AccountDataPlane, AgentOperationKind.AdminSecretWrite));
        Assert.False(authorizer.IsAllowed(OperationActorKind.AccountDataPlane, AgentOperationKind.DesktopProjectDirectoryGrant));
        Assert.False(authorizer.IsAllowed(OperationActorKind.AccountDataPlane, AgentOperationKind.DesktopProviderLocalEdit));
        Assert.False(authorizer.IsAllowed(OperationActorKind.AccountDataPlane, AgentOperationKind.DesktopSecretLocalEdit));
    }

    [Fact]
    public void TenantAdminPlaneMatchesExactWhitelistAndEnforcesPrivacyBoundary_R1_R10()
    {
        var authorizer = DefaultOperationWhitelistAuthorizer.Instance;
        var expected = ExpectedAdminPlaneOps.ToHashSet();

        foreach (var op in Enum.GetValues<AgentOperationKind>())
        {
            var shouldAllow = expected.Contains(op);
            var decision = authorizer.Authorize(OperationActorKind.TenantAdminPlane, op);
            Assert.Equal(shouldAllow, decision.Allowed);
            Assert.Equal(shouldAllow, authorizer.IsAllowed(OperationActorKind.TenantAdminPlane, op));
        }

        // R-10: Admins cannot read user session content or personal memory.
        var sessionRead = authorizer.Authorize(OperationActorKind.TenantAdminPlane, AgentOperationKind.SessionRead);
        Assert.False(sessionRead.Allowed);
        Assert.Equal("ADMIN_PRIVACY_BOUNDARY_DENIED", sessionRead.ReasonCode);

        var memoryList = authorizer.Authorize(OperationActorKind.TenantAdminPlane, AgentOperationKind.MemoryList);
        Assert.False(memoryList.Allowed);
        Assert.Equal("ADMIN_PRIVACY_BOUNDARY_DENIED", memoryList.ReasonCode);

        Assert.False(authorizer.IsAllowed(OperationActorKind.TenantAdminPlane, AgentOperationKind.DesktopProjectDirectoryGrant));
    }

    [Fact]
    public void DesktopHostOnlyAllowsDesktopHostAndOwnerOpsButDeniesTenantAdminOps()
    {
        var authorizer = DefaultOperationWhitelistAuthorizer.Instance;
        var expected = ExpectedDataPlaneOps.Concat(ExpectedDesktopOnlyOps).ToHashSet();

        foreach (var op in Enum.GetValues<AgentOperationKind>())
        {
            var shouldAllow = expected.Contains(op);
            var decision = authorizer.Authorize(OperationActorKind.DesktopHostOnly, op);
            Assert.Equal(shouldAllow, decision.Allowed);
            Assert.Equal(shouldAllow, authorizer.IsAllowed(OperationActorKind.DesktopHostOnly, op));
        }
    }

    [Fact]
    public void UnknownOperationOrActorIsDefaultDenied_R1()
    {
        var authorizer = DefaultOperationWhitelistAuthorizer.Instance;
        var invalidOp = (AgentOperationKind)99999;
        var invalidActor = (OperationActorKind)99999;

        foreach (var actor in Enum.GetValues<OperationActorKind>())
        {
            var decision = authorizer.Authorize(actor, invalidOp);
            Assert.False(decision.Allowed);
            Assert.Equal("OPERATION_DENIED_DEFAULT", decision.ReasonCode);
            Assert.False(authorizer.IsAllowed(actor, invalidOp));
        }

        var unknownActorDecision = authorizer.Authorize(invalidActor, AgentOperationKind.SessionRead);
        Assert.False(unknownActorDecision.Allowed);
        Assert.Equal("UNKNOWN_ACTOR_DENIED", unknownActorDecision.ReasonCode);
        Assert.Empty(authorizer.AllowedOperationsFor(invalidActor));
    }
}
