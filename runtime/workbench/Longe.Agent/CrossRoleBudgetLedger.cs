using Longe.LocalStorage;

namespace Longe.Agent;

// Collaboration CR-5, CR-6 · D-26 · D-70 §2 · D-105 · #71.
// Mirrors Formal.WorkOwnership budget functions 1-to-1 and persists on the EXISTING GoLedger
// (`meter.json` / `meter.lock`) — never creates a second ledger.
internal enum BudgetChargeState
{
    Pending,
    Settled,
    ReleasedProvenAbsent,
    UnknownAwaitingHuman,
    AssumedByHuman
}

internal enum BudgetAction
{
    SettleActual,
    ReleaseAbsent,
    MarkUnknown,
    HumanAssume,
    AutoReleaseAttempt
}

internal enum BudgetReserveOutcome
{
    AllowReserve,
    ReplayOnly,
    DenyInvalidAmount,
    DenyRole,
    DenyPaused,
    DenyExhausted
}

internal enum ChargeStepOutcome
{
    ToSettled,
    ToReleasedAbsent,
    ToUnknown,
    ToAssumed,
    ReplayReceipt,
    ConflictMismatch,
    DenyAutoRelease,
    DenyInvalidTransition
}

internal static class CrossRoleBudgetDecisions
{
    // CR-5, CR-6: Formal.WorkOwnership.atomicReserve
    public static (BudgetReserveOutcome Outcome, long RemRequests, long RemTokens) AtomicReserve(
        long reqLeft, long tokenLeft, long reqTokens,
        bool roleOk, bool watchdogOk, bool paused, bool validAttempt)
    {
        if (!validAttempt || reqTokens <= 0) return (BudgetReserveOutcome.DenyInvalidAmount, reqLeft, tokenLeft);
        if (!roleOk) return (BudgetReserveOutcome.DenyRole, reqLeft, tokenLeft);
        if (paused || !watchdogOk) return (BudgetReserveOutcome.DenyPaused, reqLeft, tokenLeft);
        if (reqLeft == 0 || reqTokens > tokenLeft) return (BudgetReserveOutcome.DenyExhausted, reqLeft, tokenLeft);
        return (BudgetReserveOutcome.AllowReserve, reqLeft - 1, tokenLeft - reqTokens);
    }

    // CR-5, D-26: Formal.WorkOwnership.stepCharge
    public static ChargeStepOutcome StepCharge(
        BudgetChargeState state, BudgetAction action,
        bool withinReserve, bool receiptMatches, bool humanConfirmed)
    {
        return (state, action) switch
        {
            (BudgetChargeState.Pending, BudgetAction.SettleActual) =>
                withinReserve && receiptMatches ? ChargeStepOutcome.ToSettled : ChargeStepOutcome.ConflictMismatch,
            (BudgetChargeState.Pending, BudgetAction.ReleaseAbsent) =>
                receiptMatches ? ChargeStepOutcome.ToReleasedAbsent : ChargeStepOutcome.DenyAutoRelease,
            (BudgetChargeState.Pending, BudgetAction.MarkUnknown) =>
                ChargeStepOutcome.ToUnknown,
            (BudgetChargeState.UnknownAwaitingHuman, BudgetAction.SettleActual) =>
                withinReserve && receiptMatches ? ChargeStepOutcome.ToSettled : ChargeStepOutcome.ConflictMismatch,
            (BudgetChargeState.UnknownAwaitingHuman, BudgetAction.HumanAssume) =>
                humanConfirmed ? ChargeStepOutcome.ToAssumed : ChargeStepOutcome.DenyInvalidTransition,
            (BudgetChargeState.UnknownAwaitingHuman, BudgetAction.ReleaseAbsent) =>
                ChargeStepOutcome.DenyAutoRelease,
            (BudgetChargeState.UnknownAwaitingHuman, BudgetAction.AutoReleaseAttempt) =>
                ChargeStepOutcome.DenyAutoRelease,
            (BudgetChargeState.Settled, BudgetAction.SettleActual) =>
                receiptMatches ? ChargeStepOutcome.ReplayReceipt : ChargeStepOutcome.ConflictMismatch,
            (BudgetChargeState.AssumedByHuman, BudgetAction.HumanAssume) =>
                humanConfirmed ? ChargeStepOutcome.ReplayReceipt : ChargeStepOutcome.ConflictMismatch,
            (_, BudgetAction.AutoReleaseAttempt) => ChargeStepOutcome.DenyAutoRelease,
            _ => ChargeStepOutcome.DenyInvalidTransition
        };
    }

