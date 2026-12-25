using System.Text;

namespace Longe.PerfHarness;

// #236 (M12 01 PR-0): Spec-derived C# lexical BM25 reference benchmark strictly following
// docs/memory-system.md §6.1 (English/numeric/identifier + snake_case/camelCase split + CJK unigrams/bigrams
// + BM25 + category decay + project scope boost + deterministic tie-breaking).
// IMPORTANT: M11 C# BM25 code is NOT yet on main (open PR #222). Reports MUST label this as a
// contract reference benchmark until M11 merges, after which this harness switches to Longe.Agent.Core.

internal sealed record MemoryRow(
    string MemoryId,
    string ScopeKind,
    string ScopeId,
    string Category,
    bool Pinned,
    int SensitivityLevel,
    string Status,
    DateTimeOffset UpdatedAtUtc,
    string TokensText,
    string[] Tokens);

internal sealed record Bm25Hit(string MemoryId, double Score, string ScopeKind, string Category);

internal static class LexicalBm25Reference
{
    private const double K1 = 1.2;
    private const double B = 0.75;
    private const double ProjectBoost = 1.25;

    public static string[] Tokenize(string text)
    {
        var tokens = new List<string>();
        var ascii = new StringBuilder();
        var cjk = new List<char>();

        void FlushAscii()
        {
            if (ascii.Length == 0) return;
            var raw = ascii.ToString();
            ascii.Clear();
            var lower = raw.ToLowerInvariant();
            if (lower.Length > 0) tokens.Add(lower);

            // Split snake_case / camelCase parts for code identifier recall (§6.1).
            var part = new StringBuilder();
            for (var i = 0; i < raw.Length; i++)
            {
                var c = raw[i];
                if (c == '_')
                {
                    if (part.Length > 0)
                    {
                        tokens.Add(part.ToString().ToLowerInvariant());
                        part.Clear();
                    }
                    continue;
                }
                if (i > 0 && char.IsUpper(c) && char.IsLower(raw[i - 1]) && part.Length > 0)
                {
                    tokens.Add(part.ToString().ToLowerInvariant());
                    part.Clear();
                }
                part.Append(c);
            }
            if (part.Length > 0)
            {
                var piece = part.ToString().ToLowerInvariant();
                if (!string.Equals(piece, lower, StringComparison.Ordinal))
                    tokens.Add(piece);
            }
        }

        void FlushCjk()
        {
            if (cjk.Count == 0) return;
            for (var i = 0; i < cjk.Count; i++)
            {
                tokens.Add(cjk[i].ToString());
                if (i + 1 < cjk.Count)
                    tokens.Add($"{cjk[i]}{cjk[i + 1]}");
            }
            cjk.Clear();
        }

        foreach (var ch in text)
        {
            if (IsCjk(ch))
            {
                FlushAscii();
                cjk.Add(ch);
            }
            else if (char.IsLetterOrDigit(ch) || ch == '_')
            {
                FlushCjk();
                ascii.Append(ch);
            }
            else
            {
                FlushAscii();
                FlushCjk();
            }
        }
        FlushAscii();
        FlushCjk();
        return [.. tokens];
    }

    public static string BuildTokensText(string content) => string.Join(' ', Tokenize(content));

    public static IReadOnlyList<Bm25Hit> Search(
        IReadOnlyList<MemoryRow> corpus,
        string query,
        string? boundProjectId,
        int maxSensitivity,
        DateTimeOffset nowUtc,
        int topK = 8)
    {
        var queryTokens = Tokenize(query).Distinct(StringComparer.Ordinal).ToArray();
        if (queryTokens.Length == 0 || topK <= 0)
            return [];

        var eligible = new List<MemoryRow>(corpus.Count);
        foreach (var row in corpus)
        {
            if (!string.Equals(row.Status, "active", StringComparison.Ordinal)) continue;
            if (row.SensitivityLevel > maxSensitivity) continue;
            if (string.Equals(row.ScopeKind, "project", StringComparison.Ordinal))
            {
                if (boundProjectId is null || !string.Equals(row.ScopeId, boundProjectId, StringComparison.Ordinal))
                    continue;
            }
            eligible.Add(row);
        }

        if (eligible.Count == 0)
            return [];

        var totalLen = 0L;
        var df = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var qt in queryTokens) df[qt] = 0;

        var docTerms = new List<Dictionary<string, int>>(eligible.Count);
        foreach (var row in eligible)
        {
            var tf = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var tok in row.Tokens)
                tf[tok] = tf.TryGetValue(tok, out var prev) ? prev + 1 : 1;
            totalLen += row.Tokens.Length;
            foreach (var qt in queryTokens)
                if (tf.ContainsKey(qt)) df[qt]++;
            docTerms.Add(tf);
        }

        var avgDl = totalLen / (double)eligible.Count;
        var idf = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var qt in queryTokens)
        {
            var n = df[qt];
            idf[qt] = n == 0 ? 0.0 : Math.Log(1.0 + (eligible.Count - n + 0.5) / (n + 0.5));
        }

        var scored = new List<(MemoryRow Row, double Score)>();
        for (var i = 0; i < eligible.Count; i++)
        {
            var row = eligible[i];
            var tfMap = docTerms[i];
            var dl = row.Tokens.Length;
            var bm25 = 0.0;
            foreach (var qt in queryTokens)
            {
                if (!tfMap.TryGetValue(qt, out var tf) || tf == 0) continue;
                var denom = tf + K1 * (1.0 - B + B * dl / Math.Max(avgDl, 1.0));
                bm25 += idf[qt] * (tf * (K1 + 1.0)) / denom;
            }
            if (bm25 <= 0.0) continue;

            var ageDays = Math.Max(0.0, (nowUtc - row.UpdatedAtUtc).TotalDays);
            var decay = row.Category switch
            {
                "preference" => 1.0,
                "status" => Math.Pow(2.0, -ageDays / 14.0),
                _ => Math.Pow(2.0, -ageDays / 180.0)
            };
            var scopeWeight = string.Equals(row.ScopeKind, "project", StringComparison.Ordinal) ? ProjectBoost : 1.0;
            scored.Add((row, bm25 * decay * scopeWeight));
        }

        // Zero-keyword / zero-match degradation guard (§6.1 item 4): return empty rather than noise.
        if (scored.Count == 0)
            return [];

        scored.Sort(static (a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            if (byScore != 0) return byScore;
            var byUpdated = b.Row.UpdatedAtUtc.CompareTo(a.Row.UpdatedAtUtc);
            if (byUpdated != 0) return byUpdated;
            return string.CompareOrdinal(a.Row.MemoryId, b.Row.MemoryId);
        });

        var take = Math.Min(topK, scored.Count);
        var hits = new List<Bm25Hit>(take);
        for (var i = 0; i < take; i++)
            hits.Add(new Bm25Hit(scored[i].Row.MemoryId, scored[i].Score, scored[i].Row.ScopeKind, scored[i].Row.Category));
        return hits;
    }

    private static bool IsCjk(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF');
}
