using Longe.Core;

namespace Longe.Llm;

/// <summary>文件块的 model-facing handle 文本；路径只属于本次投影。</summary>
/// <remarks>
/// 上游 <c>fileHandleText</c>：文件的唯一 provider 形态是确定性说明文本——
/// 没有任何 provider 原生收 file 块，请求装配时无条件投影。
/// </remarks>
public static class FileRequestText
{
    /// <summary>标明文件身份、字节数、摘要前缀与可选的只读 verbatim 副本路径。</summary>
    /// <param name="file">durable 文件引用块。</param>
    /// <param name="executionPath">本次执行世界里可读的存储副本路径；不可解析时给出 no-path 说明。</param>
    public static string Handle(MessageFileAttachment file, string? executionPath)
    {
        ArgumentNullException.ThrowIfNull(file);
        var digest = file.AttachmentId.Substring("sha256:".Length, 8);
        var identity = FormattableString.Invariant(
            $"File {Utf16JsonString.Quote(file.Name)} ({file.Bytes} bytes, sha256:{digest})");
        return executionPath is null
            ? $"[{identity} was uploaded, but the current execution environment cannot access a readable path. Report that limitation if its contents are needed; do not claim to have read it.]"
            : $"[{identity}: verbatim read-only copy saved at {Utf16JsonString.Quote(executionPath)}. Read that path with your file tools when its contents are needed; copy it to a writable location before modifying it. When delegating file work, include this saved path in the delegation prompt; only subagents sharing this execution environment can read it.]";
    }
}
