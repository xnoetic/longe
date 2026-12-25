using Formal.Vectors;
using Longe.Agent.Core.Memory;
using Longe.Agent.Core.Ports;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>
/// Memory R-1, R-2, R-4, R-7, D-102 (#209, #210). Exhaustive replay of all 1065 Lean vectors in
/// <c>memory-policy-vectors.json</c> against <see cref="MemoryPolicyDecisions"/>.
/// </summary>
public sealed class MemoryPolicyFormalVectorTests
{
    private const string FileName = "memory-policy-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static MemoryHostKind ParseHostKind(string text) => text switch
    {
        "desktop" => MemoryHostKind.Desktop,
        "server" => MemoryHostKind.Server,
        _ => throw new InvalidOperationException($"Unknown hostKind: {text}")
    };

    private static MemoryScopeKind ParseScopeKind(string text) => text switch
    {
        "global" => MemoryScopeKind.Global,
        "project" => MemoryScopeKind.Project,
        _ => throw new InvalidOperationException($"Unknown scopeKind: {text}")
    };

    private static MemoryOp ParseMemoryOp(string text) => text switch
    {
        "read" => MemoryOp.Read,
        "write" => MemoryOp.Write,
        "propose" => MemoryOp.Propose,
        "promote" => MemoryOp.Promote,
        "consolidate" => MemoryOp.Consolidate,
        "archive_search" => MemoryOp.ArchiveSearch,
        _ => throw new InvalidOperationException($"Unknown memoryOp: {text}")
    };

    private static MemoryWriteSourceKind ParseSourceKind(string text) => text switch
    {
        "user_typed" => MemoryWriteSourceKind.UserTyped,
        "tool_output" => MemoryWriteSourceKind.ToolOutput,
        "external_mcp" => MemoryWriteSourceKind.ExternalMcp,
        "assistant_reply" => MemoryWriteSourceKind.AssistantReply,
        "interview_option" => MemoryWriteSourceKind.InterviewOption,
        "attachment" => MemoryWriteSourceKind.Attachment,
        _ => throw new InvalidOperationException($"Unknown write source: {text}")
    };

    private static MemoryLifecycleStatus ParseStatus(string text) => text switch
    {
        "pending_candidate" => MemoryLifecycleStatus.PendingCandidate,
        "active" => MemoryLifecycleStatus.Active,
        "archived_superseded" => MemoryLifecycleStatus.ArchivedSuperseded,
        _ => throw new InvalidOperationException($"Unknown status: {text}")
    };

    private static MemoryPromoteActor ParseActor(string text) => text switch
    {
        "user_explicit" => MemoryPromoteActor.UserExplicit,
        "model_tool" => MemoryPromoteActor.ModelTool,
        "routine_job" => MemoryPromoteActor.RoutineJob,
        "consolidator" => MemoryPromoteActor.Consolidator,
        _ => throw new InvalidOperationException($"Unknown promote actor: {text}")
    };

    private static MemoryInjectionMode ParseMode(string text) => text switch
    {
        "normal_turn" => MemoryInjectionMode.NormalTurn,
        "desktop_cold_review" => MemoryInjectionMode.DesktopColdReview,
        "server_cold_review" => MemoryInjectionMode.ServerColdReview,
        "liupei_cold_read" => MemoryInjectionMode.LiupeiColdRead,
        _ => throw new InvalidOperationException($"Unknown injection mode: {text}")
    };

    private static MemorySnapshotKind ParseSnapKind(string text) => text switch
    {
        "pinned" => MemorySnapshotKind.Pinned,
        "recall" => MemorySnapshotKind.Recall,
        _ => throw new InvalidOperationException($"Unknown snapshot kind: {text}")
    };

    private static SensitivityLevel ParseLevel(string text) => text switch
    {
        "l0_public" => SensitivityLevel.Public,
        "l1_internal" => SensitivityLevel.Internal,
        "l2_confidential" => SensitivityLevel.Confidential,
        "l3_secret" => SensitivityLevel.Secret,
        _ => throw new InvalidOperationException($"Unknown sensitivity level: {text}")
    };

