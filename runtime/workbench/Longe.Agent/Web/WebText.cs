using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Longe.Agent;

// R-5, S-13. A parser with no loader and no script engine. No markup is sent as a fallback.
internal static class WebText
{
    private const int MaxText = 32 * 1024;
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.NonBacktracking);
    private static readonly Regex HiddenStyle = new(@"(?:^|;)\s*(?:display\s*:\s*none|visibility\s*:\s*(?:hidden|collapse)|content-visibility\s*:\s*hidden|(?:opacity|font-size)\s*:\s*0(?:\.0+)?(?:px|em|rem|%)?\s*(?:!important)?\s*(?:;|$))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Rules = new(@"([^{}]+)\{([^{}]*)\}", RegexOptions.NonBacktracking);
    private static readonly Regex Comments = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.NonBacktracking);
    private static readonly Regex SimpleSelector = new(@"^[a-zA-Z0-9_*#.-]+(?:(?:\s*>\s*|\s+)[a-zA-Z0-9_*#.-]+)*$", RegexOptions.NonBacktracking);

    private static string StripComments(string css)
    {
        var plain = Comments.Replace(css, "");
        if (plain.Contains("/*", StringComparison.Ordinal)) throw WebFailure.Unreadable();
        return plain;
    }

    internal static string SearchResults(string body, CancellationToken token)
    {
        using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 24 });
        if (!doc.RootElement.TryGetProperty("web", out var web) || !web.TryGetProperty("results", out var hits) ||
            hits.ValueKind != JsonValueKind.Array) throw WebFailure.Unreadable();
        var result = new StringBuilder();
        foreach (var row in hits.EnumerateArray().Take(8))
        {
            token.ThrowIfCancellationRequested();
            if (!row.TryGetProperty("url", out var url) || !WebTarget.TryParse(url.GetString() ?? "", false, out var source)) continue;
            string Field(string key) => row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? Extract(value.GetString()!, false, token, allowEmpty: true) : "";
            result.AppendLine(Field("title")).AppendLine(source.AbsoluteUri).AppendLine(Field("description")).AppendLine();
            if (result.Length >= MaxText) break;
        }
        return result.Length == 0 ? "没有可显示的搜索结果。" : Limit(result.ToString());
    }

    internal static string Extract(string body, bool plainText, CancellationToken token, bool allowEmpty = false)
    {
        if (plainText) return Limit(body);
        // Cap structure before invoking a DOM parser. Reject pathological tree growth instead of falling back to HTML.
        if (body.Count(c => c == '<') > 20_000) throw WebFailure.Unreadable();
        using var document = new HtmlParser().ParseDocument(body);
        var hidden = new HashSet<IElement>();
        var selectors = 0;
        foreach (var style in document.QuerySelectorAll("style"))
        {
            foreach (Match rule in Rules.Matches(StripComments(style.TextContent)))
            {
                if (!HiddenStyle.IsMatch(rule.Groups[2].Value)) continue;
                foreach (var item in rule.Groups[1].Value.Split(','))
                {
                    token.ThrowIfCancellationRequested();
                    var selector = item.Trim();
                    if (selector.Length is 0 or > 100 || !SimpleSelector.IsMatch(selector) || ++selectors > 64)
                        throw WebFailure.Unreadable();
                    foreach (var el in document.QuerySelectorAll(selector)) hidden.Add(el);
                }
            }
        }
        var text = new StringBuilder();
        if (document.Body != null) Collect(document.Body, 0);
        if (!allowEmpty && text.Length == 0) throw WebFailure.Unreadable();
        return Limit(text.ToString());

        void Collect(INode node, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 128) throw WebFailure.Unreadable();
            if (text.Length >= MaxText) return;
            if (node is IText segment)
            {
                var part = Whitespace.Replace(segment.Data, " ").Trim();
                if (part.Length > 0) text.Append(part).Append(' ');
                return;
            }
            if (node is not IElement el || el.LocalName is "script" or "style" or "noscript" or "template" or "iframe" or
                "object" or "embed" or "svg" or "math" or "form" or "button" or "input" or "textarea" or "canvas" or
                "audio" or "video" or "head" || el.HasAttribute("hidden") || el.HasAttribute("inert") || hidden.Contains(el) ||
                string.Equals(el.GetAttribute("aria-hidden"), "true", StringComparison.OrdinalIgnoreCase) ||
                HiddenStyle.IsMatch(StripComments(el.GetAttribute("style") ?? ""))) return;
            foreach (var child in el.ChildNodes) Collect(child, depth + 1);
            if (el.LocalName is "p" or "div" or "li" or "br" or "h1" or "h2" or "h3" or "tr" or "pre") text.AppendLine();
        }
    }

    private static string Limit(string text) => text.Length > MaxText
        ? Longe.Core.SurrogateSafeClip.KeepHead(text, MaxText) + "\n（后续内容已省略）" : text.Trim();
}
