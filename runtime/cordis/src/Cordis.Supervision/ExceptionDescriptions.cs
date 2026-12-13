namespace Cordis.Supervision;

/// <summary>提供宿主间一致的异常链文本描述。</summary>
public static class ExceptionDescriptions
{
    /// <summary>按异常消息顺序连接外层异常及其全部内部异常。</summary>
    public static string Describe(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var text = new System.Text.StringBuilder(error.Message);
        for (var inner = error.InnerException; inner is not null; inner = inner.InnerException)
            text.Append(" -> ").Append(inner.Message);
        return text.ToString();
    }
}
