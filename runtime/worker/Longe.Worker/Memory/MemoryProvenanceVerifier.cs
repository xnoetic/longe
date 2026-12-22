using System.Text;
using Longe.Worker.Storage;

namespace Longe.Worker.Memory;

// D-88, D-90 Q4 Option B, R-3 §2, S-4, S-6, A-4, A-6.
// Deterministic programmatic provenance verifier for automatic personal memory writes (`save_memory`).
// Never trusts model self-attestation: verifies `proposedContent` appears verbatim inside the committed
// user-typed (`role == "user"`, see `WorkerEntryKinds.IsTypedByUser`) message at `sourceSeq` in the SAME session. Per R-3 §2 the ONLY normalization is whitespace
// (runs of whitespace collapse to one space, ends trimmed); comparison is ordinal. No Unicode compatibility
// folding and no punctuation stripping, so a model cannot slip punctuation, newlines, markdown fences or
// homoglyphs between the user's words. The text that gets stored is the matched span of the ORIGINAL user
// message (`MatchedOriginal`), never the model-supplied string.

public sealed record MemoryProvenanceResult(
    bool Verified,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? MatchedOriginal = null);

public static class MemoryProvenanceVerifier
{
    public const string ErrorEmptyContent = "PROVENANCE_EMPTY_CONTENT";
    public const string ErrorSourceNotFound = "PROVENANCE_SOURCE_NOT_FOUND";
    public const string ErrorNonUserSource = "PROVENANCE_NON_USER_SOURCE";
    public const string ErrorVerificationFailed = "PROVENANCE_VERIFICATION_FAILED";

    /// <summary>
    /// Whitespace-only normalization (R-3 §2): collapse every whitespace run into one ASCII space and trim.
    /// </summary>
    public static string Normalize(string? text) => CollapseWhitespace(text ?? string.Empty, out _);

    /// <summary>
    /// Programmatically verifies that <paramref name="proposedContent"/> contains at least one letter or digit and
    /// appears verbatim (whitespace-normalized, ordinal) in the committed <c>role == "user"</c> entry at
    /// <c>sourceSeq</c> belonging to <paramref name="expectedSessionId"/> (R-3 §2, D-90 Q4 B). On success
    /// <see cref="MemoryProvenanceResult.MatchedOriginal"/> is the exact span of the user's original text.
    /// </summary>
    public static MemoryProvenanceResult Verify(
        WorkerSessionEntryRecord? sourceEntry,
        string expectedSessionId,
        string? proposedContent)
    {
        var normalizedProposed = Normalize(proposedContent);
        if (!normalizedProposed.Any(char.IsLetterOrDigit))
        {
            return new MemoryProvenanceResult(
                Verified: false,
                ErrorCode: ErrorEmptyContent,
                ErrorMessage: "拟保存的个人记忆正文不能为空（R-3）。");
        }

        if (sourceEntry is null ||
            !string.Equals(sourceEntry.SessionId, expectedSessionId, StringComparison.Ordinal))
        {
            return new MemoryProvenanceResult(
                Verified: false,
                ErrorCode: ErrorSourceNotFound,
                ErrorMessage: "引用的来源消息序号在当前会话中不存在或尚未落盘（R-3）。");
        }

        // Role alone is not enough: only entries that hold text the user typed count, never option text the model wrote.
        if (!string.Equals(sourceEntry.Role, "user", StringComparison.Ordinal) || !WorkerEntryKinds.IsTypedByUser(sourceEntry.Kind))
        {
            return new MemoryProvenanceResult(
                Verified: false,
                ErrorCode: ErrorNonUserSource,
                ErrorMessage: $"个人记忆自动保存只能引用用户本人（role=\"user\"）发言，拒绝来源角色 \"{sourceEntry.Role}\"（R-3、D-90 Q4）。");
        }

        var original = sourceEntry.Content ?? string.Empty;
        var collapsedUser = CollapseWhitespace(original, out var map);
        var at = collapsedUser.IndexOf(normalizedProposed, StringComparison.Ordinal);
        if (at < 0)
        {
            return new MemoryProvenanceResult(
                Verified: false,
                ErrorCode: ErrorVerificationFailed,
                ErrorMessage: "拟保存内容未能逐字匹配该条用户发言原文，已确定性拒收（R-3、D-90 Q4）。");
        }

        // normalizedProposed is trimmed, so its first and last chars are non-space and map to original chars.
        var originalStart = map[at];
        var originalEnd = map[at + normalizedProposed.Length - 1] + 1;
        return new MemoryProvenanceResult(
            Verified: true,
            MatchedOriginal: original[originalStart..originalEnd]);
    }

    /// <summary>
    /// Collapses whitespace runs to one space and trims; <paramref name="map"/>[i] is the index in
    /// <paramref name="text"/> of collapsed char i (for a collapsed space: the first char of its run).
    /// </summary>
    private static string CollapseWhitespace(string text, out List<int> map)
    {
        var sb = new StringBuilder(text.Length);
        map = new List<int>(text.Length);
        var pendingSpaceAt = -1;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 && pendingSpaceAt < 0)
                    pendingSpaceAt = i;
                continue;
            }

            if (pendingSpaceAt >= 0)
            {
                sb.Append(' ');
                map.Add(pendingSpaceAt);
                pendingSpaceAt = -1;
            }

            sb.Append(ch);
            map.Add(i);
        }

        return sb.ToString();
    }
}
