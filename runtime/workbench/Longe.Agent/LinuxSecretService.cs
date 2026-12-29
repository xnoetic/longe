using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Longe.LocalStorage;

namespace Longe.Agent;

// R-8, W10. Use the installed Secret Service client on a local Linux desktop.
// A project cannot choose the binary, a bus address, attributes or a fallback file.
// The secret travels only through anonymous pipes and is never part of the command.
internal sealed class LinuxSecretService : IDeviceSecret
{
    private const string Client="/usr/bin/secret-tool";
    private const string DefaultService="ai.longe.workbench.opencode.go";
    private const string DefaultLabel="Longe · OpenCode Go";
    private const int DefaultLimit=4096;
    private readonly string service;
    private readonly string label;
    private readonly int limit;
    private readonly string partition;
    private readonly string runtime;
    private readonly Func<ProcessStartInfo,byte[],Task<(int Code,byte[] Bytes,bool Silent)>> execute;
    public bool Available { get; }

    [DllImport("libc")]
    private static extern uint geteuid();

    internal LinuxSecretService(string partition,string serviceName=DefaultService,string itemLabel=DefaultLabel,int maxBytes=DefaultLimit)
        : this(partition,RuntimeDirectory(),(cmd,input)=>RunAsync(cmd,input,maxBytes),serviceName,itemLabel,maxBytes) { }

    // The test double only receives a fixed command descriptor and synthetic bytes.
    internal LinuxSecretService(string partition,string? directory,
        Func<ProcessStartInfo,byte[],Task<(int Code,byte[] Bytes,bool Silent)>> execute,
        string serviceName=DefaultService,string itemLabel=DefaultLabel,int maxBytes=DefaultLimit)
    {
        if (partition.Length!=64 || !partition.All(char.IsAsciiHexDigitLower))
            throw new DeskError("KEYCHAIN");
        this.partition=partition;
        service=serviceName;
        label=itemLabel;
        limit=maxBytes;
        runtime=directory ?? "";
        Available=directory!=null;
        this.execute=execute;
    }

    private static string? RuntimeDirectory()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            var path=$"/run/user/{geteuid()}";
            if (LocalPathProbe.InspectKind(Client)!=LocalPathEntryKind.RegularFile ||
                !LocalPathProbe.Inspect(path).IsTrustedOwnerDirectory ||
                LocalPathProbe.InspectKind(path+"/bus")!=LocalPathEntryKind.Other) return null;
            var mode=File.GetUnixFileMode(Client);
            if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite))!=0 ||
                !mode.HasFlag(UnixFileMode.OtherExecute)) return null;
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private ProcessStartInfo Command(string operation)
    {
        var start=new ProcessStartInfo(Client)
        {
            WorkingDirectory="/", UseShellExecute=false, RedirectStandardInput=true,
            RedirectStandardOutput=true, RedirectStandardError=true
        };
        start.Environment.Clear();
        start.Environment["LANG"]="C.UTF-8";
        start.Environment["XDG_RUNTIME_DIR"]=runtime;
        start.Environment["DBUS_SESSION_BUS_ADDRESS"]="unix:path="+runtime+"/bus";
        start.ArgumentList.Add(operation);
        if (operation=="store") start.ArgumentList.Add("--label="+label);
        foreach (var arg in new[]{"service",service,"account",partition}) start.ArgumentList.Add(arg);
        return start;
    }

    // secret-tool emits the exact value when stdout is a pipe. Never trim extra
    // bytes, accept an unterminated partial read on error, or print stderr.
    internal static async Task<byte[]> ReceiveAsync(Stream output,CancellationToken token,int maxBytes=DefaultLimit)
    {
        var buffer=new byte[maxBytes+1];
        try
        {
            int count=await output.ReadAtLeastAsync(buffer,buffer.Length,false,token).ConfigureAwait(false);
            if (count>maxBytes) throw new DeskError("KEYCHAIN");
            return buffer[..count];
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    // Count the diagnostic bytes and drop them. Their text is never kept or shown.
    private static async Task<bool> SilentAsync(Stream errors,CancellationToken token)
    {
        var scratch=new byte[256];
        var silent=true;
        while (await errors.ReadAsync(scratch,token).ConfigureAwait(false)>0) silent=false;
        return silent;
    }

    private static async Task<(int Code,byte[] Bytes,bool Silent)> RunAsync(ProcessStartInfo command,byte[] input,int maxBytes)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token=deadline.Token;
        using var child=Process.Start(command) ?? throw new DeskError("KEYCHAIN");
        byte[]? output=null;
        try
        {
            var drain=SilentAsync(child.StandardError.BaseStream,token);
            if (input.Length!=0) await child.StandardInput.BaseStream.WriteAsync(input,token).ConfigureAwait(false);
            child.StandardInput.Close();
            output=await ReceiveAsync(child.StandardOutput.BaseStream,token,maxBytes).ConfigureAwait(false);
            await child.WaitForExitAsync(token).ConfigureAwait(false);
            var silent=await drain.ConfigureAwait(false);
            var result=(child.ExitCode,output,silent);
            output=null;
            return result;
        }
        finally
        {
            if (output!=null) CryptographicOperations.ZeroMemory(output);
            if (!child.HasExited) child.Kill();
        }
    }

    private byte[] Access(string operation,byte[]? value=null)
    {
        byte[]? output=null;
        try
        {
            if (!Available) throw new DeskError("NO_KEYCHAIN");
            if (value!=null) DeviceKeychain.Check(value,limit);
            var result=execute(Command(operation),value ?? []).GetAwaiter().GetResult();
            output=result.Bytes;
            // secret-tool lookup exits 1 for a missing item and for a failure. Only a failure writes a diagnostic.
            if (operation=="lookup" && result.Code==1 && result.Silent && output.Length==0)
                throw new DeskError("NO_CREDENTIAL");
            if (result.Code!=0) throw new DeskError("KEYCHAIN");
            if (operation=="search") return output.Length==0 ? [] : [1];
            if (operation!="lookup")
            {
                if (output.Length!=0) throw new DeskError("KEYCHAIN");
                return [];
            }
            if (output.Length==0) throw new DeskError("NO_CREDENTIAL");
            DeviceKeychain.Check(output,limit);
            var bytes=output;
            output=null;
            return bytes; // GoClient clears this buffer after constructing the request.
        }
        catch (Exception e) when (e is Win32Exception or IOException or OperationCanceledException or
            InvalidOperationException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new DeskError("KEYCHAIN");
        }
        finally
        {
            if (value!=null) CryptographicOperations.ZeroMemory(value);
            if (output!=null) CryptographicOperations.ZeroMemory(output);
        }
    }

    // secret-tool search does not unlock a locked collection unless --unlock is requested.
    // Access zeroes the entire response, including any attribute values returned by the local service.
    public bool IsPresent() => Access("search").Length!=0;
    public void Save(byte[] value)=>Access("store",value);
    public byte[] Resolve()=>Access("lookup");
    public void Clear()=>Access("clear");
}
