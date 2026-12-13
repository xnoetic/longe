namespace Cordis.Scripting;

public sealed partial class DynamicPackageRegistry
{
    /// <summary>按自然 GC 观察滞留 artifact，经 contained alarm 报告一次，不触发 GC。</summary>
    /// <param name="gracePeriod">宽限期，缺省一分钟；Infinite 禁止告警。</param>
    public void CheckRetainedContexts(TimeSpan? gracePeriod = null)
    {
        var retained = _retired.CheckRetainedContexts(gracePeriod ?? TimeSpan.FromMinutes(1));
        // 首次确认滞留时同步 fence：终止 admitted/pending exact handles 并立刻
        // 暴露 Faulted；后续 admission/publication 被拒绝。
        if (retained.Count > 0 && Interlocked.Exchange(ref _retentionFaulted, 1) == 0)
        {
            FenceRetention();
        }

        foreach (var entry in retained)
        {
            ReportAlarm(entry.PackageId ?? entry.Source, new InvalidOperationException(entry.RetentionLimitExceeded
                ? $"The live retired-assembly capacity was exceeded while retiring '{entry.Source}' (generation {entry.Generation}); rebuild the registry."
                : $"The retired assembly for '{entry.Source}' (generation {entry.Generation}) " +
                    "is still retained past the grace period; a live reference (delegate, timer, " +
                    "or static cache) may be preventing collection."), correlation:
                new LifecycleCorrelation($"{_identity}:retained:{entry.Generation}",
                    LifecycleIdentityKind.Artifact, $"{_identity}:{entry.Source}", entry.Generation,
                    LifecycleOperationKind.ArtifactRetention)
                { PackageId = entry.PackageId, ArtifactId = entry.Source, ArtifactGeneration = entry.Generation });
        }
    }

    /// <summary>
    /// Retention fault 的同步 fence：终止每个 admitted/pending exact handle
    /// （<see cref="PluginHandle.RequestDispose"/> 同步置位 terminal IsDisposed，
    /// 迟到的 disposal 失败由其自身 contained 观察上报，无需保留引用的包装），
    /// 把受影响包立刻暴露为 <see cref="DynamicPackagePhase.Faulted"/>。Script
    /// ownership 保留在各自 package 上，直到 Stop/Undefine/Dispose await 完
    /// exact disposal。
    /// </summary>
    private void FenceRetention()
    {
        AdmittedCandidate[] admitted;
        lock (_fenceGate)
        {
            admitted = [.. _admitted];
        }

        List<PluginHandle> terminate = [];
        // Handle 快照与 Phase/RunId/LastFailure 权威写入与 CommitAuthority 同锁：
        // 否则 fence 可与并发 swap commit 撕裂——读到过期 Handle 漏终止新句柄，
        // 或刚写的 Faulted 被 CommitAuthority 覆盖回 Active。
        lock (_gate)
        {
            foreach (var pair in _packages)
            {
                if (pair.Value.Handle is { } handle)
                {
                    MarkRetentionFaulted(pair.Value);
                    terminate.Add(handle);
                }
            }

            foreach (var candidate in admitted)
            {
                MarkRetentionFaulted(candidate.Package);
                terminate.Add(candidate.Handle);
            }
        }

        foreach (var handle in terminate)
        {
            handle.RequestDispose();
        }

        PublishSnapshot();
    }

    // 调用方必须持 _gate：与 CommitAuthority 写同一组权威字段。
    private static void MarkRetentionFaulted(Package package)
    {
        package.Phase = DynamicPackagePhase.Faulted;
        package.RunId = null;
        package.LastFailure ??= new DynamicPackageFailure(
            typeof(InvalidOperationException).FullName!, RetentionFenceMessage);
    }

    private void TrackAdmitted(string pluginId, Package package, PluginHandle handle)
    {
        lock (_fenceGate)
        {
            _admitted.Add(new AdmittedCandidate(pluginId, package, handle));
        }
    }

    private void UntrackAdmitted(PluginHandle handle)
    {
        lock (_fenceGate)
        {
            _admitted.RemoveAll(candidate => ReferenceEquals(candidate.Handle, handle));
        }
    }

    private ValueTask ObserveStatusAsync(FiberStatusFact fact)
    {
        // Fast path（无任何 await）：real failed fiber 的 package 报告必须在
        // 后续 status listener 记录裸 fiber incident 之前先落地，且共享 fact 的
        // producer correlation。权威状态机仍在 lifecycle 线性化域内稍后收敛。
        if (fact.Phase == FiberPhase.Failed && fact.Failure is not null && fact.Correlation is not null
            && ResolveFactOwner(fact) is { } owner)
        {
            ReportAlarm(owner, fact.Failure!, correlation: FiberAlarmCorrelation(fact, owner));
        }

        return ObserveStatusCoreAsync(fact);
    }

