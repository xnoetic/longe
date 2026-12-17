using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Core;

namespace Longe.Session.Projection;

/// <summary>单个投影最后接受的序号、状态版本、当前登记与停止标记。缓存行只证明前缀，不能证明停止。</summary>
public sealed record ProjectionStateMeta(SessionSeqCursor Seq, int StateVersion, bool Registered, bool Error);

/// <summary>一次读取的投影视图。各键可独立停在已接受的前缀。</summary>
public sealed class ProjectionSnapshot
{
    /// <summary>从旧提供者返回的视图构造快照，未提供单键诊断。</summary>
    public ProjectionSnapshot(SessionSeqCursor asOfSeq, IReadOnlyDictionary<string, JsonElement> values)
        : this(asOfSeq, values, new Dictionary<string, ProjectionStateMeta>(), null) { }

    private readonly IReadOnlyDictionary<string, Exception>? _keyErrors;

    internal ProjectionSnapshot(
        SessionSeqCursor asOfSeq,
        IReadOnlyDictionary<string, JsonElement> values,
        IReadOnlyDictionary<string, ProjectionStateMeta> meta,
        Exception? error,
        IReadOnlyDictionary<string, Exception>? keyErrors = null)
    {
        AsOfSeq = asOfSeq;
        Values = values ?? throw new ArgumentNullException(nameof(values));
        Meta = meta;
        _keyErrors = keyErrors;
        Error = error ?? keyErrors?.Values.FirstOrDefault();
    }

    /// <summary>扫描到的日志水位（空日志为 -1）。已停止单元的值仅反映到其自身的 Seq。</summary>
    public SessionSeqCursor AsOfSeq { get; }

    /// <summary>客户端可见的当前值。停止的单元保留最后接受的前缀视图。</summary>
    public IReadOnlyDictionary<string, JsonElement> Values { get; }

    /// <summary>宿主诊断。全量读取含 host-only 单元，按键读取只含选中的可见键。</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, ProjectionStateMeta> Meta { get; }

    /// <summary>首个停止的可见单元抛出的异常，仅供同进程调用方使用。</summary>
    [JsonIgnore]
    public Exception? Error { get; }

    /// <summary>必须取得完整可见视图时，重新抛出首个失败。宿主私有状态通过 StateOf 严格读取。</summary>
    public void ThrowIfIncomplete()
    {
        if (Error is not null) ExceptionDispatchInfo.Throw(Error);
    }

    internal ProjectionSnapshot Select(IReadOnlyCollection<string> keys)
    {
        var values = Values.Where(pair => keys.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var meta = Meta.Where(pair => values.ContainsKey(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Dictionary<string, Exception>? selectedErrors = null;
        if (_keyErrors is not null)
        {
            foreach (var key in values.Keys)
            {
                if (_keyErrors.TryGetValue(key, out var keyError))
                {
                    selectedErrors ??= new Dictionary<string, Exception>(StringComparer.Ordinal);
                    selectedErrors[key] = keyError;
                }
            }
        }

        var error = selectedErrors is { Count: > 0 }
            ? selectedErrors.Values.First()
            : _keyErrors is null && meta.Values.Any(value => value.Error) ? Error : null;
        return new ProjectionSnapshot(AsOfSeq, values, meta, error, selectedErrors);
    }
}
