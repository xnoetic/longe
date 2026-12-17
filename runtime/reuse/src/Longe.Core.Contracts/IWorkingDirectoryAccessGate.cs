namespace Longe.Core;

/// <summary>
/// 进入工作目录前的可选准入门（dsh <c>working-directory/access</c> 的 Longe 收窄版，v0.48 Q7 #1165）：
/// 回收中的 worktree 在删除完成之前阻止会话解析或切换到它的内部。缺席时零行为变化。
/// </summary>
public interface IWorkingDirectoryAccessGate
{
    /// <summary>等到 <paramref name="path"/> 不再处于被回收的目录内；不会因此改变任何目录。</summary>
    /// <param name="path">即将解析或进入的绝对目录。</param>
    /// <param name="cancellation">调用方取消。</param>
    ValueTask WaitAsync(string path, CancellationToken cancellation);
}
