using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Longe.Agent;

// R-8. Created lazily; never consult an environment file, a shell, or a command line.
// Opening history and rendering configuration do not unlock the keychain.
internal interface IDeviceSecret
{
    bool Available { get; }
    // R-5 / S-13. Production backends provide a non-interactive presence check. The default is for
    // injected stores without a separate metadata API and never retains resolved bytes.
    bool IsPresent()
    {
        if (!Available) return false;
        var bytes=Resolve();
        try { DeviceKeychain.Check(bytes); return true; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    void Save(byte[] value);
    byte[] Resolve();
    void Clear();
}

internal sealed class DeviceKeychain(string partition,string serviceName="ai.longe.workbench.opencode.go",int maxBytes=4096) : IDeviceSecret
{
    private const string Security="/System/Library/Frameworks/Security.framework/Security";
    private const string Core="/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private readonly byte[] service=Wire.Utf8.GetBytes(serviceName);
    private readonly byte[] account=Wire.Utf8.GetBytes(partition);
    private readonly int limit=maxBytes;
    private const int NotFound=-25300;
    public bool Available=>OperatingSystem.IsMacOS();

    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychain,uint serviceSize,byte[] serviceName,
        uint accountSize,byte[] user,out uint length,out IntPtr data,out IntPtr item);
    [DllImport(Security,EntryPoint="SecKeychainFindGenericPassword")]
    private static extern int FindItem(IntPtr keychain,uint serviceSize,byte[] serviceName,
        uint accountSize,byte[] accountName,IntPtr length,IntPtr data,out IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain,uint serviceSize,byte[] serviceName,
        uint accountSize,byte[] user,uint length,byte[] data,IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainItemModifyAttributesAndData(IntPtr item,IntPtr attrs,uint length,byte[] data);
    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(IntPtr attrs,IntPtr data);
    [DllImport(Security)]
    private static extern int SecKeychainItemDelete(IntPtr item);
    [DllImport(Core)]
    private static extern void CFRelease(IntPtr item);

    private byte[] Access(string action,byte[]? bytes=null)
    {
        if (!Available) throw new DeskError("NO_KEYCHAIN");
        IntPtr data=IntPtr.Zero,item=IntPtr.Zero;
        try
        {
            var status=SecKeychainFindGenericPassword(IntPtr.Zero,(uint)service.Length,service,
                (uint)account.Length,account,out var length,out data,out item);
            if (status==NotFound)
            {
                if (action=="clear") return [];
                if (bytes==null) throw new DeskError("NO_CREDENTIAL");
                status=SecKeychainAddGenericPassword(IntPtr.Zero,(uint)service.Length,service,
                    (uint)account.Length,account,(uint)bytes.Length,bytes,IntPtr.Zero);
            }
            else if (status==0 && item!=IntPtr.Zero)
            {
                if (action=="clear") status=SecKeychainItemDelete(item);
                else if (bytes!=null)
                    status=SecKeychainItemModifyAttributesAndData(item,IntPtr.Zero,(uint)bytes.Length,bytes);
                else
                {
                    if (length<1 || length>(uint)limit || data==IntPtr.Zero) throw new DeskError("KEYCHAIN");
                    var value=new byte[(int)length];
                    Marshal.Copy(data,value,0,(int)length);
                    return value;
                }
            }
            else throw new DeskError("KEYCHAIN");
            if (status!=0) throw new DeskError("KEYCHAIN");
            return [];
        }
        finally
        {
            if (data!=IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero,data);
            if (item!=IntPtr.Zero) CFRelease(item);
        }
    }

    // Request an item reference only. Passing null for both password outputs avoids prompting for the key.
    public bool IsPresent()
    {
        if (!Available) return false;
        var status=FindItem(IntPtr.Zero,(uint)service.Length,service,(uint)account.Length,account,
            IntPtr.Zero,IntPtr.Zero,out var item);
        if (item!=IntPtr.Zero) CFRelease(item);
        return status==0 && item!=IntPtr.Zero;
    }

    internal static void Check(byte[] bytes,int maxBytes=4096)
    {
        if (bytes.Length<1 || bytes.Length>maxBytes || bytes.Any(b=>b is <33 or >126)) throw new DeskError("BAD_CREDENTIAL");
    }
    public byte[] Resolve()=>Access("read");
    public void Save(byte[] value)
    {
        try { Check(value,limit); Access("save",value); }
        finally { CryptographicOperations.ZeroMemory(value); }
    }
    public void Clear()=>Access("clear");
}
