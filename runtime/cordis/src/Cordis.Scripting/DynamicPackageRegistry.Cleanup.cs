namespace Cordis.Scripting;

public sealed partial class DynamicPackageRegistry
{
    /// <summary>停止 active 与 in-flight 候选；外部并发调用加入同一个完整清理结果。</summary>
    /// <param name="pluginId">目标插件。</param>
    /// <param name="cancellation">协作取消（仅在等待事务线性化域排空阶段生效）。</param>
    /// <remarks>同一 exact package 的 awaited cleanup flow 重入只重复请求，不反向等待自己；其它 package 与外部调用不获得此特例。</remarks>
    public ValueTask StopAsync(string pluginId, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        cancellation.ThrowIfCancellationRequested();
        return StopInternalAsync(pluginId, cancellation);
    }

    private ValueTask StopInternalAsync(string pluginId, CancellationToken cancellation = default, bool throwIfDisposed = true)
    {
        TaskCompletionSource stopping;
        Package package;
        RunOperation? starting;
        bool selfCleanup;
        Task[] handoffs;
        lock (_gate)
        {
            if (throwIfDisposed) ThrowIfDisposedForLifecycleJoin();
            if (!_packages.TryGetValue(pluginId, out package!)) return ValueTask.CompletedTask;
            selfCleanup = IsOwnCleanup(package);
            handoffs = selfCleanup ? [] : PendingCleanupHandoffs(package);
            if (package.Stopping is { } existing)
            {
                if (selfCleanup) return ValueTask.CompletedTask;
                // 排队期取消要凭它判断“清理义务是否还有别的承担者”：有 join 方
                // 时只移交簿记（后台完成清理），无 join 方时彻底撤回。
                package.StoppingJoiners++;
                return new ValueTask(JoinCleanupAsync(package, handoffs, existing.Task));
            }
            stopping = package.Stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
            package.StoppingJoiners = 0;
            starting = package.Starting;
            if (starting is not null && !starting.Published) starting.Retired = true;
        }

        if (starting is not null)
        {
            // in-flight 事务持有线性化域：撤回准入（终止 candidate）后 join 其完整 drain。
            RetireOperation(starting);
            if (selfCleanup || handoffs.Length != 0)
                QueueOutsideCleanup(() => StopJoinAsync(pluginId, package, starting, stopping));
            else
                _ = StopJoinAsync(pluginId, package, starting, stopping);
            return selfCleanup ? ValueTask.CompletedTask : new ValueTask(JoinCleanupAsync(package, handoffs, stopping.Task));
        }

        if (selfCleanup || LifecycleFlow.HasActiveScopeCleanup)
        {
            // 任何 ambient cleanup flow 内的请求都不能阻塞在事务线性化域上（持有者可能
            // 正在等待本 cleanup 完成）；逃逸 flow 后并发执行协作核心。
            QueueOutsideCleanup(() => StopJoinAsync(pluginId, package, null, stopping));
            return selfCleanup ? ValueTask.CompletedTask : new ValueTask(JoinCleanupAsync(package, handoffs, stopping.Task));
        }

        // 外部直达调用：若事务线性化域正忙，先排队等待其排空（取消只在此阶段生效），
        // 排队被取消时不做任何 mutation 并撤回簿记。
        return new ValueTask(StopAfterAdmissionAsync(pluginId, package, stopping, cancellation));
    }

    private async Task StopAfterAdmissionAsync(
        string pluginId,
        Package package,
        TaskCompletionSource stopping,
        CancellationToken cancellation)
    {
        var admitted = false;
        try
        {
            await _lifecycle.WaitAsync(cancellation).ConfigureAwait(false);
            admitted = true;
            cancellation.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            // 排队期（或刚取到线性化域就撞上）取消：本请求从未开始 mutation。
            // 无 join 方时彻底撤回簿记；有 join 方时簿记是共享的，不得
            // TrySetCanceled 打断它，清理义务移交给后台完成。
            WithdrawStoppingBookkeeping(package, stopping);
            throw;
        }
        finally
        {
            // 只有真的取到域才归还，否则会把互斥量释放成“两人同时持有”。
            if (admitted) _lifecycle.Release();
        }

        _ = StopJoinAsync(pluginId, package, null, stopping);
        await stopping.Task.ConfigureAwait(false);
    }

