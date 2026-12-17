using Longe.Core;

namespace Longe.Llm;

/// <summary>同一工具请求冻结的图片准入；私有 key 避免与其他组件发布冲突。</summary>
public static class LlmToolImageAdmission
{
    private sealed record Admission(bool? AllowsImages);
    private static readonly object Key = new();

    /// <summary>由请求 owner 在路线准备完成后发布一次；未知能力保持未知。</summary>
    public static void Publish(ToolInvocationContext context, bool? admitsImages)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Publish(Key, new Admission(admitsImages));
    }

    /// <summary>读取当前请求的冻结能力；缺席与已撤销上下文均返回未知。</summary>
    public static bool? Read(ToolInvocationContext? context)
        => context is not null && context.TryGet<Admission>(Key, out var admission) ? admission!.AllowsImages : null;
}
