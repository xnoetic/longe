namespace Longe.Storage;

/// <summary>
/// 一条 typed domain record 的完整视图：解码值 + 后端 Etag + 介质 schema version。
/// 它是乐观并发（CAS）调用方构造下一次 <see cref="StorageExpectation"/> 的权威基础——
/// 配合记录自带的单调递增逻辑版本，避免内容散列相同造成的 ABA 误认领。
/// </summary>
/// <typeparam name="T">domain 声明的记录类型。</typeparam>
public sealed record TypedStorageRecord<T>
    where T : class
{
    /// <summary>创建 typed 记录视图。</summary>
    /// <param name="recordKey">domain 内的 record key（不含 <c>domain:{name}/</c> 前缀）。</param>
    /// <param name="value">经 domain codec 解码并通过 decoded invariant 校验的记录值。</param>
    /// <param name="etag">后端为当前存储内容分配的并发校验标识。</param>
    /// <param name="version">介质上记录的 schema 版本。</param>
    public TypedStorageRecord(string recordKey, T value, string etag, int version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordKey);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(etag);
        RecordKey = recordKey;
        Value = value;
        Etag = etag;
        Version = version;
    }

    /// <summary>domain 内的 record key。</summary>
    public string RecordKey { get; }

    /// <summary>解码后的记录值。</summary>
    public T Value { get; }

    /// <summary>后端分配的并发校验标识；每次提交后由后端重发。</summary>
    public string Etag { get; }

    /// <summary>介质上记录的 schema 版本。</summary>
    public int Version { get; }
}

/// <summary>
/// <see cref="StorageDomain{T}.ReadDecodedRecordAsync"/> 的结果：typed 视图 + 解码时的 payload 原文。
/// 下一次读取只在读到的原文、etag、version 全部相同时复用 <see cref="Record"/>。
/// </summary>
/// <typeparam name="T">domain 声明的记录类型。</typeparam>
/// <param name="Record">typed 记录视图。</param>
/// <param name="Payload">解码所用的 payload 原文（<see cref="System.Text.Json.JsonElement.GetRawText"/>）。</param>
public sealed record DecodedStorageRecord<T>(TypedStorageRecord<T> Record, string Payload)
    where T : class;
