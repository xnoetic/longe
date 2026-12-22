using System.Runtime.InteropServices;
using Longe.Agent.Core.Ports;
using Longe.Worker.Sessions;
using Microsoft.Win32.SafeHandles;

namespace Longe.Worker.ControlPlane;

// R-6, A-9: Local-only (CLI / tests) SKILL.md package directory scan. NEVER reachable from the HTTP admin
// contract — tenant admins upload content; the server never reads a caller-chosen path.
// Every file is opened without following symlinks and without blocking (FIFO), then the opened handle is
// verified to behave as a regular file, and at most MaxSkillBytes + 1 bytes are read from that handle.

internal static class LocalSkillPackageReader
{
    public static ServiceOutcome<(string Content, int TotalBytes)?> ScanAndValidateDirectory(string directoryPath, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_PACKAGE", "技能包目录不能为空。");

        var root = new DirectoryInfo(directoryPath);
        if (root.LinkTarget is not null || (root.Exists && (root.Attributes & FileAttributes.ReparsePoint) != 0))
            return Fail(StatusCodes.Status400BadRequest, "SKILL_SYMLINK_FORBIDDEN", "技能包根目录不允许为符号链接（R-6）。");
        if (!root.Exists)
            return Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_PACKAGE", "技能包目录不存在。");

        var fullRoot = Path.GetFullPath(root.FullName);
        var queue = new Queue<DirectoryInfo>();
        queue.Enqueue(root);

        string? skillMdContent = null;
        var totalBytes = 0;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var entry in current.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
            {
                if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    return Fail(StatusCodes.Status400BadRequest, "SKILL_SYMLINK_FORBIDDEN", $"技能包包含禁止的符号链接：{entry.Name}（R-6）。");

                var rel = Path.GetRelativePath(fullRoot, entry.FullName).Replace('\\', '/');
                if (!WorkerSkillCatalogService.IsSafeRelativePath(rel))
                    return Fail(StatusCodes.Status400BadRequest, "SKILL_PATH_TRAVERSAL_FORBIDDEN", $"技能包路径非法：{rel}（R-6）。");

                if (entry is DirectoryInfo subDir)
                {
                    queue.Enqueue(subDir);
                    continue;
                }

                if (entry is not FileInfo fileInfo || (fileInfo.Attributes & (FileAttributes.Device | FileAttributes.Offline)) != 0)
                    return Fail(StatusCodes.Status400BadRequest, "SKILL_SPECIAL_FILE_FORBIDDEN", $"技能包包含禁止的特殊文件：{rel}（R-6）。");

                // Read through a safely opened handle (no symlink follow, no FIFO block, regular-file check, bounded).
                var read = ReadRegularFileBounded(fileInfo.FullName, maxBytes - totalBytes);
                switch (read.Status)
                {
                    case ReadStatus.NotRegular:
                        return Fail(StatusCodes.Status400BadRequest, "SKILL_SPECIAL_FILE_FORBIDDEN", $"技能包包含禁止的特殊文件：{rel}（R-6）。");
                    case ReadStatus.Symlink:
                        return Fail(StatusCodes.Status400BadRequest, "SKILL_SYMLINK_FORBIDDEN", $"技能包包含禁止的符号链接：{rel}（R-6）。");
                    case ReadStatus.TooLarge:
                        return Fail(StatusCodes.Status400BadRequest, "SKILL_SIZE_EXCEEDED", $"技能包总大小超过单技能上限 {maxBytes} 字节（32 KiB，R-6）。");
                    case ReadStatus.Unsupported:
                        return Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_PACKAGE", "当前平台不支持安全读取本地技能包目录。");
                    case ReadStatus.Error:
                        return Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_PACKAGE", $"无法读取技能包文件：{rel}。");
                }

                totalBytes += read.Bytes!.Length;
                if (string.Equals(rel, "SKILL.md", StringComparison.Ordinal))
                    skillMdContent = CoreDigest.Utf8.GetString(read.Bytes);
            }
        }

