namespace Longe.LocalStorage;

/// <summary>
/// 递归删除整棵目录树。Windows 上文件带 read-only 属性时
/// <see cref="Directory.Delete(string, bool)"/> 直接抛 UnauthorizedAccess——
/// git loose objects、`File.Copy` 保留的只读位都会触发——先逐文件摘掉再删。
/// POSIX 无此语义（目录写权限即可删除只读文件），直连原 API。
/// </summary>
internal static class LocalPathTree
{
    internal static void DeleteDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
            }
        }

        Directory.Delete(path, recursive: true);
    }
}
