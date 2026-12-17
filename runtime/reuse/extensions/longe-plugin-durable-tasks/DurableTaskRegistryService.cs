using Longe.DurableTasks;

namespace LongePlugins.DurableTasks;

/// <summary>
/// <see cref="IDurableTaskRegistry"/> 的实现（#652）：
/// 注册句柄立即挂进注册方的 EffectScope——scope 回收（卸载/HMR）时强制撤销：
/// 先封闭新阶段准入（resolver 不再返回 sealed 定义），再可等待地排空已认领阶段，
/// 不用同步 Dispose 阻塞异步回收。
/// </summary>
internal sealed class DurableTaskRegistryService : IDurableTaskRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Kind, int Version), RegistrationEntry> _entries = new();

    /// <inheritdoc />
    public ValueTask<IDurableTaskRegistration> RegisterAsync(
        Cordis.Context owner,
        IDurableTaskDefinition definition,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Kind);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(definition.Version);
        cancellation.ThrowIfCancellationRequested();

        RegistrationEntry entry;
        lock (_gate)
        {
            var key = (definition.Kind, definition.Version);
            if (_entries.ContainsKey(key))
            {
                throw new InvalidOperationException(
                    $"durable task definition '{definition.Kind}' version {definition.Version} is already registered");
            }

            entry = new RegistrationEntry(definition);
            _entries.Add(key, entry);
        }

        var registration = new Registration(this, entry);
        // scope 回收即撤销注册：EffectScope LIFO 走本句柄的 DisposeAsync。
        owner.Effect(registration.DisposeAsync);
        return new ValueTask<IDurableTaskRegistration>(registration);
    }

    /// <summary>
    /// 原子地取定义并占用一个阶段槽：已封闭返回 null（新阶段准入被封闭）；
    /// 成功占槽后 dispose 返回的句柄释放槽位，排空以槽位归零为准。
    /// </summary>
    public StageLease? TryBeginStage(string kind, int version)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue((kind, version), out var entry) || entry.Sealed)
            {
                return null;
            }

            entry.RunningStages++;
            return new StageLease(this, entry);
        }
    }

    /// <summary>取某 kind 的全部活跃版本（升序，仅供版本选择/迁移裁决）。</summary>
    public IReadOnlyList<IDurableTaskDefinition> ActiveVersionsOf(string kind)
    {
        lock (_gate)
        {
            return _entries
                .Where(pair => pair.Key.Kind == kind && !pair.Value.Sealed)
                .OrderBy(pair => pair.Key.Version)
                .Select(pair => pair.Value.Definition)
                .ToArray();
        }
    }

    /// <summary>注册表当前条目快照（管理视图用）。</summary>
    public IReadOnlyList<(string Kind, int Version, bool Sealed, int RunningStages)> Snapshot()
    {
        lock (_gate)
        {
            return _entries
                .Select(pair => (pair.Key.Kind, pair.Key.Version, pair.Value.Sealed, pair.Value.RunningStages))
                .ToArray();
        }
    }

    private void EndStage(RegistrationEntry entry)
    {
        lock (_gate)
        {
            entry.RunningStages--;
            if (entry.Sealed && entry.RunningStages == 0)
            {
                entry.Drained.TrySetResult();
            }
        }
    }

    private void Remove(RegistrationEntry entry)
    {
        lock (_gate)
        {
            _entries.Remove((entry.Definition.Kind, entry.Definition.Version));
        }
    }

    internal sealed class RegistrationEntry(IDurableTaskDefinition definition)
    {
        public IDurableTaskDefinition Definition { get; } = definition;
        public bool Sealed { get; set; }
        public int RunningStages { get; set; }
        public TaskCompletionSource Drained { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>一次阶段执行的槽位租约；dispose 时归还。</summary>
    public sealed class StageLease : IDisposable
    {
        private DurableTaskRegistryService? _owner;
        private readonly RegistrationEntry _entry;

        internal StageLease(DurableTaskRegistryService owner, RegistrationEntry entry)
        {
            _owner = owner;
            _entry = entry;
            Definition = entry.Definition;
        }

        /// <summary>本槽位对应的定义。</summary>
        public IDurableTaskDefinition Definition { get; }

        /// <inheritdoc />
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndStage(_entry);
    }

    private sealed class Registration(
        DurableTaskRegistryService owner,
        RegistrationEntry entry) : IDurableTaskRegistration
    {
        private Task? _drain;

        public string Kind => entry.Definition.Kind;
        public int Version => entry.Definition.Version;
        public bool IsSealed => entry.Sealed;

        public async ValueTask DisposeAsync()
        {
            Task drain;
            lock (owner._gate)
            {
                if (_drain is null)
                {
                    entry.Sealed = true;
                    _drain = entry.RunningStages == 0
                        ? Task.CompletedTask
                        : entry.Drained.Task;
                }

                drain = _drain;
            }

            await drain.ConfigureAwait(false);
            owner.Remove(entry);
        }
    }
}
