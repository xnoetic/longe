namespace Longe.Core;

/// <summary>
/// 跨域共享的稳定失败码（#1373）：同一个上游协议字面量被多个产品域使用时，字面量只在这里
/// 定义一次；各域的 <c>*ErrorCodes</c> 以只读成员引用它，避免两个 owner 同时定义一个字符串
/// （<c>ErrorCodeOwnershipTests</c> 的单一 owner 门）。字符串值属于对外协议与持久化词汇，
/// 调整归属不得改动值。
/// </summary>
public static class CommonErrorCodes
{
    /// <summary>
    /// 调用方取消（上游 <c>WorkflowErrorCode</c> 的 <c>CANCELLED</c> 与 subagent listing 的
    /// <c>SubagentError('CANCELLED')</c> 共用的字面量）。
    /// </summary>
    public const string Cancelled = "CANCELLED";
}
