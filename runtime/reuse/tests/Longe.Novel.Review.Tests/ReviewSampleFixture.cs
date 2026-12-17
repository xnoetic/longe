namespace Longe.Novel.Review.Tests;

/// <summary>
/// 审校回放用的合成样例（#1118 / #1122）。
/// </summary>
/// <remarks>
/// <para>
/// 素材在 <c>Fixtures/review-sample/</c>：被审章节正文（与存储里的 <c>blocks[0].text</c> 逐字节一致）、
/// 创作契约 <c>creative-contract</c> 钉住修订（r2）的正文，以及每章对应的审校应答
/// （模型应当输出的 JSON 数组）。
/// </para>
/// <para>
/// 这些文件都是为测试手写的合成样例，模仿早先一次真实试跑里见过的应答形态，
/// 不含真实模型输出，也不含凭据。回放的意义是“用固定的模型应答去驱动真实的证据校验”，
/// 而不是重新调用模型（本仓库测试不访问外部模型）。
/// </para>
/// </remarks>
public static class ReviewSampleFixture
{
    private static string Directory => Path.Combine(AppContext.BaseDirectory, "Fixtures", "review-sample");

    /// <summary>创作契约（<c>creative-contract</c>）钉住修订 r2 的 <c>contract-body</c> 块正文。</summary>
    public static string ContractR2 { get; } = Read("creative-contract.r2.md");

    /// <summary>读一章正文（按“文档.修订”命名）。</summary>
    /// <param name="documentId">文档 id（如 <c>chapter-0003</c>）。</param>
    /// <param name="revision">该文档在样例里的修订号。</param>
    public static string Chapter(string documentId, int revision)
        => Read($"{documentId}.r{revision}.txt");

    /// <summary>
    /// 单章审校样本（#1122）的应答：第一章 r2 的单章审校输出，文件里只有 JSON 数组。
    /// </summary>
    public static string ChapterOneResponse { get; } =
        Read("review-response-chapter-0001.r2.json");

    /// <summary>读一份审校应答（模型对该章该修订应当输出的 JSON 数组）。</summary>
    /// <param name="documentId">被审文档 id。</param>
    /// <param name="revision">被审修订号。</param>
    public static string Response(string documentId, int revision)
        => Read($"review-response-{documentId}.r{revision}.json");

    private static string Read(string name)
    {
        var path = Path.Combine(Directory, name);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"审校回放样例缺失：{path}");
        }

        return File.ReadAllText(path);
    }
}
