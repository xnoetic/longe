internal static class LocalTestTree
{
    /// <summary>
    /// 删除整棵夹具目录。Windows 上 git loose objects 与带只读位的文件会让
    /// <see cref="Directory.Delete(string, bool)"/> 抛 UnauthorizedAccess——
    /// 先逐文件摘掉 read-only 再删；POSIX 直连原 API。
    /// </summary>
    internal static void ForceDeleteDirectory(string path)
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