    /// <summary>
    /// 把 Failed fact 归属到一个 exact 包：先匹配 tracked in-flight candidate 与
    /// committed authority 的 FiberId，最后回退到 flow-local 挂载身份（同步完成
    /// 的 apply 失败在 _mount 同步链内派发，唯一未 track 的 in-flight 挂载就是
    /// 当前流自己的 candidate）。
    /// </summary>
    private string? ResolveFactOwner(FiberStatusFact fact)
    {
        lock (_fenceGate)
        {
            foreach (var candidate in _admitted)
            {
                if (string.Equals(candidate.Handle.FiberId, fact.FiberId, StringComparison.Ordinal))
                {
                    return candidate.PluginId;
                }
            }
        }

        lock (_gate)
        {
            foreach (var pair in _packages)
            {
                var handle = pair.Value.Handle;
                if (handle is not null
                    && string.Equals(handle.FiberId, fact.FiberId, StringComparison.Ordinal)
                    && pair.Value.Phase is DynamicPackagePhase.Pending or DynamicPackagePhase.Active)
                {
                    return pair.Key;
                }
            }
        }

        return _mounting.Value;
    }

    private async ValueTask ObserveStatusCoreAsync(FiberStatusFact fact)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || Volatile.Read(ref _retentionFaulted) != 0)
            {
                return;
            }

            string? pluginId = null;
            Package? package = null;
            lock (_gate)
            {
                foreach (var pair in _packages)
                {
                    if (string.Equals(pair.Value.Handle?.FiberId, fact.FiberId, StringComparison.Ordinal))
                    {
                        pluginId = pair.Key;
                        package = pair.Value;
                        break;
                    }
                }
            }

            if (package is null
                || package.Phase is not (DynamicPackagePhase.Pending or DynamicPackagePhase.Active)
                || fact.Generation < package.ObservedFiberGeneration)
            {
                return;
            }

            DynamicPackagePhase? nextPhase = fact.Phase switch
            {
                FiberPhase.Active => DynamicPackagePhase.Active,
                FiberPhase.Pending or FiberPhase.Unloading => DynamicPackagePhase.Pending,
                FiberPhase.Failed when fact.Failure is not null && HasCleanupIntegrityLoss(fact.Failure)
                    => DynamicPackagePhase.Faulted,
                FiberPhase.Failed => DynamicPackagePhase.Failed,
                _ => null,
            };
            if (nextPhase is null)
            {
                return;
            }

            DynamicPackageVersion? version;
            DynamicPackagePhase previousPhase;
            lock (_gate)
            {
                // 相位读与写回之间 fence 可能已把该 package 终态化为 Faulted
                // （FenceRetention 不经 _lifecycle，可在任意 PublishSnapshot 路径
                // 上触发）：与 swap 提交路径同构，锁内复检，绝不让陈旧读覆盖
                // fence 终态。
                if (Volatile.Read(ref _retentionFaulted) != 0
                    || package.Phase is not (DynamicPackagePhase.Pending or DynamicPackagePhase.Active)
                    || nextPhase == package.Phase)
                {
                    return;
                }

                package.ObservedFiberGeneration = fact.Generation;
                version = package.Versions[package.CurrentVersion - 1];
                previousPhase = package.Phase;
                package.Phase = nextPhase.Value;
                if (fact.Phase == FiberPhase.Failed && fact.Failure is not null)
                {
                    package.LastFailure = DetailedFailureSnapshot(fact.Failure);
                }

                if (nextPhase == DynamicPackagePhase.Faulted)
                {
                    package.RunId = null;
                }
            }

            if (fact.Phase == FiberPhase.Failed && fact.Failure is not null && fact.Correlation is null)
            {
                // 合成 fact（无 producer correlation）在权威路径回退告警；
                // real fact 已由前缀以共享 correlation 上报。
                ReportAlarm(pluginId!, fact.Failure, correlation: FiberAlarmCorrelation(fact, pluginId!));
            }

            PublishSnapshot();
            var publication = CreatePublication(
                pluginId!,
                version,
                package.RunId,
                nextPhase == DynamicPackagePhase.Active);
            try
            {
                await CommitPublicationAsync(
                    CapturePublicationParticipants(),
                    publication).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                lock (_gate)
                {
                    package.Phase = previousPhase;
                }

                PublishSnapshot();
                await EnterFaultedAsync(
                    pluginId!,
                    package,
                    "Dynamic package lifecycle publication failed.",
                    failure).ConfigureAwait(false);
            }
        }
        catch (Exception failure)
        {
            ReportAlarm("status-observer", failure);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async ValueTask EnterFaultedAsync(
        string pluginId,
        Package package,
        string message,
        Exception failure,
        LifecycleCorrelation? shared = null)
    {
        lock (_gate)
        {
            package.Phase = DynamicPackagePhase.Faulted;
            package.LastFailure = FailureSnapshot(failure);
            package.RunId = null;
        }

        var correlation = shared ?? (_operation ?? PackageCorrelation(pluginId, LifecycleOperationKind.Cleanup))
            .WithOperation(LifecycleOperationKind.Cleanup);
        ReportAlarm(pluginId, failure, correlation: correlation);
        PublishSnapshot();

        var version = package.Versions.FirstOrDefault(v => v.Version == package.CurrentVersion);
        if (version is null)
        {
            return;
        }

        var publication = CreatePublication(pluginId, version, null, published: false);
        try
        {
            await CommitPublicationAsync(
                CapturePublicationParticipants(),
                publication).ConfigureAwait(false);
        }
        catch (Exception retractFailure)
        {
            ReportAlarm(pluginId, new AggregateException(
                "Faulted package client-half retraction also failed.",
                failure,
                retractFailure), correlation: correlation);
        }
    }

    private LifecycleCorrelation PackageCorrelation(string pluginId, LifecycleOperationKind operation)
    {
        var generation = Interlocked.Increment(ref _operationGeneration);
        return new LifecycleCorrelation(Guid.NewGuid().ToString("N"), LifecycleIdentityKind.Package,
            $"{_identity}:{pluginId}", generation, operation)
        { PackageId = pluginId, PackageGeneration = generation };
    }

    /// <summary>
    /// 把 failed fiber fact 的 correlation 映射为携带 package 身份的共享
    /// 告警 correlation；cleanup integrity 失败按 Cleanup 分类，其余按
    /// Activation。fact 未携带 correlation 时回退到 registry 自身的
    /// package correlation。
    /// </summary>
    private LifecycleCorrelation FiberAlarmCorrelation(FiberStatusFact fact, string pluginId)
    {
        var operation = fact.Failure is not null && HasCleanupIntegrityLoss(fact.Failure)
            ? LifecycleOperationKind.Cleanup
            : LifecycleOperationKind.Activation;
        return fact.Correlation is { } correlation
            ? correlation.WithOperation(operation) with { PackageId = pluginId }
            : (_operation ?? PackageCorrelation(pluginId, operation)).WithOperation(operation);
    }

    /// <summary>
    /// 用 failed exact handle 的 detached <see cref="PluginHandle.FailureCorrelation"/>
    /// （必须在任何 disposal 前捕获——retire 会按语义清除该值）作为 package
    /// 告警的共享 incident，使 fiber status fact 与 package 报告合并为一个
    /// incident；捕获失败时回退到操作 correlation。
    /// </summary>
    private LifecycleCorrelation OwnedFailureCorrelation(
        LifecycleCorrelation? shared,
        string pluginId,
        LifecycleOperationKind operation)
        => shared is not null
            ? shared.WithOperation(operation) with { PackageId = pluginId }
            : (_operation ?? PackageCorrelation(pluginId, operation)).WithOperation(operation);

    private void ReportAlarm(string pluginId, Exception failure,
        LifecycleOperationKind operation = LifecycleOperationKind.Observer,
        LifecycleCorrelation? correlation = null)
    {
        var metadata = correlation ?? (_operation ?? PackageCorrelation(pluginId, operation)).WithOperation(operation);
        try { _lifecycleAlarm?.Invoke(failure, $"dynamic-package:{pluginId}", metadata); }
        catch (Exception observer) { LifecycleFallback.Write("dynamic lifecycle alarm", observer); }
        try { _alarm?.Invoke(failure, $"dynamic-package:{pluginId}"); }
        catch (Exception observer) { LifecycleFallback.Write("dynamic alarm", observer); }
        if (_alarm is null && _lifecycleAlarm is null)
            LifecycleFallback.Write($"dynamic-package:{pluginId}", failure);
    }

    private static DynamicPackageFailure FailureSnapshot(Exception failure)
        => new(failure.GetType().FullName ?? failure.GetType().Name, failure.Message);

    private static DynamicPackageFailure DetailedFailureSnapshot(Exception failure)
    {
        var message = failure.Message;
        for (var current = failure.InnerException;
             current is not null;
             current = current.InnerException)
        {
            message = $"{message} {current.Message}";
        }

        return new DynamicPackageFailure(
            failure.GetType().FullName ?? failure.GetType().Name,
            message);
    }

    private static bool HasCleanupIntegrityLoss(Exception failure)
        => failure is PluginApplyException { CleanupFailed: true }
            || failure is AggregateException aggregate
                && aggregate.Flatten().InnerExceptions.Any(HasCleanupIntegrityLoss)
            || failure.InnerException is not null
                && HasCleanupIntegrityLoss(failure.InnerException);

    private static List<Exception> DistinctFailures(params Exception?[] failures)
    {
        var result = new List<Exception>();
        foreach (var failure in failures)
        {
            if (failure is not null && !result.Any(item => ReferenceEquals(item, failure)))
            {
                result.Add(failure);
            }
        }

        return result;
    }
}
