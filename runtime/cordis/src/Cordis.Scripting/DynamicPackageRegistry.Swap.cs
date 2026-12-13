namespace Cordis.Scripting;

public sealed partial class DynamicPackageRegistry
{
    /// <summary>运行 pending 版本：authoritative settlement 完成后才返回 run id，不在异步 mount 窗口报告成功。</summary>
    /// <param name="pluginId">目标插件。</param>
    /// <param name="cancellation">协作取消（仅在事务线性化域排队准入阶段生效）。</param>
    /// <returns>已提交 run 的 run id；相位 outcome 经 <see cref="List"/> 观察。</returns>
    public async ValueTask<string> RunAsync(
        string pluginId,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        await _lifecycle.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            // semaphore release 与取消回调可能竞争；进入事务前最后检查一次，之后不再取消半完成的 mutation。
            cancellation.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            var package = RequirePackage(pluginId);
            ThrowIfFaulted(package, pluginId);
            ThrowIfRetentionFaulted();
            AssertNoLifecycleOperation(pluginId, package);

            // target 永远是最高已定义版本：与 current 相同即为 restart。
            var target = package.Versions[^1];
            return await RunCoreAsync(pluginId, package, target).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// 运行指定版本：web dynamic runner 的包级 current/next 模型需要自己挑选目标版本
    /// （上游 <c>resolvePlan</c> 允许把任意已定义 package 提到运行位），不能总是取
    /// 最高版本。其余门禁与 <see cref="RunAsync"/> 完全一致。
    /// </summary>
    /// <param name="pluginId">目标插件。</param>
    /// <param name="version">目标版本号（1 起，按 <see cref="Define"/> 顺序）。</param>
    /// <param name="cancellation">协作取消（仅在事务线性化域排队准入阶段生效）。</param>
    /// <returns>已提交 run 的 run id。</returns>
    public async ValueTask<string> RunVersionAsync(
        string pluginId,
        int version,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        await _lifecycle.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            // semaphore release 与取消回调可能竞争；进入事务前最后检查一次，之后不再取消半完成的 mutation。
            cancellation.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            var package = RequirePackage(pluginId);
            ThrowIfFaulted(package, pluginId);
            ThrowIfRetentionFaulted();
            AssertNoLifecycleOperation(pluginId, package);

            if (version < 1 || version > package.Versions.Count)
            {
                throw new InvalidOperationException(
                    $"dynamic plugin '{pluginId}' has no version {version}");
            }

            var target = package.Versions[version - 1];
            return await RunCoreAsync(pluginId, package, target).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>Run/Rollback 共用的挂载事务体：调用方必须已持有 <c>_lifecycle</c> 并完成全部准入门禁。</summary>
    private async ValueTask<string> RunCoreAsync(
        string pluginId,
        Package package,
        DynamicPackageVersion target)
    {
        var runId = Guid.NewGuid().ToString("N");
        var operation = new RunOperation(package);
        lock (_gate)
        {
            package.Starting = operation;
            package.Phase = DynamicPackagePhase.Loading;
        }

        // 不发布 Loading 快照：事务窗口内 List()/Metadata 仍显示旧 authority
        // （prepare-failure 保旧快照的里程碑保证）；首个权威事件才重发布。
        try
        {
            _operation = PackageCorrelation(pluginId, LifecycleOperationKind.Activation);
            try
            {
                await SwapCandidateAsync(pluginId, package, target, runId, operation).ConfigureAwait(false);
            }
            finally
            {
                _operation = null;
            }

            return runId;
        }
        finally
        {
            SettleOperation(operation);
        }
    }

    /// <summary>回滚到上一个版本；回滚失败自动恢复当前版本，双重失败进入 Faulted。</summary>
    /// <param name="pluginId">目标插件。</param>
    /// <param name="cancellation">协作取消（仅在事务线性化域排队准入阶段生效）。</param>
    /// <returns>回滚到的版本号。</returns>
    public async ValueTask<int> RollbackAsync(
        string pluginId,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        await _lifecycle.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            // semaphore release 与取消回调可能竞争；进入事务前最后检查一次，之后不再取消半完成的 mutation。
            cancellation.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            var package = RequirePackage(pluginId);
            ThrowIfFaulted(package, pluginId);
            ThrowIfRetentionFaulted();
            AssertNoLifecycleOperation(pluginId, package);

            var current = package.CurrentVersion;
            var previousVersion = current > 1 ? package.Versions[current - 2] : null;
            if (previousVersion is null || current == 0)
            {
                throw new InvalidOperationException(
                    $"dynamic plugin '{pluginId}' has no version to roll back to");
            }

            await RunCoreAsync(pluginId, package, previousVersion).ConfigureAwait(false);
            return previousVersion.Version;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// 统一事务化 swap：first run / update / restart / rollback 共用。
    /// capture exact old → dispose old handle 到 quiescence（integrity 失败即
    /// Faulted，不盲目并行 candidate）→ 挂载 candidate 并等待稳定 generation →
    /// 失败时从 source 恢复 exact old → candidate authority snapshot 先提交，
    /// 然后 publication participants commit；任何失败反向补偿并恢复 old authority。
    /// Stop/Undefine/Dispose 撤回准入（retired）时事务在成功结算点让位于
    /// OperationCanceledException，不恢复旧版本，由撤回方的 stop 完成静止。
    /// </summary>
    private async ValueTask SwapCandidateAsync(
        string pluginId,
        Package package,
        DynamicPackageVersion target,
        string runId,
        RunOperation operation)
    {
        lock (_gate)
        {
            package.Phase = DynamicPackagePhase.Loading;
            package.LastFailure = null;
        }

        var oldVersion = package.CurrentVersion > 0
            ? package.Versions[package.CurrentVersion - 1]
            : null;
        var oldAuthority = CaptureAuthority(package);
        lock (_gate)
        {
            package.Handle = null;
            package.Script = null;
            package.RunId = null;
        }

        // 1) dispose 旧 handle 到 quiescence；integrity 无法证明 → Faulted。
        if (oldAuthority.Handle is not null)
        {
            try
            {
                await DisposeOwnedHandleAsync(package, oldAuthority.Handle).ConfigureAwait(false);
                await oldAuthority.Handle.AwaitSettledAsync().ConfigureAwait(false);
                if (oldAuthority.Script is not null)
                {
                    await oldAuthority.Script.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception failure)
            {
                lock (_gate)
                {
                    RestoreAuthority(package, oldAuthority);
                }

                await EnterFaultedAsync(
                    pluginId,
                    package,
                    "The previous generation failed to reach disposal quiescence.",
                    failure).ConfigureAwait(false);
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                throw;
            }
        }

        // 旧 handle 已静止；编译/挂载前最后检查准入（撤回或 fence 都不再消耗编译产物）。
        ThrowIfWithdrawn(package, operation);
        if (Volatile.Read(ref _retentionFaulted) != 0)
        {
            throw new InvalidOperationException(RetentionFenceMessage);
        }

        CompiledScript? candidateScript = null;
        PluginHandle? candidateHandle = null;
        try
        {
            try
            {
                candidateScript = _compiler.Compile(
                    target.ServerSource, $"Cordis.Dynamic.{pluginId}.v{target.Version}", _retired, packageId: pluginId);
                _mounting.Value = pluginId;
                try
                {
                    candidateHandle = await _mount(pluginId, candidateScript).ConfigureAwait(false);
                }
                finally
                {
                    _mounting.Value = null;
                }

                TrackAdmitted(pluginId, package, candidateHandle);
                bool withdrawn;
                lock (_gate)
                {
                    operation.Candidate = candidateHandle;
                    operation.Handoff.TrySetResult();
                    withdrawn = operation.Retired || _disposed
                        || package.Stopping is not null || package.Removal is not null;
                }

                // 撤回发生在身份交付前后：先终止 candidate，再观察其终态；成功路径
                // 的准入复检在 settle 之前（main 的 ThrowIfRetired 时序：Completion
                // 之后立即判定，撤回的 settle 失败只进 drain 通道，不覆盖撤回 OCE）。
                if (withdrawn) RequestOwnedDisposal(package, candidateHandle);
                await candidateHandle.Completion.ConfigureAwait(false);
                if (Volatile.Read(ref _retentionFaulted) != 0)
                {
                    // fence 在本事务飞行中落下：candidate 不得提交权威或 client half。
                    throw new InvalidOperationException(RetentionFenceMessage);
                }

                ThrowIfWithdrawn(package, operation);
                try
                {
                    await candidateHandle.AwaitSettledAsync().ConfigureAwait(false);
                }
                catch (Exception settleFailure) when (IsWithdrawn(package, operation))
                {
                    // 撤回终止 candidate 引发的 settle 失败属于 drain 通道（join 方
                    // 观察同一清理结果），不作为 run 的主失败。
                    RecordUnwindFailure(operation, settleFailure);
                }

                if (Volatile.Read(ref _retentionFaulted) != 0)
                {
                    throw new InvalidOperationException(RetentionFenceMessage);
                }

                ThrowIfWithdrawn(package, operation);
            }
            catch (Exception candidateFailure)
            {
                await HandleCandidateFailureAsync(
                    pluginId,
                    package,
                    target,
                    runId,
                    oldVersion,
                    candidateHandle,
                    candidateScript,
                    candidateFailure,
                    operation).ConfigureAwait(false);
                throw;
            }

            var committedPhase = candidateHandle.IsActive
                ? DynamicPackagePhase.Active
                : DynamicPackagePhase.Pending;
            var publication = CreatePublication(
                pluginId,
                target,
                runId,
                committedPhase == DynamicPackagePhase.Active);
            var transaction = CapturePublicationParticipants();
            var candidateAuthority = new PackageAuthority(
                candidateHandle,
                candidateScript,
                target.Version,
                runId,
                oldAuthority.Generation + 1,
                committedPhase,
                null,
                0);
            try
            {
                var prepared = await PreparePublicationAsync(transaction, publication).ConfigureAwait(false);
                if (Volatile.Read(ref _retentionFaulted) != 0)
                {
                    // fence 落在 publication 窗口：candidate 仍被 admitted 跟踪、
                    // 已被 fence 终止；补偿已 prepare 的 participants，不提交权威，
                    // 交由 publication-failure 处理器的 retention 分支进入 Faulted。
                    Exception fenceFailure = new InvalidOperationException(RetentionFenceMessage);
                    if (publication is not null && prepared.Length > 0)
                    {
                        fenceFailure = await RollbackPublicationAsync(
                            [.. prepared], publication, fenceFailure).ConfigureAwait(false);
                    }

                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fenceFailure).Throw();
                    throw new InvalidOperationException("unreachable");
                }

                // 提交点与准入撤回在同一把锁内原子判定：撤回晚于 prepare 也不得提交。
                lock (_gate)
                {
                    // fence 可恰好落在 prepare 与提交之间：锁内复检，绝不让被
                    // fence 终止的 candidate 以 Active 提交权威覆盖 FenceRetention 的写入。
                    if (Volatile.Read(ref _retentionFaulted) != 0)
                    {
                        throw new InvalidOperationException(RetentionFenceMessage);
                    }

                    ThrowIfWithdrawn(package, operation);
                    CommitAuthority(
                        pluginId,
                        package,
                        target,
                        runId,
                        candidateHandle,
                        candidateScript!,
                        committedPhase);
                    operation.Published = true;
                }

                await CommitPreparedPublicationAsync(prepared, publication).ConfigureAwait(false);
            }
            catch (Exception publicationFailure)
            {
                try
                {
                    await HandlePublishedCandidateFailureAsync(
                        pluginId,
                        package,
                        runId,
                        oldVersion,
                        candidateAuthority,
                        publicationFailure,
                        operation).ConfigureAwait(false);
                }
                catch (Exception handlingFailure)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(handlingFailure).Throw();
                    throw;
                }

                throw;
            }
        }
        finally
        {
            // admitted 覆盖到 publication 提交为止：fence 在整个 commit 窗口内
            // 都能终止 live candidate 并把包标记为 Faulted。
            if (candidateHandle is not null)
            {
                UntrackAdmitted(candidateHandle);
            }
        }
    }

    private async ValueTask HandleCandidateFailureAsync(
        string pluginId,
        Package package,
        DynamicPackageVersion target,
        string runId,
        DynamicPackageVersion? oldVersion,
        PluginHandle? candidateHandle,
        CompiledScript? candidateScript,
        Exception candidateFailure,
        RunOperation operation)
    {
        // 在任何 disposal 之前捕获 failed generation 的共享 correlation：
        // retire/dispose 会按语义清除 handle 上的 detached 值。
        var shared = candidateHandle?.FailureCorrelation;
        // Apply 故障是所有已加入 drain 的外部调用的共同终态。cleanup 干净时它不会再有
        // 第二次抛出机会，必须先于 cleanup 故障记入 drain，否则 joiner 观察到 null。
        RecordUnwindFailure(operation, candidateFailure as PluginApplyException);
        var cleanupFailure = await TryDisposeResourcesAsync(
            package,
            candidateHandle,
            candidateScript).ConfigureAwait(false);
        RecordUnwindFailure(operation, cleanupFailure);
        var intrinsicCleanupFailure = HasCleanupIntegrityLoss(candidateFailure)
            ? candidateFailure
            : null;
        var withdrawn = IsWithdrawn(package, operation);
        // 撤回终止 candidate 引发的 disposal 失败属于 drain 通道：只有非撤回场景
        // （或确证 cleanup integrity 丢失）才按 Faulted 处置。
        var integrityLoss = intrinsicCleanupFailure is not null
            || (cleanupFailure is not null && (!withdrawn || HasCleanupIntegrityLoss(cleanupFailure)));
        if (integrityLoss)
        {
            lock (_gate)
            {
                package.Handle = candidateHandle;
                package.Script = candidateScript;
                package.CurrentVersion = target.Version;
            }

            var failures = DistinctFailures(candidateFailure, cleanupFailure);
            Exception integrityFailure = failures.Count == 1
                ? failures[0]
                : new AggregateException(
                    "Plugin apply failed and candidate cleanup integrity was lost.",
                    failures);
            await EnterFaultedAsync(
                pluginId,
                package,
                "Candidate cleanup integrity could not be proven.",
                integrityFailure,
                OwnedFailureCorrelation(shared, pluginId, LifecycleOperationKind.Cleanup)).ConfigureAwait(false);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(integrityFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        if (Volatile.Read(ref _retentionFaulted) != 0)
        {
            // fenced 事务不进入 Failed/恢复路径：late admission 被拒绝。
            await EnterFaultedAsync(
                pluginId,
                package,
                RetentionFenceMessage,
                candidateFailure,
                OwnedFailureCorrelation(shared, pluginId, LifecycleOperationKind.Cleanup)).ConfigureAwait(false);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(candidateFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        if (IsWithdrawn(package, operation))
        {
            // 停止/删除/处置撤回了准入且 candidate 自身失败：不恢复旧版本、不把
            // 真实失败伪装成撤回；落静止相位并原样上抛，join 方观察同一失败。
            MarkStopped(package);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(candidateFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        if (oldVersion is null)
        {
            lock (_gate)
            {
                package.Phase = DynamicPackagePhase.Failed;
                package.LastFailure = FailureSnapshot(candidateFailure);
            }

            PublishSnapshot();
            ReportAlarm(pluginId, candidateFailure, correlation:
                OwnedFailureCorrelation(shared, pluginId, LifecycleOperationKind.Activation));
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(candidateFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        Exception? restoreFailure = null;
        try
        {
            await MountStableAsync(pluginId, package, oldVersion, runId, operation).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            restoreFailure = failure;
        }

        if (restoreFailure is null)
        {
            lock (_gate)
            {
                package.LastFailure = FailureSnapshot(candidateFailure);
            }

            PublishSnapshot();
            ReportAlarm(pluginId, candidateFailure, correlation:
                OwnedFailureCorrelation(shared, pluginId, package.Handle?.IsActive == true
                    ? LifecycleOperationKind.HotReload
                    : LifecycleOperationKind.Activation));
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(candidateFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        if (IsWithdrawn(package, operation) && IsWithdrawalNotification(restoreFailure))
        {
            // 撤回落在恢复窗口：被恢复的 handle 已被终止，不进入双重失败。
            MarkStopped(package);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(candidateFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        var combined = new AggregateException(
            "Plugin apply failed and the previous version could not be restored.",
            candidateFailure,
            restoreFailure);
        await EnterFaultedAsync(pluginId, package, combined.Message, combined).ConfigureAwait(false);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(combined).Throw();
        throw new InvalidOperationException("unreachable");
    }

    private async ValueTask HandlePublishedCandidateFailureAsync(
        string pluginId,
        Package package,
        string runId,
        DynamicPackageVersion? oldVersion,
        PackageAuthority candidateAuthority,
        Exception publicationFailure,
        RunOperation operation)
    {
        lock (_gate)
        {
            RestoreAuthority(package, candidateAuthority);
        }

        var candidateHandle = candidateAuthority.Handle;
        var candidateScript = candidateAuthority.Script;
        var compensationFailure = IsPublicationCompensationFailure(publicationFailure);
        var cleanupFailure = await TryDisposeResourcesAsync(
            package,
            candidateHandle,
            candidateScript).ConfigureAwait(false);
        RecordUnwindFailure(operation, cleanupFailure);
        var withdrawn = IsWithdrawn(package, operation);
        // 与 candidate 失败路径同判据：撤回引发的 disposal 失败走 drain 通道，
        // 只有非撤回场景或确证 integrity 丢失才 Faulted。
        if (cleanupFailure is not null && (!withdrawn || HasCleanupIntegrityLoss(cleanupFailure) || compensationFailure))
        {
            lock (_gate)
            {
                package.Handle = candidateHandle;
                package.Script = candidateScript;
                package.CurrentVersion = candidateAuthority.CurrentVersion;
                package.Generation = candidateAuthority.Generation;
                package.Phase = candidateAuthority.Phase;
            }

            var combined = new AggregateException(
                "Candidate publication failed and candidate cleanup integrity was lost.",
                publicationFailure,
                cleanupFailure);
            await EnterFaultedAsync(pluginId, package, combined.Message, combined).ConfigureAwait(false);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(combined).Throw();
            throw new InvalidOperationException("unreachable");
        }

        lock (_gate)
        {
            package.Handle = null;
            package.Script = null;
            package.RunId = null;
            package.CurrentVersion = 0;
            // 候选权威已在 CommitAuthority 中发布过该 generation：回收 client half 后
            // 不得把 generation 倒回，否则随后恢复的 last-good 提交会复用同一
            // generation 标识另一次 exact authority（代际单调且每次提交唯一）。
            package.Generation = candidateAuthority.Generation;
            package.Phase = DynamicPackagePhase.Defined;
            package.LastFailure = null;
        }

        PublishSnapshot();

        if (compensationFailure)
        {
            await EnterFaultedAsync(
                pluginId,
                package,
                "Dynamic package publication compensation failed.",
                publicationFailure).ConfigureAwait(false);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(publicationFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        if (Volatile.Read(ref _retentionFaulted) != 0)
        {
            // fenced 事务不恢复 last-good：late admission/publication 被拒绝。
            await EnterFaultedAsync(
                pluginId,
                package,
                RetentionFenceMessage,
                publicationFailure).ConfigureAwait(false);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(publicationFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        if (IsWithdrawn(package, operation))
        {
            // 撤回落在 publication 窗口：不恢复旧版本，落静止相位并原样上抛。
            MarkStopped(package);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(publicationFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        if (oldVersion is null)
        {
            lock (_gate)
            {
                package.Phase = DynamicPackagePhase.Failed;
                package.LastFailure = FailureSnapshot(publicationFailure);
            }

            PublishSnapshot();
            ReportAlarm(pluginId, publicationFailure, LifecycleOperationKind.Activation);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(publicationFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        Exception? restoreFailure = null;
        try
        {
            await MountStableAsync(pluginId, package, oldVersion, runId, operation).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            restoreFailure = failure;
        }

        if (restoreFailure is null)
        {
            lock (_gate)
            {
                package.LastFailure = FailureSnapshot(publicationFailure);
            }

            PublishSnapshot();
            var outcome = new InvalidOperationException(
                "Dynamic package client-half publication failed; the last-good version was restored.",
                publicationFailure);
            ReportAlarm(pluginId, outcome, package.Handle?.IsActive == true
                ? LifecycleOperationKind.HotReload : LifecycleOperationKind.Activation);
            throw outcome;
        }

        if (IsWithdrawn(package, operation) && IsWithdrawalNotification(restoreFailure))
        {
            MarkStopped(package);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(publicationFailure).Throw();
            throw new InvalidOperationException("unreachable");
        }

        var failures = new AggregateException(
            "Candidate publication failed and the previous version could not be restored.",
            publicationFailure,
            restoreFailure);
        await EnterFaultedAsync(pluginId, package, failures.Message, failures).ConfigureAwait(false);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures).Throw();
        throw new InvalidOperationException("unreachable");
    }

    /// <summary>从 source 重新挂载 <paramref name="version"/> 并等待稳定 generation。</summary>
    private async ValueTask MountStableAsync(
        string pluginId,
        Package package,
        DynamicPackageVersion version,
        string runId,
        RunOperation operation)
    {
        if (Volatile.Read(ref _retentionFaulted) != 0)
        {
            // fenced registry 不再挂载新 generation。
            throw new InvalidOperationException(RetentionFenceMessage);
        }

        ThrowIfWithdrawn(package, operation);
        var script = _compiler.Compile(
            version.ServerSource, $"Cordis.Dynamic.{pluginId}.v{version.Version}", _retired, packageId: pluginId);
        PluginHandle? handle = null;
        try
        {
            _mounting.Value = pluginId;
            try
            {
                handle = await _mount(pluginId, script).ConfigureAwait(false);
            }
            finally
            {
                _mounting.Value = null;
            }

            TrackAdmitted(pluginId, package, handle);
            try
            {
                await handle.Completion.ConfigureAwait(false);
                if (Volatile.Read(ref _retentionFaulted) != 0)
                {
                    // fence 落在 restore 窗口：被恢复的 handle 已被 fence 终止，
                    // 不得作为 Pending/Active 权威提交；补偿已 prepare 的
                    // participants 后抛出，由 catch 清理资源、外层进入 Faulted。
                    throw new InvalidOperationException(RetentionFenceMessage);
                }

                ThrowIfWithdrawn(package, operation);
                try
                {
                    await handle.AwaitSettledAsync().ConfigureAwait(false);
                }
                catch (Exception settleFailure) when (IsWithdrawn(package, operation))
                {
                    RecordUnwindFailure(operation, settleFailure);
                    throw new PublicationWithdrawnException(WithdrawnMessage, settleFailure);
                }

                if (Volatile.Read(ref _retentionFaulted) != 0)
                {
                    throw new InvalidOperationException(RetentionFenceMessage);
                }

                ThrowIfWithdrawn(package, operation);
                var restoredPhase = handle.IsActive
                    ? DynamicPackagePhase.Active
                    : DynamicPackagePhase.Pending;
                var publication = CreatePublication(
                    pluginId,
                    version,
                    runId,
                    restoredPhase == DynamicPackagePhase.Active);
                var prepared = await PreparePublicationAsync(
                    CapturePublicationParticipants(),
                    publication).ConfigureAwait(false);
                if (Volatile.Read(ref _retentionFaulted) != 0)
                {
                    Exception fenceFailure = new InvalidOperationException(RetentionFenceMessage);
                    if (publication is not null && prepared.Length > 0)
                    {
                        fenceFailure = await RollbackPublicationAsync(
                            [.. prepared], publication, fenceFailure).ConfigureAwait(false);
                    }

                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fenceFailure).Throw();
                    throw new InvalidOperationException("unreachable");
                }

                lock (_gate)
                {
                    ThrowIfWithdrawn(package, operation);
                    CommitAuthority(
                        pluginId,
                        package,
                        version,
                        runId,
                        handle,
                        script,
                        restoredPhase);
                }

                await CommitPreparedPublicationAsync(prepared, publication).ConfigureAwait(false);
            }
            finally
            {
                // admitted 覆盖到 restore 提交为止：fence 在整个 restore 窗口内
                // 都能终止 live handle 并保持包 Faulted。
                UntrackAdmitted(handle);
            }
        }
        catch (Exception restoreFailure)
        {
            var cleanupFailure = await TryDisposeResourcesAsync(package, handle, script).ConfigureAwait(false);
            RecordUnwindFailure(operation, cleanupFailure);
            lock (_gate)
            {
                package.Handle = handle;
                package.Script = script;
            }

            if (cleanupFailure is null && !HasCleanupIntegrityLoss(restoreFailure))
            {
                lock (_gate)
                {
                    package.Handle = null;
                    package.Script = null;
                }

                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(restoreFailure).Throw();
                throw;
            }

            var failures = DistinctFailures(restoreFailure, cleanupFailure);
            var combined = failures.Count == 1
                ? failures[0]
                : new AggregateException(
                    "Previous-version restore failed and restore cleanup integrity was lost.",
                    failures);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(combined).Throw();
            throw;
        }
    }

    private PackageAuthority CommitAuthority(
        string pluginId,
        Package package,
        DynamicPackageVersion version,
        string runId,
        PluginHandle handle,
        CompiledScript script,
        DynamicPackagePhase phase)
    {
        lock (_gate)
        {
            package.Handle = handle;
            package.Script = script;
            package.CurrentVersion = version.Version;
            package.RunId = runId;
            package.Generation++;
            package.Phase = phase;
            package.LastFailure = null;
            package.ObservedFiberGeneration = 0;
        }

        PublishSnapshot();
        return CaptureAuthority(package);
    }

    private static PackageAuthority CaptureAuthority(Package package)
        => new(
            package.Handle,
            package.Script,
            package.CurrentVersion,
            package.RunId,
            package.Generation,
            package.Phase,
            package.LastFailure,
            package.ObservedFiberGeneration);

    private static void RestoreAuthority(Package package, PackageAuthority authority)
    {
        package.Handle = authority.Handle;
        package.Script = authority.Script;
        package.CurrentVersion = authority.CurrentVersion;
        package.RunId = authority.RunId;
        package.Generation = authority.Generation;
        package.Phase = authority.Phase;
        package.LastFailure = authority.LastFailure;
        package.ObservedFiberGeneration = authority.ObservedFiberGeneration;
    }
}
