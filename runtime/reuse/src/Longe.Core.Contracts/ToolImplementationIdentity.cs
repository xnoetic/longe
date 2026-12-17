using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>
/// Immutable runtime generation identity for a tool implementation.
/// Expresses package identity, component hash, WIT version, effective limits,
/// and execution environment facts without capturing transient execution grants,
/// secrets, or resource scopes.
/// </summary>
public sealed record ToolImplementationIdentity
{
    /// <summary>Creates a tool implementation identity snapshot.</summary>
    [JsonConstructor]
    public ToolImplementationIdentity(
        string packageId,
        string version,
        string archiveSha256,
        string componentSha256,
        string witVersion,
        string effectiveLimitsHash,
        string configHash,
        string activationCeilingHash,
        string providerIdentity,
        string providerVersion,
        string workerBuildIdentity,
        string wasmtimeVersion,
        string targetTriple,
        string cpuCompatibilityKey,
        string engineConfigHash)
    {
        ArgumentException.ThrowIfNullOrEmpty(packageId);
        ArgumentException.ThrowIfNullOrEmpty(version);
        ArgumentException.ThrowIfNullOrEmpty(archiveSha256);
        ArgumentException.ThrowIfNullOrEmpty(componentSha256);
        ArgumentException.ThrowIfNullOrEmpty(witVersion);
        ArgumentException.ThrowIfNullOrEmpty(effectiveLimitsHash);
        ArgumentException.ThrowIfNullOrEmpty(configHash);
        ArgumentException.ThrowIfNullOrEmpty(activationCeilingHash);
        ArgumentException.ThrowIfNullOrEmpty(providerIdentity);
        ArgumentException.ThrowIfNullOrEmpty(providerVersion);
        ArgumentException.ThrowIfNullOrEmpty(workerBuildIdentity);
        ArgumentException.ThrowIfNullOrEmpty(wasmtimeVersion);
        ArgumentException.ThrowIfNullOrEmpty(targetTriple);
        ArgumentException.ThrowIfNullOrEmpty(cpuCompatibilityKey);
        ArgumentException.ThrowIfNullOrEmpty(engineConfigHash);

        PackageId = packageId;
        Version = version;
        ArchiveSha256 = archiveSha256;
        ComponentSha256 = componentSha256;
        WitVersion = witVersion;
        EffectiveLimitsHash = effectiveLimitsHash;
        ConfigHash = configHash;
        ActivationCeilingHash = activationCeilingHash;
        ProviderIdentity = providerIdentity;
        ProviderVersion = providerVersion;
        WorkerBuildIdentity = workerBuildIdentity;
        WasmtimeVersion = wasmtimeVersion;
        TargetTriple = targetTriple;
        CpuCompatibilityKey = cpuCompatibilityKey;
        EngineConfigHash = engineConfigHash;
    }

    /// <summary>Package identifier (e.g. reverse-DNS name).</summary>
    public string PackageId { get; }

    /// <summary>SemVer package version.</summary>
    public string Version { get; }

    /// <summary>SHA-256 digest of the frozen archive.</summary>
    public string ArchiveSha256 { get; }

    /// <summary>SHA-256 digest of the component binary.</summary>
    public string ComponentSha256 { get; }

    /// <summary>WIT interface version exported by the component.</summary>
    public string WitVersion { get; }

    /// <summary>Hash of the effective execution limits.</summary>
    public string EffectiveLimitsHash { get; }

    /// <summary>Hash of the non-sensitive configuration payload.</summary>
    public string ConfigHash { get; }

    /// <summary>Hash of the activation capability ceiling.</summary>
    public string ActivationCeilingHash { get; }

    /// <summary>Execution provider identifier (e.g. "longe.wasm.runtime.local").</summary>
    public string ProviderIdentity { get; }

    /// <summary>Execution provider version.</summary>
    public string ProviderVersion { get; }

    /// <summary>Worker binary build identity.</summary>
    public string WorkerBuildIdentity { get; }

