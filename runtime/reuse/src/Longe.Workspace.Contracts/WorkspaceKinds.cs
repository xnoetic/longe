using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Workspace;

/// <summary>
/// 工作区类型：浏览器 <c>WorkspaceView.kind</c> 的取值与推导规则（设计 §4.4）。类型是派生值，
/// 不写进登记表——默认工作区按保留 id 判定，插件项目按工作区根目录下的标记文件判定。
/// 标记在 <c>workspace/create</c> 之前写入，所以创建帧就带类型；之后标记被删改不会主动
/// 推送，在该工作区下一次 upsert 或宿主重启后生效。
/// </summary>
public static class WorkspaceKinds
{
    /// <summary>内置默认工作区（「对话」）的保留 id。</summary>
    public const string DefaultWorkspaceId = "ws_default";

    /// <summary>默认工作区的类型值。</summary>
    public const string Default = "default";

    /// <summary>插件项目的类型值。</summary>
    public const string Plugin = "plugin";

    /// <summary>插件项目标记文件相对工作区根的路径（正斜杠分隔；插件项目落地与 plugin_project 工具复用）。</summary>
    public const string PluginProjectMarkerPath = ".longe/plugin-project.json";

    /// <summary>当前唯一认可的标记 schema 版本。</summary>
    public const int PluginProjectMarkerSchema = 1;

    /// <summary>标记文件的读取上限（字节）；超过即视为非插件项目。</summary>
    public const long MaxMarkerBytes = 64 * 1024;

    /// <summary>
    /// 推导一个工作区的类型。IO 失败、标记损坏、schema 不符一律按普通文件夹处理，
    /// 绝不抛出——类型只影响图标，不能让列表投影失败。
    /// </summary>
    /// <param name="workspaceId">工作区 id。</param>
    /// <param name="directory">工作区根目录（canonical path）。</param>
    /// <returns><see cref="Default"/>、<see cref="Plugin"/>，普通文件夹为 <see langword="null"/>。</returns>
    public static string? Resolve(string workspaceId, string directory)
    {
        ArgumentNullException.ThrowIfNull(workspaceId);
        ArgumentNullException.ThrowIfNull(directory);
        if (string.Equals(workspaceId, DefaultWorkspaceId, StringComparison.Ordinal))
        {
            return Default;
        }

        return IsPluginProject(directory) ? Plugin : null;
    }

    /// <summary>目录根下是否有可解析、schema 受认可的插件项目标记。</summary>
    /// <param name="directory">候选目录。</param>
    /// <returns>是插件项目时为 <see langword="true"/>；任何读取或解析失败都为 <see langword="false"/>。</returns>
    public static bool IsPluginProject(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        try
        {
            var markerPath = Path.Combine(
                directory,
                PluginProjectMarkerPath.Replace('/', Path.DirectorySeparatorChar));
            using var stream = RegularFileReader.OpenRead(markerPath);
            var buffer = new byte[(int)MaxMarkerBytes + 1];
            var totalRead = 0;
            while (totalRead < buffer.Length)
            {
                var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead > MaxMarkerBytes)
            {
                return false;
            }

            using var document = JsonDocument.Parse(buffer.AsMemory(0, totalRead));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("schema", out var schema)
                && schema.ValueKind == JsonValueKind.Number
                && schema.TryGetInt32(out var version)
                && version == PluginProjectMarkerSchema;
        }
        catch (Exception error) when (error is IOException
            or UnauthorizedAccessException
            or JsonException
            or ArgumentException
            or NotSupportedException
            or InvalidOperationException)
        {
            return false;
        }
    }
}