    private static string FormatLevel(SensitivityLevel level) => level switch
    {
        SensitivityLevel.Public => "l0_public",
        SensitivityLevel.Internal => "l1_internal",
        SensitivityLevel.Confidential => "l2_confidential",
        SensitivityLevel.Secret => "l3_secret",
        _ => throw new InvalidOperationException(level.ToString())
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "partition_access":
                var actor = new MemoryPartition(
                    ParseHostKind(v.GetString("actorHostKind")),
                    v.GetString("actorTenantId"),
                    v.GetString("actorClientAppId"),
                    v.GetString("actorAccountId"),
                    ParseScopeKind(v.GetString("actorScopeKind")),
                    v.GetString("actorScopeId"));
                var target = new MemoryPartition(
                    ParseHostKind(v.GetString("targetHostKind")),
                    v.GetString("targetTenantId"),
                    v.GetString("targetClientAppId"),
                    v.GetString("targetAccountId"),
                    ParseScopeKind(v.GetString("targetScopeKind")),
                    v.GetString("targetScopeId"));
                var allowed = MemoryPolicyDecisions.CanAccessPartition(
                    actor,
                    target,
                    ParseMemoryOp(v.GetString("memoryOp")),
                    v.GetBoolean("incognito"),
                    v.GetBoolean("crossClientSessionRead"),
                    v.GetBoolean("allowCrossProjectArchiveSearch"));
                Assert.Equal(v.GetBoolean("expected"), allowed);
                break;

            case "direct_save":
                Assert.Equal(
                    v.GetBoolean("expected"),
                    MemoryPolicyDecisions.CanDirectSave(
                        ParseSourceKind(v.GetString("source")),
                        v.GetBoolean("verbatimMatch"),
                        v.GetBoolean("incognito"),
                        v.GetBoolean("autoSaveEnabled")));
                break;

            case "propose_candidate":
                Assert.Equal(
                    v.GetBoolean("expected"),
                    MemoryPolicyDecisions.CanProposeCandidate(
                        v.GetBoolean("incognito"),
                        v.GetBoolean("autoSaveEnabled"),
                        v.GetInt32("turnProposals"),
                        v.GetInt32("turnLimit"),
                        v.GetInt32("partitionQueueCount"),
                        v.GetInt32("queueLimit")));
                break;

            case "status_injectable":
                Assert.Equal(
                    v.GetBoolean("expected"),
                    MemoryPolicyDecisions.IsStatusInjectable(ParseStatus(v.GetString("status"))));
                break;

            case "promote_candidate":
                Assert.Equal(
                    v.GetBoolean("expected"),
                    MemoryPolicyDecisions.CanPromoteCandidate(
                        ParseActor(v.GetString("actor")),
                        ParseStatus(v.GetString("status"))));
                break;

            case "promoted_level":
                var promoted = MemoryPolicyDecisions.PromotedSensitivityLevel(
                    ParseLevel(v.GetString("candidateLevel")),
                    ParseLevel(v.GetString("requestedLevel")));
                Assert.Equal(v.GetString("expected"), FormatLevel(promoted));
                break;

            case "snapshot_replay":
                var mode = ParseMode(v.GetString("mode"));
                var check = new MemorySnapshotReplayCheck(
                    ParseSnapKind(v.GetString("kind")),
                    v.GetBoolean("incognito"),
                    v.GetBoolean("partitionAllowed"),
                    v.GetBoolean("existsLive"),
                    ParseStatus(v.GetString("liveStatus")),
                    v.GetBoolean("livePinned"),
                    v.GetBoolean("hashMatches"),
                    ParseLevel(v.GetString("liveLevel")),
                    ParseLevel(v.GetString("targetModelMaxLevel")));
                var replayed = MemoryPolicyDecisions.CanReplaySnapshotItem(mode, check);
                Assert.Equal(v.GetBoolean("expected"), replayed);
                if (mode != MemoryInjectionMode.NormalTurn)
                    Assert.Empty(MemoryPolicyDecisions.ReplaySnapshotList(mode, [check]));
                break;

            case "embedding_write":
                Assert.Equal(
                    v.GetBoolean("expected"),
                    MemoryPolicyDecisions.CanEgressEmbeddingWrite(
                        ParseStatus(v.GetString("memoryStatus")),
                        ParseLevel(v.GetString("memoryLevel")),
                        ParseLevel(v.GetString("embeddingMaxLevel"))));
                break;

            case "embedding_query":
                Assert.Equal(
                    v.GetBoolean("expected"),
                    MemoryPolicyDecisions.CanEgressEmbeddingQuery(
                        ParseLevel(v.GetString("sessionLevel")),
                        ParseLevel(v.GetString("userInputLevel")),
                        ParseLevel(v.GetString("maxAttachmentLevel")),
                        ParseLevel(v.GetString("embeddingMaxLevel"))));
                break;

            case "past_session":
                Assert.Equal(
                    v.GetBoolean("expected"),
                    MemoryPolicyDecisions.CanReturnPastSession(
                        v.GetBoolean("targetIncognito"),
                        v.GetBoolean("partitionAllowed"),
                        ParseLevel(v.GetString("sessionWatermark")),
                        ParseLevel(v.GetString("targetModelMaxLevel"))));
                break;

            case "consolidation_eligible":
                Assert.Equal(
                    v.GetBoolean("expected"),
                    MemoryPolicyDecisions.IsConsolidationEligible(
                        ParseStatus(v.GetString("status")),
                        v.GetBoolean("pinned")));
                break;

            case "cluster_max":
                var sources = v.Get("sourceLevels").EnumerateArray().Select(e => ParseLevel(e.GetString()!)).ToArray();
                var max = MemoryPolicyDecisions.ClusterMaxSensitivity(sources);
                Assert.Equal(v.GetNullableString("expected"), max.HasValue ? FormatLevel(max.Value) : null);
                break;

            case "consolidate_cluster":
                var levels = v.Get("clusterLevels").EnumerateArray().Select(e => ParseLevel(e.GetString()!)).ToArray();
                Assert.Equal(
                    v.GetBoolean("expected"),
                    MemoryPolicyDecisions.CanConsolidateCluster(
                        v.GetBoolean("samePartitionAndScope"),
                        v.GetBoolean("allEligible"),
                        levels,
                        v.GetBoolean("usesModel"),
                        ParseLevel(v.GetString("modelMaxLevel"))));
                break;

            case "restore_batch":
                Assert.Equal(
                    v.GetBoolean("expected"),
                    MemoryPolicyDecisions.CanRestoreBatch(
                        ParseStatus(v.GetString("mergedStatus")),
                        v.GetBoolean("mergedManuallyModifiedOrDeleted"),
                        v.GetBoolean("userConfirmedDiff")));
                break;

            default:
                throw new InvalidOperationException($"Unknown memory-policy op: {op}");
        }
    }

    [Fact]
    public void ExhaustiveDomainHasExactSizeAndAllOpsReplayed()
    {
        var all = FormalVectors.All(FileName);
        Assert.Equal(1065, all.Count);
        var counts = all.GroupBy(v => v.Op).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(
            [
                "cluster_max", "consolidate_cluster", "consolidation_eligible", "direct_save",
                "embedding_query", "embedding_write", "partition_access", "past_session",
                "promote_candidate", "promoted_level", "propose_candidate", "restore_batch",
                "snapshot_replay", "status_injectable"
            ],
            counts.Keys.Order());
        Assert.Equal(480, counts["partition_access"]);
        Assert.Equal(48, counts["direct_save"]);
        Assert.Equal(8, counts["propose_candidate"]);
        Assert.Equal(3, counts["status_injectable"]);
        Assert.Equal(12, counts["promote_candidate"]);
        Assert.Equal(16, counts["promoted_level"]);
        Assert.Equal(96, counts["snapshot_replay"]);
        Assert.Equal(48, counts["embedding_write"]);
        Assert.Equal(256, counts["embedding_query"]);
        Assert.Equal(64, counts["past_session"]);
        Assert.Equal(6, counts["consolidation_eligible"]);
        Assert.Equal(8, counts["cluster_max"]);
        Assert.Equal(8, counts["consolidate_cluster"]);
        Assert.Equal(12, counts["restore_batch"]);
        Assert.Equal(all.Count, all.Select(v => (v.Op, v.Name)).Distinct().Count());
    }
}
