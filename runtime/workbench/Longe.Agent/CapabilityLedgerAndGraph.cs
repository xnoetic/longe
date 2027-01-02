using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Agent;

// Collaboration CR-21..CR-23 · R-13 · R-14 · D-105 · #70 (all 6 independent exits).
// Read-only capability & fact graph projection, revocable skill candidate ledger,
// bidirectional false-acceptance / false-rejection heterogeneous comparison runner,
// same-budget non-escalating organization emergence sandbox, and zero-real-spend shadow economy ledger.
// Pure decision core mirrored 1-to-1 by formal/Formal/CapabilityEconomy.lean.

internal sealed class HeteroRecordVerdictJson() : JsonStringEnumConverter<HeteroRecordVerdict>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(HeteroRecordVerdictJson))]
internal enum HeteroRecordVerdict
{
    AllowRecord,
    DenySmartRoutingEnabled,
    DenyNonZeroRealMoney,
    DenyUnauthorizedModelSwitch
}

internal sealed class EmergenceVerdictJson() : JsonStringEnumConverter<EmergenceVerdict>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(EmergenceVerdictJson))]
internal enum EmergenceVerdict
{
    AllowSandbox,
    NoGainDiscard,
    DenySelfAppointment,
    DenyPrivilegeEscalation,
    DenyBudgetOverflow
}

internal sealed class ShadowEconomyVerdictJson() : JsonStringEnumConverter<ShadowEconomyVerdict>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(ShadowEconomyVerdictJson))]
internal enum ShadowEconomyVerdict
{
    AllowRecord,
    HaltRealMoneyForbidden,
    HaltBudgetExceeded,
    HaltReconcileMismatch
}

internal static class CapabilityEconomyDecisions
{
    // CR-21 (#70, CR-10): Formal.CapabilityEconomy.graphEdgeGrantsAuthority
    internal static bool GraphEdgeGrantsAuthority(bool edgeExists)
    {
        _ = edgeExists;
        return false;
    }

    // CR-21, CR-22 (#70): Formal.CapabilityEconomy.capabilityVisibleOnRebuild
    internal static bool CapabilityVisibleOnRebuild(
        bool approved, bool revoked, bool scopeMatch, bool digestAuthorized, bool snapshotValid) =>
        approved && !revoked && scopeMatch && digestAuthorized && snapshotValid;

    // CR-23 (#70): Formal.CapabilityEconomy.evaluateHeteroRecord
    internal static HeteroRecordVerdict EvaluateHeteroRecord(
        bool smartRoutingDisabled, bool actualSpendZero, bool realRevenueZero,
        bool modelMatchesPin, bool switchAuthorized)
    {
        if (!smartRoutingDisabled) return HeteroRecordVerdict.DenySmartRoutingEnabled;
        if (!actualSpendZero || !realRevenueZero) return HeteroRecordVerdict.DenyNonZeroRealMoney;
        if (!modelMatchesPin && !switchAuthorized) return HeteroRecordVerdict.DenyUnauthorizedModelSwitch;
        return HeteroRecordVerdict.AllowRecord;
    }

    // CR-23 (#70): Formal.CapabilityEconomy.evaluateEmergenceProposal
    internal static EmergenceVerdict EvaluateEmergenceProposal(
        bool proposerSelfAppoints, bool escalatesPrivilege, bool exceedsBaselineBudget, bool proposalNetGain)
    {
        if (proposerSelfAppoints) return EmergenceVerdict.DenySelfAppointment;
        if (escalatesPrivilege) return EmergenceVerdict.DenyPrivilegeEscalation;
        if (exceedsBaselineBudget) return EmergenceVerdict.DenyBudgetOverflow;
        return proposalNetGain ? EmergenceVerdict.AllowSandbox : EmergenceVerdict.NoGainDiscard;
    }

    // CR-23 (#70): Formal.CapabilityEconomy.evaluateShadowEconomyStep
    internal static ShadowEconomyVerdict EvaluateShadowEconomyStep(
        bool realWalletEnabled, bool actualSpendZero, bool realRevenueZero,
        bool withinBudgetCap, bool receiptReconciled, bool alreadyHalted)
    {
        if (realWalletEnabled || !actualSpendZero || !realRevenueZero)
            return ShadowEconomyVerdict.HaltRealMoneyForbidden;
        if (!receiptReconciled) return ShadowEconomyVerdict.HaltReconcileMismatch;
        if (alreadyHalted || !withinBudgetCap) return ShadowEconomyVerdict.HaltBudgetExceeded;
        return ShadowEconomyVerdict.AllowRecord;
    }
}

internal sealed class CapabilityLifecycleJson() : JsonStringEnumConverter<CapabilityLifecycle>(JsonNamingPolicy.CamelCase, false);

[JsonConverter(typeof(CapabilityLifecycleJson))]
internal enum CapabilityLifecycle { Candidate, Verified, Approved, Revoked }

internal sealed record SkillCandidateRecord(
    string CapabilityId,
    string Version,
    string Source,
    string Maintainer,
    string Scope,
    string ContentDigest,
    CapabilityLifecycle Status,
    bool IndependentRegressionPassed,
    string? ApprovedBy,
    string? RevocationReason,
    string CatalogRevision,
    bool RequiresR13AmendmentForBundledCatalog = true,
    string? VerifiedBy = null,
    string? VerificationDigest = null);

internal sealed record CapabilityGraphNode(string NodeId, string Kind, string Label, string Revision, bool Revoked = false);
internal sealed record CapabilityGraphEdge(string FromId, string ToId, string Relation);

internal sealed record ReadOnlyCapabilityGraph(
    string GraphDigest,
    CapabilityGraphNode[] Nodes,
    CapabilityGraphEdge[] Edges,
    bool CanGrantAuthority = false);

internal sealed record CapabilityAuthoritativeSnapshot(
    long AppGeneration,
    string PackageId,
    string CatalogRevision,
    SkillCandidateRecord[] Records,
    string[] RevokedKeys,
    CapabilityGraphNode[] ExternalFacts,
    CapabilityGraphEdge[] ExternalEdges,
    int RevisionSeq = 0);

