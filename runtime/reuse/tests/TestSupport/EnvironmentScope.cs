namespace Longe.TestSupport;

/// <summary>
/// 进程级环境变量的快照/恢复夹具（#1083）。环境变量是进程全局状态：测试类在构造时改、
/// 在 Dispose 时清，只靠 xunit collection 的 <c>DisableParallelization</c> 串行——新测试类
/// 漏挂 <c>[Collection]</c> 就会并行互踩。本夹具把这个陷阱变成确定性失败：
/// <list type="bullet">
/// <item>首次 <see cref="Set"/> 某变量时快照原值，<see cref="Dispose"/> 时逐个恢复原值（而不是一律清空）。</item>
/// <item>同一变量同一时刻只能被一个存活的 scope 持有；另一个 scope 试图改写时立即抛
/// <see cref="InvalidOperationException"/>，指出漏挂的 collection。</item>
/// <item><see cref="AssertOwned"/> 与 <see cref="Dispose"/> 断言当前值仍是本夹具写入的值，
/// 发现被外部改写即失败。</item>
/// </list>
/// 按项目以 <c>&lt;UseEnvironmentScope&gt;true&lt;/UseEnvironmentScope&gt;</c> opt-in。
/// </summary>
internal sealed class EnvironmentScope : IDisposable
{
    // 进程级持有表：环境变量本身就是进程级状态，持有关系必须与它同寿命。
    private static readonly Dictionary<string, EnvironmentScope> Holders = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    private readonly Dictionary<string, string?> _originals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _expected = new(StringComparer.Ordinal);
    private readonly string _owner;
    private bool _disposed;

    /// <summary>创建一个空 scope；<paramref name="owner"/> 只用于冲突诊断信息。</summary>
    public EnvironmentScope(string owner)
    {
        _owner = owner;
    }

    /// <summary>创建 scope 并一次性写入 <paramref name="values"/>（null 表示删除该变量）。</summary>
    public EnvironmentScope(string owner, IEnumerable<KeyValuePair<string, string?>> values)
        : this(owner)
    {
        foreach (var (name, value) in values)
        {
            Set(name, value);
        }
    }

    /// <summary>
    /// 写入（或以 null 删除）环境变量；首次触碰时快照原值。另一个存活 scope 已持有该变量时失败。
    /// </summary>
    public EnvironmentScope Set(string name, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (Gate)
        {
            if (Holders.TryGetValue(name, out var holder) && !ReferenceEquals(holder, this))
            {
                throw new InvalidOperationException(
                    $"环境变量 {name} 正被另一个 EnvironmentScope（{holder._owner}）持有，{_owner} 不能并行改写；"
                    + "改进程环境的测试类必须挂同一个 DisableParallelization 的 [Collection]。");
            }

            if (!_originals.ContainsKey(name))
            {
                _originals[name] = Environment.GetEnvironmentVariable(name);
                Holders[name] = this;
            }

            Environment.SetEnvironmentVariable(name, value);
            _expected[name] = value;
        }

        return this;
    }

    /// <summary>断言本 scope 写入的每个变量当前仍是写入值（未被并行测试改写）。</summary>
    public void AssertOwned()
    {
        lock (Gate)
        {
            var drift = Drift();
            if (drift.Count > 0)
            {
                throw new InvalidOperationException(
                    $"{_owner} 写入的环境变量被外部改写：{string.Join(", ", drift)}；疑似并行测试未串行。");
            }
        }
    }

    /// <summary>恢复所有被触碰变量的原值并释放持有；若期间被外部改写，恢复后再失败。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        List<string> drift;
        lock (Gate)
        {
            drift = Drift();
            foreach (var (name, original) in _originals)
            {
                Environment.SetEnvironmentVariable(name, original);
                if (Holders.TryGetValue(name, out var holder) && ReferenceEquals(holder, this))
                {
                    Holders.Remove(name);
                }
            }
        }

        if (drift.Count > 0)
        {
            throw new InvalidOperationException(
                $"{_owner} 写入的环境变量在测试期间被外部改写：{string.Join(", ", drift)}（已恢复原值）。");
        }
    }

    private List<string> Drift()
        => _expected
            .Where(pair => !string.Equals(Environment.GetEnvironmentVariable(pair.Key), pair.Value, StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .ToList();
}
