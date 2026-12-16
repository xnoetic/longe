namespace Longe.Novel.Review.Tests;

/// <summary>
/// M58 真实试写的回放素材（#1118）。
/// </summary>
/// <remarks>
/// <para>
/// 数据来源：M58 真实试写（live-final4 轮）证据目录里的
/// <c>llm-requests.jsonl</c> / <c>llm-responses.jsonl</c> / <c>chapters/</c>。这里只保留
/// 与审校证据校验相关的片段：被审章节正文（与存储里的 <c>blocks[0].text</c> 逐字节一致）、
/// 创作契约 <c>creative-contract</c> 的钉住修订（r2）正文，以及 DeepSeek 的真实审校应答原文。
/// </para>
/// <para>
/// 已脱敏：素材里没有凭据、请求头或账户信息。回放的意义是“用真实模型输出去驱动真实的证据校验”，
/// 而不是重新调用模型（本仓库测试不访问外部模型）。
/// </para>
/// </remarks>
public static class LiveM58Fixture
{
    private static string Directory => Path.Combine(AppContext.BaseDirectory, "Fixtures", "live-m58");

    /// <summary>创作契约（<c>creative-contract</c>）钉住修订 r2 的 <c>contract-body</c> 块正文。</summary>
    public static string ContractR2 { get; } = Read("creative-contract.r2.md");

    /// <summary>读一章真实正文（按“文档.修订”命名）。</summary>
    /// <param name="documentId">文档 id（如 <c>chapter-0003</c>）。</param>
    /// <param name="revision">该文档在回放快照里的修订号。</param>
    public static string Chapter(string documentId, int revision)
        => Read($"{documentId}.r{revision}.txt");

    /// <summary>
    /// 单章审校样本的真实应答（#1122）：M58 后续在 #1122 落地提交上的真实单章审校输出
    /// （DeepSeek deepseek-flash）。文件里只有模型输出的 JSON 数组，不含请求头或任何凭据字段。
    /// </summary>
    public static string LiveChapterOneResponse { get; } =
        Read("review-response-live.chapter-0001.r2.json");

    /// <summary>读一份真实审校应答原文（模型对该章该修订输出的 JSON 数组）。</summary>
    /// <param name="documentId">被审文档 id。</param>
    /// <param name="revision">被审修订号。</param>
    public static string Response(string documentId, int revision)
        => Read($"review-response-{documentId}.r{revision}.json");

    private static string Read(string name)
    {
        var path = Path.Combine(Directory, name);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"M58 replay fixture 缺失：{path}");
        }

        return File.ReadAllText(path);
    }
}
