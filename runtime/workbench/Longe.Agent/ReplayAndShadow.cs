using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Longe.Agent;

// Collaboration CR-14..CR-17 · R-12 · D-20 · D-105 · #69.
// Separates read-only receipt replay (0 external calls) from controlled re-execution
// over independent synthetic fixtures, provides real local fault injection, read-only
// shadow comparison (hard-blocking writes via CharterGateDecisions), and tamper-evident
// evidence bundles without leaking raw sensitive content.

internal static class EvidenceFields
{
    internal static bool Id(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static void RequireSynthetic(SyntheticFixture fixture)
    {
        if (fixture == null || !fixture.IsSynthetic) throw new DeskError("SYNTHETIC_FIXTURE_REQUIRED");
        if (fixture.DerivedFromTraceOnly) throw new DeskError("CANNOT_RECONSTRUCT_FROM_TRACE");
        if (!Id(fixture.FixtureId) || !Id(fixture.Version) || !Id(fixture.ExpectedSemantics) ||
            string.IsNullOrWhiteSpace(fixture.SyntheticPayload))
            throw new DeskError("BAD_INPUT");
    }
}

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
        var seenOps = new HashSet<(string Operation, string Kind)>();
        long prevSeq = 0;
        var replayed = 0;
        var digests = new List<string>(trace.Length);

        foreach (var ev in trace)
        {
            if (ev == null || ev.ContainsRawMaterial)
                throw new DeskError("TRACE_RAW_MATERIAL_FORBIDDEN");
            if (ev.Seq <= prevSeq)
                divergences.Add($"OUT_OF_ORDER_SEQ:{ev.Seq}");
            prevSeq = ev.Seq;
            if (!EvidenceFields.Id(ev.OperationId) || !EvidenceFields.Id(ev.TaskId) ||
                !EvidenceFields.Id(ev.Kind) || !EvidenceFields.Id(ev.OutcomeCode) ||
                !EvidenceFields.Digest(ev.OutputDigest))
            {
                divergences.Add($"MISSING_RECEIPT:{ev.Seq}");
                continue;
            }
            if (!seenOps.Add((ev.OperationId, ev.Kind)))
            {
                divergences.Add($"DUPLICATE_RECEIPT:{ev.Seq}");
                continue;
            }
            digests.Add(Wire.Digest(new { ev.Seq, ev.OperationId, ev.TaskId, ev.Kind, ev.OutcomeCode, ev.OutputDigest }));
            replayed++;
        }

        var traceDigest = Wire.Digest(trace);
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
        Func<SyntheticFixture, string[], (string StatusCode, string[] Actions, string OutputDigest, string ObservedSemantics)> handler,
        string[]? faultsApplied = null)
    {
        EvidenceFields.RequireSynthetic(fixture);
        string[] faults = faultsApplied == null ? [] : [.. faultsApplied];
        var (status, actions, outputDigest, observed) = handler(fixture, [.. faults]);
        if (!EvidenceFields.Id(status) || !EvidenceFields.Digest(outputDigest) ||
            actions == null || actions.Length == 0 || actions.Any(a => !EvidenceFields.Id(a)) ||
            faults.Any(f => !EvidenceFields.Id(f)) || !EvidenceFields.Id(observed))
            throw new DeskError("INVALID_REEXECUTION_EVIDENCE");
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
            string.Equals(fixture.ExpectedSemantics, observed, StringComparison.Ordinal));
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
    internal static async Task<FaultInjectionRecord> InjectLoopbackDisconnectAsync(
        CancellationToken ct = default, Action? beforeReply = null)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token).ConfigureAwait(false);
        using var accepted = await listener.AcceptTcpClientAsync(deadline.Token).ConfigureAwait(false);
        var stream = client.GetStream();
        deadline.Token.ThrowIfCancellationRequested();
        beforeReply?.Invoke();
        accepted.LingerState = new LingerOption(true, 0);
        accepted.Close();
        // A failed bind/connect is not evidence of a live connection being lost.
        try
        {
            var read = await stream.ReadAsync(new byte[16], deadline.Token).ConfigureAwait(false);
            return read == 0
                ? new("disconnect_connection", true, "CONNECTION_DISCONNECTED")
                : new("disconnect_connection", false, "UNEXPECTED_DATA");
        }
        catch (IOException) when (!deadline.IsCancellationRequested)
        {
            return new("disconnect_connection", true, "CONNECTION_RESET");
        }
    }

    internal static async Task<FaultInjectionRecord> InjectChildProcessTerminationAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1")
            : new ProcessStartInfo("/bin/sleep", "30");
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        // No shell, PATH lookup or inherited account credentials in the isolated child.
        psi.Environment.Clear();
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
        finally
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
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
            await slowDependency(cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
            cts.Token.ThrowIfCancellationRequested();
            return new("dependency_timeout", false, "COMPLETED_BEFORE_TIMEOUT");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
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
        EvidenceFields.RequireSynthetic(fixture);
        var baseCtx = new ShadowResourceContext();
        var candCtx = new ShadowResourceContext();
        var baseOut = baseline(fixture, baseCtx);
        var candOut = candidate(fixture, candCtx);

        var diffs = new List<string>();
        foreach (var output in new[] { baseOut, candOut })
            if (!EvidenceFields.Id(output.StatusCode) || !EvidenceFields.Id(output.SemanticVerdict) ||
                !EvidenceFields.Digest(output.OutputDigest) || output.Actions is not { Length: > 0 } ||
                output.Actions.Any(a => !EvidenceFields.Id(a)))
                throw new DeskError("INVALID_SHADOW_OUTPUT");
        if (baseCtx.FormalWriteAttemptsBlocked + candCtx.FormalWriteAttemptsBlocked != 0)
            diffs.Add("SHADOW_WRITE_FORBIDDEN");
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
        // Check unescaped field values too. JSON quoting must not hide a canary containing a newline or quote.
        var values = new[] { bundleId, candidateSha, inputDigest, permissionRevision, environment, executedScope, outputDigest }
            .Concat(negativeCases.SelectMany(n => new[] { n.CaseId, n.ReasonCode })).Concat(missingEvidence);
        var serialized = Wire.Text(draft);
        if (sensitiveCanaries != null)
        {
            foreach (var canary in sensitiveCanaries.Where(c => !string.IsNullOrEmpty(c)))
            {
                if (serialized.Contains(canary, StringComparison.Ordinal) ||
                    values.Any(value => value?.Contains(canary, StringComparison.Ordinal) == true))
                    throw new DeskError("SENSITIVE_DATA_LEAK");
            }
        }
        if (!EvidenceFields.Id(bundleId) || !EvidenceFields.Id(environment) ||
            !EvidenceFields.Id(permissionRevision) || !EvidenceFields.Id(executedScope) ||
            !EvidenceFields.Digest(inputDigest) || !EvidenceFields.Digest(outputDigest) ||
            candidateSha is not { Length: 40 or 64 } || !candidateSha.All(char.IsAsciiHexDigitLower) ||
            negativeCases.Any(n => !EvidenceFields.Id(n.CaseId) || !EvidenceFields.Id(n.ReasonCode)) ||
            missingEvidence.Any(n => !EvidenceFields.Id(n)))
            throw new DeskError("INVALID_EVIDENCE");
        return draft with { NegativeCases = [.. negativeCases], MissingEvidence = [.. missingEvidence],
            BundleDigest = draft.ComputeDigest() };
    }
}

