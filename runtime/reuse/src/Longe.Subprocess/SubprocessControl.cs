using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Longe.Subprocess;

/// <summary>
/// 子进程一侧的带外控制通道入口（对应 dsh 的 fd 7 / 命名管道交付）：provider
/// 在 spawn 时把通道存在性写进 <see cref="MarkerVariable"/> 环境变量，载荷进程
/// 调用 <see cref="OpenInherited"/> 取回双工字节流。POSIX 上通道固定在 fd
/// <see cref="PosixFd"/> 交付；Windows 上载荷用 <see cref="PipeNameVariable"/>
/// 点名的命名管道回连 host，并先写入 <see cref="TokenVariable"/> 的十六进制
/// 令牌完成归属校验。读取后标记变量即从环境中移除，孙进程不再看到通道坐标。
/// </summary>
public static class SubprocessControl
{
    /// <summary>POSIX 上承载控制通道的固定描述符号。</summary>
    public const int PosixFd = 7;

    /// <summary>标记子进程拥有控制通道的环境变量名；值为 <see cref="MarkerValuePipe"/>。</summary>
    public const string MarkerVariable = "LONGE_SUBPROCESS_CONTROL";

    /// <summary><see cref="MarkerVariable"/> 的通道种类标记：duplex byte pipe。</summary>
    public const string MarkerValuePipe = "pipe";

    /// <summary>Windows 命名管道名（不含 <c>\\.\pipe\</c> 前缀）的环境变量名。</summary>
    public const string PipeNameVariable = "LONGE_SUBPROCESS_CONTROL_PIPE";

    /// <summary>Windows 回连方首先写入管道的归属令牌（64 个十六进制字符）的环境变量名。</summary>
    public const string TokenVariable = "LONGE_SUBPROCESS_CONTROL_TOKEN";

    /// <summary>归属令牌的字节长度：32 字节随机数的十六进制 ASCII 形式。</summary>
    public const int TokenBytes = 64;

    /// <summary>
    /// 打开当前进程继承到的控制通道。无标记时返回 <see langword="null"/>；
    /// 标记存在但坐标不完整或平台不支持时抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    public static Stream? OpenInherited()
    {
        var marker = Environment.GetEnvironmentVariable(MarkerVariable);
        if (marker is null)
        {
            return null;
        }

        var pipeName = Environment.GetEnvironmentVariable(PipeNameVariable);
        var token = Environment.GetEnvironmentVariable(TokenVariable);
        // 标记一经读取即清除：孙进程不得再凭环境变量发现这条通道。
        Environment.SetEnvironmentVariable(MarkerVariable, null);
        Environment.SetEnvironmentVariable(PipeNameVariable, null);
        Environment.SetEnvironmentVariable(TokenVariable, null);

        if (!string.Equals(marker, MarkerValuePipe, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"unsupported {MarkerVariable} value: {marker}");
        }

        if (OperatingSystem.IsWindows())
        {
            return OpenWindowsPipe(pipeName, token);
        }

        return OpenPosixFd();
    }

    /// <summary>
    /// 把 fd <see cref="PosixFd"/> 包装成可读写流；fd 的所有权随之转移给返回的流，
    /// dispose 即关闭描述符。
    /// </summary>
    private static Stream OpenPosixFd()
    {
        var socket = new Socket(new SafeSocketHandle((IntPtr)PosixFd, ownsHandle: true));
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>
    /// 回连 host 创建的命名管道并先写入归属令牌；令牌是 pipe 实例的归属证据，
    /// 同 euid 的抢连者没有令牌会被 host 在校验时拒绝。
    /// </summary>
    private static Stream OpenWindowsPipe(string? pipeName, string? token)
    {
        if (string.IsNullOrEmpty(pipeName)
            || string.IsNullOrEmpty(token)
            || token.Length != TokenBytes)
        {
            throw new InvalidOperationException(
                $"{MarkerVariable}=pipe requires {PipeNameVariable} and a {TokenBytes}-character {TokenVariable}");
        }

        var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);
        try
        {
            client.Connect(30_000);
            var tokenBytes = Encoding.ASCII.GetBytes(token);
            client.Write(tokenBytes, 0, tokenBytes.Length);
            client.Flush();
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
