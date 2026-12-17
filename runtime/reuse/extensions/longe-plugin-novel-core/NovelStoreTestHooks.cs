namespace LongePlugins.NovelCore;

/// <summary>novel-core 故障注入钩子（测试用；生产为 <see cref="None"/>）。</summary>
internal sealed class NovelStoreTestHooks
{
    internal static readonly NovelStoreTestHooks None = new();

    /// <summary>取写租约前。</summary>
    public Action<string>? BeforeLease { get; init; }

    /// <summary>追加 journal 前（此时内容文件已写）。</summary>
    public Action<string, string>? BeforeJournalAppend { get; init; }

    /// <summary>journal flush 前。</summary>
    public Action<string, string>? BeforeJournalFlush { get; init; }

    /// <summary>journal flush 后（提交点已过）。</summary>
    public Action<string, string>? AfterJournalFlush { get; init; }

    /// <summary>提交点前（内容/记录文件已发布，journal 未写）。</summary>
    public Action<string, string>? BeforeCommitPoint { get; init; }

    /// <summary>提交点后（journal 已 flush）。</summary>
    public Action<string, string>? AfterCommitPoint { get; init; }
}
