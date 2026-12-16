namespace Longe.Agent;

// D-43 / R-33. Ported from longe-legacy 7d9f6a6 (src/Longe.Usage.Runtime/UsageLinkMatcher.cs).
/// <summary>按适配器公开规则判定模型路由能否派生账号；纯函数，不发网络。</summary>
internal static class UsageLinkMatcher
{
    /// <summary>派生前置条件：绝对 HTTPS，或 loopback HTTP；拒绝 userinfo、query 与 fragment。</summary>
    internal static bool IsEligible(Uri baseUrl) =>
        baseUrl.IsAbsoluteUri && baseUrl.UserInfo.Length == 0 && baseUrl.Query.Length == 0 && baseUrl.Fragment.Length == 0
        && (baseUrl.Scheme == Uri.UriSchemeHttps || (baseUrl.Scheme == Uri.UriSchemeHttp && baseUrl.IsLoopback));

    /// <summary>host 不区分大小写相等，路径去尾斜杠后按段命中任一前缀。</summary>
    internal static bool Matches(UsageLinkRule rule, Uri baseUrl)
    {
        if (!string.Equals(rule.Host, baseUrl.Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (rule.PathPrefixes is not { Count: > 0 } prefixes) return true;
        var path = baseUrl.AbsolutePath.TrimEnd('/');
        return prefixes.Any(prefix => IsSegmentPrefix(prefix.TrimEnd('/'), path));
    }

    /// <summary>唯一命中的适配器；无命中返回 null。ValidateCatalog 保证不会多命中。</summary>
    internal static IUsageProvider? Match(IEnumerable<IUsageProvider> providers, Uri baseUrl) =>
        providers.FirstOrDefault(p => p.Definition.Links is { Count: > 0 } rules && rules.Any(rule => Matches(rule, baseUrl)));

    /// <summary>目录级校验：可关联适配器的 Required 字段只有 apiKey；不同适配器同 host 的规则不得互为前缀。</summary>
    internal static void ValidateCatalog(IEnumerable<IUsageProvider> providers)
    {
        var list = providers.ToArray();
        foreach (var provider in list.Where(p => p.Definition.Links is { Count: > 0 } || p.Definition.ExplicitLink))
            if (provider.Definition.Fields.Any(field => field.Required && field.Id != "apiKey"))
                throw new InvalidOperationException($"usage provider \"{provider.Definition.Id}\" cannot link routes: it requires fields other than apiKey");
        var rules = list.SelectMany(p => (p.Definition.Links ?? []).Select(rule => (Owner: p.Definition.Id, Rule: rule))).ToArray();
        for (var i = 0; i < rules.Length; i++)
            for (var j = i + 1; j < rules.Length; j++)
            {
                if (rules[i].Owner == rules[j].Owner || !string.Equals(rules[i].Rule.Host, rules[j].Rule.Host, StringComparison.OrdinalIgnoreCase)) continue;
                var first = rules[i].Rule.PathPrefixes ?? [];
                var second = rules[j].Rule.PathPrefixes ?? [];
                if (first.Count == 0 || second.Count == 0 || first.Any(a => second.Any(b =>
                        IsSegmentPrefix(a.TrimEnd('/'), b.TrimEnd('/')) || IsSegmentPrefix(b.TrimEnd('/'), a.TrimEnd('/')))))
                    throw new InvalidOperationException($"usage link rules overlap on host \"{rules[i].Rule.Host}\" between \"{rules[i].Owner}\" and \"{rules[j].Owner}\"");
            }
    }

    private static bool IsSegmentPrefix(string prefix, string path) =>
        path.Equals(prefix, StringComparison.Ordinal) || path.StartsWith(prefix + "/", StringComparison.Ordinal);
}
