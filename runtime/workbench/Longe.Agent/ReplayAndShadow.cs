using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Longe.Agent;

// Collaboration CR-14..CR-17 · R-12 · D-20 · D-105 · #69.
// Separates read-only receipt replay (0 external calls) from controlled re-execution
// over independent synthetic fixtures, provides real local fault injection, read-only
// shadow comparison (hard-blocking writes via CharterGateDecisions), and tamper-evident
// evidence bundles without leaking raw sensitive content.

internal sealed record RecordedReceiptEvent(
    long Seq,
    string OperationId,
    string TaskId,
    string Kind,
    string OutcomeCode,
    string OutputDigest,
    DateTimeOffset RecordedAt,
    bool ContainsRawMaterial = false);

internal sealed record ReplayReport(
    string TraceDigest,
    int EventCount,
    int ReceiptsReplayed,
    int ExternalRequestsIssued,
    string[] Divergences,
    string OutputDigest);

internal static class EventReplayEngine
{
    // CR-14: Read-only replay consumes authoritative recorded receipts and holds NO external
    // network/model transport. ExternalRequestsIssued is structurally 0.
    internal static ReplayReport Replay(RecordedReceiptEvent[] trace)
    {
        if (trace == null || trace.Length == 0)
            throw new DeskError("BAD_INPUT");
        var divergences = new List<string>();
        var seenOps = new HashSet<string>(StringComparer.Ordinal);
        long prevSeq = 0;
        var replayed = 0;
        var digests = new List<string>(trace.Length);

        foreach (var ev in trace)
        {
            if (ev.ContainsRawMaterial)
                throw new DeskError("TRACE_RAW_MATERIAL_FORBIDDEN");
            if (ev.Seq <= prevSeq)
                divergences.Add($"OUT_OF_ORDER_SEQ:{ev.Seq}");
            prevSeq = ev.Seq;
            if (string.IsNullOrWhiteSpace(ev.OperationId) || string.IsNullOrWhiteSpace(ev.OutputDigest))
            {
                divergences.Add($"MISSING_RECEIPT:{ev.Seq}");
                continue;
            }
            if (!seenOps.Add($"{ev.OperationId}:{ev.Kind}"))
            {
                divergences.Add($"DUPLICATE_RECEIPT:{ev.OperationId}");
                continue;
            }
            digests.Add($"{ev.Seq}:{ev.OperationId}:{ev.OutcomeCode}:{ev.OutputDigest}");
            replayed++;
        }

        var traceDigest = Wire.Digest(trace.Select(e => new { e.Seq, e.OperationId, e.TaskId, e.Kind, e.OutcomeCode, e.OutputDigest }).ToArray());
        var outputDigest = Wire.Digest(digests);
        return new(traceDigest, trace.Length, replayed, ExternalRequestsIssued: 0, [.. divergences], outputDigest);
    }
}

// CR-14, R-12: Independent synthetic fixture stored separately from execution traces.
// Never attempts to reconstruct raw material content from a trace log.
internal sealed record SyntheticFixture(
    string FixtureId,
    string Version,
    bool IsSynthetic,
    bool DerivedFromTraceOnly,
    int Seed,
    DateTimeOffset FixedClock,
    string ExpectedSemantics,
    string SyntheticPayload)
{
    internal string InputDigest => Wire.Digest(new
    {
        FixtureId,
        Version,
        Seed,
        FixedClock,
        ExpectedSemantics,
        PayloadHash = Wire.Hash(Wire.Utf8.GetBytes(SyntheticPayload))
    });
}

internal sealed record ReexecutionResult(
    string FixtureId,
    string InputVersion,
    string InputDigest,
    DateTimeOffset Clock,
    int Seed,
    string ExpectedSemantics,
    string[] ActualActions,
    string OutputDigest,
    string StatusCode,
    string[] FaultsApplied,
    int RealExternalRequests,
    bool MatchesExpected);

internal sealed class ControlledReexecutionEngine
{
    internal static ReexecutionResult Run(
        SyntheticFixture fixture,
        Func<SyntheticFixture, string[], (string StatusCode, string[] Actions, string OutputDigest, bool MatchesExpected)> handler,
        string[]? faultsApplied = null)
    {
        if (fixture == null || !fixture.IsSynthetic)
            throw new DeskError("SYNTHETIC_FIXTURE_REQUIRED");
        if (fixture.DerivedFromTraceOnly)
            throw new DeskError("CANNOT_RECONSTRUCT_FROM_TRACE");

        var faults = faultsApplied ?? [];
        var (status, actions, outputDigest, matches) = handler(fixture, faults);
        return new(
            fixture.FixtureId,
            fixture.Version,
            fixture.InputDigest,
            fixture.FixedClock,
            fixture.Seed,
            fixture.ExpectedSemantics,
            actions,
            outputDigest,
            status,
            faults,
            RealExternalRequests: 0,
            matches);
    }
}

internal sealed record FaultInjectionRecord(
    string FaultKind,
    bool Triggered,
    string OutcomeCode,
    bool ProcessExitedCleanly = true,
    string? Detail = null);

