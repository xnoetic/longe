using System.Security.Cryptography;
using System.Text;
using Longe.Expedition.Definitions;
using Longe.Storage;

namespace Longe.Expedition.Logbook;

/// <summary>
/// 声明并持有远征模块全部 7 个持久化域的定义与宿主实例。
/// 所有域严格固定写入 <c>backend: "main"</c>，按域特性区分可丢弃派生数据与 fail-closed 权威数据。
/// </summary>
public static class ExpeditionStorageDomains
{
    /// <summary><c>expedition-logbook</c> 域名称。</summary>
    public const string LogbookDomainName = "expedition-logbook";

    /// <summary><c>expedition-verdicts</c> 域名称。</summary>
    public const string VerdictsDomainName = "expedition-verdicts";

    /// <summary><c>expedition-acks</c> 域名称。</summary>
    public const string AcksDomainName = "expedition-acks";

    /// <summary><c>expedition-layout</c> 域名称。</summary>
    public const string LayoutDomainName = "expedition-layout";

    /// <summary><c>expedition-player</c> 域名称。</summary>
    public const string PlayerDomainName = "expedition-player";

    /// <summary><c>expedition-blueprints</c> 域名称。</summary>
    public const string BlueprintsDomainName = "expedition-blueprints";

    /// <summary><c>expedition-construction</c> 域名称。</summary>
    public const string ConstructionDomainName = "expedition-construction";

    /// <summary>生成 <c>expedition-logbook</c> 域配置（可丢弃派生账本 + 损坏隔离跳过）。</summary>
    internal static StorageDomainOptions<ExpeditionLogbookRecord> LogbookOptions(string backend = "main") => new(
        backend: NormalizeBackend(backend),
        codec: ExpeditionJsonContext.Default.ExpeditionLogbookRecord,
        version: 1,
        compatibleVersions: null,
        invalidRecordPolicy: InvalidRecordPolicy.QuarantineAndSkip,
        kind: StorageDomainKind.DisposableRecords,
        validateDecoded: static record =>
        {
            bool valid = record.RecordKind switch
            {
                ExpeditionLogbookRecord.KindSession =>
                    record.Session is { Summary: { SessionId: { Length: > 0 }, BucketTimeZone: { Length: > 0 }, LastSeq: >= -1 } },
                ExpeditionLogbookRecord.KindMedals =>
                    record.Medals is not null,
                _ => false,
            };
            if (!valid)
            {
                throw new InvalidDataException("Invalid expedition-logbook record envelope.");
            }
        });

    /// <summary>生成 <c>expedition-verdicts</c> 域配置（权威玩家裁定 + 严格 fail-loud）。</summary>
    public static StorageDomainOptions<ExpeditionVerdictRecord> VerdictDomainOptions(string backend = "main") => new(
        backend: NormalizeBackend(backend),
        codec: ExpeditionJsonContext.Default.ExpeditionVerdictRecord,
        version: 1,
        compatibleVersions: null,
        invalidRecordPolicy: InvalidRecordPolicy.FailLoud,
        kind: StorageDomainKind.AuthoritativeRecords,
        validateDecoded: static record =>
        {
            if (string.IsNullOrWhiteSpace(record.SessionId) || record.Revision < 1)
            {
                throw new InvalidDataException("Invalid expedition-verdicts record.");
            }
        });

    /// <summary>生成 <c>expedition-acks</c> 域配置（可丢弃单调水位 + 损坏隔离跳过）。</summary>
    public static StorageDomainOptions<ExpeditionAwayAckRecord> AckDomainOptions(string backend = "main") => new(
        backend: NormalizeBackend(backend),
        codec: ExpeditionJsonContext.Default.ExpeditionAwayAckRecord,
        version: 1,
        compatibleVersions: null,
        invalidRecordPolicy: InvalidRecordPolicy.QuarantineAndSkip,
        kind: StorageDomainKind.DisposableRecords,
        validateDecoded: static record =>
        {
            if (string.IsNullOrWhiteSpace(record.SessionId) || record.Seq < 0)
            {
                throw new InvalidDataException("Invalid expedition-acks record.");
            }
        });

    /// <summary>生成 <c>expedition-layout</c> 域配置（权威营地布局 + 严格 fail-loud）。</summary>
    public static StorageDomainOptions<ExpeditionLayoutRecord> LayoutDomainOptions(string backend = "main") => new(
        backend: NormalizeBackend(backend),
        codec: ExpeditionJsonContext.Default.ExpeditionLayoutRecord,
        version: 1,
        compatibleVersions: null,
        invalidRecordPolicy: InvalidRecordPolicy.FailLoud,
        kind: StorageDomainKind.AuthoritativeRecords,
        validateDecoded: static record =>
        {
            if (string.IsNullOrWhiteSpace(record.Mode) || record.LayoutVersion < 2 || record.Revision < 1)
            {
                throw new InvalidDataException("Invalid expedition-layout record.");
            }
        });

    /// <summary>生成 <c>expedition-player</c> 域配置（权威演出偏好 + 严格 fail-loud）。</summary>
    public static StorageDomainOptions<ExpeditionPlayerRecord> PlayerDomainOptions(string backend = "main") => new(
        backend: NormalizeBackend(backend),
        codec: ExpeditionJsonContext.Default.ExpeditionPlayerRecord,
        version: 1,
        compatibleVersions: null,
        invalidRecordPolicy: InvalidRecordPolicy.FailLoud,
        kind: StorageDomainKind.AuthoritativeRecords,
        validateDecoded: static record =>
        {
            if (string.IsNullOrWhiteSpace(record.Key)
                || record.Revision < 1
                || record.Preferences is null
                || !IsValidPreferences(record.Preferences))
            {
                throw new InvalidDataException("Invalid expedition-player record.");
            }
        });

