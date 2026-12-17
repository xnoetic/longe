namespace Longe.Core;

/// <summary>
/// 包准入失败分类码（SCREAMING_SNAKE 稳定常量），plugin-package-v1 与未来 Wasm package-v1（#199）共享。
/// 与 Wasm package-v1 的分类词汇对照：strict schema（未知/缺字段拒绝）、frozen digest（内容冻结与摘要复核）、
/// durable identity（反向域名包 id、SemVer 版本、catalog name 前缀）、exact generation（ABI 契约版本落在声明范围内）。
/// 一切失败 fail closed：准入失败即不发布任何东西。
/// </summary>
public static class PackageAdmissionCodes
{
    /// <summary>清单 JSON 非法：未知字段、缺必需字段或结构错误（strict schema 违规）。</summary>
    public const string ManifestInvalid = "MANIFEST_INVALID";

    /// <summary>packageId 违反反向域名规则（≥2 段、全小写、段内 [a-z0-9] 与内部 '-'）——durable identity 违规。</summary>
    public const string InvalidPackageId = "INVALID_PACKAGE_ID";

    /// <summary>version 不是合法 SemVer 2.0——durable identity 违规。</summary>
    public const string InvalidVersion = "INVALID_VERSION";

    /// <summary>catalog 项 name 前缀或字符集违规（必须以 packageId + "." 前缀，字符集受限）——durable identity 违规。</summary>
    public const string InvalidPluginName = "INVALID_PLUGIN_NAME";

    /// <summary>外部 name 遮蔽了同名内建行——durable identity 冲突。</summary>
    public const string NameShadowsBuiltin = "NAME_SHADOWS_BUILTIN";

    /// <summary>同名 catalog 项被不同 packageId 的既有外部条目占用——durable identity 冲突。</summary>
    public const string PackageNameConflict = "PACKAGE_NAME_CONFLICT";

    /// <summary>replaces 目标非法：为空或不是已存在的内建行 id——exact generation / 组合完整性违规。</summary>
    public const string ReplacesInvalid = "REPLACES_INVALID";

    /// <summary>清单声明的 digest 与冻结内容实际计算值不符——frozen digest 违规。</summary>
    public const string DigestMismatch = "DIGEST_MISMATCH";

    /// <summary>宿主契约版本不落在清单声明的 ABI 范围内——exact generation 违规。</summary>
    public const string AbiOutOfRange = "ABI_OUT_OF_RANGE";

    /// <summary>清单声明的 entry 相对路径在冻结内容中不存在或不是普通文件。</summary>
    public const string EntryMissing = "ENTRY_MISSING";

    /// <summary>kind 不是本里程碑唯一合法值 <c>assembly</c>。</summary>
    public const string KindUnsupported = "KIND_UNSUPPORTED";

    /// <summary>安装记录（lock）与磁盘内容不一致——frozen digest / durable identity 违规。</summary>
    public const string LockInconsistent = "LOCK_INCONSISTENT";

    /// <summary>内容树校验失败：超限、含链接、非法路径等（LocalContentSnapshot 拒绝）——frozen digest 前置违规。</summary>
    public const string ContentInvalid = "CONTENT_INVALID";

    /// <summary>在 hmr 组合行未启用的 profile 上尝试热装——被稳定拒绝，绝不静默降级。</summary>
    public const string HotInstallDisabled = "HOT_INSTALL_DISABLED";

    /// <summary>
    /// 目标 profile 目录缺少 <c>profile.yaml</c> 装配文件——安装/移除无处记录 lock，fail closed。
    /// 诊断指名 profile 目录与模板位置，引导用户先创建 profile 装配再安装。
    /// </summary>
    public const string ProfileMissing = "PROFILE_MISSING";

    /// <summary>
    /// 请求移除的包在安装锁里没有条目（#905/G7）：目标从未装过、或是
    /// <c>bundles/optional.json</c>/<c>bundles/&lt;name&gt;.yaml</c> 随附 bundle
    /// （不由安装锁持有，不可经 plugin remove 移除）。与
    /// <see cref="LockInconsistent"/> 分开：后者意味着「装过但登记损坏」，
    /// 误导用户去修 lock；NOT_INSTALLED 说明是「不可移除/不存在」的目标语义。
    /// </summary>
    public const string NotInstalled = "NOT_INSTALLED";
}

/// <summary>
/// 包准入失败的唯一异常载体（fail closed）。携带稳定分类码、可选 packageId 与可读诊断，
/// 供 plugin-package-v1 与 Wasm package-v1 共用。
/// </summary>
public sealed class PackageAdmissionException : Exception
{
    /// <summary>用分类码、可选 packageId 与诊断构造异常。</summary>
    /// <param name="code">来自 <see cref="PackageAdmissionCodes"/> 的稳定分类码。</param>
    /// <param name="detail">可读诊断（英文标识符、可含中文说明）。</param>
    /// <param name="packageId">相关包 id，未知时为 <c>null</c>。</param>
    /// <param name="innerException">底层异常，无则为 <c>null</c>。</param>
    public PackageAdmissionException(string code, string detail, string? packageId = null, Exception? innerException = null)
        : base(FormatMessage(code, detail, packageId), innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(detail);
        Code = code;
        Detail = detail;
        PackageId = packageId;
    }

    /// <summary>ABI 拒绝时携带的清单声明范围（<see cref="PackageAdmissionCodes.AbiOutOfRange"/>）。</summary>
    public IReadOnlyDictionary<string, string>? UnsatisfiedPeers { get; init; }

    /// <summary>ABI 拒绝时携带的包版本。</summary>
    public string? PackageVersion { get; init; }

    /// <summary>稳定分类码。</summary>
    public string Code { get; }

    /// <summary>相关包 id，未知时为 <c>null</c>。</summary>
    public string? PackageId { get; }

    /// <summary>可读诊断。</summary>
    public string Detail { get; }

    private static string FormatMessage(string code, string detail, string? packageId)
        => packageId is null
            ? $"[{code}] {detail}"
            : $"[{code}] ({packageId}) {detail}";
}
