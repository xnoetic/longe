# cordis-stale-pending-missing — pending fiber keeps reporting an already-published dependency

状态：fixed（提交 3667b814：依赖部分发布时同步收窄 fiber Missing）

## Severity
Low (diagnostics / observability; activation behavior is correct)

## C# location
- `src/Cordis/Registry.cs:1046-1069` `PrepareSatisfiedPluginsLocked`:
  ```csharp
  var missing = MissingDependencies(handle);
  if (missing.Count > 0)
  {
      handle.Pending = missing;   // handle-side set refreshed
      continue;                   // FiberEntry.Missing NOT refreshed
  }
  ```
- `src/Cordis/Registry.cs:374-402` `PrepareFiberLocked` is the only place that
  resets `FiberEntry.Missing` (clear + union); it is called only when the handle
  changes bucket, never on the "still pending" branch above.
- `src/Cordis/Registry.cs:326-354` `SnapshotRuntimeLocked` reports
  `entry.Missing` verbatim for `FiberBucket.Pending` (the `Failed` branch
  recomputes `MissingDependencies` live, the `Pending` branch does not).
- Contract: `src/Cordis/RegistrySnapshots.cs` `FiberSnapshot.Missing` —
  "Declared dependencies not currently published; empty outside Pending."
- Consumers that surface the stale value: `src/Cordis.Loader/StartupAudit.cs:148-150`
  → `StartupDiagnostics.cs:185` ("pending (waiting for services: …)"),
  `src/Cordis.Console/ConsoleManagement.cs:263`.

## Defect
A pending fiber that injects several services records all missing keys in
`FiberEntry.Missing` when it becomes pending. When one of those keys is later
published (`Provide` outside a batch, or `CommitPublicationBatchLocked`),
`PrepareSatisfiedPluginsLocked` recomputes `handle.Pending` but leaves
`FiberEntry.Missing` untouched, so `SnapshotFibers()` / `SnapshotRuntime()` keep
listing the published key as missing until the fiber finally activates.
`RemoveRegistrationAsync` only ever *adds* to `FiberEntry.Missing` for pending
handles, so the stale set can also accumulate across provide/remove cycles.

Startup diagnostics and the console therefore tell the operator to wait for a
service that is already there — pointing at the wrong missing dependency.

## Lean model / counterexample
`LongeFormal/Cordis/Activation.lean`:
- `staleRun` = `track 0 [1, 2]` then unbatched `provide 1`.
- `stale_missing_counterexample` (by `decide`): key 1 is published, the fiber is
  `pending`, `FiberEntry.Missing = [1, 2]`, `handle.Pending = some [2]`, and the
  `FiberSnapshot.Missing` contract (`missingContract`) is violated.
- `stale_missing_contract_before`: the contract held before the publication.
- `prepareSatisfied_pending_set_accurate`: `handle.Pending` *is* exact after
  publication (so activation is unaffected; only the projection is wrong).
- `fixed_missing_accurate`: refreshing `Missing` in the pending branch restores
  the contract.

## Reproduction path
1. `var h = ctx.Plugin(new NeedsService([typeof(Counter), typeof(IGreeter)]));`
   → `Track`: both missing → `_pending`, `FiberEntry.Missing = {Counter, IGreeter}`.
2. `ctx.Provide(new Counter())` → `Registry.Provide` (published) →
   `PrepareSatisfiedPluginsLocked`: missing = `{IGreeter}` → `handle.Pending`
   updated, `continue`.
3. `ctx.Registry.SnapshotFibers()` → Pending branch returns `entry.Missing`
   = `{Counter, IGreeter}`.

Not executed here: the machine has no .NET 10 SDK (`global.json` requests
10.0.400; only 6/7/8 installed), so the draft below is unrun.

## xunit draft (NOT committed) — for `tests/Cordis.Tests/RegistrySnapshotTests.cs`

```csharp
[Fact]
public async Task Pending_fiber_missing_drops_a_dependency_once_it_is_published()
{
    var ctx = new Context();
    var handle = ctx.Plugin(new NeedsService([typeof(Counter), typeof(IGreeter)]));
    await handle.AwaitSettledAsync();
    Assert.Equal(2, Assert.Single(ctx.Registry.SnapshotFibers()).Missing.Count);

    await ctx.Provide(new Counter()).Completion;

    var pending = Assert.Single(ctx.Registry.SnapshotFibers());
    Assert.Equal(FiberBucket.Pending, pending.Bucket);
    Assert.DoesNotContain(typeof(Counter), pending.Missing);   // fails today
    Assert.Equal([typeof(IGreeter)], pending.Missing);
    await ctx.DisposeAsync();
}
```

## Suggested fix
In `PrepareSatisfiedPluginsLocked`, refresh the projection together with the
handle-side set:

```csharp
if (missing.Count > 0)
{
    handle.Pending = missing;
    var entry = _fibers[handle];
    if (!entry.Missing.SetEquals(missing))
    {
        entry.Missing.Clear();
        entry.Missing.UnionWith(missing);
        MutatedLocked();   // the snapshot projection changed
    }
    continue;
}
```

(Alternatively make `SnapshotRuntimeLocked` compute `MissingDependencies` live
for `Pending` as it already does for `Failed`.)
