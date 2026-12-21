using System.Text;
using Longe.Worker.Storage;

namespace Longe.Worker.Memory;

// D-88, D-90 Q4 Option B, R-3 §2, S-4, S-6, A-4, A-6.
// Deterministic programmatic provenance verifier for automatic personal memory writes (`save_memory`).
// Never trusts model self-attestation: verifies `proposedContent` appears verbatim (after deterministic
// NFKC + punctuation-strip + whitespace-collapse normalization) inside the committed `role == "user"`
// message at `sourceSeq` in the SAME session.

public sealed record MemoryProvenanceResult(
    bool Verified,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? NormalizedProposed = null);

public static class MemoryProvenanceVerifier
{
    public const string ErrorEmptyContent = "PROVENANCE_EMPTY_CONTENT";
    public const string ErrorSourceNotFound = "PROVENANCE_SOURCE_NOT_FOUND";
    public const string ErrorNonUserSource = "PROVENANCE_NON_USER_SOURCE";
    public const string ErrorVerificationFailed = "PROVENANCE_VERIFICATION_FAILED";

    /// <summary>
    /// Deterministic text normalization: Unicode NFKC, strip common ASCII/CJK punctuation,
    /// collapse whitespace runs into a single ASCII space, and trim.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var nfkc = text.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(nfkc.Length);
        var pendingSpace = false;

        foreach (var ch in nfkc)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0)
                    pendingSpace = true;
                continue;
            }

            if (IsStrippedPunctuation(ch))
                continue;

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Programmatically verifies that <paramref name="proposedContent"/> is non-empty and appears
    /// verbatim as a substring of the committed <c>role == "user"</c> entry at <c>sourceSeq</c>
    /// belonging to <paramref name="expectedSessionId"/> (R-3 §2, D-90 Q4 B).
    /// </summary>
    public static MemoryProvenanceResult Verify(
        WorkerSessionEntryRecord? sourceEntry,
        string expectedSessionId,
        string? proposedContent)
    {
        var normalizedProposed = Normalize(proposedContent);
        if (normalizedProposed.Length == 0)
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

        if (!string.Equals(sourceEntry.Role, "user", StringComparison.Ordinal))
        {
            return new MemoryProvenanceResult(
                Verified: false,
                ErrorCode: ErrorNonUserSource,
                ErrorMessage: $"个人记忆自动保存只能引用用户本人（role=\"user\"）发言，拒绝来源角色 \"{sourceEntry.Role}\"（R-3、D-90 Q4）。");
        }

        var normalizedUserText = Normalize(sourceEntry.Content);
        if (normalizedUserText.Length == 0 ||
            !normalizedUserText.Contains(normalizedProposed, StringComparison.Ordinal))
        {
            return new MemoryProvenanceResult(
                Verified: false,
                ErrorCode: ErrorVerificationFailed,
                ErrorMessage: "拟保存内容未能逐字匹配该条用户发言原文，已确定性拒收（R-3、D-90 Q4）。");
        }

        return new MemoryProvenanceResult(
            Verified: true,
            NormalizedProposed: normalizedProposed);
    }

    private static bool IsStrippedPunctuation(char ch) =>
        char.IsPunctuation(ch) ||
        ch is '`' or '~' or '^' or '+' or '=' or '|' or '<' or '>' or '$' or '￥' or '｜';
}
