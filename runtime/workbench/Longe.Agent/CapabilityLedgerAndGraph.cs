namespace Longe.Agent;

// Collaboration CR-21..CR-23 · R-13 · R-14 · D-105 · #70 (deliverable & read-only parts).
// Read-only capability & fact graph projection, revocable skill candidate ledger, and
// zero-real-spend heterogeneous/shadow cost comparison ledger.
// Graph edges NEVER grant authority; revoking a capability permanently excludes it from rebuilds.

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
    private string currentRevision = Wire.Digest(new { appGeneration, packageId, seq = 0 });
    private int revisionSeq;

    internal string CatalogRevision => currentRevision;

    private static string KeyOf(string capabilityId, string version) => $"{capabilityId}@{version}";

    private void BumpRevision()
    {
        revisionSeq++;
        currentRevision = Wire.Digest(new { appGeneration, packageId, seq = revisionSeq,
            active = records.Where(r => r.Status == CapabilityLifecycle.Approved && !revokedKeys.Contains(KeyOf(r.CapabilityId, r.Version)))
                .OrderBy(r => KeyOf(r.CapabilityId, r.Version), StringComparer.Ordinal)
                .Select(r => new { r.CapabilityId, r.Version, r.ContentDigest, r.Scope }).ToArray() });
    }

    // CR-21: Read-only discovery from #63 RuntimeCapabilitySnapshot + approved non-revoked candidates.
    internal (CapabilityStamp Snapshot, SkillCandidateRecord[] AvailableCandidates) Discover(CapabilityAuthority authority)
    {
        lock (sync)
        {
            var snapshot = authority.Snapshot;
            if (authority.PackageId != packageId || snapshot.Generation != appGeneration || !snapshot.ContextKnown ||
                snapshot.Capabilities.ToolCalling is not { Availability: CapabilityAvailability.Available,
                    Verification: VerificationStatus.Verified })
                throw new DeskError("DENIED");
            var active = records.Where(r => r.Status == CapabilityLifecycle.Approved &&
                !revokedKeys.Contains(KeyOf(r.CapabilityId, r.Version)) && authority.Scope == r.Scope &&
                authority.AuthorizedContentDigests.Contains(r.ContentDigest, StringComparer.Ordinal)).ToArray();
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
            var digest = Wire.Digest(new
            {
                Nodes = nodes.OrderBy(n => n.NodeId, StringComparer.Ordinal).ToArray(),
                Edges = edges.OrderBy(e => e.FromId + "->" + e.ToId + ":" + e.Relation, StringComparer.Ordinal).ToArray()
            });
            return new(digest, [.. nodes], [.. edges], CanGrantAuthority: false);
        }
    }

    // CR-10, CR-21: Graph edges NEVER grant authority.
    internal static bool CanGraphEdgeGrantAuthority(CapabilityGraphEdge _) => false;
}

// CR-23: Zero-real-spend shadow & heterogeneous comparison ledger.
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
    decimal RealRevenue = 0m);

internal sealed record ArmCostSummary(
    string Arm,
    int TotalAttempts,
    int AcceptedOutputs,
    long TotalTokensIncludingRetries,
    long TotalHumanAndSupervisionSeconds,
    decimal? EstimatedShadowCostPerAcceptedOutput,
    long? ElapsedMsPerAcceptedOutput,
    decimal ActualSpend,
    decimal RealRevenue);

internal sealed class HeterogeneousShadowCostLedger
{
    private readonly List<ShadowCostEntry> entries = [];
    private readonly object sync = new();
    private readonly Dictionary<(string Experiment, string Arm), (string Provider, string Model)> pinnedArms = [];

    internal void Record(ShadowCostEntry entry, bool switchAuthorized = false)
    {
        lock (sync)
        {
            if (!entry.SmartRoutingDisabled)
                throw new DeskError("SMART_ROUTING_MUST_BE_DISABLED");
            if (entry.ActualSpend != 0m || entry.RealRevenue != 0m)
                throw new DeskError("ZERO_REAL_SPEND_ONLY");
            if (!EvidenceFields.Id(entry.ExperimentId) || entry.Arm is not ("single_model" or "heterogeneous") ||
                string.IsNullOrWhiteSpace(entry.ProviderId) || string.IsNullOrWhiteSpace(entry.ModelId) ||
                entry.TokensUsed < 0 || entry.FailureAndRetryTokens < 0 || entry.SupervisionSeconds < 0 ||
                entry.HumanReviewSeconds < 0 || entry.ElapsedMs < 0 || entry.EstimatedShadowCost < 0)
                throw new DeskError("BAD_INPUT");
            var armKey = (entry.ExperimentId, entry.Arm);
            if (pinnedArms.TryGetValue(armKey, out var pinned) &&
                (pinned.Provider != entry.ProviderId || pinned.Model != entry.ModelId) && !switchAuthorized)
                throw new DeskError("UNAUTHORIZED_MODEL_SWITCH");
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
            return new(
                arm,
                armRows.Length,
                accepted,
                totalTokens,
                humanSec,
                accepted > 0 ? Math.Round(totalShadow / accepted, 6) : null,
                accepted > 0 ? totalMs / accepted : null,
                ActualSpend: 0m,
                RealRevenue: 0m);
        }
    }
}
