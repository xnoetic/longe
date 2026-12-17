using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Longe.Novel.Core;

namespace LongePlugins.NovelCore;

/// <summary>novel-core 本地持久化 JSON 口径（键序规范化用于哈希与幂等指纹）。</summary>
internal static class NovelJson
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    internal static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    internal static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);

    /// <summary>规范化 JSON（对象键 ordinal 排序、数组保序）后取 SHA-256 小写十六进制。</summary>
    internal static string Hash(object value)
    {
        var node = JsonSerializer.SerializeToNode(value, Options) ?? new JsonObject();
        var canonical = Canonicalize(node)!.ToJsonString(Options);
        return HashText(canonical);
    }

    internal static string HashText(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static JsonNode? Canonicalize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                {
                    var result = new JsonObject();
                    foreach (var pair in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        result[pair.Key] = Canonicalize(pair.Value);
                    }

                    return result;
                }
            case JsonArray array:
                {
                    var result = new JsonArray();
                    foreach (var item in array)
                    {
                        result.Add(Canonicalize(item));
                    }

                    return result;
                }
            default:
                return node?.DeepClone();
        }
    }
}

/// <summary>按内容哈希去重的不可变文档内容。</summary>
internal sealed class NovelContentFile
{
    public NovelDocumentKind Kind { get; set; }

    public string Title { get; set; } = string.Empty;

    public List<NovelBlock> Blocks { get; set; } = [];
}

/// <summary>附属记录某一版本的落盘内容。</summary>
internal sealed class NovelRecordFile
{
    public string RecordKind { get; set; } = string.Empty;

    public string RecordId { get; set; } = string.Empty;

    public long Revision { get; set; }

    public string BodyJson { get; set; } = "{}";

    public DateTimeOffset UpdatedAt { get; set; }

    public string? UpdatedBy { get; set; }

    public string? TransactionId { get; set; }
}

/// <summary>分支创建/派生元信息。</summary>
internal sealed class JournalBranchInfo
{
    public string BranchId { get; set; } = string.Empty;

    public string? BaseBranchId { get; set; }

    public long? BaseRevision { get; set; }

    public string? Label { get; set; }

    public bool IsDefault { get; set; }

    public long SnapshotRevision { get; set; }
}

/// <summary>一次事务里的文档变化（重放据此重建当前状态与回执）。</summary>
internal sealed class JournalDocChange
{
    public string DocumentId { get; set; } = string.Empty;

    public long? PreviousRevision { get; set; }

    public long Revision { get; set; }

    public string ContentHash { get; set; } = string.Empty;

    public List<string> ChangedBlockIds { get; set; } = [];

    public Dictionary<string, long> BlockVersions { get; set; } = [];

    public string CommittedBy { get; set; } = string.Empty;

    public string? SourceTaskId { get; set; }

    public DateTimeOffset CommittedAt { get; set; }

    public string? Message { get; set; }

    public long? RestoredFromRevision { get; set; }

    public bool IsCreate { get; set; }

    public string? DerivationVersion { get; set; }

    /// <summary>新分支严格复制时的历史修订元数据（含目标修订及更早；可选）。</summary>
    public List<JournalDocChange>? HistoryMeta { get; set; }
}

/// <summary>一次事务里的附属记录变化。</summary>
internal sealed class JournalRecordMeta
{
    public string RecordKind { get; set; } = string.Empty;

    public string RecordId { get; set; } = string.Empty;

    public long Revision { get; set; }
}

/// <summary>派生水位变化。</summary>
internal sealed class JournalWatermark
{
    public string DocumentId { get; set; } = string.Empty;

    public long RequestedRevision { get; set; }

    public long? CompletedRevision { get; set; }

    public string ExtractorVersion { get; set; } = string.Empty;

    public string? InputFingerprint { get; set; }

    /// <summary>该修订上精确处理过的块 id（覆盖率按修订 + extractor + 块集合判定）。</summary>
    public List<string>? IndexedBlockIds { get; set; }

    /// <summary>已识别但未处理的块 id（非空即未覆盖完）。</summary>
    public List<string>? PendingBlockIds { get; set; }
}

/// <summary>journal 单行（一次权威事务的完整判定）。</summary>
internal sealed class JournalRecord
{
    public int Schema { get; set; } = 1;

    public long Seq { get; set; }

    public string TxId { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string RequestId { get; set; } = string.Empty;

    public string PayloadHash { get; set; } = string.Empty;

    public string ActorId { get; set; } = string.Empty;

    public DateTimeOffset At { get; set; }

    public long BookRevision { get; set; }

    public long BranchRevision { get; set; }

    public string BranchId { get; set; } = string.Empty;

    public NovelScope? Scope { get; set; }

    public string? Title { get; set; }

    public string? DefaultBranchId { get; set; }

    public string? Message { get; set; }

    public string? SourceTaskId { get; set; }

    public JournalBranchInfo? Branch { get; set; }

    public List<JournalDocChange> Docs { get; set; } = [];

    public List<JournalRecordMeta> Records { get; set; } = [];

    public string? StructureJson { get; set; }

    public NovelDocumentRef? CanonRevision { get; set; }

    public NovelDocumentRef? IntentRevision { get; set; }

    public NovelCommitReceipt? Receipt { get; set; }

    public List<NovelOutboxEvent> Events { get; set; } = [];

    public string? DerivationVersion { get; set; }

    public string? InputFingerprint { get; set; }

    public List<JournalWatermark> Watermarks { get; set; } = [];

    public List<StoryClaim> Claims { get; set; } = [];

    public List<StoryEntity> Entities { get; set; } = [];

    public List<StoryRelationship> Relationships { get; set; } = [];

    public string PrevChain { get; set; } = string.Empty;

    public string Chain { get; set; } = string.Empty;
}
