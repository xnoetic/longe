using Longe.Novel.Core;

namespace Longe.Novel.Core.Tests;

/// <summary>订阅通知的后台排空语义：取消经 callback token 表达，卸载不因“委托未开始就被取消”而抛错。</summary>
public sealed class NovelStoreSubscriptionTests : NovelStoreTestBase
{
    [Fact]
    public async Task Listener_IsCancelledThroughCallbackToken_AndDisposeDrains()
    {
        var book = await OpenBookAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = Store.Subscribe(
            book.BookId,
            "main",
            Scope,
            Author,
            async (_, ct) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult();
                    throw;
                }
            });

        var commit = await Store.CommitAsync(
            WithBook(CreateChapterRequest("ch1", "c-1"), book.BookId, "main"), Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, commit.Status);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 卸载：先取消、再排空已投递的通知；不得因取消而让 Dispose 抛异常。
        await Store.DisposeAsync();
        Assert.True(cancelled.Task.IsCompleted);
    }

    [Fact]
    public async Task ThrowingListener_DoesNotFailCommitOrDispose()
    {
        var book = await OpenBookAsync();
        using var subscription = Store.Subscribe(
            book.BookId,
            "main",
            Scope,
            Author,
            (_, _) => throw new InvalidOperationException("listener boom"));

        var commit = await Store.CommitAsync(
            WithBook(CreateChapterRequest("ch1", "c-1"), book.BookId, "main"), Scope, Author);
        Assert.Equal(NovelCommitStatus.Committed, commit.Status);

        await Store.DisposeAsync();
    }
}
