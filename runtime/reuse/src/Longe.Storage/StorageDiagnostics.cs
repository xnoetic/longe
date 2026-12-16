namespace Longe.Storage;

/// <summary>
/// 一次已成功的 invalid-record quarantine 诊断：只记录定位信息与 cause chain，
/// 不携带任何 payload 内容（记录可能是敏感数据）。
/// </summary>
public sealed record StorageQuarantineDiagnostic(
    string Backend,
    string Medium,
    string Domain,
    string Key,
    string RecordKey,
    int StoredVersion,
    string QuarantineLocator,
    Exception Cause);

/// <summary>invalid-record quarantine 诊断订阅面：best-effort 遥测，listener 失败不回收已成立的 salvage。</summary>
public interface IStorageQuarantineDiagnostics
{
    /// <summary>订阅后续 quarantine 诊断；返回提前摘除的手段。</summary>
    IDisposable Subscribe(Action<StorageQuarantineDiagnostic> listener);
}