    /// <summary>Underlying Wasmtime runtime engine version.</summary>
    public string WasmtimeVersion { get; }

    /// <summary>Target platform triple (e.g. x86_64-unknown-linux-gnu).</summary>
    public string TargetTriple { get; }

    /// <summary>CPU architecture compatibility key.</summary>
    public string CpuCompatibilityKey { get; }

    /// <summary>Deterministic hash of the full engine configuration.</summary>
    public string EngineConfigHash { get; }
}

/// <summary>
/// 通用稳定重放身份（#649 F2）：独立于 WASM 专用 <see cref="ToolImplementationIdentity"/>
/// 的第二个可选描述符，供受管 C# 与 MCP 工具绑定可跨进程核验的实现身份。
/// 字段三不变量：<see cref="Kind"/>/<see cref="Provider"/> 标出身份来源域，
/// <see cref="Version"/> 是注册方宣告的实现版本，<see cref="Fingerprint"/> 是该域下
/// 可复算的稳定指纹（method/table/connection 身份 + 非秘密 config），
/// 永不允许进程实例地址、瞬时 scope id 或秘密。任何一侧缺席即不构成可核验身份。
/// </summary>
public sealed record ToolReplayIdentity
{
    /// <summary>构造一个托管工具的稳定重放身份描述符。</summary>
    [JsonConstructor]
    public ToolReplayIdentity(
        string kind,
        string provider,
        string version,
        string fingerprint,
        string? configFingerprint = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        ArgumentException.ThrowIfNullOrEmpty(provider);
        ArgumentException.ThrowIfNullOrEmpty(version);
        ArgumentException.ThrowIfNullOrEmpty(fingerprint);
        Kind = kind;
        Provider = provider;
        Version = version;
        Fingerprint = fingerprint;
        ConfigFingerprint = configFingerprint;
    }

    /// <summary>身份来源域（如 <c>managed</c> / <c>mcp</c>）。</summary>
    public string Kind { get; }

    /// <summary>该域内的 provider 命名空间（程序集名、server namespace）。</summary>
    public string Provider { get; }

    /// <summary>注册方宣告的实现版本。</summary>
    public string Version { get; }

    /// <summary>域内可复算的稳定指纹；同名换实现时必须变。</summary>
    public string Fingerprint { get; }

    /// <summary>可选非秘密配置指纹；参与身份但不暴露秘密。</summary>
    public string? ConfigFingerprint { get; }

    /// <summary>
    /// 用宿主自身的程序集、模块与方法体为内置 C# 工具构造一个跨进程可复算的
    /// 稳定身份：<c>managed</c> kind，provider=<paramref name="function"/> 所在程序集
    /// simple name，version=程序集版本号（<see cref="System.Reflection.AssemblyName.Version"/>，
    /// 不用 informational——后者可能带 build metadata 且重编不变时不可核验），
    /// fingerprint=<c>{assembly}:{assemblyVersion}:{moduleVersionId}:{methodToken}:{toolName}</c>
    /// 的 SHA-256 前 32 hex。<see cref="MethodInfo.MetadataToken"/> 把身份钉在具体
    /// 方法本体上：同名同版本换实现方法、改方法签名/body 后重编（token 或 MVID
    /// 漂移）都使指纹变。module 无 MVID、方法无 token（动态发射）或程序集名不可
    /// 解析时拒绝构造，不编造指纹。
    /// </summary>
    /// <param name="function">承载工具的实现方法（取 <see cref="System.Reflection.MethodInfo"/>，通常指宿主插件的公开/受保护方法）。</param>
    /// <param name="toolName">公开工具名。</param>
    /// <param name="configFingerprint">可选非秘密配置指纹。</param>
    /// <exception cref="ArgumentException">方法无 <see cref="MethodInfo.Module"/>、MVID/token 不可解析或程序集名缺失时抛出。</exception>
    public static ToolReplayIdentity ForManagedTool(
        System.Reflection.MethodInfo function,
        string toolName,
        string? configFingerprint = null)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentException.ThrowIfNullOrEmpty(toolName);
        var module = function.Module;
        var assembly = function.DeclaringType?.Assembly ?? module.Assembly
            ?? throw new ArgumentException(
                "Managed tool method must resolve to a real module and assembly.",
                nameof(function));
        if (module.ModuleVersionId == Guid.Empty)
        {
            throw new ArgumentException(
                "Managed tool module must expose a real ModuleVersionId (dynamic modules are rejected).",
                nameof(function));
        }

