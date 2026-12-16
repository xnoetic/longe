using System.Text.Json;
using Longe.DurableTasks;

namespace Longe.Novel.Production.Tests;

/// <summary>
/// 极简 durable 运行时（测试用）：按定义返回的 <see cref="DurableTaskStepResult"/> 提交检查点，
/// 先写者胜 memo，并把“进程死亡”表示为在某个提交点前抛 <see cref="SimulatedCrashException"/>
/// ——已提交的检查点/已写的 memo 保留，未提交的运行态全部丢失，与真实运行时语义一致。
/// </summary>
public sealed class DurableTaskHarness
{
    private readonly IDurableTaskDefinition _definition;
    private int _commitIndex;

    public DurableTaskHarness(IDurableTaskDefinition definition, string taskId = "task-1")
    {
        _definition = definition;
        Record = new DurableTaskRecord
        {
            Id = taskId,
            Kind = definition.Kind,
            RecordVersion = 1,
            DefinitionVersion = definition.Version,
            Revision = 1,
            Etag = "e1",
            Input = default,
            State = DurableTaskStateKind.Pending,
            Checkpoint = new DurableTaskCheckpoint("init"),
            Authority = new DurableTaskAuthority("/tmp", "test", "test"),
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        };
    }

    /// <summary>当前记录（检查点/memo/终态）。</summary>
    public DurableTaskRecord Record { get; private set; }

    /// <summary>实际跑过的阶段顺序（诊断）。</summary>
    public List<string> Phases { get; } = [];

    /// <summary>在第 N 次提交（1 基）之前崩溃；null = 不注入。</summary>
    public int? CrashBeforeCommitIndex { get; set; }

    /// <summary>
    /// 从持久记录恢复（模拟进程重启后调度器加载同一任务记录）：检查点/memo/修订/终态原样保留。
    /// </summary>
    /// <param name="record">持久记录。</param>
    public DurableTaskHarness Restore(DurableTaskRecord record)
    {
        Record = record;
        return this;
    }

    /// <summary>在指定阶段的第 N 次提交（1 基）前崩溃（用于“memo 已写、推进未提交”窗口）。</summary>
    public (string Phase, int Ordinal)? CrashBeforeCommitAtPhase { get; set; }

    private readonly Dictionary<string, int> _phaseCommits = new(StringComparer.Ordinal);

    /// <summary>以输入初始化检查点。</summary>
    public DurableTaskHarness WithInput(JsonElement input)
    {
        Record = Record with { Input = input, Checkpoint = _definition.Initial(input) };
        return this;
    }

    /// <summary>从当前持久记录继续执行到终态或崩溃。</summary>
    public async Task<DurableTaskStepResult?> RunAsync(CancellationToken cancellation = default)
    {
        for (var guard = 0; guard < 128; guard++)
        {
            if (Record.State is DurableTaskStateKind.Terminal)
            {
                return new DurableTaskStepResult.Done(Record.Outcome ?? DurableTaskOutcome.Completed);
            }

            Phases.Add(Record.Checkpoint.Phase);
            var context = new HarnessContext(this, cancellation);
            var step = await _definition.RunAsync(Record, context);
            await context.CommitAsync(step, cancellation);
            if (step is DurableTaskStepResult.Done)
            {
                return step;
            }
        }

        throw new InvalidOperationException("durable harness exceeded step budget");
    }

