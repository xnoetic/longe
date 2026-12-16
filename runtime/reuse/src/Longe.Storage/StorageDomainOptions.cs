using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Longe.Storage;

/// <summary>domain 的记录布局与权威性声明。</summary>
public enum StorageDomainKind
{
    /// <summary>单一 whole-unit 值（默认）：介质记录是 authoritative 单值。</summary>
    SingleValue = 0,

    /// <summary>authoritative per-record 集：介质上每条记录都是权威数据，不可丢弃。</summary>
    AuthoritativeRecords = 1,

    /// <summary>disposable derived per-record 数据：记录可隔离丢弃、可从权威来源重建。</summary>
    DisposableRecords = 2,
}

/// <summary>domain 记录无法通过当前 schema 校验时的处置策略。</summary>
public enum InvalidRecordPolicy
{
    /// <summary>默认：任何 schema 失败使整个 read/open 失败（authoritative 数据的唯一合法策略）。</summary>
    FailLoud = 0,

    /// <summary>
    /// 仅限 <see cref="StorageDomainKind.DisposableRecords"/>：把 exact record 原子移入
    /// backend 的随机 quarantine namespace 后按 missing 跳过；quarantine 失败整体失败。
    /// </summary>
    QuarantineAndSkip = 1,
}

/// <summary>versioned domain form 的声明：构造时一次性验证并冻结的 get-only 权威状态。</summary>
/// <typeparam name="T">payload CLR 类型。</typeparam>
/// <remarks>
/// <para>
/// current version 隐式 accepted；compatible versions 声明 current schema 仍能读取的旧
/// version，必须唯一、非负且小于 current。declared 旧 version 用 current codec 读取，
/// 下一次正常写入 stamp current。未声明的 version 一律
/// <see cref="StorageErrorCodes.FormatMismatch"/>，永不 migrate 或 relabel。
/// </para>
/// <para>
/// accepted-version 状态是构造时归一化的不可变快照：调用方在构造后继续改动传入的集合、
/// 或经通用接口改写返回的集合，都无法改变或 desynchronize 这份 authority；副本
/// （record clone）共享同一份已冻结快照，不会重新归一化。
/// </para>
/// </remarks>
public sealed record StorageDomainOptions<T> where T : class
{
    /// <summary>声明一个 versioned domain form。</summary>
    /// <param name="backend">承载记录的 named backend。</param>
    /// <param name="codec">payload 的 current codec。</param>
    /// <param name="version">current schema 版本（隐式 accepted，非负）。</param>
    /// <param name="compatibleVersions">
    /// current schema 仍能读取的旧 version 集；缺省为空。元素必须唯一、非负且小于
    /// <paramref name="version"/>，在构造时防御性拷贝并升序去重。
    /// </param>
    /// <param name="invalidRecordPolicy">schema 失败时的处置策略。</param>
    /// <param name="kind">domain 的记录布局与权威性声明。</param>
    /// <param name="validateDecoded">
    /// codec 解码成功后的语义校验钩子：在 domain decode 边界内执行，抛出的异常会被归类为
    /// DECODE_FAILURE（可参与 quarantine），而不是逃出 containment。校验不得执行 I/O 或
    /// 安全检查——I/O、owner/ACL/symlink、identity/lease/conflict 与 format-version 失败
    /// 永远不经过此缝，必须保持 fail loud。
    /// </param>
    public StorageDomainOptions(
        string backend,
        JsonTypeInfo<T> codec,
        int version,
        IEnumerable<int>? compatibleVersions = null,
        InvalidRecordPolicy invalidRecordPolicy = InvalidRecordPolicy.FailLoud,
        StorageDomainKind kind = StorageDomainKind.SingleValue,
        Action<T>? validateDecoded = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backend);
        ArgumentNullException.ThrowIfNull(codec);
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentException($"storage domain kind is not a defined value: {kind}", nameof(kind));
        }

        if (!Enum.IsDefined(invalidRecordPolicy))
        {
            throw new ArgumentException(
                $"invalid-record policy is not a defined value: {invalidRecordPolicy}",
                nameof(invalidRecordPolicy));
        }

        Backend = backend;
        Codec = codec;
        Version = NormalizeVersion(version);
        var compatibleSet = NormalizeCompatible(version, compatibleVersions);
        CompatibleSet = compatibleSet;
        // CompatibleSet 全部小于 version 且升序，追加 current 后仍是升序去重的 accepted 集。
        AcceptedVersions = compatibleSet.Add(version);
        InvalidRecordPolicy = invalidRecordPolicy;
        Kind = kind;
        ValidateDecoded = validateDecoded;
    }

    private readonly Func<T, JsonElement>? _serialize;
    private readonly Func<JsonElement, T?>? _deserialize;

    /// <summary>为需要独立读写配置的 codec 指定成对操作；提交、镜像与通知顺序不变。</summary>
    public StorageDomainOptions(string backend, JsonTypeInfo<T> codec, int version,
        Func<T, JsonElement> serialize, Func<JsonElement, T?> deserialize,
        IEnumerable<int>? compatibleVersions = null,
        InvalidRecordPolicy invalidRecordPolicy = InvalidRecordPolicy.FailLoud,
        StorageDomainKind kind = StorageDomainKind.SingleValue,
        Action<T>? validateDecoded = null)
        : this(backend, codec, version, compatibleVersions, invalidRecordPolicy, kind, validateDecoded)
    {
        _serialize = serialize ?? throw new ArgumentNullException(nameof(serialize));
        _deserialize = deserialize ?? throw new ArgumentNullException(nameof(deserialize));
    }

    internal JsonElement Serialize(T value) => _serialize is null
        ? JsonSerializer.SerializeToElement(value, Codec) : _serialize(value);

    internal T? Deserialize(JsonElement value) => _deserialize is null
        ? value.Deserialize(Codec) : _deserialize(value);

    /// <summary>Gets 目标 named backend 名。</summary>
    public string Backend { get; }

    /// <summary>Gets payload 的 current codec。</summary>
    public JsonTypeInfo<T> Codec { get; }

    /// <summary>Gets current schema 版本；写入始终 stamp 该值。</summary>
    public int Version { get; }

    /// <summary>
    /// Gets 归一化后的 compatible version 集：升序去重，且保证全部非负并小于
    /// <see cref="Version"/>。current version 不在其中，由 <see cref="IsVersionAccepted"/>
    /// 隐式接受。返回的集合不可变，副本共享同一份冻结快照。
    /// </summary>
    public IReadOnlyList<int> CompatibleSet { get; }

    /// <summary>Gets current 加 compatible 的完整 accepted 集（升序去重，不可变）。</summary>
    public IReadOnlyList<int> AcceptedVersions { get; }

    /// <summary>Gets 记录无法通过当前 schema 校验时的处置策略。</summary>
    public InvalidRecordPolicy InvalidRecordPolicy { get; }

    /// <summary>Gets domain 的记录布局与权威性声明。</summary>
    public StorageDomainKind Kind { get; }

    /// <summary>
    /// Gets decode 边界内的语义校验钩子（可空）。它不是 registration authority 的一部分：
    /// 同 domain 的重复声明只比较 type/backend/current/compatible 集/policy/kind。
    /// </summary>
    public Action<T>? ValidateDecoded { get; }

    /// <summary>介质上该 stamped version 是否可被 current schema 读取。</summary>
    public bool IsVersionAccepted(int version)
        => version == Version || CompatibleSet.Contains(version);

    private static int NormalizeVersion(int version)
    {
        if (version < 0)
        {
            throw new ArgumentException($"domain version must be a non-negative integer, got {version}");
        }

        return version;
    }

    private static ImmutableArray<int> NormalizeCompatible(int version, IEnumerable<int>? compatible)
    {
        if (compatible is null)
        {
            return [];
        }

        // 防御性拷贝：只枚举一次调用方集合，归一化结果与调用方后续变化无关。
        var normalized = new SortedSet<int>();
        foreach (var candidate in compatible)
        {
            if (candidate < 0 || candidate >= version)
            {
                throw new ArgumentException(
                    $"compatible versions must be non-negative integers below the current version {version}, got {candidate}");
            }

            if (!normalized.Add(candidate))
            {
                throw new ArgumentException($"compatible versions must be unique, got duplicate {candidate}");
            }
        }

        return [.. normalized];
    }
}
