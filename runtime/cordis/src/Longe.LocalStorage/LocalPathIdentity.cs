namespace Longe.LocalStorage;

/// <summary>保存一次 no-follow 路径检查得到的 opaque filesystem identity。</summary>
public sealed class LocalPathIdentity
{
    internal LocalPathIdentity(LocalEntryKind kind, LocalEntry entry)
    {
        Kind = kind;
        Entry = entry;
    }

    internal LocalEntryKind Kind { get; }

    internal LocalEntry Entry { get; }
}
