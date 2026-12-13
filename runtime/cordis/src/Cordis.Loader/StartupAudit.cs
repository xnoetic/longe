namespace Cordis.Loader;

/// <summary>
/// Applies startup policy to a settled composition tree
/// (upstream <c>auditStartupEntries</c>/<c>inactiveEntries</c>). Rows whose id
/// belongs to the host's required-entry set must activate; other inactive rows
/// join the failure diagnostic or produce one warning while successful
/// siblings remain active. Required ids absent from the tree, and disabled
/// rows, are ignored. The audit runs at initial boot only; later updates keep
/// their own reconcile comparison.
/// </summary>
public static class StartupAudit
{
    /// <summary>
    /// Settles every mounted handle best-effort, classifies each non-disabled
    /// row, then throws <see cref="StartupException"/> when the intersection
    /// with <paramref name="requiredEntryIds"/> is non-empty; otherwise emits
    /// one warning through <paramref name="warn"/> when optional rows failed.
    /// </summary>
    /// <param name="mounted">The mounted composition to audit.</param>
    /// <param name="context">The root context; its registry snapshot supplies pending-service names.</param>
    /// <param name="requiredEntryIds">Entry ids whose activation defines a usable application.</param>
    /// <param name="binName">The diagnostic prefix on startup diagnostics.</param>
    /// <param name="warn">Sink for optional-entry warnings; defaults to stderr.</param>
    /// <returns>After optional warnings when required startup checks pass.</returns>
    /// <exception cref="StartupException">
    /// A required entry is inactive; its message includes optional failures too.
    /// </exception>
    public static async ValueTask AuditAsync(
        MountedComposition mounted,
        Context context,
        IReadOnlySet<string> requiredEntryIds,
        string binName,
        Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(mounted);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(requiredEntryIds);
        ArgumentException.ThrowIfNullOrEmpty(binName);
        warn ??= static line => Console.Error.Write(line);

        var failures = await InactiveEntriesAsync(mounted, context).ConfigureAwait(false);
        var diagnostics = failures
            .Select(entry => entry with { Required = requiredEntryIds.Contains(entry.Id) })
            .ToArray();
        if (diagnostics.Any(entry => entry.Required))
        {
            throw new StartupException(
                StartupDiagnostics.StartupDiagnosticText(binName, diagnostics),
                diagnostics);
        }

        if (diagnostics.Length > 0)
        {
            warn(StartupDiagnostics.ActivationDiagnostic(binName, diagnostics));
        }
    }

    /// <summary>
    /// Collect mount and activation failures plus pending rows. Failed handles
    /// are awaited to recover their recorded rejection reason and to mark
    /// the activation task exception as observed.
    /// </summary>
    /// <summary>
    /// Reconcile 用的 richer 收集器：在 <see cref="InactiveEntriesAsync"/> 同一分类
    /// 之外附上行 spec 与 handle，供前后两代的失败去重（entry+fiber+options+diagnostic）。
    /// </summary>
    internal sealed record InactiveRow(
        MountedPluginRow Row,
        PluginHandle? Handle,
        StartupEntryDiagnostic Diagnostic,
        string DiagnosticText,
        string Signature);

    private static async ValueTask<List<StartupEntryDiagnostic>> InactiveEntriesAsync(
        MountedComposition mounted,
        Context context)
        => (await InactiveRowsAsync(mounted, context).ConfigureAwait(false))
            .Select(row => row.Diagnostic)
            .ToList();

