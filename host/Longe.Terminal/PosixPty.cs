using System.Runtime.InteropServices;

namespace Longe.Terminal;

/// <summary>
/// S-45. The few POSIX calls behind one interactive terminal. No native helper is compiled or
/// shipped: the child becomes a session leader through posix_spawn, and /bin/sh opens the
/// terminal by name so that it becomes the controlling terminal on both macOS and Linux.
/// </summary>
internal static unsafe class PosixPty
{
    internal const int SigHup=1, SigKill=9;
    private static readonly int SigCont=OperatingSystem.IsMacOS() ? 19 : 18;
    private static readonly int NoCtty=OperatingSystem.IsMacOS() ? 0x20000 : 0x100;
    private static readonly int CloseOnExec=OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    private static readonly int NonBlocking=OperatingSystem.IsMacOS() ? 0x4 : 0x800;
    private const int ReadWrite=2, Exited=4, ByPid=1, Eintr=4;
    private static readonly int KeepZombie=OperatingSystem.IsMacOS() ? 0x20 : 0x1000000;
    private static readonly int Again=OperatingSystem.IsMacOS() ? 35 : 11;

    // $0 is the terminal. Opening it without O_NOCTTY in a fresh session makes it controlling.
    private const string Launcher="exec 0<>\"$0\" 1>&0 2>&0 && exec \"$@\"";

    internal sealed record Spawned(int Master,int Pid);

    internal static Spawned Spawn(string shell,IReadOnlyList<string> args,IReadOnlyDictionary<string,string> env,
        string directory,int cols,int rows)
    {
        var master=open("/dev/ptmx",ReadWrite|NoCtty|CloseOnExec|NonBlocking);
        if (master<0) throw Failed("ptmx");
        var keep=-1;
        try
        {
            if (grantpt(master)!=0 || unlockpt(master)!=0) throw Failed("grant");
            var buffer=stackalloc byte[256];
            if (ptsname_r(master,buffer,256)!=0) throw Failed("name");
            var name=Marshal.PtrToStringUTF8((nint)buffer)!;
            // Stays open here until the child owns a copy: a terminal nobody holds reads as ended.
            keep=open(name,ReadWrite|NoCtty|CloseOnExec);
            if (keep<0) throw Failed("open");
            Resize(keep,cols,rows);
            return new(master,Start(keep,name,shell,args,env,directory));
        }
        catch
        {
            close(master);
            throw;
        }
        finally { if (keep>=0) close(keep); }
    }

    private static int Start(int terminal,string name,string shell,IReadOnlyList<string> args,IReadOnlyDictionary<string,string> env,
        string directory)
    {
        // Larger than either platform's posix_spawn_file_actions_t, posix_spawnattr_t and sigset_t.
        var actions=stackalloc long[128];
        var attributes=stackalloc long[128];
        var every=stackalloc long[32];
        var none=stackalloc long[32];
        var argv=Strings(["sh","-c",Launcher,name,shell,..args]);
        var envp=Strings(env.Select(e=>e.Key+"="+e.Value).ToArray());
        Check(posix_spawn_file_actions_init(actions));
        Check(posix_spawnattr_init(attributes));
        try
        {
            for (var fd=0;fd<=2;fd++) Check(posix_spawn_file_actions_adddup2(actions,terminal,fd));
            Check(posix_spawn_file_actions_addchdir_np(actions,directory));
            // The runtime ignores SIGPIPE and masks others. A shell expects the defaults.
            sigfillset(every);
            sigemptyset(none);
            Check(posix_spawnattr_setsigdefault(attributes,every));
            Check(posix_spawnattr_setsigmask(attributes,none));
            // SETSIGDEF | SETSIGMASK | SETSID, plus CLOEXEC_DEFAULT on macOS.
            Check(posix_spawnattr_setflags(attributes,(short)(OperatingSystem.IsMacOS() ? 0x4|0x8|0x400|0x4000 : 0x4|0x8|0x80)));
            int pid;
            Check(posix_spawn(&pid,"/bin/sh",actions,attributes,argv,envp));
            return pid;
        }
        finally
        {
            posix_spawn_file_actions_destroy(actions);
            posix_spawnattr_destroy(attributes);
            Release(argv);
            Release(envp);
        }
    }

    // Darwin arm64 passes variadic arguments on the stack. A plain declaration of ioctl can succeed
    // and store garbage (longe-legacy finding terminal-window-size-darwin-arm64-ioctl), so use the
    // fixed three-argument entry there.
    internal static void Resize(int fd,int cols,int rows)
    {
        var size=stackalloc ushort[4] {(ushort)rows,(ushort)cols,0,0};
        var result=OperatingSystem.IsMacOS() ? darwin_ioctl(fd,0x80087467,size) : linux_ioctl(fd,0x5414,size);
        if (result!=0) throw Failed("resize");
    }

    /// <summary>Wait up to <paramref name="wait"/> ms. Null: nothing yet. Zero: the terminal is gone.</summary>
    internal static int? Read(int fd,Span<byte> target,int wait)
    {
        if (!Ready(fd,1,wait)) return null;
        fixed (byte* p=target)
        {
            var n=read(fd,p,target.Length);
            if (n>=0) return (int)n;
            var error=Marshal.GetLastPInvokeError();
            return error==Again || error==Eintr ? null : 0;
        }
    }

    /// <summary>Bytes taken, zero when the program is not reading yet, -1 when the terminal is gone.</summary>
    internal static int Write(int fd,ReadOnlySpan<byte> source,int wait)
    {
        if (!Ready(fd,4,wait)) return 0;
        fixed (byte* p=source)
        {
            var n=write(fd,p,source.Length);
            if (n>=0) return (int)n;
            var error=Marshal.GetLastPInvokeError();
            return error==Again || error==Eintr ? 0 : -1;
        }
    }