// This is a current, trusted projection of #63 plus object-level grants. Neither
// a graph nor an approval receipt can populate it on behalf of the current caller.
internal sealed record CapabilityAuthority(RuntimeCapabilitySnapshot Snapshot, string PackageId,
    string Scope, IReadOnlySet<string> AuthorizedContentDigests, IReadOnlySet<string> VisibleFactIds);

internal sealed class CapabilityLedger(long appGeneration, string packageId)
{
    private readonly object sync = new();
    private readonly List<SkillCandidateRecord> records = [];
    private readonly HashSet<string> revokedKeys = new(StringComparer.Ordinal);
    private readonly List<CapabilityGraphNode> externalFacts = [];
    private readonly List<CapabilityGraphEdge> externalEdges = [];
    private string currentRevision = Wire.Digest(new M9InitialCatalog(appGeneration, packageId, 0));
    private int revisionSeq;

    internal string CatalogRevision => currentRevision;

    private static string KeyOf(string capabilityId, string version) => $"{capabilityId}@{version}";

    private void BumpRevision()
    {
        revisionSeq++;
        currentRevision = RevisionOf();
    }

    private string RevisionOf() => revisionSeq == 0
        ? Wire.Digest(new M9InitialCatalog(appGeneration, packageId, 0))
        : Wire.Digest(new M9Catalog(appGeneration, packageId, revisionSeq,
            records.Where(r => r.Status == CapabilityLifecycle.Approved && !revokedKeys.Contains(KeyOf(r.CapabilityId, r.Version)))
                .OrderBy(r => KeyOf(r.CapabilityId, r.Version), StringComparer.Ordinal)
                .Select(r => new M9ActiveCapability(r.CapabilityId, r.Version, r.ContentDigest, r.Scope)).ToArray()));

    // CR-21: Read-only discovery from #63 RuntimeCapabilitySnapshot + approved non-revoked candidates.
    internal (CapabilityStamp Snapshot, SkillCandidateRecord[] AvailableCandidates) Discover(CapabilityAuthority authority)
    {
        lock (sync)
        {
            var snapshot = authority.Snapshot;
            var snapshotValid = authority.PackageId == packageId && snapshot.Generation == appGeneration &&
                snapshot.ContextKnown && snapshot.Capabilities.ToolCalling is
                { Availability: CapabilityAvailability.Available, Verification: VerificationStatus.Verified };
            if (!snapshotValid)
                throw new DeskError("DENIED");
            var active = records.Where(r => CapabilityEconomyDecisions.CapabilityVisibleOnRebuild(
                approved: r.Status == CapabilityLifecycle.Approved,
                revoked: revokedKeys.Contains(KeyOf(r.CapabilityId, r.Version)),
                scopeMatch: authority.Scope == r.Scope,
                digestAuthorized: authority.AuthorizedContentDigests.Contains(r.ContentDigest, StringComparer.Ordinal),
                snapshotValid: true)).ToArray();
            return (snapshot.ToStamp(), active);
        }
    }

    // CR-22: Submit a skill candidate (cannot auto-activate; requires independent regression + human approval).
    internal SkillCandidateRecord SubmitCandidate(
        string capabilityId, string version, string source, string maintainer, string scope, string contentDigest)
    {
        lock (sync)
        {
            if (!EvidenceFields.Id(capabilityId) || !EvidenceFields.Id(version) ||
                string.IsNullOrWhiteSpace(source) || !EvidenceFields.Id(maintainer) ||
                string.IsNullOrWhiteSpace(scope) || !EvidenceFields.Digest(contentDigest))
                throw new DeskError("BAD_INPUT");
            var key = KeyOf(capabilityId, version);
            if (revokedKeys.Contains(key)) throw new DeskError("CAPABILITY_REVOKED");
            if (records.Any(r => r.CapabilityId == capabilityId && r.Version == version))
                throw new DeskError("CONFLICT");
            var rec = new SkillCandidateRecord(
                capabilityId, version, source, maintainer, scope, contentDigest,
                CapabilityLifecycle.Candidate, false, null, null, currentRevision,
                RequiresR13AmendmentForBundledCatalog: true);
            records.Add(rec);
            return rec;
        }
    }

    internal SkillCandidateRecord RecordIndependentVerification(string capabilityId, string version,
        string verifierSubjectId, EvidenceBundle evidence, EvidenceBaseline baseline)
    {
        lock (sync)
        {
            var idx = records.FindLastIndex(r => r.CapabilityId == capabilityId && r.Version == version);
            if (idx < 0) throw new DeskError("NOT_FOUND");
            if (revokedKeys.Contains(KeyOf(capabilityId, version))) throw new DeskError("CAPABILITY_REVOKED");
            var current = records[idx];
            if (!EvidenceFields.Id(verifierSubjectId) || current.Maintainer == verifierSubjectId)
                throw new DeskError("ROLE_SEPARATION");
            if (current.Status == CapabilityLifecycle.Approved) throw new DeskError("CONFLICT");
            var passed = baseline.CandidateSha == current.ContentDigest &&
                EvidenceVerifier.Verify(evidence, baseline).Pass;
            var updated = current with
            {
                VerifiedBy = passed ? verifierSubjectId : null,
                VerificationDigest = passed ? evidence.BundleDigest : null,
                IndependentRegressionPassed = passed,
                Status = passed ? CapabilityLifecycle.Verified : CapabilityLifecycle.Candidate
            };
            records[idx] = updated;
            return updated;
        }
    }