    private sealed class HarnessContext(DurableTaskHarness harness, CancellationToken cancellation)
        : IDurableTaskContext
    {
        public string TaskId => harness.Record.Id;

        public long Generation => 1;

        public CancellationToken CancellationToken => cancellation;

        public ValueTask CommitAsync(DurableTaskStepResult next, CancellationToken ct = default)
        {
            harness._commitIndex++;
            var phase = harness.Record.Checkpoint.Phase;
            harness._phaseCommits[phase] = harness._phaseCommits.GetValueOrDefault(phase) + 1;
            if (harness.CrashBeforeCommitAtPhase is { } at &&
                at.Phase == phase && at.Ordinal == harness._phaseCommits[phase])
            {
                harness.CrashBeforeCommitAtPhase = null;
                throw new SimulatedCrashException(
                    $"crash before commit #{harness._phaseCommits[phase]} at {phase}");
            }

            if (harness.CrashBeforeCommitIndex == harness._commitIndex)
            {
                harness.CrashBeforeCommitIndex = null;
                throw new SimulatedCrashException(
                    $"crash before commit #{harness._commitIndex} at {harness.Record.Checkpoint.Phase}");
            }

            var record = harness.Record;
            switch (next)
            {
                case DurableTaskStepResult.Advance advance:
                    harness.Record = record with
                    {
                        Revision = record.Revision + 1,
                        State = DurableTaskStateKind.Running,
                        Checkpoint = new DurableTaskCheckpoint(
                            advance.Checkpoint.Phase, advance.Checkpoint.Body?.Clone()),
                        UpdatedAt = DateTimeOffset.UnixEpoch,
                    };
                    break;
                case DurableTaskStepResult.Done done:
                    harness.Record = record with
                    {
                        Revision = record.Revision + 1,
                        State = DurableTaskStateKind.Terminal,
                        Outcome = done.Outcome,
                        Output = done.Output?.Clone(),
                        UpdatedAt = DateTimeOffset.UnixEpoch,
                    };
                    break;
                case DurableTaskStepResult.Completing completing:
                    harness.Record = record with
                    {
                        Revision = record.Revision + 1,
                        State = DurableTaskStateKind.Completing,
                        Outcome = completing.Outcome,
                        Output = completing.Output?.Clone(),
                        UpdatedAt = DateTimeOffset.UnixEpoch,
                    };
                    break;
                case DurableTaskStepResult.Waiting:
                    throw new NotSupportedException("novel batch definition never waits");
                default:
                    throw new NotSupportedException($"unsupported step result {next.GetType().Name}");
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask SleepUntilAsync(DateTimeOffset utcDateTime, CancellationToken ct = default)
            => throw new NotSupportedException("novel batch definition never sleeps");

        public ValueTask<JsonElement> MemoAsync(
            string key, JsonElement candidateValue, CancellationToken ct = default)
        {
            var memos = harness.Record.Memos is null
                ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(harness.Record.Memos, StringComparer.Ordinal);
            if (memos.TryGetValue(key, out var existing))
            {
                return ValueTask.FromResult(existing.Clone());
            }

            var detached = candidateValue.Clone();
            memos[key] = detached;
            harness.Record = harness.Record with
            {
                Revision = harness.Record.Revision + 1,
                Memos = memos,
            };
            return ValueTask.FromResult(detached.Clone());
        }
    }
}

/// <summary>模拟进程死亡（不是业务异常）。</summary>
public sealed class SimulatedCrashException(string message) : Exception(message);

/// <summary>
/// 内存 durable 任务门面（服务层 Start/Resume/Pause 测试用）：
/// requestId 幂等、IsPrimary 可配、记录 Create/Abort 调用。
/// </summary>
public sealed class RecordingDurableTasks : IDurableTasks
{
    private readonly Dictionary<string, DurableTaskRecord> _records = new(StringComparer.Ordinal);

    /// <summary>创建的输入参数。</summary>
    public List<DurableTaskCreateOptions> Creates { get; } = [];

    /// <summary>收到的 abort。</summary>
    public List<(string Id, string? Reason)> Aborts { get; } = [];

    /// <summary>是否主调度。</summary>
    public bool IsPrimary { get; set; } = true;

    /// <summary>下一次 CreateAsync 直接失败（模拟 claim/state/active 已落但 durable 创建失败或进程退出）。</summary>
    public bool FailNextCreate { get; set; }

    bool IDurableTasks.IsPrimary => IsPrimary;

    /// <inheritdoc />
    public ValueTask<DurableTaskRecord> CreateAsync(
        DurableTaskCreateOptions options, CancellationToken cancellation = default)
    {
        if (FailNextCreate)
        {
            FailNextCreate = false;
            throw new IOException("injected durable create failure");
        }

        Creates.Add(options);
        var id = options.TaskId ?? $"task-{_records.Count + 1}";
        if (!_records.TryGetValue(id, out var record))
        {
            record = new DurableTaskRecord
            {
                Id = id,
                Kind = options.Kind,
                RecordVersion = 1,
                DefinitionVersion = 1,
                Revision = 1,
                Etag = "e1",
                Owner = options.Owner,
                Input = options.Input.Clone(),
                State = DurableTaskStateKind.Pending,
                Checkpoint = new DurableTaskCheckpoint("init"),
                Authority = new DurableTaskAuthority("/tmp", "test", "test"),
                CreatedAt = DateTimeOffset.UnixEpoch,
                UpdatedAt = DateTimeOffset.UnixEpoch,
                RequestId = options.RequestId,
            };
            _records[id] = record;
        }

        return ValueTask.FromResult(record);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 对齐 <see cref="IDurableTasks.AbortAsync"/> 契约：先照常记录本次 abort（调用方确实发出过），
    /// 任务记录不存在（从未创建，或已过留存窗口被回收）时以 <see cref="KeyNotFoundException"/> 失败，
    /// 与真实实现一样表现为出错的 <see cref="ValueTask"/>，而不是静默成功。
    /// </remarks>
    public ValueTask AbortAsync(string id, string? reason = null, CancellationToken cancellation = default)
    {
        Aborts.Add((id, reason));
        return _records.ContainsKey(id)
            ? ValueTask.CompletedTask
            : ValueTask.FromException(new KeyNotFoundException($"durable task '{id}' does not exist"));
    }

    /// <inheritdoc />
    public ValueTask<DurableTaskRecord?> GetAsync(string id, CancellationToken cancellation = default)
        => ValueTask.FromResult(_records.TryGetValue(id, out var record) ? record : null);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<DurableTaskRecord>> ListAsync(
        DurableTaskFilter filter, CancellationToken cancellation = default)
        => ValueTask.FromResult<IReadOnlyList<DurableTaskRecord>>([.. _records.Values]);

    /// <inheritdoc />
    public ValueTask<DurableTaskRecord> WaitAsync(
        string id, TimeSpan timeout, CancellationToken cancellation = default)
        => _records.TryGetValue(id, out var record)
            ? ValueTask.FromResult(record)
            : throw new KeyNotFoundException(id);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<DurableTaskOutcomeView>> OutcomesAsync(
        DurableTaskFilter filter, CancellationToken cancellation = default)
        => ValueTask.FromResult<IReadOnlyList<DurableTaskOutcomeView>>([]);
}

/// <summary>记录登记/撤销次数的 durable 定义注册表（插件生命周期测试用）。</summary>
public sealed class RecordingTaskRegistry : IDurableTaskRegistry
{
    private readonly List<string> _registered = [];

    /// <summary>成功登记次数。</summary>
    public int RegisterCount { get; private set; }

    /// <summary>已撤销次数。</summary>
    public int UnregisterCount { get; private set; }

    /// <summary>当前已登记的 kind/version。</summary>
    public IReadOnlyList<string> Registered => _registered;

    /// <inheritdoc />
    public ValueTask<IDurableTaskRegistration> RegisterAsync(
        Cordis.Context owner, IDurableTaskDefinition definition, CancellationToken cancellation = default)
    {
        RegisterCount++;
        var key = $"{definition.Kind}@{definition.Version}";
        _registered.Add(key);
        return ValueTask.FromResult<IDurableTaskRegistration>(new Registration(this, key, definition));
    }

    private sealed class Registration(RecordingTaskRegistry registry, string key, IDurableTaskDefinition definition)
        : IDurableTaskRegistration
    {
        public string Kind => definition.Kind;

        public int Version => definition.Version;

        public bool IsSealed { get; private set; }

        public ValueTask DisposeAsync()
        {
            if (IsSealed)
            {
                return ValueTask.CompletedTask;
            }

            IsSealed = true;
            registry.UnregisterCount++;
            registry._registered.Remove(key);
            return ValueTask.CompletedTask;
        }
    }
}
