namespace Longe.Core;

/// <summary>
/// 一个提议步骤解析工具步骤期准入条件时的输入（上游 <c>ToolActivationContext</c>）：
/// 准备该步骤的 exact Agent 与本步已捕获的模型选择。取消经条件委托的
/// <see cref="CancellationToken"/> 传入，异步条件必须观察它。
/// </summary>
public sealed class ToolActivationContext
{
    /// <summary>创建一次步骤准入解析的输入。</summary>
    /// <param name="agent">准备本步的 exact Agent。</param>
    /// <param name="modelSelection">本步已捕获的 provider/model/effort 选择。</param>
    public ToolActivationContext(IAgent agent, ModelSelection modelSelection)
    {
        Agent = agent ?? throw new ArgumentNullException(nameof(agent));
        ModelSelection = modelSelection ?? throw new ArgumentNullException(nameof(modelSelection));
    }

    /// <summary>准备本步的 exact Agent。</summary>
    public IAgent Agent { get; }

    /// <summary>本步已捕获的 provider 路由、模型与可选推理强度。</summary>
    public ModelSelection ModelSelection { get; }
}

/// <summary>
/// 工具步骤期准入条件（上游 <c>ToolRegistrationOptions.when</c>）。返回
/// <see langword="false"/> 时该工具同时退出本步的声明、Native 派发、PTC 绑定与嵌套调用；
/// 抛错则步骤准备失败并以 <see cref="ToolActivationException.ErrorCode"/> 结束回合。
/// 条件不得修改注册，也不得启动工具工作。
/// </summary>
/// <param name="context">准备本步的 Agent 与已捕获的模型选择。</param>
/// <param name="cancellation">步骤准备的取消信号。</param>
/// <returns>该工具是否参与本步。</returns>
public delegate ValueTask<bool> ToolActivationCondition(
    ToolActivationContext context,
    CancellationToken cancellation);

/// <summary>
/// 无法判定某个工具的步骤期可用性（上游 <c>ToolActivationError</c>）：条件抛错不是
/// 「不可用」，而是让本步准备失败、回合以 <see cref="ErrorCode"/> 结束。
/// </summary>
public sealed class ToolActivationException : Exception, IToolStructuredFailure
{
    /// <summary>Canonical durable error name.</summary>
    public const string ErrorNameValue = "ToolActivationError";

    /// <summary>turn/end 失败使用的稳定错误码。</summary>
    public const string ErrorCode = "TOOL_ACTIVATION_FAILED";

    /// <summary>保留一次条件失败，不把它当作正常的不可用。</summary>
    /// <param name="toolName">条件抛错的工具名。</param>
    /// <param name="innerException">底层条件失败。</param>
    public ToolActivationException(string toolName, Exception innerException)
        : base($"cannot resolve availability of tool \"{toolName}\"", innerException)
    {
        ArgumentException.ThrowIfNullOrEmpty(toolName);
        ArgumentNullException.ThrowIfNull(innerException);
        ToolName = toolName;
    }

    /// <summary>条件抛错的工具名。</summary>
    public string ToolName { get; }

    /// <summary>稳定错误码，恒为 <see cref="ErrorCode"/>。</summary>
    public string Code => ErrorCode;

    /// <inheritdoc />
    public string ErrorName => ErrorNameValue;

    /// <inheritdoc />
    string IToolStructuredFailure.ErrorCode => ErrorCode;
}