    /// <summary>生成 <c>expedition-blueprints</c> 域配置（权威蓝图库 + 严格 fail-loud）。</summary>
    internal static StorageDomainOptions<ExpeditionStoredBlueprintRecord> BlueprintDomainOptions(string backend = "main") => new(
        backend: NormalizeBackend(backend),
        codec: ExpeditionJsonContext.Default.ExpeditionStoredBlueprintRecord,
        version: 1,
        compatibleVersions: null,
        invalidRecordPolicy: InvalidRecordPolicy.FailLoud,
        kind: StorageDomainKind.AuthoritativeRecords,
        validateDecoded: static record =>
        {
            if (string.IsNullOrWhiteSpace(record.Id) || record.Revision < 1 || record.Document is null)
            {
                throw new InvalidDataException("Invalid expedition-blueprints record.");
            }
        });

    /// <summary>生成 <c>expedition-construction</c> 域配置（权威施工申请卡 + 严格 fail-loud）。</summary>
    public static StorageDomainOptions<ExpeditionConstructionProposal> ConstructionDomainOptions(string backend = "main") => new(
        backend: NormalizeBackend(backend),
        codec: ExpeditionJsonContext.Default.ExpeditionConstructionProposal,
        version: 1,
        compatibleVersions: null,
        invalidRecordPolicy: InvalidRecordPolicy.FailLoud,
        kind: StorageDomainKind.AuthoritativeRecords,
        validateDecoded: static record =>
        {
            if (string.IsNullOrWhiteSpace(record.RequestId)
                || string.IsNullOrWhiteSpace(record.SessionId)
                || string.IsNullOrWhiteSpace(record.TargetBlueprintId))
            {
                throw new InvalidDataException("Invalid expedition-construction record.");
            }
        });

    internal static bool IsValidPreferences(ExpeditionShowPreferences preferences)
    {
        if (preferences.Level is not ("full" or "reduced" or "off"))
        {
            return false;
        }

        if (preferences.Sound is not ("on" or "off"))
        {
            return false;
        }

        return preferences.Volume is >= 0 and <= 100;
    }

    private static string NormalizeBackend(string backend)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backend);
        if (!string.Equals(backend, "main", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Expedition storage domains must bind to 'main', got '{backend}'.", nameof(backend));
        }

        return backend;
    }
}

/// <summary>
/// 聚合 7 个已绑定到 <see cref="IStorageHub"/> 的强类型远征存储域与确定性键名映射。
/// </summary>
internal sealed class ExpeditionStorage
{
    public const string MedalsRecordKey = "_medals";

    public ExpeditionStorage(IStorageHub hub, ExpeditionLogbookOptions options)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(options);

        string backend = options.Backend;
        Logbook = hub.Domain(ExpeditionStorageDomains.LogbookDomainName, ExpeditionStorageDomains.LogbookOptions(backend));
        Verdicts = hub.Domain(ExpeditionStorageDomains.VerdictsDomainName, ExpeditionStorageDomains.VerdictDomainOptions(backend));
        Acks = hub.Domain(ExpeditionStorageDomains.AcksDomainName, ExpeditionStorageDomains.AckDomainOptions(backend));
        Layout = hub.Domain(ExpeditionStorageDomains.LayoutDomainName, ExpeditionStorageDomains.LayoutDomainOptions(backend));
        Player = hub.Domain(ExpeditionStorageDomains.PlayerDomainName, ExpeditionStorageDomains.PlayerDomainOptions(backend));
        Blueprints = hub.Domain(ExpeditionStorageDomains.BlueprintsDomainName, ExpeditionStorageDomains.BlueprintDomainOptions(backend));
        Construction = hub.Domain(ExpeditionStorageDomains.ConstructionDomainName, ExpeditionStorageDomains.ConstructionDomainOptions(backend));
    }

    public StorageDomain<ExpeditionLogbookRecord> Logbook { get; }

    public StorageDomain<ExpeditionVerdictRecord> Verdicts { get; }

    public StorageDomain<ExpeditionAwayAckRecord> Acks { get; }

    public StorageDomain<ExpeditionLayoutRecord> Layout { get; }

    public StorageDomain<ExpeditionPlayerRecord> Player { get; }

    public StorageDomain<ExpeditionStoredBlueprintRecord> Blueprints { get; }

    public StorageDomain<ExpeditionConstructionProposal> Construction { get; }

    public static string SessionRecordKey(string sessionId) => "s:" + EncodeKeyPart(sessionId);

    public static string VerdictRecordKey(string sessionId) => EncodeKeyPart(sessionId);

    public static string AckRecordKey(string sessionId) => EncodeKeyPart(sessionId);

    public static string LayoutRecordKey(string mode) => EncodeDirectOrHashed(mode);

    public static string PlayerRecordKey(string key) => EncodeDirectOrHashed(key);

    public static string BlueprintRecordKey(string id) => EncodeDirectOrHashed(id);

    public static string ProposalRecordKey(string requestId) => EncodeKeyPart(requestId);

    private static string EncodeKeyPart(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (IsSafeAsciiKey(value))
        {
            return "r:" + value;
        }

        return "h:" + Sha256Hex(value);
    }

    private static string EncodeDirectOrHashed(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return IsSafeAsciiKey(value) ? value : "h:" + Sha256Hex(value);
    }

    private static bool IsSafeAsciiKey(string value)
    {
        if (value.Length > 96)
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch is '-' or '.' or '_')
            {
                continue;
            }

            return false;
        }

        return true;
    }

    internal static string Sha256Hex(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }
}
