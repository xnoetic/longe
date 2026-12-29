using System.Runtime.InteropServices;

namespace Longe.Core;

/// <summary>
/// R-62 (workbench R-23). POSIX descriptor helpers used by the shell handoff pipes so child
/// processes (terminals, tools, workers) can never inherit the Host's control channel.
/// </summary>
public static class PosixFd
{
    private const int FGetFd = 1;
    private const int FSetFd = 2;
    private const int FdCloExec = 1;
    private const int FGetFl = 3;
    private const int FSetFl = 4;
    private const short PollOut = 0x0004;
    private const short PollIn = 0x0001;
    private const short PollErr = 0x0008;
    private const short PollHup = 0x0010;
    private const short PollNval = 0x0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(int fd, int cmd, int arg);

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollFd fds, nuint nfds, int timeoutMs);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint ReadNative(int fd, [Out] byte[] buf, nuint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint WriteNative(int fd, [In] byte[] buf, nuint count);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int CloseNative(int fd);

    public static void SetCloseOnExec(int fd)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (fd < 3) throw new ArgumentOutOfRangeException(nameof(fd), "Control pipe descriptors must be >= 3.");
        var flags = Fcntl(fd, FGetFd, 0);
        if (flags < 0)
            throw new IOException($"Cannot inspect descriptor {fd} (errno {Marshal.GetLastPInvokeError()}).");
        if ((flags & FdCloExec) == 0 && Fcntl(fd, FSetFd, flags | FdCloExec) < 0)
            throw new IOException($"Cannot set FD_CLOEXEC on descriptor {fd} (errno {Marshal.GetLastPInvokeError()}).");
    }

    public static bool HasCloseOnExec(int fd)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var flags = Fcntl(fd, FGetFd, 0);
        return flags >= 0 && (flags & FdCloExec) != 0;
    }

    /// <summary>Returns bytes read, 0 on EOF, or -1 on poll timeout (no data yet).</summary>
    public static int PollAndRead(int fd, byte[] buffer, int timeoutMs)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var pfd = new PollFd { Fd = fd, Events = PollIn };
        var rc = Poll(ref pfd, 1, timeoutMs);
        if (rc == 0) return -1;
        if (rc < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err == 4) return -1; // EINTR
            throw new IOException($"poll failed on descriptor {fd} (errno {err}).");
        }
        if ((pfd.Revents & PollNval) != 0)
            throw new IOException($"Invalid descriptor {fd}.");
        if ((pfd.Revents & (PollIn | PollHup | PollErr)) == 0)
            return -1;
        var read = ReadNative(fd, buffer, (nuint)buffer.Length);
        if (read < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err is 4 or 35 or 11) return -1; // EINTR / EAGAIN on macOS or Linux
            throw new IOException($"read failed on descriptor {fd} (errno {err}).");
        }
        return (int)read;
    }

    /// <summary>Fail before sending a ticket if a launcher supplied a file or a descriptor of the wrong direction.</summary>
    public static void PreparePipe(int fd, bool writer)
    {
        SetCloseOnExec(fd);
        // The runtime validates that the descriptor denotes a pipe. Ownership stays with ShellPipe.
        using var handle = new Microsoft.Win32.SafeHandles.SafePipeHandle((nint)fd, ownsHandle: false);
        using var pipe = new System.IO.Pipes.AnonymousPipeClientStream(
            writer ? System.IO.Pipes.PipeDirection.Out : System.IO.Pipes.PipeDirection.In, handle);
        var flags = Fcntl(fd, FGetFl, 0);
        if (flags < 0 || (flags & 3) != (writer ? 1 : 0)) throw new IOException("Incorrect control pipe access.");
        var nonBlocking = OperatingSystem.IsMacOS() ? 4 : 0x800;
        if (writer && Fcntl(fd, FSetFl, flags | nonBlocking) < 0) throw new IOException("Invalid control pipe.");
    }

    public static void WriteAll(int fd, byte[] data, CancellationToken token = default)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var offset = 0;
        var slice = data;
        while (offset < data.Length)
        {
            token.ThrowIfCancellationRequested();
            var written = WriteNative(fd, slice, (nuint)slice.Length);
            if (written < 0)
            {
                var err = Marshal.GetLastPInvokeError();
                if (err == 4) continue; // EINTR
                if (err is 35 or 11)
                {
                    // Backpressure must never prevent us from noticing EOF on the other pipe.
                    var pfd = new PollFd { Fd = fd, Events = PollOut };
                    var ready = Poll(ref pfd, 1, 100);
                    if ((ready < 0 && Marshal.GetLastPInvokeError() != 4) ||
                        (pfd.Revents & (PollErr | PollHup | PollNval)) != 0) throw new IOException("Control pipe closed.");
                    continue;
                }
                throw new IOException($"write failed on descriptor {fd} (errno {err}).");
            }
            if (written == 0) throw new IOException($"Short write on descriptor {fd}.");
            offset += (int)written;
            if (offset < data.Length) slice = data[offset..];
        }
    }

    public static void Close(int fd)
    {
        if (OperatingSystem.IsWindows() || fd < 0) return;
        _ = CloseNative(fd);
    }
}