    // Formal.WorkOwnership.isUnsettled
    public static bool IsUnsettled(BudgetChargeState state) =>
        state is BudgetChargeState.Pending or BudgetChargeState.UnknownAwaitingHuman;
}

internal sealed record CrossRoleReserveRequest(
    string RunId,
    string Role,
    string ProviderId,
    string ModelId,
    string Conversation,
    string AttemptId,
    int EstimatedInput,
    int ReservedOutput,
    bool RoleAuthorized,
    bool WatchdogOk,
    bool Paused = false);

// Only a trusted transport can attest that this particular request never left the process.
internal sealed record UnsentReceipt(string Id, string ChargeId, string ArgsDigest);

internal sealed record CrossRoleReserveResult(
    BudgetReserveOutcome Outcome,
    Charge? Charge,
    long RemainingRequests,
    long RemainingTokens,
    bool Replayed = false);

internal sealed record CrossRoleBudgetSummary(
    string RunId,
    string Unit,
    int MaxRequests,
    long MaxTokens,
    long UsedRequests,
    long UsedTokens,
    long RemainingRequests,
    long RemainingTokens,
    int UnknownCount,
    int PendingCount,
    int AssumedCount,
    bool FailClosedWhenWatchdogDown);

// CR-5, CR-6, D-26 (#71): Extends the existing GoLedger (single meter.json + meter.lock) to cover
// ALL provider requests across roles with deterministic request-count + token caps.
internal sealed class CrossRoleBudgetLedger(GoLedger ledger)
{
    private readonly object sync = new();

    private FileStream AcquireLock()
    {
        var deadline = Environment.TickCount64 + 5_000;
        while (true)
        {
            try { return ledger.Own(); }
            catch (LocalPathLeaseException) when (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(5);
            }
        }
    }

    private static string StateOf(Charge row) => row.BudgetState ?? row.State;

    private static BudgetChargeState ParseChargeState(Charge row) => StateOf(row) switch
    {
        "pending" => BudgetChargeState.Pending,
        "settled" => BudgetChargeState.Settled,
        "released_absent" => BudgetChargeState.ReleasedProvenAbsent,
        "unknown" or "blocked" => BudgetChargeState.UnknownAwaitingHuman,
        "assumed" => BudgetChargeState.AssumedByHuman,
        _ => BudgetChargeState.UnknownAwaitingHuman
    };

    private static (long UsedRequests, long UsedTokens) UsageOf(IEnumerable<Charge> rows)
    {
        long reqs = 0;
        long toks = 0;
        foreach (var row in rows)
        {
            var st = ParseChargeState(row);
            if (st == BudgetChargeState.ReleasedProvenAbsent) continue;
            reqs++;
            toks += st == BudgetChargeState.Settled && row.Actual != null
                ? (long)row.Actual.Input + row.Actual.Output
                : (long)row.ReservedInput + row.ReservedOutput;
        }
        return (reqs, toks);
    }

    private static readonly HashSet<string> Roles = Enum.GetNames<CharterRole>()
        .Select(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName).ToHashSet(StringComparer.Ordinal);

    private static CrossRoleBudgetCap Cap(Charging book, string runId) =>
        book.CrossRoleCaps?.SingleOrDefault(c => c.RunId == runId) ?? throw new DeskError("BUDGET");

