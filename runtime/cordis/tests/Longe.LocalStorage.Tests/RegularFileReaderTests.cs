using System.Net.Sockets;
using System.Runtime.InteropServices;
using Xunit.Abstractions;

namespace Longe.LocalStorage.Tests;

public sealed class RegularFileReaderTests(ITestOutputHelper output) : IDisposable
{
    [Fact]
    public async Task Bounded_read_uses_the_native_handle_mode_and_rejects_links()
    {
        var path = Path.Combine(_root, "bounded");
        await OwnerOnlyTestFile.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await BoundedPathRead.ReadFileAsync(_root, path, 4));
        var link = Path.Combine(_root, "link");
        File.CreateSymbolicLink(link, path);
        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() =>
            BoundedPathRead.ReadFileAsync(_root, link, 4).AsTask());
        Assert.Equal(LocalPathSecurityFailure.ReparsePointTarget, failure.Failure);
    }
    private readonly string _root = OwnerOnlyTempDirectory.Create("rr-");

    [Fact]
    public async Task Reads_regular_file_without_tightening_permissions()
    {
        var path = Path.Combine(_root, "image");
        await OwnerOnlyTestFile.WriteAllBytesAsync(path, [0xff, 0xfe]);
        UnixFileMode? mode = null;
        if (!OperatingSystem.IsWindows())
        {
            mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            File.SetUnixFileMode(path, mode.Value);
        }

        await using var stream = RegularFileReader.OpenRead(path);
        var bytes = new byte[2];
        await stream.ReadExactlyAsync(bytes);
        Assert.Equal(new byte[] { 0xff, 0xfe }, bytes);
        Assert.False(stream.CanWrite);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(mode, File.GetUnixFileMode(path));
        }
    }

    [Fact]
    public async Task Unix_can_read_a_foreign_owned_system_file()
    {
        if (OperatingSystem.IsWindows() || UnixPathSecurity.CurrentOwner == "0") return;
        var path = new FileInfo("/bin/sh").ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? "/bin/sh";
        Assert.NotEqual(UnixPathSecurity.CurrentOwner, UnixPathSecurity.Inspect(path).Owner);
        await using var stream = RegularFileReader.OpenRead(path);
        Assert.Equal(1, await stream.ReadAsync(new byte[1]));
    }

    [Fact]
    public async Task Unix_rejects_fifo_without_waiting_for_a_writer()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "fifo");
        Assert.Equal(0, MakeFifo(path, 0x180));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var failure = await Task.Run(() => Record.Exception(() =>
        {
            using var stream = RegularFileReader.OpenRead(path);
        })).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LocalPathSecurityFailure.UnexpectedType, Assert.IsType<LocalPathSecurityException>(failure).Failure);
    }

    [Fact]
    public void Unix_rejects_socket_as_non_regular()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "s");
        // D-20. Some Linux sessions permit the filesystem inode but not a live AF_UNIX endpoint.
        // The reader must reject a real socket inode in either case. Never substitute a regular file.
        Socket? endpoint;
        try
        {
            endpoint = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        }
        catch (SocketException ex) when (OperatingSystem.IsLinux() && ex.SocketErrorCode == SocketError.AccessDenied)
        {
            const uint socketOwnerReadWrite = 0xC000 | 0x180; // S_IFSOCK | 0600
            Assert.Equal(0, MakeNode(path, socketOwnerReadWrite, 0));
            endpoint = null;
        }
        using var socket = endpoint;
        socket?.Bind(new UnixDomainSocketEndPoint(path));
        Assert.Equal(LocalEntryKind.Other, UnixPathSecurity.Inspect(path).Kind);
        output.WriteLine(socket is null ? "socket-inode" : "bound-socket");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var failure = Assert.Throws<LocalPathSecurityException>(() => RegularFileReader.OpenRead(path));
        Assert.Equal(LocalPathSecurityFailure.UnexpectedType, failure.Failure);
    }

    [Fact]
    public void Rejects_directory_and_missing_file()
    {
        var directory = Assert.Throws<LocalPathSecurityException>(() => RegularFileReader.OpenRead(_root));
        Assert.Equal(LocalPathSecurityFailure.UnexpectedType, directory.Failure);
        var missing = Assert.Throws<LocalPathSecurityException>(() => RegularFileReader.OpenRead(Path.Combine(_root, "missing")));
        Assert.Equal(LocalPathSecurityFailure.Missing, missing.Failure);
    }

    [Theory]
    [InlineData("grow")]
    [InlineData("same-length")]
    [InlineData("replace")]
    public async Task Bounded_authority_read_rejects_mutation_after_exact_open(string mutation)
    {
        if (OperatingSystem.IsWindows()) return; // Windows exact handle 本身阻止并发写入/替换。
        var path = Path.Combine(_root, "bounded");
        await OwnerOnlyTestFile.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        var before = File.GetLastWriteTimeUtc(path);
        var failure = await Record.ExceptionAsync(() => BoundedPathRead.ReadFileAsync(
            _root, path, 4, default, beforeRead: () =>
            {
                if (mutation == "grow") File.AppendAllText(path, "winner");
                else if (mutation == "same-length")
                {
                    OwnerOnlyTestFile.WriteAllBytes(path, [5, 6, 7, 8]);
                    File.SetLastWriteTimeUtc(path, before.AddSeconds(1));
                }
                else
                {
                    File.Move(path, path + ".displaced");
                    OwnerOnlyTestFile.WriteAllBytes(path, [9, 9, 9, 9]);
                }
            }).AsTask());
        Assert.NotNull(failure);
        if (mutation == "grow") Assert.StartsWith("file exceeds ", Assert.IsType<IOException>(failure).Message);
        else Assert.Equal(LocalPathSecurityFailure.IdentityChanged, Assert.IsType<LocalPathSecurityException>(failure).Failure);
    }

    // #1103：原子替换发布（staging + rename）与 exact read 交错。
    private static void PublishAtomically(string path, byte[] content)
    {
        var staging = path + ".staging";
        OwnerOnlyTestFile.WriteAllBytes(staging, content);
        File.Move(staging, path, overwrite: true);
    }

    [Fact]
    public async Task Published_read_rereads_after_whole_entry_replacement_mid_read()
    {
        if (OperatingSystem.IsWindows()) return; // Windows exact handle 本身阻止并发替换。
        var path = Path.Combine(_root, "published");
        await OwnerOnlyTestFile.WriteAllBytesAsync(path, [1, 2, 3, 4]);

        // 修复前规则：同一交错下严格 exact read 必然 fail closed。
        var strict = await Assert.ThrowsAsync<LocalPathSecurityException>(() => BoundedPathRead.ReadFileAsync(
            _root, path, 4, default, beforeRead: () => PublishAtomically(path, [5, 6, 7, 8])).AsTask());
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, strict.Failure);
        Assert.True(strict.IsTargetReplacement);

        var attempts = new List<int>();
        var bytes = await BoundedPathRead.ReadPublishedFileAsync(
            _root, path, 4, maxAttempts: 3, default, beforeRead: attempt =>
            {
                attempts.Add(attempt);
                if (attempt == 1) PublishAtomically(path, [9, 9, 9, 9]);
            });
        Assert.Equal(new byte[] { 9, 9, 9, 9 }, bytes);
        Assert.Equal([1, 2], attempts);
    }

    [Fact]
    public async Task Published_read_fails_closed_when_replacement_outlasts_the_budget()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "published");
        await OwnerOnlyTestFile.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        var attempts = 0;
        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(() => BoundedPathRead.ReadPublishedFileAsync(
            _root, path, 4, maxAttempts: 3, default, beforeRead: _ =>
            {
                attempts++;
                PublishAtomically(path, [(byte)attempts, 0, 0, 0]);
            }).AsTask());
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
        Assert.Equal(3, attempts);
    }

    [Theory]
    [InlineData("grow")]
    [InlineData("same-length")]
    [InlineData("link")]
    [InlineData("ancestor")]
    public async Task Published_read_does_not_reread_tampering(string mutation)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(_root, "docs");
        OwnerOnlyPath.EnsureDirectory(directory);
        var path = Path.Combine(directory, "published");
        await OwnerOnlyTestFile.WriteAllBytesAsync(path, [1, 2, 3, 4]);
        var before = File.GetLastWriteTimeUtc(path);
        var attempts = 0;
        var failure = await Record.ExceptionAsync(() => BoundedPathRead.ReadPublishedFileAsync(
            _root, path, 4, maxAttempts: 3, default, beforeRead: _ =>
            {
                attempts++;
                switch (mutation)
                {
                    case "grow":
                        File.AppendAllText(path, "winner");
                        break;
                    case "same-length":
                        // 原地改写同一 inode：不是整体替换。
                        OwnerOnlyTestFile.WriteAllBytes(path, [5, 6, 7, 8]);
                        File.SetLastWriteTimeUtc(path, before.AddSeconds(1));
                        break;
                    case "link":
                        var target = Path.Combine(_root, "elsewhere");
                        OwnerOnlyTestFile.WriteAllBytes(target, [7, 7, 7, 7]);
                        var link = path + ".link";
                        File.CreateSymbolicLink(link, target);
                        File.Move(link, path, overwrite: true);
                        break;
                    default:
                        // 祖先目录被整体换掉，新目录里放一个同名文件。
                        Directory.Move(directory, directory + ".displaced");
                        OwnerOnlyPath.EnsureDirectory(directory);
                        OwnerOnlyTestFile.WriteAllBytes(path, [8, 8, 8, 8]);
                        break;
                }
            }).AsTask());
        Assert.NotNull(failure);
        Assert.Equal(1, attempts); // fail closed，不进入重读。
        switch (mutation)
        {
            case "grow":
                Assert.StartsWith("file exceeds ", Assert.IsType<IOException>(failure).Message);
                break;
            case "link":
                Assert.Equal(LocalPathSecurityFailure.ReparsePointTarget,
                    Assert.IsType<LocalPathSecurityException>(failure).Failure);
                break;
            default:
                var security = Assert.IsType<LocalPathSecurityException>(failure);
                Assert.Equal(LocalPathSecurityFailure.IdentityChanged, security.Failure);
                Assert.False(security.IsTargetReplacement);
                break;
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [DllImport("libc", EntryPoint = "mknod", SetLastError = true)]
    private static extern int MakeNode([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode, ulong device);

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
}