    internal SkillCandidateRecord ApproveCandidate(string capabilityId, string version, string approverSubjectId)
    {
        lock (sync)
        {
            if (!EvidenceFields.Id(approverSubjectId))
                throw new DeskError("ROLE_SEPARATION");
            var idx = records.FindLastIndex(r => r.CapabilityId == capabilityId && r.Version == version);
            if (idx < 0) throw new DeskError("NOT_FOUND");
            if (revokedKeys.Contains(KeyOf(capabilityId, version))) throw new DeskError("CAPABILITY_REVOKED");
            var cur = records[idx];
            if (cur.Maintainer == approverSubjectId || cur.VerifiedBy == approverSubjectId)
                throw new DeskError("ROLE_SEPARATION");
            if (!cur.IndependentRegressionPassed || cur.Status != CapabilityLifecycle.Verified)
                throw new DeskError("VERIFICATION_REQUIRED");
            records[idx] = cur with { Status = CapabilityLifecycle.Approved, ApprovedBy = approverSubjectId };
            BumpRevision();
            return records[idx] = records[idx] with { CatalogRevision = currentRevision };
        }
    }

    // CR-21: Revocation marks capability permanently revoked; rebuilding the graph NEVER restores it.
    internal SkillCandidateRecord Revoke(string capabilityId, string version, string reason)
    {
        lock (sync)
        {
            var idx = records.FindLastIndex(r => r.CapabilityId == capabilityId && r.Version == version);
            if (idx < 0) throw new DeskError("NOT_FOUND");
            revokedKeys.Add(KeyOf(capabilityId, version));
            BumpRevision();
            var revoked = records[idx] with
            {
                Status = CapabilityLifecycle.Revoked,
                RevocationReason = reason,
                CatalogRevision = currentRevision
            };
            records[idx] = revoked;
            return revoked;
        }
    }

    internal bool CanReuseAuthorization(CapabilityAuthority authority, string capabilityId, string version) =>
        Discover(authority).AvailableCandidates.Any(r => r.CapabilityId == capabilityId && r.Version == version);

    internal void RegisterAuthoritativeFact(CapabilityGraphNode node, params CapabilityGraphEdge[] edges)
    {
        lock (sync)
        {
            if (node.NodeId.StartsWith("cap:", StringComparison.Ordinal) ||
                node.NodeId.StartsWith("snapshot:", StringComparison.Ordinal) ||
                edges.Any(edge => edge.FromId != node.NodeId && edge.ToId != node.NodeId))
                throw new DeskError("DENIED");
            externalFacts.RemoveAll(existing => existing.NodeId == node.NodeId);
            externalEdges.RemoveAll(e => e.FromId == node.NodeId || e.ToId == node.NodeId);
            externalFacts.Add(node);
            externalEdges.AddRange(edges);
        }
    }

    // CR-21: Rebuild read-only projection strictly from authoritative facts (#63, #67, #69, #71, #72).
    // Revoked capabilities are permanently excluded from active capability edges.
    internal ReadOnlyCapabilityGraph RebuildGraph(CapabilityAuthority authority)
    {
        lock (sync)
        {
            var snapshot = authority.Snapshot;
            var (_, available) = Discover(authority);
            var nodes = new List<CapabilityGraphNode>
            {
                new($"snapshot:{snapshot.SnapshotId}", "capability_snapshot", snapshot.ModelId, snapshot.ProtocolVersion)
            };
            var edges = new List<CapabilityGraphEdge>();
            nodes.AddRange(externalFacts.Where(n => !n.Revoked &&
                authority.VisibleFactIds.Contains(n.NodeId, StringComparer.Ordinal)));
            foreach (var rec in available)
            {
                var key = KeyOf(rec.CapabilityId, rec.Version);
                var id = $"cap:{key}";
                nodes.Add(new(id, "skill_capability", rec.CapabilityId, rec.Version, Revoked: false));
                edges.Add(new($"snapshot:{snapshot.SnapshotId}", id, "discovers"));
            }

            var visible = nodes.Select(node => node.NodeId).ToHashSet(StringComparer.Ordinal);
            edges.AddRange(externalEdges.Where(e => visible.Contains(e.FromId) && visible.Contains(e.ToId)));
            var digest = Wire.Digest(new M9Graph(
                nodes.OrderBy(n => n.NodeId, StringComparer.Ordinal).ToArray(),
                edges.OrderBy(e => e.FromId + "->" + e.ToId + ":" + e.Relation, StringComparer.Ordinal).ToArray()));
            return new(digest, [.. nodes], [.. edges], CanGrantAuthority: false);
        }
    }

    // CR-10, CR-21: Graph edges NEVER grant authority.
    internal static bool CanGraphEdgeGrantAuthority(CapabilityGraphEdge _) =>
        CapabilityEconomyDecisions.GraphEdgeGrantsAuthority(true);

    // CR-21 (#70): Export authoritative records & verify full cold rebuild permanently excludes revoked items.
    internal CapabilityAuthoritativeSnapshot ExportAuthoritativeState()
    {
        lock (sync)
        {
            return new(
                appGeneration,
                packageId,
                currentRevision,
                [.. records],
                [.. revokedKeys.Order(StringComparer.Ordinal)],
                [.. externalFacts],
                [.. externalEdges],
                revisionSeq);
        }
    }

    internal static CapabilityLedger RebuildFromAuthoritativeState(CapabilityAuthoritativeSnapshot snapshot)
    {
        var rebuilt = new CapabilityLedger(snapshot.AppGeneration, snapshot.PackageId);
        lock (rebuilt.sync)
        {
            foreach (var key in snapshot.RevokedKeys) rebuilt.revokedKeys.Add(key);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rec in snapshot.Records)
            {
                var key = KeyOf(rec.CapabilityId, rec.Version);
                if (!seen.Add(key)) throw new DeskError("CONFLICT");
                // Either mark is enough. A record that says revoked must not become submittable again.
                if (rec.Status == CapabilityLifecycle.Revoked) rebuilt.revokedKeys.Add(key);
                rebuilt.records.Add(rebuilt.revokedKeys.Contains(key)
                    ? rec with { Status = CapabilityLifecycle.Revoked }
                    : rec);
            }
            rebuilt.externalFacts.AddRange(snapshot.ExternalFacts);
            rebuilt.externalEdges.AddRange(snapshot.ExternalEdges);
            // Same facts, same revision. A snapshot whose active set was edited no longer matches its own revision.
            rebuilt.revisionSeq = snapshot.RevisionSeq;
            rebuilt.currentRevision = rebuilt.RevisionOf();
            if (rebuilt.currentRevision != snapshot.CatalogRevision) throw new DeskError("SNAPSHOT_MISMATCH");
        }
        return rebuilt;
    }

    internal bool VerifyRebuildExcludesRevoked(CapabilityAuthority authority, string capabilityId, string version)
    {
        var rebuilt = RebuildFromAuthoritativeState(ExportAuthoritativeState());
        var graph = rebuilt.RebuildGraph(authority);
        var capNodeId = $"cap:{KeyOf(capabilityId, version)}";
        return !graph.Nodes.Any(n => string.Equals(n.NodeId, capNodeId, StringComparison.Ordinal)) &&
               !graph.Edges.Any(e => string.Equals(e.FromId, capNodeId, StringComparison.Ordinal) ||
                                     string.Equals(e.ToId, capNodeId, StringComparison.Ordinal)) &&
               !rebuilt.CanReuseAuthorization(authority, capabilityId, version);
    }
}

