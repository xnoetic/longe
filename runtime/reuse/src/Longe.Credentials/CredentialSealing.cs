namespace Longe.Credentials;

/// <summary>受管凭据库在磁盘上的模式，由文件本身决定。</summary>
public enum CredentialStoreMode
{
    /// <summary>明文与密封文件都不存在。</summary>
    Empty,
    /// <summary>只有明文 <c>credentials.json</c>。</summary>
    Plaintext,
    /// <summary>只有密封的 <c>credentials.json.sealed</c>。</summary>
    Sealed,
    /// <summary>两者同时存在：加密或解密被中断，需重新执行同一命令收尾。</summary>
    Pending,
}

/// <summary>受管凭据库的密封状态，只含公开信息。</summary>
/// <param name="Mode">磁盘模式。</param>
/// <param name="SealedAccountId">密封账户；非 Sealed/Pending 或 header 不可读时为 null。</param>
/// <param name="SealedController">密封时的控制钥地址。</param>
/// <param name="Sequence">密封文档序号。</param>
/// <param name="Unlocked">当前 keyring 是否已安装可开封该文档的根钥（不解密，只比对账户与控制钥）。</param>
public sealed record CredentialSealingStatus(
    CredentialStoreMode Mode,
    string? SealedAccountId,
    string? SealedController,
    ulong? Sequence,
    bool Unlocked);

/// <summary>
/// 受管凭据库的可选密封：用账户派生的配置钥在明文与密封之间迁移。迁移在凭据写区间内执行，
/// 任意步骤崩溃后重跑同一命令都会收敛；迁移中断（<see cref="CredentialStoreMode.Pending"/>）期间读写 fail closed。
/// </summary>
public interface ICredentialSealing
{
    /// <summary>读取当前模式与公开 header；不需要根钥。</summary>
    ValueTask<CredentialSealingStatus> GetStatusAsync(CancellationToken cancellation = default);

    /// <summary>用 <paramref name="accountId"/> 已安装的根钥把凭据库迁移为密封；已由同一账户密封时幂等。</summary>
    ValueTask<CredentialSealingStatus> SealAsync(string accountId, CancellationToken cancellation = default);

    /// <summary>开封并迁移回明文；已是明文或为空时幂等。</summary>
    ValueTask<CredentialSealingStatus> UnsealAsync(CancellationToken cancellation = default);
}