        int token;
        try
        {
            token = function.MetadataToken;
        }
        catch (InvalidOperationException failure)
        {
            throw new ArgumentException(
                "Managed tool method must have a resolvable metadata token.",
                nameof(function),
                failure);
        }
        var assemblyName = assembly.GetName();
        if (assemblyName.Name is null)
        {
            throw new ArgumentException(
                "Managed tool assembly must expose a simple name.",
                nameof(function));
        }

        var version = assemblyName.Version?.ToString() ?? "0.0.0";
        var fingerprint = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(
                    $"{assemblyName.Name}:{version}:{module.ModuleVersionId:N}:{token}:{toolName}")))
            .ToLowerInvariant()[..32];
        return new ToolReplayIdentity(
            "managed",
            assemblyName.Name,
            version,
            fingerprint,
            configFingerprint);
    }
}

/// <summary>
/// A resolved model-declared tool call bound to its catalog revision and optional implementation identity.
/// </summary>
public sealed class ResolvedToolCall
{
    /// <summary>构造一个已解析 tool call 快照。</summary>
    /// <param name="call">原始模型声明的调用。</param>
    /// <param name="revision">不透明目录修订号（若已解析）。</param>
    /// <param name="implementation">detached 工具实现身份（若存在）。</param>
    /// <param name="replay">
    /// declare 期重放分类：仅当已解析注册的 <see cref="ToolRegistrationOptions.IsReplaySafe"/>
    /// 对已验证参数返回 <see langword="true"/> 时才为 <see cref="ToolReplayStates.Safe"/>。
    /// 其他值一律拒绝——未知词表 fail closed。
    /// </param>
    /// <param name="replayIdentity">
    /// managed/MCP 工具的可选跨进程稳定重放身份；缺席的 durable 记录绝不与在场的
    /// 身份判等，缺席不重新解释为一致。
    /// </param>
    public ResolvedToolCall(
        ToolCall call,
        ToolRegistrationRevision? revision = null,
        ToolImplementationIdentity? implementation = null,
        string? replay = null,
        ToolReplayIdentity? replayIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (replay is not null && replay != ToolReplayStates.Safe)
        {
            throw new ArgumentException(
                $"Resolved replay state must be \"{ToolReplayStates.Safe}\" or omitted.",
                nameof(replay));
        }

        Call = call;
        Revision = revision;
        Implementation = implementation;
        Replay = replay;
        ReplayIdentity = replayIdentity;
    }

    /// <summary>原始模型声明的调用。</summary>
    public ToolCall Call { get; }

    /// <summary>不透明目录修订号；未解析为 <see langword="null"/>。</summary>
    public ToolRegistrationRevision? Revision { get; }

    /// <summary>detached 工具实现身份；标准 C# 工具为 <see langword="null"/>。</summary>
    public ToolImplementationIdentity? Implementation { get; }

    /// <summary>
    /// declare 期重放分类，由 durable sink 转发给 <see cref="ToolCallEventData.Replay"/>；
    /// <see langword="null"/> 即不可重放。
    /// </summary>
    public string? Replay { get; }

    /// <summary>
    /// 可选稳定重放身份，转发给 <see cref="ToolCallEventData.ReplayIdentity"/>；
    /// 缺此字段的 durable 记录永不自动重放。
    /// </summary>
    public ToolReplayIdentity? ReplayIdentity { get; }
}