        if (string.IsNullOrWhiteSpace(skillMdContent))
            return Fail(StatusCodes.Status400BadRequest, "MISSING_SKILL_MD", "技能包根目录缺少必填的 SKILL.md 文件（R-6）。");

        return ServiceOutcome<(string, int)?>.Ok((skillMdContent, totalBytes));
    }

    internal enum ReadStatus { Ok, NotRegular, Symlink, TooLarge, Unsupported, Error }

    internal readonly record struct ReadResult(ReadStatus Status, byte[]? Bytes = null);

    /// <summary>
    /// Opens <paramref name="path"/> without following a final-component symlink and without blocking on a FIFO,
    /// verifies the opened handle is a regular file (seekable and its reported length equals the bytes read),
    /// and reads at most <paramref name="remainingBudget"/> + 1 bytes from that same handle.
    /// </summary>
    internal static ReadResult ReadRegularFileBounded(string path, int remainingBudget)
    {
        if (remainingBudget < 0)
            return new ReadResult(ReadStatus.TooLarge);

        SafeFileHandle handle;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new ReadResult(ReadStatus.Error);
            }

            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                handle.Dispose();
                return new ReadResult(ReadStatus.Symlink);
            }
        }
        else
        {
            var flags = UnixOpenFlags();
            if (flags is null)
                return new ReadResult(ReadStatus.Unsupported);

            var fd = PosixOpen(path, flags.Value);
            if (fd < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                // ELOOP: final component became a symlink after enumeration (TOCTOU swap).
                return new ReadResult(errno == Eloop() ? ReadStatus.Symlink : ReadStatus.Error);
            }

            handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        }

        using (handle)
        {
            try
            {
                using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1);
                // FIFOs, sockets and TTYs are not seekable.
                if (!stream.CanSeek)
                    return new ReadResult(ReadStatus.NotRegular);

                var reportedLength = RandomAccess.GetLength(handle);
                if (reportedLength > remainingBudget)
                    return new ReadResult(ReadStatus.TooLarge);

                var buffer = new byte[remainingBudget + 1];
                var total = 0;
                while (total < buffer.Length)
                {
                    var n = stream.Read(buffer, total, buffer.Length - total);
                    if (n == 0)
                        break;
                    total += n;
                }

                if (total > remainingBudget)
                    return new ReadResult(reportedLength == 0 ? ReadStatus.NotRegular : ReadStatus.TooLarge);
                // Character devices (e.g. /dev/zero) are seekable but report a length unrelated to what they yield.
                if (total != reportedLength)
                    return new ReadResult(ReadStatus.NotRegular);

                return new ReadResult(ReadStatus.Ok, buffer[..total]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                return new ReadResult(ReadStatus.NotRegular);
            }
        }
    }

    private static int? UnixOpenFlags()
    {
        const int O_RDONLY = 0;
        if (OperatingSystem.IsMacOS())
            return O_RDONLY | 0x0004 /* O_NONBLOCK */ | 0x0100 /* O_NOFOLLOW */ | 0x01000000 /* O_CLOEXEC */;
        if (OperatingSystem.IsLinux())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => O_RDONLY | 0x800 /* O_NONBLOCK */ | 0x20000 /* O_NOFOLLOW */ | 0x80000 /* O_CLOEXEC */,
                Architecture.Arm64 => O_RDONLY | 0x800 /* O_NONBLOCK */ | 0x8000 /* O_NOFOLLOW */ | 0x80000 /* O_CLOEXEC */,
                _ => null
            };
        }
        return null;
    }

    private static int Eloop() => OperatingSystem.IsMacOS() ? 62 : 40;

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int PosixOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    private static ServiceOutcome<(string Content, int TotalBytes)?> Fail(int status, string code, string message) =>
        ServiceOutcome<(string, int)?>.Fail(status, code, message);
}
