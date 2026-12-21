using Formal.Vectors;
using Longe.Worker.Policy;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>
/// Worker R-1, R-10, D-88, D-90 Q2 (#184, #186). Exhaustive replay of all 292 Lean vectors in
/// <c>worker-isolation-vectors.json</c> against <see cref="WorkerIsolationPolicy"/>.
/// </summary>
public sealed class WorkerIsolationFormalVectorTests
{
    private const string FileName = "worker-isolation-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static WorkerDataOp ParseDataOp(string text) => text switch
    {
        "session_read" => WorkerDataOp.SessionRead,
        "session_list" => WorkerDataOp.SessionList,
        "session_search" => WorkerDataOp.SessionSearch,
        "session_export" => WorkerDataOp.SessionExport,
        "session_write" => WorkerDataOp.SessionWrite,
        "draft_write" => WorkerDataOp.DraftWrite,
        "attachment_mutate" => WorkerDataOp.AttachmentMutate,
        "session_fork" => WorkerDataOp.SessionFork,
        "session_stop" => WorkerDataOp.SessionStop,
        "card_approve" => WorkerDataOp.CardApprove,
        "cold_review" => WorkerDataOp.ColdReview,
        "memory_read" => WorkerDataOp.MemoryRead,
        "memory_write" => WorkerDataOp.MemoryWrite,
        _ => throw new InvalidOperationException($"Unknown dataOp: {text}")
    };

    private static string FormatDataResult(WorkerDataAccessResult result) => result switch
    {
        WorkerDataAccessResult.Allow => "allow",
        WorkerDataAccessResult.AllowReadOnlyCrossClient => "allow_read_only_cross_client",
        WorkerDataAccessResult.Deny => "deny",
        _ => throw new InvalidOperationException(result.ToString())
    };

    private static WorkerAdminKind ParseAdminKind(string text) => text switch
    {
        "tenant_admin" => WorkerAdminKind.TenantAdmin,
        "platform_ops" => WorkerAdminKind.PlatformOps,
        _ => throw new InvalidOperationException($"Unknown adminKind: {text}")
    };

    private static WorkerAdminOp ParseAdminOp(string text) => text switch
    {
        "config_manage" => WorkerAdminOp.ConfigManage,
        "account_manage" => WorkerAdminOp.AccountManage,
        "read_user_session_content" => WorkerAdminOp.ReadUserSessionContent,
        "read_user_memory" => WorkerAdminOp.ReadUserMemory,
        _ => throw new InvalidOperationException($"Unknown adminOp: {text}")
    };

    private static string FormatAdminResult(WorkerAdminAccessResult result) => result switch
    {
        WorkerAdminAccessResult.Allow => "allow",
        WorkerAdminAccessResult.Deny => "deny",
        _ => throw new InvalidOperationException(result.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "data_access":
                var principal = new WorkerPrincipal(
                    v.GetString("principalTenant"),
                    v.GetString("principalClientApp"),
                    v.GetString("principalAccount"),
                    v.GetInt64("principalAuthGen"));
                var target = new WorkerTargetResource(
                    v.GetString("targetTenant"),
                    v.GetString("targetOriginClientApp"),
                    v.GetString("targetAccount"));
                var actualData = WorkerIsolationPolicy.CheckDataAccess(
                    principal,
                    target,
                    ParseDataOp(v.GetString("dataOp")),
                    v.GetBoolean("accountActive"),
                    v.GetInt64("currentAuthGen"),
                    v.GetBoolean("crossClientSessionRead"));
                Assert.Equal(v.GetString("expected"), FormatDataResult(actualData));
                break;

            case "admin_access":
                var actualAdmin = WorkerIsolationPolicy.CheckAdminAccess(
                    ParseAdminKind(v.GetString("adminKind")),
                    v.GetString("actorTenant"),
                    v.GetString("targetTenant"),
                    ParseAdminOp(v.GetString("adminOp")));
                Assert.Equal(v.GetString("expected"), FormatAdminResult(actualAdmin));
                break;

            default:
                throw new InvalidOperationException($"Unknown worker-isolation op: {op}");
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var all = FormalVectors.All(FileName);
        Assert.Equal(292, all.Count);
        var counts = all.GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(["admin_access", "data_access"], counts.Keys.Order());
        Assert.Equal(260, counts["data_access"]);
        Assert.Equal(32, counts["admin_access"]);
        Assert.Equal(13, Enum.GetValues<WorkerDataOp>().Length);
        Assert.Equal(3, Enum.GetValues<WorkerDataAccessResult>().Length);
        Assert.Equal(2, Enum.GetValues<WorkerAdminKind>().Length);
        Assert.Equal(4, Enum.GetValues<WorkerAdminOp>().Length);
        Assert.Equal(2, Enum.GetValues<WorkerAdminAccessResult>().Length);
        Assert.Equal(all.Count, all.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