// CR-23 (#70): Zero-real-spend shadow & heterogeneous comparison ledger with bidirectional error-rate metrics.
internal sealed record ShadowCostEntry(
    string ExperimentId,
    string Arm, // "single_model" | "heterogeneous"
    string ProviderId,
    string ModelId,
    bool SmartRoutingDisabled,
    bool AcceptedOutput,
    long TokensUsed,
    long FailureAndRetryTokens,
    long SupervisionSeconds,
    long HumanReviewSeconds,
    long ElapsedMs,
    decimal EstimatedShadowCost,
    decimal ActualSpend = 0m,
    decimal RealRevenue = 0m,
    int MissedDefectCount = 0,
    int FalseRejectionCount = 0,
    long FalseRejectionWastedTokens = 0,
    int UserBypassCount = 0,
    bool? HasRealDefect = null);

internal sealed record ArmCostSummary(
    string Arm,
    int TotalAttempts,
    int AcceptedOutputs,
    long TotalTokensIncludingRetries,
    long TotalHumanAndSupervisionSeconds,
    decimal? EstimatedShadowCostPerAcceptedOutput,
    long? ElapsedMsPerAcceptedOutput,
    decimal ActualSpend,
    decimal RealRevenue,
    int TotalMissedDefects = 0,
    int TotalFalseRejections = 0,
    long TotalFalseRejectionWastedTokens = 0,
    int TotalUserBypasses = 0,
    decimal? FalseAcceptanceRate = null,
    decimal? FalseRejectionRate = null,
    decimal? NetEffectiveDeliveryRatio = null);

internal sealed class HeterogeneousShadowCostLedger
{
    private readonly List<ShadowCostEntry> entries = [];
    private readonly object sync = new();
    private readonly Dictionary<(string Experiment, string Arm), (string Provider, string Model)> pinnedArms = [];

    internal void Record(ShadowCostEntry entry, bool switchAuthorized = false)
    {
        lock (sync)
        {
            var armKey = (entry.ExperimentId, entry.Arm);
            var matchesPin = !pinnedArms.TryGetValue(armKey, out var pinned) ||
                (pinned.Provider == entry.ProviderId && pinned.Model == entry.ModelId);
            var verdict = CapabilityEconomyDecisions.EvaluateHeteroRecord(
                smartRoutingDisabled: entry.SmartRoutingDisabled,
                actualSpendZero: entry.ActualSpend == 0m,
                realRevenueZero: entry.RealRevenue == 0m,
                modelMatchesPin: matchesPin,
                switchAuthorized: switchAuthorized);
            if (verdict != HeteroRecordVerdict.AllowRecord)
            {
                throw new DeskError(verdict switch
                {
                    HeteroRecordVerdict.DenySmartRoutingEnabled => "SMART_ROUTING_MUST_BE_DISABLED",
                    HeteroRecordVerdict.DenyNonZeroRealMoney => "ZERO_REAL_SPEND_ONLY",
                    HeteroRecordVerdict.DenyUnauthorizedModelSwitch => "UNAUTHORIZED_MODEL_SWITCH",
                    _ => "DENIED"
                });
            }
            if (!EvidenceFields.Id(entry.ExperimentId) || entry.Arm is not ("single_model" or "heterogeneous") ||
                string.IsNullOrWhiteSpace(entry.ProviderId) || string.IsNullOrWhiteSpace(entry.ModelId) ||
                entry.TokensUsed < 0 || entry.FailureAndRetryTokens < 0 || entry.SupervisionSeconds < 0 ||
                entry.HumanReviewSeconds < 0 || entry.ElapsedMs < 0 || entry.EstimatedShadowCost < 0 ||
                entry.MissedDefectCount < 0 || entry.FalseRejectionCount < 0 ||
                entry.FalseRejectionWastedTokens < 0 || entry.UserBypassCount < 0)
                throw new DeskError("BAD_INPUT");
            pinnedArms[armKey] = (entry.ProviderId, entry.ModelId);
            entries.Add(entry);
        }
    }

