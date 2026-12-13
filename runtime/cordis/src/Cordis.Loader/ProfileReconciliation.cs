namespace Cordis.Loader;

/// <summary>
/// Applies one complete patch generation to a live mounted composition and waits
/// for Loader activation diagnostics — the C# port of upstream
/// <c>reconcileProfilePatches</c> (app-boot <c>index.ts</c>).
/// </summary>
/// <remarks>
/// Semantics, matching upstream step for step:
/// <list type="number">
/// <item>Collect the pre-replace inactive entries with a dedupe signature
/// (entry + fiber + options + diagnostic).</item>
/// <item>Snapshot the previous handles and whether each was already failed.</item>
/// <item>Apply the patch generation as a whole-tree candidate
/// (<see cref="MountedComposition.ReplaceFromCurrentAsync"/>); a candidate that
/// cannot settle fails the reconcile before any failure comparison.</item>
/// <item>Best-effort settle the previous handles, then collect inactive entries
/// again.</item>
/// <item><paramref name="requiredIds"/> failures, and failures not matching a
/// previous entry+fiber+options+diagnostic, are <em>introduced</em> and reject.</item>
/// <item>A previously-live handle whose latest activation newly rejected also
/// rejects (upstream rethrows the prior fiber's own reason).</item>
/// <item>Otherwise the collected diagnostics are returned for the caller to log
/// as warnings — unchanged pre-existing inactives never fail a reload.</item>
/// </list>
/// </remarks>
public static class ProfileReconciliation
{
    /// <summary>One pre-replace fiber's settle outcome for the introduced-failure check.</summary>
    private sealed record PreviousFiber(PluginHandle Handle, bool Failed);

    /// <summary>
    /// Applies <paramref name="patchYaml"/> as one generation against
    /// <paramref name="baseRevision"/> and reconciles activation diagnostics.
    /// </summary>
    /// <param name="mounted">The live mounted composition to update.</param>
    /// <param name="context">The root context; supplies the registry fiber snapshot.</param>
    /// <param name="loader">Renders the candidate from the mounted YAML + patch layer.</param>
    /// <param name="patchYaml">The complete ordered patch layer.</param>
    /// <param name="binName">Diagnostic prefix on the introduced-failure error.</param>
    /// <param name="baseRevision">CAS revision the update applies against.</param>
    /// <param name="requiredIds">
    /// Explicit enablement targets whose failures — even unchanged ones — also reject.
    /// </param>
    /// <param name="cancellation">Cooperative cancellation.</param>
    /// <returns>
    /// Diagnostics for every inactive entry after the update (unchanged pre-existing
    /// inactives included, as upstream returns them for the caller to log).
    /// </returns>
    /// <exception cref="StartupException">
    /// One or more new or required entries failed to activate.
    /// </exception>
    /// <exception cref="Exception">
    /// A previously-live handle's latest activation newly rejected.
    /// </exception>
    public static async ValueTask<IReadOnlyList<string>> ReconcileAsync(
        MountedComposition mounted,
        Context context,
        CompositionLoader loader,
        string patchYaml,
        string binName,
        long baseRevision,
        IReadOnlySet<string>? requiredIds = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(mounted);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentNullException.ThrowIfNull(patchYaml);
        ArgumentException.ThrowIfNullOrEmpty(binName);
        requiredIds ??= new HashSet<string>(StringComparer.Ordinal);

        // 1. Pre-replace inactives with dedupe signature (entry+fiber+options+diagnostic).
        var previousFailures = await StartupAudit.InactiveRowsAsync(mounted, context)
            .ConfigureAwait(false);
        var previousSignatures = previousFailures
            .Select(failure => failure.Signature)
            .ToHashSet(StringComparer.Ordinal);

        // Removed entries leave the mounted store before their async disposers finish —
        // capture handle + was-failed now (upstream previousFibers).
        var previousFibers = mounted.SnapshotRows()
            .Where(row => row.Handle is not null)
            .Select(row => new PreviousFiber(
                row.Handle!,
                row.Handle!.Phase is PluginRowPhase.Failed || row.Handle.IsDisposed))
            .ToArray();

        // 2. Apply the complete patch generation (whole-tree candidate replace — the C#
        //    equivalent of upstream's root-Include entry.update({config:{patches}})).
        //    Render the candidate once so the ids the patch introduces can be named when
        //    a non-commit outcome needs an activation diagnostic.
        var candidate = loader.RenderFromRendered(mounted.Composition.Yaml, patchYaml);
        var previousRowIds = mounted.Rows.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        var introducedIds = candidate.Select(row => row.Id)
            .Where(id => !previousRowIds.Contains(id))
            .ToArray();
        var update = await mounted.ReplaceFromCurrentAsync(
            _ => candidate,
            baseRevision,
            cancellation).ConfigureAwait(false);
        if (update.Outcome is not CompositionUpdateOutcome.Completed)
        {
            // 预先存在的 inactive 已被 tolerate-set 保留——一次未提交的更新意味着
            // 引入了新失败（新 mount 失败/新行故障）。按 upstream activationDiagnostic
            // 以 StartupException 拒绝，点名补丁引入的行，原始失败作为 cause。
            var introduced = introducedIds.Length == 0
                ? [new StartupEntryDiagnostic
                {
                    Id = "<update>",
                    Module = "<update>",
                    Required = true,
                    FiberState = update.Outcome.ToString(),
                    Outcome = new StartupEntryOutcome.Failed(
                        update.Failure ?? new CompositionException("update did not settle")),
                }]
                : introducedIds.Select(id => new StartupEntryDiagnostic
                {
                    Id = id,
                    Module = id,
                    Required = true,
                    FiberState = update.Outcome.ToString(),
                    Outcome = new StartupEntryOutcome.Failed(
                        update.Failure ?? new CompositionException("update did not settle")),
                }).ToArray();
            throw new StartupException(
                StartupDiagnostics.ActivationDiagnostic(binName, introduced).TrimEnd(),
                introduced);
        }

        // 3. Settle the previous handles (upstream Promise.allSettled on prior fibers),
        //    then collect the post-replace inactive set.
        await StartupAudit.SettleBestEffortAsync(
            previousFibers.Select(fiber => fiber.Handle).ToArray()).ConfigureAwait(false);
        var failures = await StartupAudit.InactiveRowsAsync(mounted, context)
            .ConfigureAwait(false);

        // 4. Introduced = requiredIds, or no identical previous failure signature.
        var introducedFailures = failures
            .Where(failure => requiredIds.Contains(failure.Diagnostic.Id)
                || !previousSignatures.Contains(failure.Signature))
            .Select(failure => failure.Diagnostic)
            .ToArray();
        if (introducedFailures.Length > 0)
        {
            throw new StartupException(
                StartupDiagnostics.ActivationDiagnostic(binName, introducedFailures).TrimEnd(),
                introducedFailures);
        }

        // 5. A previously-live handle whose latest activation newly rejected also rejects
        //    (upstream rethrows that fiber's own reason).
        foreach (var previous in previousFibers)
        {
            if (previous.Failed) continue;
            if (previous.Handle.Phase is PluginRowPhase.Failed)
            {
                try
                {
                    await previous.Handle.Completion.ConfigureAwait(false);
                }
                catch (Exception reason)
                {
                    throw new InvalidOperationException(
                        $"{binName}: a previously-live entry failed during reconcile", reason);
                }
            }
        }

        // 更新事务的行级诊断（volatile 候选失败等）并入 reconcile 结果由宿主报告。
        return [.. failures.Select(failure => failure.DiagnosticText), .. update.Diagnostics];
    }
}