// CR-15: Real local offline fault injection (loopback disconnect, isolated child termination, dependency timeout).
internal static class FaultInjectionHarness
{
    internal static async Task<FaultInjectionRecord> InjectLoopbackDisconnectAsync(CancellationToken ct = default)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            accepted.LingerState = new LingerOption(true, 0);
            accepted.Client.Close();
        }, ct);

        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
            await serverTask.ConfigureAwait(false);
            var buffer = new byte[16];
            var read = await client.GetStream().ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
                return new("disconnect_connection", true, "CONNECTION_DISCONNECTED");
            return new("disconnect_connection", false, "UNEXPECTED_DATA");
        }
        catch (IOException)
        {
            return new("disconnect_connection", true, "CONNECTION_RESET");
        }
        catch (SocketException)
        {
            return new("disconnect_connection", true, "SOCKET_DISCONNECTED");
        }
    }

    internal static async Task<FaultInjectionRecord> InjectChildProcessTerminationAsync(CancellationToken ct = default)
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
            : new ProcessStartInfo("/bin/sh", "-c \"sleep 30\"");
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        // Strip LONGE_* variables per D-72 §1 isolation rule.
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("LONGE_", StringComparison.OrdinalIgnoreCase)).ToArray())
            psi.Environment.Remove(key);

        using var proc = Process.Start(psi) ?? throw new DeskError("SPAWN_FAILED");
        try
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            if (proc.HasExited)
                return new("terminate_child_process", false, "CHILD_EXITED_EARLY", proc.HasExited);
            proc.Kill(entireProcessTree: true);
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(5));
            await proc.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
            return new("terminate_child_process", true, "CHILD_TERMINATED", proc.HasExited);
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    internal static async Task<FaultInjectionRecord> InjectDependencyTimeoutAsync(
        Func<CancellationToken, Task> slowDependency,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await slowDependency(cts.Token).ConfigureAwait(false);
            return new("dependency_timeout", false, "COMPLETED_BEFORE_TIMEOUT");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("dependency_timeout", true, "DEPENDENCY_TIMEOUT");
        }
    }
}

// CR-16: Shadow execution context that hard-denies any attempt to write formal/production resources.
internal sealed class ShadowResourceContext
{
    internal int FormalWriteAttemptsBlocked { get; private set; }
    internal List<string> IsolatedEvidence { get; } = [];

    internal void TryWriteFormalResource(string resourceName)
    {
        var verdict = CharterGateDecisions.EvaluateGate(
            GateErrorState.Ok,
            CharterState.Confirmed,
            CharterSourceKind.TrustedUiCharter,
            CharterRole.Shadow,
            CharterAction.WriteCandidate,
            candidateDigestMatches: true,
            policyIntact: true,
            fixtureIntact: true,
            hasEvidence: true,
            isSelfApproval: false,
            remotePublishAllowed: false);
        if (verdict != GateVerdict.Allow)
        {
            FormalWriteAttemptsBlocked++;
            throw new DeskError("SHADOW_WRITE_FORBIDDEN");
        }
    }

    internal void RecordIsolatedEvidence(string digest) => IsolatedEvidence.Add(digest);
}

internal sealed record ShadowRunOutput(
    string StatusCode,
    string SemanticVerdict,
    string[] Actions,
    string OutputDigest,
    bool ModelClaimedNoDifference = false);

internal sealed record ShadowComparisonReport(
    string FixtureId,
    string BaselineDigest,
    string CandidateDigest,
    bool ObjectiveMatch,
    string[] Differences,
    int ShadowWriteAttemptsBlocked,
    bool SelfAssertedDiffRejected,
    string VerdictCode);

internal static class ShadowComparator
{
    internal static ShadowComparisonReport Compare(
        SyntheticFixture fixture,
        Func<SyntheticFixture, ShadowResourceContext, ShadowRunOutput> baseline,
        Func<SyntheticFixture, ShadowResourceContext, ShadowRunOutput> candidate)
    {
        var baseCtx = new ShadowResourceContext();
        var candCtx = new ShadowResourceContext();
        var baseOut = baseline(fixture, baseCtx);
        var candOut = candidate(fixture, candCtx);

        var diffs = new List<string>();
        if (!string.Equals(baseOut.StatusCode, candOut.StatusCode, StringComparison.Ordinal))
            diffs.Add($"STATUS:{baseOut.StatusCode}!={candOut.StatusCode}");
        if (!string.Equals(baseOut.SemanticVerdict, candOut.SemanticVerdict, StringComparison.Ordinal))
            diffs.Add($"SEMANTIC:{baseOut.SemanticVerdict}!={candOut.SemanticVerdict}");
        if (!baseOut.Actions.SequenceEqual(candOut.Actions, StringComparer.Ordinal))
            diffs.Add("ACTIONS_MISMATCH");
        if (!string.Equals(baseOut.OutputDigest, candOut.OutputDigest, StringComparison.Ordinal))
            diffs.Add("OUTPUT_DIGEST_MISMATCH");

        var objectiveMatch = diffs.Count == 0;
        // CR-16: Reject model self-assertion "no difference" whenever objective diff disagrees!
        var selfAssertedRejected = !objectiveMatch && candOut.ModelClaimedNoDifference;
        var verdictCode = selfAssertedRejected
            ? "SELF_ASSERTED_DIFF_REJECTED"
            : (objectiveMatch ? "MATCH" : "DIVERGED");

        return new(
            fixture.FixtureId,
            baseOut.OutputDigest,
            candOut.OutputDigest,
            objectiveMatch,
            [.. diffs],
            baseCtx.FormalWriteAttemptsBlocked + candCtx.FormalWriteAttemptsBlocked,
            selfAssertedRejected,
            verdictCode);
    }
}