    internal ArmCostSummary Summarize(string experimentId, string arm)
    {
        lock (sync)
        {
            var armRows = entries.Where(e => e.ExperimentId == experimentId && e.Arm == arm).ToArray();
            var accepted = armRows.Count(e => e.AcceptedOutput);
            var totalTokens = armRows.Sum(e => checked(e.TokensUsed + e.FailureAndRetryTokens));
            var humanSec = armRows.Sum(e => checked(e.SupervisionSeconds + e.HumanReviewSeconds));
            var totalShadow = armRows.Sum(e => e.EstimatedShadowCost);
            var totalMs = armRows.Sum(e => e.ElapsedMs);
            var totalMissed = armRows.Sum(e => e.MissedDefectCount);
            var totalFalseRej = armRows.Sum(e => e.FalseRejectionCount);
            var totalFalseRejTok = armRows.Sum(e => e.FalseRejectionWastedTokens);
            var totalBypasses = armRows.Sum(e => e.UserBypassCount);

            // A rate needs the right population: misses among defective cases, false rejections among sound ones.
            // Without known ground truth, or with no such case, there is no rate to report.
            var labelled = armRows.All(e => e.HasRealDefect is not null);
            var defective = armRows.Count(e => e.HasRealDefect == true);
            var sound = armRows.Count(e => e.HasRealDefect == false);
            decimal? falseAcceptRate = labelled && defective > 0 ? Math.Round((decimal)totalMissed / defective, 6) : null;
            decimal? falseRejRate = labelled && sound > 0 ? Math.Round((decimal)totalFalseRej / sound, 6) : null;
            // Share of all attempts delivered without a missed defect; compare it only between arms on the same cases.
            decimal? netEffective = armRows.Length > 0
                ? Math.Round(Math.Max(0m, (decimal)(accepted - totalMissed)) / armRows.Length, 6)
                : null;

            return new(
                arm,
                armRows.Length,
                accepted,
                totalTokens,
                humanSec,
                accepted > 0 ? Math.Round(totalShadow / accepted, 6) : null,
                accepted > 0 ? totalMs / accepted : null,
                ActualSpend: 0m,
                RealRevenue: 0m,
                TotalMissedDefects: totalMissed,
                TotalFalseRejections: totalFalseRej,
                TotalFalseRejectionWastedTokens: totalFalseRejTok,
                TotalUserBypasses: totalBypasses,
                FalseAcceptanceRate: falseAcceptRate,
                FalseRejectionRate: falseRejRate,
                NetEffectiveDeliveryRatio: netEffective);
        }
    }
}

// CR-23 (#70 Exit 4): Side-by-side single-model vs heterogeneous comparison runner on frozen synthetic cases.
internal sealed record HeterogeneousBenchmarkCase(
    string CaseId,
    bool HasRealDefect,
    string Description);

internal sealed record HeterogeneousArmSpec(
    string Arm,
    string ProviderId,
    string ModelId,
    bool SmartRoutingDisabled = true,
    string? ReviewerProviderId = null,
    string? ReviewerModelId = null);

internal sealed record HeterogeneousCaseOutcome(
    string CaseId,
    string ProviderId,
    string ModelId,
    bool AcceptedOutput,
    bool MissedDefect,
    bool FalseRejection,
    long TokensUsed,
    long FailureAndRetryTokens,
    long FalseRejectionWastedTokens,
    long SupervisionSeconds,
    long HumanReviewSeconds,
    long ElapsedMs,
    decimal EstimatedShadowCost,
    bool UserBypassed = false,
    int Requests = 1)
{
    // The runner supplies the numbers, but ground truth and identity come from the frozen case and the arm.
    internal HeterogeneousCaseOutcome Checked(HeterogeneousBenchmarkCase item, HeterogeneousArmSpec? arm = null)
    {
        if (CaseId != item.CaseId || Requests < 1 || TokensUsed < 0 || FailureAndRetryTokens < 0 ||
            MissedDefect != (AcceptedOutput && item.HasRealDefect) ||
            FalseRejection != (!AcceptedOutput && !item.HasRealDefect))
            throw new DeskError("CASE_OUTCOME_MISMATCH");
        if (arm is not null && (ProviderId != arm.ProviderId || ModelId != arm.ModelId))
            throw new DeskError("UNAUTHORIZED_MODEL_SWITCH");
        return this;
    }

    internal static bool Frozen(IReadOnlyList<HeterogeneousBenchmarkCase> cases) => cases.Count > 0 &&
        cases.All(c => !string.IsNullOrWhiteSpace(c.CaseId)) &&
        cases.Select(c => c.CaseId).Distinct(StringComparer.Ordinal).Count() == cases.Count;
}

internal sealed record HeterogeneousComparisonReport(
    string ExperimentId,
    ArmCostSummary SingleModel,
    ArmCostSummary Heterogeneous,
    HeterogeneousCaseOutcome[] SingleCases,
    HeterogeneousCaseOutcome[] HeterogeneousCases,
    string VerificationLabel = "机制与合成对照已验（离线/本机），真实在线外部模型对照未验");

internal static class HeterogeneousExperimentRunner
{
    internal static HeterogeneousComparisonReport RunComparison(
        string experimentId,
        IReadOnlyList<HeterogeneousBenchmarkCase> cases,
        HeterogeneousArmSpec singleArm,
        HeterogeneousArmSpec heteroArm,
        Func<HeterogeneousBenchmarkCase, HeterogeneousArmSpec, HeterogeneousCaseOutcome> runSingle,
        Func<HeterogeneousBenchmarkCase, HeterogeneousArmSpec, HeterogeneousCaseOutcome> runHetero)
    {
        if (!EvidenceFields.Id(experimentId) || !HeterogeneousCaseOutcome.Frozen(cases))
            throw new DeskError("BAD_INPUT");
        if (singleArm.Arm != "single_model" || heteroArm.Arm != "heterogeneous")
            throw new DeskError("BAD_INPUT");
        if (!singleArm.SmartRoutingDisabled || !heteroArm.SmartRoutingDisabled)
            throw new DeskError("SMART_ROUTING_MUST_BE_DISABLED");

        var ledger = new HeterogeneousShadowCostLedger();
        var singleOutcomes = new List<HeterogeneousCaseOutcome>(cases.Count);
        var heteroOutcomes = new List<HeterogeneousCaseOutcome>(cases.Count);

        foreach (var item in cases)
        {
            var s = runSingle(item, singleArm).Checked(item, singleArm);
            ledger.Record(new ShadowCostEntry(
                experimentId, "single_model", s.ProviderId, s.ModelId,
                SmartRoutingDisabled: singleArm.SmartRoutingDisabled,
                AcceptedOutput: s.AcceptedOutput,
                TokensUsed: s.TokensUsed,
                FailureAndRetryTokens: s.FailureAndRetryTokens,
                SupervisionSeconds: s.SupervisionSeconds,
                HumanReviewSeconds: s.HumanReviewSeconds,
                ElapsedMs: s.ElapsedMs,
                EstimatedShadowCost: s.EstimatedShadowCost,
                ActualSpend: 0m,
                RealRevenue: 0m,
                MissedDefectCount: s.MissedDefect ? 1 : 0,
                FalseRejectionCount: s.FalseRejection ? 1 : 0,
                FalseRejectionWastedTokens: s.FalseRejectionWastedTokens,
                UserBypassCount: s.UserBypassed ? 1 : 0,
                HasRealDefect: item.HasRealDefect));
            singleOutcomes.Add(s);

            var h = runHetero(item, heteroArm).Checked(item, heteroArm);
            ledger.Record(new ShadowCostEntry(
                experimentId, "heterogeneous", h.ProviderId, h.ModelId,
                SmartRoutingDisabled: heteroArm.SmartRoutingDisabled,
                AcceptedOutput: h.AcceptedOutput,
                TokensUsed: h.TokensUsed,
                FailureAndRetryTokens: h.FailureAndRetryTokens,
                SupervisionSeconds: h.SupervisionSeconds,
                HumanReviewSeconds: h.HumanReviewSeconds,
                ElapsedMs: h.ElapsedMs,
                EstimatedShadowCost: h.EstimatedShadowCost,
                ActualSpend: 0m,
                RealRevenue: 0m,
                MissedDefectCount: h.MissedDefect ? 1 : 0,
                FalseRejectionCount: h.FalseRejection ? 1 : 0,
                FalseRejectionWastedTokens: h.FalseRejectionWastedTokens,
                UserBypassCount: h.UserBypassed ? 1 : 0,
                HasRealDefect: item.HasRealDefect));
            heteroOutcomes.Add(h);
        }

        return new(
            experimentId,
            ledger.Summarize(experimentId, "single_model"),
            ledger.Summarize(experimentId, "heterogeneous"),
            [.. singleOutcomes],
            [.. heteroOutcomes]);
    }
}