    internal void ConfigureRun(CrossRoleBudgetCap cap)
    {
        if (string.IsNullOrWhiteSpace(cap.RunId) || cap.MaxRequests < 0 || cap.MaxTokens < 0 ||
            cap.Unit != "requests_and_tokens" ||
            cap.RoleMaxRequests?.Any(r => !Roles.Contains(r.Key) || r.Value < 0) == true ||
            cap.RoleMaxTokens?.Any(r => !Roles.Contains(r.Key) || r.Value < 0) == true)
            throw new DeskError("BAD_INPUT");
        lock (sync)
        {
            using var lease = AcquireLock();
            var book = ledger.Read();
            var caps = book.CrossRoleCaps ?? [];
            var existing = caps.SingleOrDefault(c => c.RunId == cap.RunId);
            if (existing != null)
            {
                if (Wire.Digest(existing) != Wire.Digest(cap)) throw new DeskError("CONFLICT");
                return;
            }
            ledger.Save(book with { CrossRoleCaps = [.. caps, cap] });
        }
    }

    internal CrossRoleBudgetSummary GetSummary(string runId)
    {
        var book = ledger.Read();
        var cap = Cap(book, runId);
        var rows = book.Rows.Where(r => r.RunId == runId && r.Role != null).ToArray();
        var (usedReq, usedTok) = UsageOf(rows);
        return new(
            runId,
            cap.Unit,
            cap.MaxRequests,
            cap.MaxTokens,
            usedReq,
            usedTok,
            Math.Max(0, cap.MaxRequests - usedReq),
            Math.Max(0, cap.MaxTokens - usedTok),
            rows.Count(r => ParseChargeState(r) == BudgetChargeState.UnknownAwaitingHuman),
            rows.Count(r => ParseChargeState(r) == BudgetChargeState.Pending),
            rows.Count(r => ParseChargeState(r) == BudgetChargeState.AssumedByHuman),
            cap.FailClosedWhenWatchdogDown);
    }

