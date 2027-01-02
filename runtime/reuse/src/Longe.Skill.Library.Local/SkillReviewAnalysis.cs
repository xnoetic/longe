using System.Text;

namespace Longe.Skill.Library.Local;

/// <summary>Skills R-13. One document, one content digest. No path or excerpt survives the scan.</summary>
internal sealed class SkillReviewAnalysis
{
    private readonly Dictionary<string, SkillReviewFacts> _facts = new(StringComparer.Ordinal);

    internal SkillReviewFacts Measure(string digest, string text, SkillDocument parsed, long bytes)
    {
        if (_facts.TryGetValue(digest, out var existing)) return existing;
        if (_facts.Count >= 4096) _facts.Clear(); // same bound as discovery
        var signals = new List<string>();
        if (parsed.Name == null) signals.Add("缺少名称");
        if (parsed.Description == null) signals.Add("缺少说明");
        if (string.IsNullOrWhiteSpace(parsed.Body)) signals.Add("正文为空");
        if (bytes > 128 * 1024) signals.Add("正文超出读取上限");

        var repeated = 0;
        var placeholder = IsPlaceholder(parsed.Description.AsSpan());
        var seen = new HashSet<string>(StringComparer.Ordinal);
        char fence = default;
        int width = 0;
        foreach (var raw in parsed.Body.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty) continue;
            if (line[0] is '`' or '~')
            {
                var length = line.Length - line.TrimStart(line[0]).Length;
                if (length >= 3)
                {
                    if (fence == default) (fence, width) = (line[0], length);
                    else if (line[0] == fence && length >= width && length == line.Length) fence = default;
                    continue;
                }
            }
            if (fence != default || line[0] is '#' or '|' or '>' || raw.StartsWith("    ") || raw[0] == '	') continue;
            if (line.Length > 1 && line[0] is ('-' or '*' or '+') && char.IsWhiteSpace(line[1])) line = line[2..].TrimStart();
            placeholder |= IsPlaceholder(line);
            // Repeated punctuation, dividers, short labels and example code are poor evidence.
            if (line.Length < 8 || Units(line, lettersOnly: true) < 32) continue;
            if (!seen.Add(line.ToString())) repeated += Units(line);
        }
        if (placeholder) signals.Add("有占位内容");
        if (repeated > 0) signals.Add("重复指令");
        return _facts[digest] = new SkillReviewFacts((Units(text) + 3) / 4, (repeated + 3) / 4, signals.AsReadOnly());
    }

    // Same rough scale as AcpReplayBudget: four ASCII characters or one non-ASCII rune
    // per token. No provider tokenizer, message overhead, billing or savings implied.
    private static int Units(ReadOnlySpan<char> text, bool lettersOnly = false)
    {
        var units = 0;
        foreach (var rune in text.EnumerateRunes())
            if (!lettersOnly || Rune.IsLetter(rune)) units += rune.IsAscii ? 1 : 4;
        return units;
    }

    private static bool IsPlaceholder(ReadOnlySpan<char> line) =>
        line.Equals("TODO", StringComparison.OrdinalIgnoreCase) || line.Equals("TBD", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("TODO:", StringComparison.OrdinalIgnoreCase) || line.StartsWith("[TODO", StringComparison.OrdinalIgnoreCase) ||
        line is "待填写" or "待补充" or "待完善";
}