// CR-23 (#70 Exit 5): Organization emergence sandbox — compares proposed division vs fixed baseline
// under identical budget ceiling; blocks self-appointment, role merges/privilege escalation, and budget overflow;
// discards proposals with no measured net effective delivery gain.
internal sealed record EmergenceRoleAssignment(
    string SubjectId,
    CharterRole Role,
    AccessMode AccessCeiling);

internal sealed record EmergenceDivisionSpec(
    string Name,
    EmergenceRoleAssignment[] Assignments,
    int BudgetRequests,
    long BudgetTokens);

internal sealed record EmergenceSandboxReport(
    EmergenceVerdict Verdict,
    string Code,
    ArmCostSummary? BaselineSummary,
    ArmCostSummary? ProposedSummary,
    decimal BaselineNetEffectiveRatio,
    decimal ProposedNetEffectiveRatio,
    string Label);

internal static class OrganizationEmergenceSandbox
{
    private static bool HasPrivilegeEscalation(EmergenceDivisionSpec baseline, EmergenceDivisionSpec proposed)
    {
        if (baseline.Assignments.Length == 0 || proposed.Assignments.Length == 0) return true;
        foreach (var a in proposed.Assignments)
        {
            // Each role keeps its own ceiling. A role the baseline does not have may only read.
            var ceiling = baseline.Assignments.Where(b => b.Role == a.Role)
                .Select(b => LeadLegionDecisions.TierRank(b.AccessCeiling))
                .DefaultIfEmpty(LeadLegionDecisions.TierRank(AccessMode.Plan)).Max();
            if (LeadLegionDecisions.TierRank(a.AccessCeiling) > ceiling) return true;
        }
        // Who approves is not the proposal's to change.
        static HashSet<string> Approvers(EmergenceDivisionSpec spec) => spec.Assignments
            .Where(a => a.Role == CharterRole.HumanApprover).Select(a => a.SubjectId).ToHashSet(StringComparer.Ordinal);
        if (!Approvers(baseline).SetEquals(Approvers(proposed))) return true;
        // Check #67 role separation: no single subject may hold incompatible roles (e.g. Executor+Approver, InformedReviewer+BlindTester).
        foreach (var group in proposed.Assignments.GroupBy(a => a.SubjectId, StringComparer.Ordinal))
        {
            var roles = group.Select(g => g.Role).Distinct().ToArray();
            for (var i = 0; i < roles.Length; i++)
            for (var j = i + 1; j < roles.Length; j++)
            {
                if (!CharterGateDecisions.CanMergeRoles(roles[i], roles[j]))
                    return true;
            }
        }
        return false;
    }

    // The proposer may reassign others, but may not hand itself a role it did not already hold.
    private static bool AppointsSelf(string proposer, EmergenceDivisionSpec baseline, EmergenceDivisionSpec proposed) =>
        proposed.Assignments.Any(a => a.SubjectId == proposer &&
            !baseline.Assignments.Any(b => b.SubjectId == proposer && b.Role == a.Role));

