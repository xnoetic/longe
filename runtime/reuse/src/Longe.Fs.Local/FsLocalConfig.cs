namespace Longe.Fs.Local;

/// <summary>本地文件系统 provider 的 profile 配置。</summary>
public sealed class FsLocalConfig
{
    /// <summary>该 provider 使用的工作区路径。</summary>
    public string? Workspace { get; set; }
}
