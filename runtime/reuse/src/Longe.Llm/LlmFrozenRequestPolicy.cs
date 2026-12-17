using Microsoft.Extensions.AI;

namespace Longe.Llm;

/// <summary>随路由请求冻结的非密钥 provider policy。</summary>
public sealed record LlmFrozenRequestPolicy
{
    /// <summary>可选的图片总字节预算；缺省时由 wire 使用自己的默认值。</summary>
    public long? MaxRequestImageBytes { get; init; }

    /// <summary>可选的图片出现次数上限。</summary>
    public int? MaxImagesPerRequest { get; init; }

    /// <summary>可选的 Files 原始字节预算。</summary>
    public long? MaxRequestFilesBytes { get; init; }

    /// <summary>可选的图片像素预算。</summary>
    public long? RequestImagePixelBudget { get; init; }

    /// <summary>可选的单张图片编码字节目标。</summary>
    public long? RequestImageMaxBytes { get; init; }

    /// <summary>可选的按数量卸载量子。</summary>
    public int? ImageOffloadCountQuantum { get; init; }

    /// <summary>可选的原始字节卸载量子。</summary>
    public long? ImageOffloadByteQuantum { get; init; }

    /// <summary>可选的内联字节卸载量子。</summary>
    public long? InlineImageOffloadByteQuantum { get; init; }

    /// <summary>一次请求并发解析的不同图片数。</summary>
    public int? FileUploadConcurrency { get; init; }

    /// <summary>每张图片的重试次数上限，含一次配额清理机会。</summary>
    public int? FileUploadMaxRetries { get; init; }

    /// <summary>遇到 429 时本地要求的最短等待毫秒数。</summary>
    public int? FileUploadRetryDelayMs { get; init; }

    /// <summary>可选的 Files 操作超时。</summary>
    public int? FilesTimeoutMilliseconds { get; init; }

    /// <summary>可选的上传文件过期秒数。</summary>
    public int? FilesExpiresAfterSeconds { get; init; }

    /// <summary>可选的上传文件刷新提前量。</summary>
    public int? FilesRefreshMarginSeconds { get; init; }

    /// <summary>可选的 Files 配额清理批大小。</summary>
    public int? FilesQuotaCleanupBatch { get; init; }

    /// <summary>按冻结路由捕获的 provider-specific 模型查询。</summary>
    public Func<string, ModelDescriptor?>? ModelLookup { get; init; }

    /// <summary>身份查询回调；凭据仍只保存在 <see cref="LlmWireRequest.Auth"/>。</summary>
    public Func<CancellationToken, ValueTask<string?>>? UserId { get; init; }

    /// <summary>provider 回放降级诊断回调。</summary>
    public Action<string, string>? OnReplayDegrade { get; init; }
}
