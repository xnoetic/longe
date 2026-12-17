namespace Longe.Sandbox;

/// <summary>
/// 标记工具实现会在执行自身方法体前完成沙箱升级审批。
/// 通用宿主执行防线借此避免重复拒绝；未实现此接口的宿主执行函数仍按原策略拒绝。
/// </summary>
public interface IToolManagedSandboxEscalation
{
    /// <summary>返回指定工具是否由其实现逐次结算升级审批。</summary>
    bool ManagesEscalation(string toolName);
}