internal sealed record EvidenceVerification(bool Pass, string[] Reasons);

// This baseline must come from the independent reviewer, not the package under test.
internal sealed record EvidenceBaseline(string CandidateSha, string InputDigest, string PermissionRevision,
    string Environment, string ExecutedScope, IReadOnlyCollection<string> RequiredNegativeCases);

internal static class EvidenceVerifier
{
    internal static EvidenceVerification Verify(EvidenceBundle bundle, EvidenceBaseline expected)
    {
        var reasons = new List<string>();
        if (bundle == null) return new(false, ["BUNDLE_NULL"]);
        if (bundle.NegativeCases == null || bundle.MissingEvidence == null ||
            bundle.NegativeCases.Any(n => n == null) || expected == null ||
            expected.RequiredNegativeCases is not { Count: > 0 } ||
            expected.RequiredNegativeCases.Any(id => !EvidenceFields.Id(id)))
            return new(false, ["MISSING_EVIDENCE"]);
        if (!string.Equals(bundle.BundleDigest, bundle.ComputeDigest(), StringComparison.Ordinal))
            reasons.Add("DIGEST_TAMPERED");
        if (bundle.CandidateSha is not { Length: 40 or 64 } || !bundle.CandidateSha.All(char.IsAsciiHexDigitLower) ||
            bundle.CandidateSha != expected.CandidateSha)
            reasons.Add("CANDIDATE_DRIFT");
        if (!EvidenceFields.Id(bundle.BundleId) || !EvidenceFields.Digest(bundle.InputDigest) ||
            !EvidenceFields.Id(bundle.PermissionRevision) || !EvidenceFields.Id(bundle.Environment) ||
            !EvidenceFields.Id(bundle.ExecutedScope) || !EvidenceFields.Digest(bundle.OutputDigest))
            reasons.Add("MISSING_REQUIRED_FIELD");
        if (bundle.InputDigest != expected.InputDigest || bundle.PermissionRevision != expected.PermissionRevision ||
            bundle.Environment != expected.Environment || bundle.ExecutedScope != expected.ExecutedScope)
            reasons.Add("BASELINE_DRIFT");
        if (bundle.MissingEvidence.Length > 0) reasons.Add("MISSING_EVIDENCE");
        if (!bundle.AssertionsPassed) reasons.Add("ASSERTION_FAILED");
        if (bundle.ExternalRequests != 0) reasons.Add("EXTERNAL_REQUEST_LEAK");

        var passed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in bundle.NegativeCases)
        {
            if (!EvidenceFields.Id(item.CaseId) || !EvidenceFields.Id(item.ReasonCode) || !item.Passed)
                reasons.Add("INVALID_NEGATIVE_CASE");
            else if (!passed.Add(item.CaseId))
                reasons.Add("DUPLICATE_NEGATIVE_CASE");
        }
        foreach (var req in expected.RequiredNegativeCases)
            if (!passed.Contains(req)) reasons.Add($"NEGATIVE_CASE_NOT_PASSED:{req}");
        return new(reasons.Count == 0, [.. reasons]);
    }
}