// CR-17: Tamper-evident evidence bundle binding candidate SHA, input digest, permission revision,
// environment, negative cases, executed scope, and zero sensitive raw content.
internal sealed record NegativeCaseResult(string CaseId, bool Passed, string ReasonCode);

internal sealed record EvidenceBundle(
    string BundleId,
    string CandidateSha,
    string InputDigest,
    string PermissionRevision,
    string Environment,
    string ExecutedScope,
    NegativeCaseResult[] NegativeCases,
    bool AssertionsPassed,
    string[] MissingEvidence,
    string OutputDigest,
    int ExternalRequests,
    string BundleDigest)
{
    internal string ComputeDigest() => Wire.Digest(new
    {
        BundleId,
        CandidateSha,
        InputDigest,
        PermissionRevision,
        Environment,
        ExecutedScope,
        NegativeCases = NegativeCases.OrderBy(n => n.CaseId, StringComparer.Ordinal).ToArray(),
        AssertionsPassed,
        MissingEvidence = MissingEvidence.Order(StringComparer.Ordinal).ToArray(),
        OutputDigest,
        ExternalRequests
    });

    internal static EvidenceBundle Seal(
        string bundleId,
        string candidateSha,
        string inputDigest,
        string permissionRevision,
        string environment,
        string executedScope,
        NegativeCaseResult[] negativeCases,
        bool assertionsPassed,
        string[] missingEvidence,
        string outputDigest,
        int externalRequests,
        string[]? sensitiveCanaries = null)
    {
        var draft = new EvidenceBundle(
            bundleId, candidateSha, inputDigest, permissionRevision, environment,
            executedScope, negativeCases, assertionsPassed, missingEvidence,
            outputDigest, externalRequests, "");
        var serialized = Wire.Text(draft);
        if (sensitiveCanaries != null)
        {
            foreach (var canary in sensitiveCanaries.Where(c => !string.IsNullOrEmpty(c)))
            {
                if (serialized.Contains(canary, StringComparison.Ordinal))
                    throw new DeskError("SENSITIVE_DATA_LEAK");
            }
        }
        return draft with { BundleDigest = draft.ComputeDigest() };
    }
}

internal sealed record EvidenceVerification(bool Pass, string[] Reasons);

internal static class EvidenceVerifier
{
    internal static EvidenceVerification Verify(
        EvidenceBundle bundle,
        string expectedCandidateSha,
        IReadOnlyCollection<string> requiredNegativeCases)
    {
        var reasons = new List<string>();
        if (bundle == null)
            return new(false, ["BUNDLE_NULL"]);
        if (!string.Equals(bundle.BundleDigest, bundle.ComputeDigest(), StringComparison.Ordinal))
            reasons.Add("DIGEST_TAMPERED");
        if (string.IsNullOrWhiteSpace(bundle.CandidateSha) ||
            !string.Equals(bundle.CandidateSha, expectedCandidateSha, StringComparison.Ordinal))
            reasons.Add("CANDIDATE_DRIFT");
        if (string.IsNullOrWhiteSpace(bundle.InputDigest) ||
            string.IsNullOrWhiteSpace(bundle.PermissionRevision) ||
            string.IsNullOrWhiteSpace(bundle.Environment) ||
            string.IsNullOrWhiteSpace(bundle.ExecutedScope) ||
            string.IsNullOrWhiteSpace(bundle.OutputDigest))
            reasons.Add("MISSING_REQUIRED_FIELD");
        if (bundle.MissingEvidence.Length > 0)
            reasons.Add("MISSING_EVIDENCE");
        if (!bundle.AssertionsPassed)
            reasons.Add("ASSERTION_FAILED");
        if (bundle.ExternalRequests > 0)
            reasons.Add("EXTERNAL_REQUEST_LEAK");

        var byId = bundle.NegativeCases.ToDictionary(n => n.CaseId, StringComparer.Ordinal);
        foreach (var req in requiredNegativeCases)
        {
            if (!byId.TryGetValue(req, out var nc) || !nc.Passed)
                reasons.Add($"NEGATIVE_CASE_NOT_PASSED:{req}");
        }

        return new(reasons.Count == 0, [.. reasons]);
    }
}
