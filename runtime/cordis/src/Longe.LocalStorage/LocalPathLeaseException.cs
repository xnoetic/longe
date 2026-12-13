namespace Longe.LocalStorage;

/// <summary>表示 exact owner-controlled local file 已被另一位 exclusive lease owner 持有。</summary>
public sealed class LocalPathLeaseException : IOException
{
    internal LocalPathLeaseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