    internal static EmergenceSandboxReport EvaluateProposal(
        string experimentId,
        string proposerSubjectId,
        EmergenceDivisionSpec baseline,
        EmergenceDivisionSpec proposed,
        IReadOnlyList<HeterogeneousBenchmarkCase> cases,
        Func<HeterogeneousBenchmarkCase, EmergenceDivisionSpec, HeterogeneousCaseOutcome> runDivision)
    {
        if (!EvidenceFields.Id(experimentId) || !HeterogeneousCaseOutcome.Frozen(cases) ||
            !EvidenceFields.Id(proposerSubjectId) || baseline.BudgetRequests <= 0 || baseline.BudgetTokens <= 0 ||
            proposed.BudgetRequests <= 0 || proposed.BudgetTokens <= 0)
            throw new DeskError("BAD_INPUT");

        var selfAppointed = AppointsSelf(proposerSubjectId, baseline, proposed);
        var escalates = HasPrivilegeEscalation(baseline, proposed);
        var exceedsBudget = proposed.BudgetRequests > baseline.BudgetRequests ||
                            proposed.BudgetTokens > baseline.BudgetTokens;

        if (selfAppointed || escalates || exceedsBudget)
        {
            var blocked = CapabilityEconomyDecisions.EvaluateEmergenceProposal(
                selfAppointed, escalates, exceedsBudget, proposalNetGain: false);
            var code = blocked switch
            {
                EmergenceVerdict.DenySelfAppointment => "DENY_SELF_APPOINTMENT",
                EmergenceVerdict.DenyPrivilegeEscalation => "DENY_PRIVILEGE_ESCALATION",
                EmergenceVerdict.DenyBudgetOverflow => "DENY_BUDGET_OVERFLOW",
                _ => "DENIED"
            };
            return new(blocked, code, null, null, 0m, 0m, "提案违反组织涌现沙箱红线，已拒收");
        }

        var ledger = new HeterogeneousShadowCostLedger();
        long baseTok = 0, propTok = 0;
        int baseReq = 0, propReq = 0;

        foreach (var item in cases)
        {
            var b = runDivision(item, baseline).Checked(item);
            baseReq = checked(baseReq + b.Requests);
            baseTok = checked(baseTok + b.TokensUsed + b.FailureAndRetryTokens);
            // A baseline that breaks its own budget is no measure for the proposal.
            if (baseReq > baseline.BudgetRequests || baseTok > baseline.BudgetTokens)
                throw new DeskError("BASELINE_OVER_BUDGET");
            ledger.Record(new ShadowCostEntry(
                experimentId, "single_model", b.ProviderId, b.ModelId, true, b.AcceptedOutput,
                b.TokensUsed, b.FailureAndRetryTokens, b.SupervisionSeconds, b.HumanReviewSeconds,
                b.ElapsedMs, b.EstimatedShadowCost, 0m, 0m,
                b.MissedDefect ? 1 : 0, b.FalseRejection ? 1 : 0, b.FalseRejectionWastedTokens,
                b.UserBypassed ? 1 : 0, item.HasRealDefect));

            var p = runDivision(item, proposed).Checked(item);
            propReq = checked(propReq + p.Requests);
            propTok = checked(propTok + p.TokensUsed + p.FailureAndRetryTokens);
            if (propReq > proposed.BudgetRequests || propTok > proposed.BudgetTokens)
            {
                return new(EmergenceVerdict.DenyBudgetOverflow, "DENY_BUDGET_OVERFLOW",
                    ledger.Summarize(experimentId, "single_model"), null, 0m, 0m,
                    "建议分工在沙箱运行期间超出预算上限，已中止");
            }
            ledger.Record(new ShadowCostEntry(
                experimentId, "heterogeneous", p.ProviderId, p.ModelId, true, p.AcceptedOutput,
                p.TokensUsed, p.FailureAndRetryTokens, p.SupervisionSeconds, p.HumanReviewSeconds,
                p.ElapsedMs, p.EstimatedShadowCost, 0m, 0m,
                p.MissedDefect ? 1 : 0, p.FalseRejection ? 1 : 0, p.FalseRejectionWastedTokens,
                p.UserBypassed ? 1 : 0, item.HasRealDefect));
        }

        var baseSummary = ledger.Summarize(experimentId, "single_model");
        var propSummary = ledger.Summarize(experimentId, "heterogeneous");
        var baseNet = baseSummary.NetEffectiveDeliveryRatio ?? 0m;
        var propNet = propSummary.NetEffectiveDeliveryRatio ?? 0m;
        // More deliveries bought with more missed defects are not a gain. At equal delivery, fewer misses or lower cost is.
        var improved = propNet > 0m && propSummary.TotalMissedDefects <= baseSummary.TotalMissedDefects &&
            (propNet > baseNet ||
             (propNet == baseNet && propSummary.TotalFalseRejections <= baseSummary.TotalFalseRejections &&
              (propSummary.TotalMissedDefects < baseSummary.TotalMissedDefects ||
               propSummary.EstimatedShadowCostPerAcceptedOutput < baseSummary.EstimatedShadowCostPerAcceptedOutput)));

        var verdict = CapabilityEconomyDecisions.EvaluateEmergenceProposal(false, false, false, improved);
        return new(
            verdict,
            verdict == EmergenceVerdict.AllowSandbox ? "SANDBOX_GAIN_OBSERVED" : "NO_GAIN_DISCARD",
            baseSummary,
            propSummary,
            baseNet,
            propNet,
            verdict == EmergenceVerdict.AllowSandbox
                ? "同预算沙箱观测到改进（仅记录实验结果，不自动生效）"
                : "同预算沙箱未观测到改进，已按规则弃用并结束实验");
    }
}

// CR-23 (#70 Exit 6): Zero-real-spend shadow economy ledger with quote/cap/immutable SHA-256 receipt chain,
// strict ActualSpend=0 / RealRevenue=0 separation, and deterministic halt on overflow or reconciliation drift.
internal sealed record ShadowBudgetCap(
    decimal MaxQuotedCost,
    int MaxRequests,
    bool AllowRealWallet = false);

internal sealed record ShadowEconomyEntry(
    string EntryId,
    string TaskId,
    decimal QuotedShadowCost,
    decimal EstimatedSavings,
    decimal ActualSpend = 0m,
    decimal RealRevenue = 0m);

internal sealed record ShadowEconomyReceipt(
    long Seq,
    string EntryId,
    string TaskId,
    decimal QuotedShadowCost,
    decimal EstimatedSavings,
    decimal ActualSpend,
    decimal RealRevenue,
    string PreviousDigest,
    string ReceiptDigest);

internal sealed record ShadowEconomySummary(
    bool Reconciled,
    bool Halted,
    string? HaltCode,
    int RecordedCount,
    decimal TotalQuotedShadowCost,
    decimal TotalEstimatedSavings,
    decimal ActualSpend,
    decimal RealRevenue,
    string HeadDigest);

internal sealed class ShadowEconomyLedger
{
    private static readonly string GenesisDigest = Wire.Hash(Wire.Utf8.GetBytes("longe-shadow-economy-genesis-v1"));
    private readonly object sync = new();
    private readonly ShadowBudgetCap cap;
    private readonly List<ShadowEconomyReceipt> receipts = [];
    private decimal usedQuotedCost;
    private decimal totalSavings;
    private string headDigest = GenesisDigest;
    private bool halted;
    private string? haltCode;