    private static bool Ready(int fd,short events,int wait)
    {
        var entry=new PollEntry {Fd=fd,Events=events};
        // Hang-up and error also count: the following call reports them.
        return poll(&entry,1,wait)>0;
    }

    /// <summary>Blocks until the leader ends but leaves it unreaped, so its session number stays reserved.</summary>
    internal static void WaitForExit(int pid)
    {
        var info=stackalloc byte[256];
        while (waitid(ByPid,(uint)pid,info,Exited|KeepZombie)!=0 && Marshal.GetLastPInvokeError()==Eintr) { }
    }

    internal static int? Reap(int pid)
    {
        int status,result;
        do result=waitpid(pid,&status,0);
        while (result<0 && Marshal.GetLastPInvokeError()==Eintr);
        if (result!=pid) return null;
        return (status&0x7f)==0 ? status>>8&0xff : 128+(status&0x7f);
    }

    /// <summary>
    /// Members of one session, except its leader. Only call while the leader is still unreaped:
    /// until then the number cannot belong to anyone else, so no unrelated process can match.
    /// </summary>
    internal static int[] Members(int session)=>
        Processes().Where(pid=>pid!=session && getsid(pid)==session).ToArray();

    internal static void Signal(int session,int number)
    {
        foreach (var pid in Members(session))
        {
            if (getsid(pid)!=session) continue;
            kill(pid,number);
            // A stopped job cannot act on a hang-up until it continues.
            if (number==SigHup) kill(pid,SigCont);
        }
    }

    internal static void SignalLeader(int pid,int number)
    {
        kill(pid,number);
        if (number==SigHup) kill(pid,SigCont);
    }

    internal static int Foreground(int master)=>tcgetpgrp(master);
    internal static void Close(int fd)=>close(fd);

    private static int[] Processes()
    {
        if (!OperatingSystem.IsMacOS())
            return Directory.EnumerateDirectories("/proc").Select(Path.GetFileName)
                .Select(n=>int.TryParse(n,out var id) ? id : 0).Where(id=>id>0).ToArray();
        var count=proc_listallpids(null,0);
        if (count<=0) return [];
        var ids=new int[count+256];
        fixed (int* p=ids) count=proc_listallpids(p,ids.Length*sizeof(int));
        return ids.AsSpan(0,Math.Clamp(count,0,ids.Length)).ToArray();
    }

    private static void Check(int error)
    {
        if (error!=0) throw new IOException("Terminal unavailable: spawn "+error);
    }
    private static IOException Failed(string step)=>new("Terminal unavailable: "+step+" "+Marshal.GetLastPInvokeError());

    private static byte** Strings(string[] values)
    {
        var list=(byte**)NativeMemory.AllocZeroed((nuint)(values.Length+1),(nuint)sizeof(byte*));
        for (var i=0;i<values.Length;i++) list[i]=(byte*)Marshal.StringToCoTaskMemUTF8(values[i]);
        return list;
    }
    private static void Release(byte** list)
    {
        for (var p=list;*p!=null;p++) Marshal.FreeCoTaskMem((nint)(*p));
        NativeMemory.Free(list);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollEntry { internal int Fd; internal short Events; internal short Seen; }

    [DllImport("libc",SetLastError=true)] private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path,int flags);
    [DllImport("libc",SetLastError=true)] private static extern int close(int fd);
    [DllImport("libc",SetLastError=true)] private static extern nint read(int fd,byte* data,nint size);
    [DllImport("libc",SetLastError=true)] private static extern nint write(int fd,byte* data,nint size);
    [DllImport("libc",SetLastError=true)] private static extern int poll(PollEntry* entries,nuint count,int wait);
    [DllImport("libc",SetLastError=true)] private static extern int grantpt(int fd);
    [DllImport("libc",SetLastError=true)] private static extern int unlockpt(int fd);
    [DllImport("libc",SetLastError=true)] private static extern int ptsname_r(int fd,byte* name,nint size);
    [DllImport("libc",EntryPoint="__ioctl",SetLastError=true)] private static extern int darwin_ioctl(int fd,ulong request,ushort* size);
    [DllImport("libc",EntryPoint="ioctl",SetLastError=true)] private static extern int linux_ioctl(int fd,ulong request,ushort* size);
    [DllImport("libc",SetLastError=true)] private static extern int tcgetpgrp(int fd);
    [DllImport("libc",SetLastError=true)] private static extern int getsid(int pid);
    [DllImport("libc",SetLastError=true)] private static extern int kill(int pid,int number);
    [DllImport("libc",SetLastError=true)] private static extern int waitid(int kind,uint id,byte* info,int options);
    [DllImport("libc",SetLastError=true)] private static extern int waitpid(int pid,int* status,int options);
    [DllImport("libproc",SetLastError=true)] private static extern int proc_listallpids(int* buffer,int size);
    [DllImport("libc")] private static extern int sigfillset(void* set);
    [DllImport("libc")] private static extern int sigemptyset(void* set);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_init(void* actions);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_destroy(void* actions);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_adddup2(void* actions,int from,int to);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_addchdir_np(void* actions,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport("libc")] private static extern int posix_spawnattr_init(void* attributes);
    [DllImport("libc")] private static extern int posix_spawnattr_destroy(void* attributes);
    [DllImport("libc")] private static extern int posix_spawnattr_setflags(void* attributes,short flags);
    [DllImport("libc")] private static extern int posix_spawnattr_setsigdefault(void* attributes,void* set);
    [DllImport("libc")] private static extern int posix_spawnattr_setsigmask(void* attributes,void* set);
    [DllImport("libc")] private static extern int posix_spawn(int* pid,[MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        void* actions,void* attributes,byte** argv,byte** envp);
}
