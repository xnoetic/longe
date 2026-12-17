using System.ComponentModel.DataAnnotations;

namespace Longe.Storage.Json;

/// <summary>JSON storage provider 的 profile 配置。</summary>
public sealed class StorageJsonConfig
{
    /// <summary>要注册的具名 backend。</summary>
    [Required] public string Backend { get; set; } = "";

    /// <summary>记录目录。</summary>
    [Required] public string Directory { get; set; } = "";
}