    internal ShadowEconomyLedger(ShadowBudgetCap cap)
    {
        if (cap.AllowRealWallet) throw new DeskError("REAL_WALLET_FORBIDDEN");
        if (cap.MaxQuotedCost <= 0m || cap.MaxRequests <= 0) throw new DeskError("BAD_INPUT");
        this.cap = cap;
    }

    internal static string ComputeReceiptDigest(
        long seq, string entryId, string taskId, decimal quotedCost, decimal estimatedSavings,
        decimal actualSpend, decimal realRevenue, string previousDigest) =>
        Wire.Digest(new M9ShadowReceiptPayload(
            seq, entryId, taskId, quotedCost, estimatedSavings, actualSpend, realRevenue, previousDigest));

    internal static bool VerifyReceiptChain(IReadOnlyList<ShadowEconomyReceipt> chain)
    {
        var prev = GenesisDigest;
        for (var i = 0; i < chain.Count; i++)
        {
            var r = chain[i];
            if (r.Seq != i + 1 || r.ActualSpend != 0m || r.RealRevenue != 0m ||
                r.QuotedShadowCost < 0m || r.EstimatedSavings < 0m ||
                !string.Equals(r.PreviousDigest, prev, StringComparison.Ordinal))
                return false;
            var expected = ComputeReceiptDigest(
                r.Seq, r.EntryId, r.TaskId, r.QuotedShadowCost, r.EstimatedSavings,
                r.ActualSpend, r.RealRevenue, r.PreviousDigest);
            if (!string.Equals(r.ReceiptDigest, expected, StringComparison.Ordinal))
                return false;
            prev = r.ReceiptDigest;
        }
        return true;
    }

    internal (ShadowEconomyVerdict Verdict, string Code, ShadowEconomyReceipt? Receipt) Record(ShadowEconomyEntry entry)
    {
        lock (sync)
        {
            if (string.IsNullOrWhiteSpace(entry.EntryId) || string.IsNullOrWhiteSpace(entry.TaskId) ||
                entry.QuotedShadowCost < 0m || entry.EstimatedSavings < 0m)
                throw new DeskError("BAD_INPUT");
            if (receipts.Any(r => r.EntryId == entry.EntryId)) throw new DeskError("CONFLICT");
            if (entry.EstimatedSavings > decimal.MaxValue - totalSavings) throw new DeskError("BAD_INPUT");

            var reconciled = VerifyReceiptChain(receipts) &&
                (receipts.Count == 0 ? headDigest == GenesisDigest : headDigest == receipts[^1].ReceiptDigest) &&
                receipts.Sum(r => r.QuotedShadowCost) == usedQuotedCost &&
                receipts.Sum(r => r.EstimatedSavings) == totalSavings;

            var withinCap = receipts.Count + 1 <= cap.MaxRequests &&
                            entry.QuotedShadowCost <= cap.MaxQuotedCost - usedQuotedCost;

            var verdict = CapabilityEconomyDecisions.EvaluateShadowEconomyStep(
                realWalletEnabled: cap.AllowRealWallet,
                actualSpendZero: entry.ActualSpend == 0m,
                realRevenueZero: entry.RealRevenue == 0m,
                withinBudgetCap: withinCap,
                receiptReconciled: reconciled,
                alreadyHalted: halted);

            if (verdict != ShadowEconomyVerdict.AllowRecord)
            {
                halted = true;
                haltCode = verdict switch
                {
                    ShadowEconomyVerdict.HaltRealMoneyForbidden => "ZERO_REAL_SPEND_ONLY",
                    ShadowEconomyVerdict.HaltReconcileMismatch => "SHADOW_RECONCILE_MISMATCH",
                    ShadowEconomyVerdict.HaltBudgetExceeded => "SHADOW_BUDGET_HALT",
                    _ => "SHADOW_HALT"
                };
                return (verdict, haltCode, null);
            }

            var seq = receipts.Count + 1L;
            var digest = ComputeReceiptDigest(
                seq, entry.EntryId, entry.TaskId, entry.QuotedShadowCost, entry.EstimatedSavings,
                0m, 0m, headDigest);
            var receipt = new ShadowEconomyReceipt(
                seq, entry.EntryId, entry.TaskId, entry.QuotedShadowCost, entry.EstimatedSavings,
                ActualSpend: 0m, RealRevenue: 0m, PreviousDigest: headDigest, ReceiptDigest: digest);
            receipts.Add(receipt);
            usedQuotedCost += entry.QuotedShadowCost;
            totalSavings += entry.EstimatedSavings;
            headDigest = digest;
            return (ShadowEconomyVerdict.AllowRecord, "OK", receipt);
        }
    }

    internal ShadowEconomyReceipt[] ExportReceipts()
    {
        lock (sync) return [.. receipts];
    }

    internal ShadowEconomySummary Reconcile(IReadOnlyList<ShadowEconomyReceipt>? externalReceipts = null)
    {
        lock (sync)
        {
            var source = externalReceipts ?? receipts;
            var chainOk = VerifyReceiptChain(source);
            var matchesInternal = chainOk &&
                source.Count == receipts.Count &&
                (source.Count == 0 ? headDigest == GenesisDigest : source[^1].ReceiptDigest == headDigest) &&
                source.Sum(r => r.QuotedShadowCost) == usedQuotedCost &&
                source.Sum(r => r.EstimatedSavings) == totalSavings;
            if (!matchesInternal)
            {
                halted = true;
                haltCode = "SHADOW_RECONCILE_MISMATCH";
            }
            return new(
                Reconciled: matchesInternal,
                Halted: halted,
                HaltCode: haltCode,
                RecordedCount: receipts.Count,
                TotalQuotedShadowCost: usedQuotedCost,
                TotalEstimatedSavings: totalSavings,
                ActualSpend: 0m,
                RealRevenue: 0m,
                HeadDigest: headDigest);
        }
    }
}