    /// <summary>
    /// Same collection as <see cref="InactiveEntriesAsync"/> but carrying each row's
    /// spec and handle so reload reconciliation can dedupe a failure across generations
    /// (upstream compares entry + fiber + options + diagnostic).
    /// </summary>
    internal static async ValueTask<List<InactiveRow>> InactiveRowsAsync(
        MountedComposition mounted,
        Context context)
    {
        // Best-effort settlement drains handle work without rejecting the tree —
        // upstream's loader.await(). Every handle reaches its latest stable
        // generation; failures surface in the classification below.
        await SettleBestEffortAsync(mounted.Handles).ConfigureAwait(false);

        var failures = new List<InactiveRow>();
        var fibers = context.Registry.SnapshotRuntime().Fibers
            .ToDictionary(fiber => fiber.FiberId, StringComparer.Ordinal);
        var mountFailures = mounted.MountFailures;
        foreach (var row in mounted.SnapshotRows())
        {
            var spec = row.Spec;
            if (spec.Disabled)
            {
                continue;
            }

            if (row.Handle is not { } handle)
            {
                // The row produced no fiber — render (module-import equivalent)
                // or mount machinery failure recorded at mount time.
                var error = mountFailures.TryGetValue(spec.Id, out var mountFailure)
                    ? mountFailure
                    : new CompositionException($"Row '{spec.Id}' failed to mount.");
                Add(failures, row, null, new StartupEntryDiagnostic
                {
                    Id = spec.Id,
                    Module = spec.Name,
                    Required = false,
                    FiberState = null,
                    Outcome = new StartupEntryOutcome.Failed(error),
                });
                continue;
            }

            switch (handle.Phase)
            {
                case PluginRowPhase.Active:
                    continue;
                case PluginRowPhase.Failed:
                    try
                    {
                        await handle.Completion.ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        Add(failures, row, handle, new StartupEntryDiagnostic
                        {
                            Id = spec.Id,
                            Module = spec.Name,
                            Required = false,
                            FiberState = nameof(PluginRowPhase.Failed),
                            Outcome = new StartupEntryOutcome.Failed(error),
                        });
                    }

                    break;
                case PluginRowPhase.Pending:
                    var missing = fibers.TryGetValue(handle.FiberId, out var fiber)
                        ? fiber.Missing.Select(service => service.Name).ToArray()
                        : [];
                    Add(failures, row, handle, new StartupEntryDiagnostic
                    {
                        Id = spec.Id,
                        Module = spec.Name,
                        Required = false,
                        FiberState = nameof(PluginRowPhase.Pending),
                        Outcome = new StartupEntryOutcome.Pending(missing),
                    });
                    break;
                default:
                    Add(failures, row, handle, new StartupEntryDiagnostic
                    {
                        Id = spec.Id,
                        Module = spec.Name,
                        Required = false,
                        FiberState = handle.Phase.ToString(),
                        Outcome = new StartupEntryOutcome.Failed(
                            new InvalidOperationException($"fiber state {handle.Phase}")),
                    });
                    break;
            }
        }

        return failures;

        // upstream dedupe signature: entry + fiber + options + diagnostic. The spec
        // subtree serializes options deterministically; fiber identity uses the
        // handle's exact FiberId+generation so a replaced fiber is not deduped away.
        static void Add(List<InactiveRow> sink, MountedPluginRow row,
            PluginHandle? handle, StartupEntryDiagnostic diagnostic)
        {
            var text = StartupDiagnostics.InactiveDiagnostic(diagnostic);
            // spec.Source 不入签名：management render（<inline>）会重写行来源，
            // 与 upstream 的 entry+fiber+options+diagnostic 对齐。
            var signature = $"{row.Spec.Id}|{handle?.FiberId ?? "-"}|"
                + $"{row.Spec.ConfigYaml ?? ""}|{text}";
            sink.Add(new InactiveRow(row, handle, diagnostic, text, signature));
        }
    }

    /// <summary>
    /// Waits until every handle's latest requested activation settles, without
    /// failing on settlement failures. The loop converges when two consecutive
    /// rounds observe identical generations — the same stability definition as
    /// the mount path, minus the fail-fast.
    /// </summary>
    internal static async ValueTask SettleBestEffortAsync(IReadOnlyList<PluginHandle> handles)
    {
        var snapshot = handles.ToArray();
        long[]? previousGenerations = null;
        while (true)
        {
            var settlements = snapshot.Select(AwaitGenerationAsync).ToArray();
            var generations = await Task.WhenAll(settlements).ConfigureAwait(false);
            if (previousGenerations is not null
                && previousGenerations.SequenceEqual(generations))
            {
                return;
            }

            previousGenerations = generations;
        }

        static async Task<long> AwaitGenerationAsync(PluginHandle handle)
        {
            try
            {
                return await handle.AwaitSettledAsync().ConfigureAwait(false);
            }
            catch
            {
                return handle.FailureCorrelation?.Generation ?? -1L;
            }
        }
    }
}