    /// <summary>停止协作核心：join in-flight drain 后执行 authoritative stop 到静止。</summary>
    private async Task StopJoinAsync(string pluginId, Package package, RunOperation? starting, TaskCompletionSource stopping)
    {
        Exception? failure = null;
        try
        {
            if (starting is not null)
            {
                var drain = await starting.Drain.Task.ConfigureAwait(false);
                if (drain is not null) failure = drain;
            }

            bool present;
            bool hasHandle;
            lock (_gate)
            {
                present = _packages.TryGetValue(pluginId, out var current) && ReferenceEquals(current, package);
                hasHandle = present && package.Handle is not null;
            }

            if (present)
            {
                if (hasHandle)
                {
                    try
                    {
                        await StopToQuiescenceAsync(pluginId, package).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        failure = failure is null ? error : new AggregateException(failure, error);
                    }
                }
                else
                {
                    MarkStopped(package);
                }
            }
        }
        catch (Exception error)
        {
            failure = failure is null ? error : new AggregateException(failure, error);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(package.Stopping, stopping)) package.Stopping = null;
            }
        }

        if (failure is null) stopping.TrySetResult();
        else stopping.TrySetException(failure);
    }

    /// <summary>先撤回启动准入、完整停止，再移除 exact 定义；owner 不匹配不得改变状态。</summary>
    /// <param name="pluginId">目标插件。</param>
    /// <param name="ownerKey">owner 身份。</param>
    /// <param name="cancellation">协作取消（仅在等待事务线性化域排空阶段生效）。</param>
    /// <returns>是否删除了一个定义。</returns>
    public ValueTask<bool> UndefineAsync(string pluginId, string ownerKey, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerKey);
        cancellation.ThrowIfCancellationRequested();
        return UndefineInternalAsync(pluginId, ownerKey, cancellation);
    }

    private ValueTask<bool> UndefineInternalAsync(string pluginId, string ownerKey, CancellationToken cancellation)
    {
        Package package;
        TaskCompletionSource<bool>? removal = null;
        RunOperation? starting = null;
        bool selfCleanup;
        Task[] handoffs;
        Task<bool>? existingRemoval = null;
        lock (_gate)
        {
            ThrowIfDisposedForLifecycleJoin();
            if (!_packages.TryGetValue(pluginId, out package!)) return ValueTask.FromResult(false);
            if (package.OwnerKey != ownerKey) throw new UnauthorizedAccessException($"'{pluginId}' is owned by another session");
            selfCleanup = IsOwnCleanup(package);
            handoffs = selfCleanup ? [] : PendingCleanupHandoffs(package);
            if (package.Removal is { } existing)
            {
                if (!selfCleanup)
                {
                    package.RemovalJoiners++;
                    existingRemoval = JoinRemovalAsync(package, handoffs, existing.Task);
                }
            }
            else
            {
                removal = package.Removal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                package.RemovalJoiners = 0;
                starting = package.Starting;
                if (starting is not null && !starting.Published) starting.Retired = true;
            }
        }

        if (existingRemoval is not null) return new ValueTask<bool>(existingRemoval);
        if (selfCleanup && removal is null) return ValueTask.FromResult(false);

        if (starting is not null)
        {
            // 删除撤回准入后在事务 drain 之外提交；当前 callback 不能把自己当作已删除。
            RetireOperation(starting);
            if (selfCleanup || handoffs.Length != 0)
                QueueOutsideCleanup(() => RemoveJoinAsync(pluginId, package, removal!));
            else
                _ = RemoveJoinAsync(pluginId, package, removal!);
        }
        else if (selfCleanup || LifecycleFlow.HasActiveScopeCleanup)
        {
            // 任何 ambient cleanup flow 内的请求都不能阻塞在事务线性化域上。
            QueueOutsideCleanup(() => RemoveJoinAsync(pluginId, package, removal!));
        }
        else
        {
            // 外部直达调用：若事务线性化域正忙，先排队等待其排空（取消只在此阶段生效）。
            return new ValueTask<bool>(RemoveAfterAdmissionAsync(pluginId, package, removal!, cancellation));
        }

        return selfCleanup
            ? ValueTask.FromResult(false)
            : new ValueTask<bool>(JoinRemovalAsync(package, handoffs, removal!.Task));
    }

    private async Task<bool> RemoveAfterAdmissionAsync(
        string pluginId,
        Package package,
        TaskCompletionSource<bool> removal,
        CancellationToken cancellation)
    {
        var admitted = false;
        try
        {
            await _lifecycle.WaitAsync(cancellation).ConfigureAwait(false);
            admitted = true;
            cancellation.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            // 与 StopAfterAdmissionAsync 同规则：无 join 方彻底撤回，有 join 方只移交。
            WithdrawRemovalBookkeeping(package, removal);
            throw;
        }
        finally
        {
            if (admitted) _lifecycle.Release();
        }

        _ = RemoveJoinAsync(pluginId, package, removal);
        return await removal.Task.ConfigureAwait(false);
    }

    /// <summary>删除协作核心：完整停止后移除 exact 定义；join 方观察同一 drain/stop 失败。</summary>
    private async Task RemoveJoinAsync(string pluginId, Package package, TaskCompletionSource<bool> removal)
    {
        try
        {
            // removal 在 dispose 竞态下也要完成：内部路径不做 disposed fail-fast。
            await StopInternalAsync(pluginId, throwIfDisposed: false).ConfigureAwait(false);
            bool removed;
            lock (_gate)
            {
                removed = _packages.TryGetValue(pluginId, out var current) && ReferenceEquals(current, package)
                    && _packages.Remove(pluginId);
            }

            if (removed)
            {
                PublishSnapshot();
            }

            removal.TrySetResult(removed);
        }
        catch (Exception error)
        {
            removal.TrySetException(error);
        }
        finally
        {
            // 与 StopJoinAsync 的 Stopping 簿记同规则：无论成败都回收，否则失败后
            // package.Removal 残留 faulted TCS，重试 undefine 只能 join 同一个已失败
            // task，该 pluginId 永久卡死在 "being removed"。
            lock (_gate)
            {
                if (ReferenceEquals(package.Removal, removal))
                {
                    package.Removal = null;
                }
            }
        }
    }

    /// <summary>撤回所有 publication 并等待全部停止；失败可见，并发 disposal 共享结算。</summary>
    public ValueTask DisposeAsync()
    {
        bool selfCleanup;
        Task[] handoffs;
        string[] ids;
        TaskCompletionSource completion;
        RunOperation[] startingOps;
        lock (_gate)
        {
            // self-flow 判定读取 registry 状态，必须在同一把锁内取一次并复用。
            selfCleanup = IsOwnCleanup();
            handoffs = selfCleanup ? [] : PendingCleanupHandoffs();
            if (_disposal is not null)
                return selfCleanup ? new ValueTask() : new ValueTask(JoinCleanupAsync(null, handoffs, _disposal.Task));
            _disposed = true;
            completion = _disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ids = [.. _packages.Keys];
            startingOps = [.. _packages.Values
                .Select(package => package.Starting)
                .OfType<RunOperation>()];
            foreach (var operation in startingOps)
            {
                if (!operation.Published) operation.Retired = true;
            }
        }

        foreach (var operation in startingOps) RetireOperation(operation);

        if (selfCleanup || handoffs.Length != 0)
            QueueOutsideCleanup(() => DisposeJoinAsync(ids, completion));
        else
            _ = DisposeJoinAsync(ids, completion);
        return selfCleanup ? new ValueTask() : new ValueTask(JoinCleanupAsync(null, handoffs, completion.Task));
    }

    private async Task DisposeJoinAsync(string[] ids, TaskCompletionSource completion)
    {
        List<Exception>? failures = null;
        foreach (var id in ids)
        {
            try
            {
                await StopInternalAsync(id, throwIfDisposed: false).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                (failures ??= []).Add(failure);
            }
        }

        lock (_gate)
        {
            _packages.Clear();
            _statusSubscription?.Dispose();
        }

        lock (_participantsGate)
        {
            _participants.Clear();
            _publicationChanged = null;
        }

        Volatile.Write(ref _snapshot, []);
        if (failures is { Count: 1 })
        {
            completion.TrySetException(failures[0]);
        }
        else if (failures is { Count: > 1 })
        {
            completion.TrySetException(new AggregateException(
                "One or more dynamic packages failed to unload cleanly.", failures));
        }
        else
        {
            completion.TrySetResult();
        }
    }

    // ---- self-flow 与 drain join（委托 Cordis.LifecycleFlow 共享生命周期流原语） ----

    // 调用方必须持有 _gate：会读取 package 的 Handle/Starting 字段与 _packages。
    private bool IsOwnCleanup(Package? package = null)
    {
        if (LifecycleFlow.IsActive(LifecycleFlowKind.PackageCleanup, this, package)) return true;
        if (package is not null) return IsActiveScopeCleanup(package);
        foreach (var current in _packages.Values)
            if (IsActiveScopeCleanup(current)) return true;
        return false;
    }

    // registry 并不是每次 disposal 的发起者：Apply 失败与宿主先发起的 exact scope teardown
    // 都由 Cordis 驱动，此时 registry 自己的记账里没有这次 cleanup。唯一可信的 self-flow
    // 判据是 handle 自身的 exact scope cleanup authority；普通外部调用不落在其中。
    private static bool IsActiveScopeCleanup(Package package)
        => package.Handle?.IsActiveCleanup == true || package.Starting?.Candidate?.IsActiveCleanup == true;

    // 调用方持有 _gate。Apply 可在 _mount 交付原始 handle 前同步失败；尚无 exact candidate
    // 时只能延后 self 判定，不能按“处于任意 cleanup”提前放行。真正外部调用不需要这层等待。
    private Task[] PendingCleanupHandoffs(Package? package = null)
    {
        if (!LifecycleFlow.HasActiveScopeCleanup) return [];
        if (package is not null)
            return package.Starting is { Candidate: null } starting ? [starting.Handoff.Task] : [];
        return _packages.Values.Select(current => current.Starting)
            .OfType<RunOperation>().Where(starting => starting.Candidate is null)
            .Select(starting => starting.Handoff.Task).ToArray();
    }

    private async Task<bool> IsSelfAfterHandoffAsync(Package? package, Task[] handoffs, Task completion)
    {
        while (handoffs.Length != 0 && !completion.IsCompleted)
        {
            await Task.WhenAny(handoffs.Append(completion)).ConfigureAwait(false);
            lock (_gate)
            {
                if (IsOwnCleanup(package)) return true;
            }
            handoffs = handoffs.Where(handoff => !handoff.IsCompleted).ToArray();
        }
        return false;
    }

    private Task JoinCleanupAsync(Package? package, Task[] handoffs, Task completion)
    {
        if (handoffs.Length == 0) return completion;
        return JoinAfterHandoffAsync();

        async Task JoinAfterHandoffAsync()
        {
            if (!await IsSelfAfterHandoffAsync(package, handoffs, completion).ConfigureAwait(false))
                await completion.ConfigureAwait(false);
        }
    }

    private async Task<bool> JoinRemovalAsync(Package package, Task[] handoffs, Task<bool> completion)
    {
        if (handoffs.Length == 0) return await completion.ConfigureAwait(false);
        if (await IsSelfAfterHandoffAsync(package, handoffs, completion).ConfigureAwait(false)) return false;
        return await completion.ConfigureAwait(false);
    }

    private async Task DisposeOwnedHandleAsync(Package package, PluginHandle handle)
    {
        using (LifecycleFlow.EnterActive(LifecycleFlowKind.PackageCleanup, this, package))
        {
            await handle.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void RequestOwnedDisposal(Package package, PluginHandle handle)
    {
        // Run/Stop 的完整 drain 仍观察同一个 handle 的 disposal 结果；这里只发起取消。
        // 必须经 Task.Run 起步：DisposeOwnedHandleAsync 同步前段会压入 LifecycleFlow 活动帧，
        // 直接在调用方上下文执行会把 flow 泄漏到调用方 ambient，误判后续生命周期调用为
        // self-flow；Task.Run 给它独立捕获上下文，写入只留在任务自己的上下文里。
        _ = Task.Run(() => DisposeOwnedHandleAsync(package, handle)).ContinueWith(static completed => _ = completed.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static void QueueOutsideCleanup(Func<Task> work)
        => _ = LifecycleFlow.RunOutsideCleanup(work);

    /// <summary>撤回一次 in-flight 事务的 publication 准入：标记 retired 并终止已交付的 candidate。</summary>
    private void RetireOperation(RunOperation operation)
    {
        PluginHandle? candidate;
        lock (_gate)
        {
            if (operation.Published) return;
            operation.Retired = true;
            candidate = operation.Candidate;
        }

        // RequestDispose 发起真正的 scope cancellation；Run 的 drain 仍会 await 同一 disposal。
        if (candidate is not null) RequestOwnedDisposal(operation.Package, candidate);
    }

    private void SettleOperation(RunOperation operation)
    {
        lock (_gate)
        {
            if (ReferenceEquals(operation.Package.Starting, operation)) operation.Package.Starting = null;
            operation.Handoff.TrySetResult();
            operation.Drain.TrySetResult(operation.UnwindFailure);
        }
    }

    private void WithdrawStoppingBookkeeping(Package package, TaskCompletionSource stopping)
    {
        bool handOff;
        bool joined;
        lock (_gate)
        {
            handOff = ReferenceEquals(package.Stopping, stopping);
            joined = package.StoppingJoiners != 0;
            if (handOff)
            {
                package.Stopping = null;
                if (!joined) stopping.TrySetCanceled();
            }
        }

        if (handOff && joined)
        {
            // 簿记已撤回后仍由后台 join 完成清理并把结果结算到共享 TCS；
            // 已发布给 join 方的 task 持续代表同一次真实 stop 结果。
            _ = StopJoinAsync(package, stopping);
        }
    }

    private void WithdrawRemovalBookkeeping(Package package, TaskCompletionSource<bool> removal)
    {
        bool handOff;
        bool joined;
        lock (_gate)
        {
            handOff = ReferenceEquals(package.Removal, removal);
            joined = package.RemovalJoiners != 0;
            if (handOff)
            {
                package.Removal = null;
                if (!joined) removal.TrySetCanceled();
            }
        }

        if (handOff && joined)
        {
            _ = RemoveJoinAsync(package, removal);
        }
    }

    private async Task StopJoinAsync(Package package, TaskCompletionSource stopping)
    {
        // 移交版协作核心：无 drain 前缀，直接对仍登记的 exact package 停止到静止。
        Exception? failure = null;
        try
        {
            bool present;
            bool hasHandle;
            string pluginId;
            lock (_gate)
            {
                pluginId = _packages.FirstOrDefault(pair => ReferenceEquals(pair.Value, package)).Key ?? string.Empty;
                present = pluginId.Length != 0;
                hasHandle = present && package.Handle is not null;
            }

            if (present)
            {
                if (hasHandle)
                {
                    await StopToQuiescenceAsync(pluginId, package).ConfigureAwait(false);
                }
                else
                {
                    MarkStopped(package);
                }
            }
        }
        catch (Exception error)
        {
            failure = error;
        }

        if (failure is null) stopping.TrySetResult();
        else stopping.TrySetException(failure);
    }

    private async Task RemoveJoinAsync(Package package, TaskCompletionSource<bool> removal)
    {
        try
        {
            string? pluginId;
            lock (_gate)
            {
                pluginId = _packages.FirstOrDefault(pair => ReferenceEquals(pair.Value, package)).Key;
            }

            bool removed = false;
            if (pluginId is not null)
            {
                // removal 在 dispose 竞态下也要完成：内部路径不做 disposed fail-fast。
                await StopInternalAsync(pluginId, throwIfDisposed: false).ConfigureAwait(false);
                lock (_gate)
                {
                    removed = _packages.TryGetValue(pluginId, out var current) && ReferenceEquals(current, package)
                        && _packages.Remove(pluginId);
                }

                if (removed)
                {
                    PublishSnapshot();
                }
            }

            removal.TrySetResult(removed);
        }
        catch (Exception error)
        {
            removal.TrySetException(error);
        }
    }

    /// <summary>authoritative stop：dispose active handle 与 owned script 到 quiescence；失败进入 Faulted 并上抛。</summary>
    private async Task StopToQuiescenceAsync(string pluginId, Package package)
    {
        PluginHandle? handle;
        CompiledScript? script;
        int versionNumber;
        lock (_gate)
        {
            handle = package.Handle;
            script = package.Script;
            versionNumber = package.CurrentVersion;
            package.RunId = null;
            // Handle/Script 保留到 disposal 静止：in-flight stop 期间 exact handle 仍是
            // self-flow 判据（IsActiveCleanup），迟到 cleanup-flow 调用据此立即返回
            // 而不是 join 一个等待自己的 stop；失败时 authority 也原样保留。
        }

        var cleanupFailure = await TryDisposeResourcesAsync(package, handle, script).ConfigureAwait(false);
        if (cleanupFailure is not null)
        {
            lock (_gate)
            {
                package.Handle = handle;
                package.Script = script;
            }

            var aggregate = cleanupFailure as AggregateException
                ?? new AggregateException(
                    $"Dynamic plugin '{pluginId}' failed to unload cleanly.",
                    cleanupFailure);
            await EnterFaultedAsync(pluginId, package, aggregate.Message, aggregate).ConfigureAwait(false);
            throw aggregate;
        }

        lock (_gate)
        {
            package.Handle = null;
            package.Script = null;
        }

        MarkStopped(package);

        var version = versionNumber > 0
            ? package.Versions.FirstOrDefault(v => v.Version == versionNumber)
            : null;
        if (version is not null)
        {
            var publication = CreatePublication(pluginId, version, null, published: false);
            try
            {
                await CommitPublicationAsync(
                    CapturePublicationParticipants(),
                    publication).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                await EnterFaultedAsync(
                    pluginId,
                    package,
                    "Dynamic package client-half retraction failed after server cleanup.",
                    failure).ConfigureAwait(false);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
    }

    /// <summary>撤回/停止后的静止相位：不覆盖 Faulted，run id 清空。</summary>
    private void MarkStopped(Package package)
    {
        lock (_gate)
        {
            if (package.Phase != DynamicPackagePhase.Faulted)
            {
                package.Phase = DynamicPackagePhase.Stopped;
            }

            package.RunId = null;
        }

        PublishSnapshot();
    }

    private async ValueTask<Exception?> TryDisposeResourcesAsync(
        Package package,
        PluginHandle? handle,
        CompiledScript? script)
    {
        List<Exception>? failures = null;
        if (handle is not null)
        {
            try
            {
                if (handle.IsDisposed)
                {
                    await handle.RetryCleanupAsync().ConfigureAwait(false);
                }
                else
                {
                    await DisposeOwnedHandleAsync(package, handle).ConfigureAwait(false);
                    await handle.AwaitSettledAsync().ConfigureAwait(false);
                }
            }
            catch (Exception failure)
            {
                (failures ??= []).Add(failure);
            }
        }

        // exact handle cleanup 未证明静止时，script 继续归 faulted package 持有。
        if (failures is null && script is not null)
        {
            try
            {
                await script.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                (failures ??= []).Add(failure);
            }
        }

        return failures switch
        {
            null => null,
            [var failure] => failure,
            _ => new AggregateException("Dynamic package resource cleanup failed.", failures),
        };
    }

    private static void RecordUnwindFailure(RunOperation operation, Exception? cleanupFailure)
    {
        if (cleanupFailure is null) return;
        lock (operation)
        {
            operation.UnwindFailure ??= cleanupFailure;
        }
    }

    /// <summary>停止/删除/处置是否已撤回本次事务的 publication 准入。</summary>
    private bool IsWithdrawn(Package package, RunOperation operation)
    {
        lock (_gate)
        {
            return operation.Retired || _disposed
                || package.Stopping is not null || package.Removal is not null;
        }
    }

    private void ThrowIfWithdrawn(Package package, RunOperation operation)
    {
        if (IsWithdrawn(package, operation))
        {
            throw new PublicationWithdrawnException(WithdrawnMessage);
        }
    }

    private static bool IsWithdrawalNotification(Exception failure)
        => failure is PublicationWithdrawnException
            || (failure is AggregateException aggregate
                && aggregate.InnerExceptions.Any(IsWithdrawalNotification));
}