    internal CrossRoleReserveResult Reserve(CrossRoleReserveRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.RunId) || string.IsNullOrWhiteSpace(req.Role) ||
            string.IsNullOrWhiteSpace(req.ProviderId) || string.IsNullOrWhiteSpace(req.ModelId) ||
            string.IsNullOrWhiteSpace(req.Conversation))
            throw new DeskError("BAD_INPUT");

        lock (sync)
        {
            using var lease = AcquireLock();
            var book = ledger.Read();
            var cap = Cap(book, req.RunId);

            var runRows = book.Rows.Where(r => r.RunId == req.RunId && r.Role != null).ToArray();
            var (usedReq, usedTok) = UsageOf(runRows);
            var remReq = Math.Max(0, cap.MaxRequests - usedReq);
            var remTok = Math.Max(0, cap.MaxTokens - usedTok);

            var validAttempt = !string.IsNullOrWhiteSpace(req.AttemptId) && req.EstimatedInput >= 0 && req.ReservedOutput >= 0;
            var argsDigest = Wire.Digest(new
            {
                req.RunId, req.Role, req.ProviderId, req.ModelId, req.Conversation,
                req.EstimatedInput, req.ReservedOutput
            });

            // Idempotent retry on same AttemptId.
            var existing = validAttempt
                ? book.Rows.SingleOrDefault(r => r.AttemptId == req.AttemptId)
                : null;
            if (existing != null)
            {
                if (existing.ArgsDigest != argsDigest)
                    throw new DeskError("CONFLICT");
                // Returning evidence must never grant a second dispatch, including after a restart.
                return new(BudgetReserveOutcome.ReplayOnly, existing, remReq, remTok, Replayed: true);
            }

            var reserveTokens = (long)req.EstimatedInput + req.ReservedOutput;
            // #72 configurable fail-closed policy when watchdog is down/stale.
            var effectiveWatchdogOk = !cap.FailClosedWhenWatchdogDown || req.WatchdogOk;

            var decision = CrossRoleBudgetDecisions.AtomicReserve(
                remReq, remTok, reserveTokens,
                req.RoleAuthorized && Roles.Contains(req.Role), effectiveWatchdogOk, req.Paused, validAttempt);
            if (decision.Outcome != BudgetReserveOutcome.AllowReserve)
                return new(decision.Outcome, null, decision.RemRequests, decision.RemTokens);

            // A Go hold must remain the last row until the Go protocol has settled it.
            if (book.Rows.Any(r => r.Role == null && GoChargeStateRules.IsUnsettled(r.State)))
                throw new DeskError("UNSETTLED");

            // Enforce optional per-role caps inside the same atomic lock.
            var roleRows = runRows.Where(r => r.Role == req.Role).ToArray();
            var (roleUsedReq, roleUsedTok) = UsageOf(roleRows);
            if (cap.RoleMaxRequests != null && cap.RoleMaxRequests.TryGetValue(req.Role, out var roleReqCap) &&
                roleUsedReq + 1 > roleReqCap)
                return new(BudgetReserveOutcome.DenyExhausted, null, remReq, remTok);
            if (cap.RoleMaxTokens != null && cap.RoleMaxTokens.TryGetValue(req.Role, out var roleTokCap) &&
                roleUsedTok + reserveTokens > roleTokCap)
                return new(BudgetReserveOutcome.DenyExhausted, null, remReq, remTok);

            var points = cap.MaxTokens > 0 ? Math.Round(100m * reserveTokens / cap.MaxTokens, 6) : 0m;
            var row = new Charge(
                Wire.Id(),
                req.RunId,
                "cross-role",
                req.ModelId,
                req.ProviderId,
                req.Conversation,
                req.EstimatedInput,
                req.ReservedOutput,
                0m,
                points,
                State: "pending",
                ReservedAt: ledger.Clock.GetUtcNow(),
                Role: req.Role,
                AttemptId: req.AttemptId,
                RunId: req.RunId,
                ProviderId: req.ProviderId,
                ArgsDigest: argsDigest,
                BudgetState: "pending");
            ledger.Save(book with { Rows = [.. book.Rows, row] });
            return new(BudgetReserveOutcome.AllowReserve, row, decision.RemRequests, decision.RemTokens);
        }
    }

    internal ChargeStepOutcome Settle(string attemptId, string receiptId, int actualInput, int actualOutput)
    {
        if (string.IsNullOrWhiteSpace(attemptId) || string.IsNullOrWhiteSpace(receiptId))
            throw new DeskError("BAD_INPUT");
        lock (sync)
        {
            using var lease = AcquireLock();
            var book = ledger.Read();
            var idx = Array.FindIndex(book.Rows, r => r.AttemptId == attemptId);
            if (idx < 0) throw new DeskError("NOT_FOUND");
            var row = book.Rows[idx];
            var state = ParseChargeState(row);
            var reservedTotal = (long)row.ReservedInput + row.ReservedOutput;
            var withinReserve = actualInput >= 0 && actualOutput >= 0 &&
                (long)actualInput + actualOutput <= reservedTotal;
            var receiptMatches = row.ReceiptId == null
                ? !book.Rows.Any(r => r.ProviderId == row.ProviderId && r.ReceiptId == receiptId)
                : row.ReceiptId == receiptId &&
                  row.Actual?.Input == actualInput &&
                  row.Actual?.Output == actualOutput;

            var step = CrossRoleBudgetDecisions.StepCharge(
                state, BudgetAction.SettleActual, withinReserve, receiptMatches, false);
            if (step != ChargeStepOutcome.ToSettled) return step;

            var cap = Cap(book, row.RunId!);
            var actualTokens = (long)actualInput + actualOutput;
            var points = cap is { MaxTokens: > 0 } ? Math.Round(100m * actualTokens / cap.MaxTokens, 6) : 0m;
            book.Rows[idx] = row with
            {
                Actual = new Usage(actualInput, actualOutput, BillingSource: row.ProviderId ?? row.Plan),
                Points = points,
                State = "settled",
                ReceiptId = receiptId,
                BudgetState = "settled"
            };
            ledger.Save(book);
            return step;
        }
    }

    internal ChargeStepOutcome MarkUnknown(string attemptId, string reasonCode)
    {
        if (string.IsNullOrWhiteSpace(attemptId)) throw new DeskError("BAD_INPUT");
        lock (sync)
        {
            using var lease = AcquireLock();
            var book = ledger.Read();
            var idx = Array.FindIndex(book.Rows, r => r.AttemptId == attemptId);
            if (idx < 0) throw new DeskError("NOT_FOUND");
            var row = book.Rows[idx];
            var step = CrossRoleBudgetDecisions.StepCharge(
                ParseChargeState(row), BudgetAction.MarkUnknown, true, true, false);
            if (step != ChargeStepOutcome.ToUnknown) return step;
            var safeCode = reasonCode is { Length: > 0 and <= 40 } &&
                reasonCode.All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_')
                ? reasonCode : "UNKNOWN";
            book.Rows[idx] = row with { State = "blocked", BudgetState = "unknown", Error = safeCode };
            ledger.Save(book);
            return step;
        }
    }

    internal ChargeStepOutcome ReleaseProvenAbsent(string attemptId, UnsentReceipt proof)
    {
        if (string.IsNullOrWhiteSpace(attemptId)) throw new DeskError("BAD_INPUT");
        lock (sync)
        {
            using var lease = AcquireLock();
            var book = ledger.Read();
            var idx = Array.FindIndex(book.Rows, r => r.AttemptId == attemptId);
            if (idx < 0) throw new DeskError("NOT_FOUND");
            var row = book.Rows[idx];
            var hasProof = !string.IsNullOrWhiteSpace(proof.Id) && proof.ChargeId == row.Id &&
                proof.ArgsDigest == row.ArgsDigest &&
                !book.Rows.Any(r => r.ProviderId == row.ProviderId && r.ReceiptId == proof.Id);
            var step = CrossRoleBudgetDecisions.StepCharge(
                ParseChargeState(row), BudgetAction.ReleaseAbsent, true, hasProof, false);
            if (step != ChargeStepOutcome.ToReleasedAbsent) return step;
            book.Rows[idx] = row with
            {
                Actual = new Usage(0, 0, BillingSource: row.ProviderId ?? row.Plan),
                Points = 0m,
                State = "failed",
                ReceiptId = proof.Id,
                BudgetState = "released_absent"
            };
            ledger.Save(book);
            return step;
        }
    }

    internal ChargeStepOutcome AttemptAutoRelease(string attemptId)
    {
        var book = ledger.Read();
        if (string.IsNullOrWhiteSpace(attemptId)) throw new DeskError("BAD_INPUT");
        var row = book.Rows.SingleOrDefault(r => r.AttemptId == attemptId) ?? throw new DeskError("NOT_FOUND");
        return CrossRoleBudgetDecisions.StepCharge(
            ParseChargeState(row), BudgetAction.AutoReleaseAttempt, false, false, false);
    }

    // D-26: Never expose an intermediate state between the budget and Go views.
    internal ChargeStepOutcome ConfirmUnknownAtReserve(string attemptId, bool humanConfirmed)
    {
        if (string.IsNullOrWhiteSpace(attemptId)) throw new DeskError("BAD_INPUT");
        lock (sync)
        {
            using var lease = AcquireLock();
            var book = ledger.Read();
            var idx = Array.FindIndex(book.Rows, r => r.AttemptId == attemptId);
            if (idx < 0) throw new DeskError("NOT_FOUND");
            var row = book.Rows[idx];
            var outcome = CrossRoleBudgetDecisions.StepCharge(
                ParseChargeState(row), BudgetAction.HumanAssume, true, true, humanConfirmed);
            if (outcome != ChargeStepOutcome.ToAssumed) return outcome;
            book.Rows[idx] = GoLedger.Assumed(row);
            ledger.Save(book);
            return outcome;
        }
    }
}
