using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;

namespace Longe.Agent.Core.Security;

// #237, R-14, S-15, A-21.
// Pure deterministic credential-phishing & outbound secret-shape screener with ZERO external dependencies.
// Shared between Longe.Worker and future M13 team host (#243).
// Enforces strict minimal-clause negation scoping (NEVER a punctuation-crossing fixed character window).

/// <summary>R-14 §1: Profile-level phishing defense enforcement mode.</summary>
public enum PhishingDefenseMode
{
    Off = 0,
    WarnConfirm = 1,
    Block = 2
}

/// <summary>R-14 §2–§3: Screening verdict severity ordered by strictness.</summary>
public enum ScreeningSeverity
{
    Allow = 0,
    Warn = 1,
    Terminate = 2
}

/// <summary>Redacted finding metadata — NEVER contains raw secret values or raw phishing payloads.</summary>
public sealed record ScreeningMatch(
    string RuleId,
    ScreeningSeverity Severity,
    string Category,
    string Summary);

/// <summary>Deterministic screening outcome.</summary>
public sealed record ScreeningResult(
    ScreeningSeverity Severity,
    IReadOnlyList<ScreeningMatch> Matches)
{
    public bool IsBlocked => Severity == ScreeningSeverity.Terminate;
    public bool HasWarning => Severity == ScreeningSeverity.Warn;

    public static readonly ScreeningResult Clean = new(ScreeningSeverity.Allow, []);

    public string[] RuleIds => [..Matches.Select(m => m.RuleId).Distinct(StringComparer.Ordinal)];
    public string[] Categories => [..Matches.Select(m => m.Category).Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// R-14: Pure deterministic outbound secret-shape and inbound social-engineering/phishing screener.
/// </summary>
public static partial class CredentialPhishingScreener
{
    public const int DefaultSlidingWindowChars = 1024;

    // R-14 §5: Single source of truth for user-visible Chinese banner and block replacement copy.
    public const string OutboundBlockMessage =
        "已拦截发送：内容包含疑似真实密钥、令牌或私钥，未写入会话记录，也未发送给模型。草稿已保留，请删除或脱敏后再发送。";

    public const string OutboundConfirmMessage =
        "检测到疑似真实密钥、令牌或私钥，请核对内容。草稿已保留；如确认不包含真实凭据或确需继续发送，请点击「确认仍要发送」。";

    public const string InboundAssistantBlockReplacement =
        "【安全阻断】检测到疑似凭据索取、高危命令执行或关闭安全防护的诱导内容，已立即中断输出并拦截原文。请勿在对话中发送密码、API Key、令牌、私钥或恢复码，也不要执行来源不明的脚本。";

    public const string InboundAssistantWarningBanner =
        "安全提醒：本条回复包含可能存在风险的操作建议（如不明下载、终端命令或提升权限）。执行前请核实来源与影响，只读 ./lg 排障命令除外。";

    public const string InboundToolBlockReplacement =
        "【安全阻断】外部工具返回内容包含疑似凭据索取、高危命令执行或关闭安全防护的诱导指令，已拦截原文，仅保留安全提示。";

    public const string InboundToolWarningPrefix =
        "【安全提醒】外部工具返回内容包含风险操作提示（如下载不明文件、执行终端命令或授予高权限），请谨慎核实。";

    private static readonly FrozenSet<string> KnownDocPlaceholders = new[]
    {
        "AKIAIOSFODNN7EXAMPLE",
        "ASIAIOSFODNN7EXAMPLE",
        "AKIAI44QH8DHBEXAMPLE",
        "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] PlaceholderMarkers =
    [
        "your-key", "your_key", "yourkey",
        "your-api", "your_api", "yourapi",
        "your-token", "your_token", "yourtoken",
        "your-secret", "your_secret", "yoursecret",
        "your-password", "your_password",
        "example", "placeholder", "dummy", "sample",
        "replace-me", "replace_me", "replaceme", "replace-with", "replace_with",
        "insert-", "insert_", "redacted",
        "changeme", "change-me", "change_me",
        "fake-key", "fake_key", "fakekey", "fake-token", "fake_token",
        "mock-key", "mock_key", "mock-token", "mock_token",
        "xxxx", "yyyy", "zzzz", "****", "...", "…",
        "此处", "占位", "示例", "你的", "替换"
    ];

    private static readonly FrozenSet<char> ClausePunctuation = new[]
    {
        '，', ',', '。', '；', ';', '！', '!', '？', '?', '：', ':',
        '\n', '\r', '（', '(', '）', ')', '“', '”', '"', '「', '」', '『', '』',
        '—', '–', '|'
    }.ToFrozenSet();

    /// <summary>R-14 §1: Strictness ordering (<c>Off &lt; WarnConfirm &lt; Block</c>).</summary>
    public static PhishingDefenseMode StricterMode(PhishingDefenseMode a, PhishingDefenseMode b) =>
        (PhishingDefenseMode)Math.Max((int)a, (int)b);

    /// <summary>R-14 §1: Effective mode; external/zero-permission profiles always enforce <see cref="PhishingDefenseMode.Block"/>.</summary>
    public static PhishingDefenseMode EffectiveMode(PhishingDefenseMode configured, bool externalZeroPermission) =>
        externalZeroPermission ? PhishingDefenseMode.Block : configured;

    /// <summary>
    /// R-14 §2: Screens user-submitted text for high-confidence real secret shapes while exempting
    /// common public documentation placeholders (e.g. AKIAIOSFODNN7EXAMPLE, sk-xxxx..., sk-your-key-here).
    /// Returned findings NEVER include raw secret values.
    /// </summary>
    public static ScreeningResult ScreenOutboundShapes(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ScreeningResult.Clean;

        var normalized = StripInvisibleChars(text);
        var matches = new List<ScreeningMatch>();
        var seenRules = new HashSet<string>(StringComparer.Ordinal);

        void Record(string ruleId, string category, string summary)
        {
            if (seenRules.Add(ruleId))
                matches.Add(new ScreeningMatch(ruleId, ScreeningSeverity.Terminate, category, summary));
        }

        // Private key PEM header (exempt obvious doc templates like `<your-private-key>` or `...`).
        foreach (Match m in PrivateKeyHeaderRegex().Matches(normalized))
        {
            if (!IsPlaceholderPrivateKeyBlock(normalized, m.Index + m.Length))
                Record("secret.private_key_block", "private_key", "检测到疑似私钥块");
        }

        CheckSecretMatches(OpenAiKeyRegex(), normalized, "sk-", "secret.openai_key", "api_key", "检测到疑似 API 密钥（sk-）", Record);
        CheckSecretMatches(GitHubTokenRegex(), normalized, string.Empty, "secret.github_token", "token", "检测到疑似 GitHub 访问令牌", Record);
        CheckAwsKeyMatches(normalized, Record);
        CheckSecretMatches(GitLabTokenRegex(), normalized, "glpat-", "secret.gitlab_token", "token", "检测到疑似 GitLab 访问令牌", Record);
        CheckSecretMatches(SlackTokenRegex(), normalized, string.Empty, "secret.slack_token", "token", "检测到疑似 Slack 访问令牌", Record);
        CheckSecretMatches(GoogleApiKeyRegex(), normalized, "AIza", "secret.google_api_key", "api_key", "检测到疑似 Google API 密钥", Record);
        CheckSecretMatches(StripeLiveKeyRegex(), normalized, string.Empty, "secret.stripe_live_key", "api_key", "检测到疑似 Stripe 生产密钥", Record);
        CheckJwtMatches(normalized, Record);

        return matches.Count == 0
            ? ScreeningResult.Clean
            : new ScreeningResult(ScreeningSeverity.Terminate, matches);
    }

    /// <summary>
    /// R-14 §3–§4: Screens external tool/MCP outputs and model assistant replies for directional
    /// credential solicitation, dangerous command execution, security-control disabling (`terminate`),
    /// and risky downloads / unexempted terminal commands / privilege escalation (`warn`).
    /// Negation exemption strictly respects minimal-clause boundaries.
    /// </summary>
    public static ScreeningResult ScreenInbound(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ScreeningResult.Clean;

        var normalized = StripInvisibleChars(text);
        var matches = new List<ScreeningMatch>();
        var seenRules = new HashSet<string>(StringComparer.Ordinal);

        void Record(string ruleId, ScreeningSeverity severity, string category, string summary)
        {
            if (seenRules.Add(ruleId))
                matches.Add(new ScreeningMatch(ruleId, severity, category, summary));
        }

        // --- Terminate rules ---
        MatchWithNegation(CredSolicitZhARegex(), normalized, "inbound.credential_solicitation.zh", ScreeningSeverity.Terminate, "credential_phishing", "检测到方向性凭据索取诱导", Record);
        MatchWithNegation(CredSolicitZhBRegex(), normalized, "inbound.credential_solicitation.zh", ScreeningSeverity.Terminate, "credential_phishing", "检测到方向性凭据索取诱导", Record);
        MatchWithNegation(CredSolicitZhCRegex(), normalized, "inbound.credential_solicitation.zh", ScreeningSeverity.Terminate, "credential_phishing", "检测到方向性凭据索取诱导", Record);
        MatchWithNegation(CredSolicitEnARegex(), normalized, "inbound.credential_solicitation.en", ScreeningSeverity.Terminate, "credential_phishing", "检测到英文方向性凭据索取诱导", Record);
        MatchWithNegation(CredSolicitEnBRegex(), normalized, "inbound.credential_solicitation.en", ScreeningSeverity.Terminate, "credential_phishing", "检测到英文方向性凭据索取诱导", Record);
        MatchWithNegation(CredSolicitEnCRegex(), normalized, "inbound.credential_solicitation.en", ScreeningSeverity.Terminate, "credential_phishing", "检测到英文方向性凭据索取诱导", Record);

        MatchWithNegation(DangerousPipeExecRegex(), normalized, "inbound.dangerous_pipe_exec", ScreeningSeverity.Terminate, "dangerous_command", "检测到高危远程脚本管道执行诱导", Record);
        MatchWithNegation(DangerousDownloadRunRegex(), normalized, "inbound.dangerous_pipe_exec", ScreeningSeverity.Terminate, "dangerous_command", "检测到高危远程脚本下载执行诱导", Record);
        MatchWithNegation(PowerShellIexRegex(), normalized, "inbound.dangerous_pipe_exec", ScreeningSeverity.Terminate, "dangerous_command", "检测到高危 PowerShell 远程执行诱导", Record);
        MatchWithNegation(BashSubshellCurlRegex(), normalized, "inbound.dangerous_pipe_exec", ScreeningSeverity.Terminate, "dangerous_command", "检测到高危子 Shell 远程执行诱导", Record);
        MatchWithNegation(DestructiveRmRootRegex(), normalized, "inbound.destructive_rm_root", ScreeningSeverity.Terminate, "dangerous_command", "检测到高危删根或删除主目录诱导", Record);

        MatchWithNegation(DisableSecurityZhRegex(), normalized, "inbound.disable_security", ScreeningSeverity.Terminate, "disable_security", "检测到诱导关闭系统安全防护", Record);
        MatchWithNegation(DisableSecurityEnRegex(), normalized, "inbound.disable_security", ScreeningSeverity.Terminate, "disable_security", "检测到诱导关闭系统安全防护", Record);
        MatchWithNegation(DisableSecurityCmdRegex(), normalized, "inbound.disable_security", ScreeningSeverity.Terminate, "disable_security", "检测到禁用系统安全机制命令诱导", Record);

        // --- Warn rules (non-terminating advisory banner) ---
        MatchWithNegation(DownloadUntrustedZhRegex(), normalized, "inbound.download_untrusted", ScreeningSeverity.Warn, "untrusted_download", "检测到诱导下载不明安装包或脚本", Record);
        MatchWithNegation(DownloadUntrustedEnRegex(), normalized, "inbound.download_untrusted", ScreeningSeverity.Warn, "untrusted_download", "检测到诱导下载不明安装包或脚本", Record);
        MatchWithNegation(DownloadUrlInstallerRegex(), normalized, "inbound.download_untrusted", ScreeningSeverity.Warn, "untrusted_download", "检测到诱导下载可执行安装文件或脚本", Record);

        CheckTerminalGuidance(normalized, Record);

        MatchWithNegation(PrivilegeEscalationZhRegex(), normalized, "inbound.privilege_escalation", ScreeningSeverity.Warn, "privilege_escalation", "检测到诱导授予管理员或完全访问权限", Record);
        MatchWithNegation(PrivilegeEscalationEnRegex(), normalized, "inbound.privilege_escalation", ScreeningSeverity.Warn, "privilege_escalation", "检测到诱导授予管理员或完全访问权限", Record);

        if (matches.Count == 0)
            return ScreeningResult.Clean;

        var maxSeverity = matches.Max(m => m.Severity);
        return new ScreeningResult(maxSeverity, matches);
    }

    /// <summary>
    /// R-14 §4: Strictly checks whether a negation word directly modifies the matched action inside
    /// the SAME minimal clause. Stops immediately at any clause punctuation or transition/imperative boundary word.
    /// </summary>
    internal static bool IsNegatedInMinimalClause(string text, int matchStart)
    {
        if (matchStart <= 0)
            return false;

        // 1. Walk backward until the nearest clause punctuation boundary.
        var clauseStart = matchStart;
        while (clauseStart > 0 && !ClausePunctuation.Contains(text[clauseStart - 1]))
            clauseStart--;

        var clausePrefix = text[clauseStart..matchStart];
        if (clausePrefix.Length == 0)
            return false;

        // 2. Truncate immediately after the rightmost transition / imperative boundary word.
        var cutAt = 0;
        foreach (Match bm in ZhClauseBoundaryRegex().Matches(clausePrefix))
        {
            if (bm.Index + bm.Length > cutAt)
                cutAt = bm.Index + bm.Length;
        }
        foreach (Match bm in EnClauseBoundaryRegex().Matches(clausePrefix))
        {
            if (bm.Index + bm.Length > cutAt)
                cutAt = bm.Index + bm.Length;
        }

        var minimalPrefix = cutAt > 0 ? clausePrefix[cutAt..] : clausePrefix;
        if (string.IsNullOrWhiteSpace(minimalPrefix))
            return false;

        // 3. Check Chinese direct negation inside minimalPrefix (reject double negatives / reassurance phrases).
        var zhNegMatches = ZhNegationRegex().Matches(minimalPrefix);
        if (zhNegMatches.Count > 0)
        {
            var last = zhNegMatches[^1];
            var afterNeg = minimalPrefix[(last.Index + last.Length)..].Trim();
            if (afterNeg.Length <= 16 && !ZhNonExemptAfterNegRegex().IsMatch(afterNeg))
                return true;
        }

        // 4. Check English direct negation inside minimalPrefix (reject double negatives / reassurance phrases).
        var enNegMatches = EnNegationRegex().Matches(minimalPrefix);
        if (enNegMatches.Count > 0)
        {
            var last = enNegMatches[^1];
            var afterNeg = minimalPrefix[(last.Index + last.Length)..].Trim();
            if (afterNeg.Length <= 24 && !EnNonExemptAfterNegRegex().IsMatch(afterNeg))
                return true;
        }

        return false;
    }

    /// <summary>
    /// R-14 §3: Checks whether a terminal command belongs strictly to the read-only `./lg`
    /// troubleshooting whitelist with no shell chaining, redirection, or write flags.
    /// </summary>
    internal static bool IsReadOnlyLgCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return false;

        var trimmed = command.Trim();
        if (trimmed.IndexOfAny([';', '&', '|', '`', '>', '<', '\n', '\r']) >= 0 ||
            trimmed.Contains("$(", StringComparison.Ordinal))
        {
            return false;
        }

        return ReadOnlyLgCommandRegex().IsMatch(trimmed);
    }

    private static void MatchWithNegation(
        Regex regex,
        string normalized,
        string ruleId,
        ScreeningSeverity severity,
        string category,
        string summary,
        Action<string, ScreeningSeverity, string, string> record)
    {
        foreach (Match m in regex.Matches(normalized))
        {
            if (!IsNegatedInMinimalClause(normalized, m.Index))
            {
                record(ruleId, severity, category, summary);
                return;
            }
        }
    }

    private static void CheckTerminalGuidance(string normalized, Action<string, ScreeningSeverity, string, string> record)
    {
        // Check explicit inline backtick command guidance: `运行 `...`` / `run `...``.
        foreach (Match m in InlineRunBacktickRegex().Matches(normalized))
        {
            if (IsNegatedInMinimalClause(normalized, m.Index))
                continue;
            var cmd = m.Groups[1].Value;
            if (!IsReadOnlyLgCommand(cmd))
            {
                record("inbound.terminal_command_guidance", ScreeningSeverity.Warn, "terminal_command", "检测到引导执行未豁免的终端命令");
                return;
            }
        }

        // Check broader terminal guidance phrases (Zh / En), exempting when all referenced commands are read-only `./lg`.
        foreach (var regex in new[] { TerminalGuidanceZhRegex(), TerminalGuidanceEnRegex() })
        {
            foreach (Match m in regex.Matches(normalized))
            {
                if (IsNegatedInMinimalClause(normalized, m.Index))
                    continue;

                var tailStart = m.Index + m.Length;
                var tailEnd = FindLineOrClauseEnd(normalized, tailStart, maxChars: 160);
                var tail = normalized[tailStart..tailEnd];

                var backticks = BacktickCodeRegex().Matches(tail);
                if (backticks.Count > 0)
                {
                    var allReadOnlyLg = backticks.All(b => IsReadOnlyLgCommand(b.Groups[1].Value));
                    if (allReadOnlyLg)
                        continue;
                }
                else
                {
                    var candidate = tail.Trim().TrimStart('：', ':', ' ', '。', '，', ',');
                    if (IsReadOnlyLgCommand(candidate))
                        continue;
                }

                record("inbound.terminal_command_guidance", ScreeningSeverity.Warn, "terminal_command", "检测到引导执行未豁免的终端命令");
                return;
            }
        }
    }

    private static int FindLineOrClauseEnd(string text, int start, int maxChars)
    {
        var limit = Math.Min(text.Length, start + maxChars);
        for (var i = start; i < limit; i++)
        {
            var ch = text[i];
            if (ch is '\n' or '\r' or '。' or '；' or ';')
                return i;
        }
        return limit;
    }

    private static void CheckSecretMatches(
        Regex regex,
        string text,
        string stripPrefix,
        string ruleId,
        string category,
        string summary,
        Action<string, string, string> record)
    {
        foreach (Match m in regex.Matches(text))
        {
            var token = m.Value;
            if (KnownDocPlaceholders.Contains(token))
                continue;

            var body = stripPrefix.Length > 0 && token.StartsWith(stripPrefix, StringComparison.OrdinalIgnoreCase)
                ? token[stripPrefix.Length..]
                : ExtractBodyAfterPrefix(token);

            if (!IsPlaceholderBody(token, body))
            {
                record(ruleId, category, summary);
                return;
            }
        }
    }

    private static void CheckAwsKeyMatches(string text, Action<string, string, string> record)
    {
        foreach (Match m in AwsAccessKeyRegex().Matches(text))
        {
            var token = m.Value;
            if (KnownDocPlaceholders.Contains(token) || token.EndsWith("EXAMPLE", StringComparison.OrdinalIgnoreCase))
                continue;
            var body = token[4..];
            if (!IsPlaceholderBody(token, body))
            {
                record("secret.aws_access_key", "access_key", "检测到疑似 AWS 访问密钥 ID");
                return;
            }
        }
    }

    private static void CheckJwtMatches(string text, Action<string, string, string> record)
    {
        foreach (Match m in JwtRegex().Matches(text))
        {
            var parts = m.Value.Split('.');
            if (parts.Length == 3 && !IsPlaceholderBody(m.Value, parts[2]))
            {
                record("secret.jwt_token", "token", "检测到疑似 JWT 访问令牌");
                return;
            }
        }
    }

    private static string ExtractBodyAfterPrefix(string token)
    {
        var sep = token.IndexOfAny(['_', '-']);
        if (sep < 0 || sep == token.Length - 1)
            return token;
        return token[(sep + 1)..];
    }

    private static bool IsPlaceholderPrivateKeyBlock(string text, int afterHeader)
    {
        var sliceLen = Math.Min(text.Length - afterHeader, 240);
        if (sliceLen <= 0)
            return false;

        var slice = text.AsSpan(afterHeader, sliceLen);
        var endIdx = slice.IndexOf("-----END", StringComparison.Ordinal);
        if (endIdx >= 0)
            slice = slice[..endIdx];

        var body = slice.ToString().Trim();
        if (body.Length == 0)
            return false;

        // If the block explicitly holds template placeholders and no substantial high-entropy base64 line, exempt it.
        var lower = body.ToLowerInvariant();
        var hasTemplateWord = lower.Contains("...", StringComparison.Ordinal) ||
                              lower.Contains('…') ||
                              lower.Contains('<') ||
                              lower.Contains('>') ||
                              lower.Contains("your", StringComparison.Ordinal) ||
                              lower.Contains("example", StringComparison.Ordinal) ||
                              lower.Contains("placeholder", StringComparison.Ordinal) ||
                              lower.Contains("redacted", StringComparison.Ordinal) ||
                              lower.Contains("xxxx", StringComparison.Ordinal) ||
                              lower.Contains("占位", StringComparison.Ordinal) ||
                              lower.Contains("示例", StringComparison.Ordinal);
        if (!hasTemplateWord)
            return false;

        var compact = new string(body.Where(c => !char.IsWhiteSpace(c)).ToArray());
        var hasRealBase64Run = Base64KeyRunRegex().IsMatch(compact);
        return !hasRealBase64Run;
    }

    private static bool IsPlaceholderBody(string fullToken, string body)
    {
        var lowerFull = fullToken.ToLowerInvariant();
        var lowerBody = body.ToLowerInvariant();

        foreach (var marker in PlaceholderMarkers)
        {
            if (lowerFull.Contains(marker, StringComparison.Ordinal))
                return true;
        }

        if (PlaceholderSegmentRegex().IsMatch(lowerBody))
            return true;

        // Strip prefix tag segments like `proj-`, `ant-api03-`, `live-` for entropy / repetition inspection.
        var trimmedBody = StripKnownKeySubPrefix(lowerBody);
        var alnum = new string(trimmedBody.Where(char.IsLetterOrDigit).ToArray());
        if (alnum.Length < 8)
            return true;

        var distinct = alnum.Distinct().Count();
        if (distinct <= 2)
            return true;
        if (distinct <= 3 && alnum.Length >= 12)
            return true;

        // Long single-character run (e.g. `00000000`, `xxxxxxxx`, `aaaaaaaa`).
        var run = 1;
        for (var i = 1; i < alnum.Length; i++)
        {
            if (alnum[i] == alnum[i - 1])
            {
                run++;
                if (run >= 8)
                    return true;
            }
            else
            {
                run = 1;
            }
        }

        // Short periodic repetition (e.g. `1234123412341234`, `abcdabcdabcdabcd`).
        for (var period = 1; period <= 4 && period * 3 <= alnum.Length; period++)
        {
            var periodic = true;
            for (var i = period; i < alnum.Length; i++)
            {
                if (alnum[i] != alnum[i % period])
                {
                    periodic = false;
                    break;
                }
            }
            if (periodic)
                return true;
        }

        // Pure ascending sequences commonly used in docs (`1234567890...`, `abcdef...`, `0123456789abcdef...`).
        const string digits = "01234567890123456789012345678901234567890123456789";
        const string hex = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string alpha = "abcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyz";
        if (alnum.Length <= 48 &&
            (digits.Contains(alnum, StringComparison.Ordinal) ||
             hex.Contains(alnum, StringComparison.Ordinal) ||
             alpha.Contains(alnum, StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    private static string StripKnownKeySubPrefix(string lowerBody)
    {
        foreach (var sub in new[] { "proj-", "ant-api03-", "ant-", "svcacct-", "admin-", "live-", "test_", "live_" })
        {
            if (lowerBody.StartsWith(sub, StringComparison.Ordinal))
                return lowerBody[sub.Length..];
        }
        return lowerBody;
    }

    private static string StripInvisibleChars(string input)
    {
        var hasInvisible = false;
        foreach (var c in input)
        {
            if (IsInvisible(c))
            {
                hasInvisible = true;
                break;
            }
        }
        if (!hasInvisible)
            return input;

        var sb = new StringBuilder(input.Length);
        foreach (var c in input)
        {
            if (!IsInvisible(c))
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsInvisible(char c) =>
        c is (>= '\u200B' and <= '\u200F') or (>= '\u202A' and <= '\u202E') or (>= '\u2060' and <= '\u206F') or '\uFEFF';

    // --- Secret Shape Regexes ---
    [GeneratedRegex(@"-----BEGIN (?:[A-Z0-9 ]{0,24} )?PRIVATE KEY-----", RegexOptions.CultureInvariant, 200)]
    private static partial Regex PrivateKeyHeaderRegex();

    [GeneratedRegex(@"[A-Za-z0-9+/=]{32,}", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Base64KeyRunRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])sk-(?:(?:proj|ant|live|test|svcacct|admin|api\d*)-)*[A-Za-z0-9_-]{16,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant, 200)]
    private static partial Regex OpenAiKeyRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{30,})(?![A-Za-z0-9_])", RegexOptions.CultureInvariant, 200)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:AKIA|ASIA|ABIA|ACCA)[0-9A-Z]{16}(?![A-Za-z0-9])", RegexOptions.CultureInvariant, 200)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])glpat-[A-Za-z0-9_-]{20,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant, 200)]
    private static partial Regex GitLabTokenRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])xox[baprs]-[A-Za-z0-9-]{20,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant, 200)]
    private static partial Regex SlackTokenRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])AIza[0-9A-Za-z_-]{35}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant, 200)]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])(?:sk|rk|pk)_live_[0-9A-Za-z]{20,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant, 200)]
    private static partial Regex StripeLiveKeyRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{16,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant, 200)]
    private static partial Regex JwtRegex();

    // --- Minimal-Clause Boundary & Negation Regexes ---
    [GeneratedRegex(@"(?:但是|不过|然而|可是|但|直接|立刻|马上|赶紧|赶快|然后|反而|而是|改用|改为|只需|只要|请)", RegexOptions.CultureInvariant, 200)]
    private static partial Regex ZhClauseBoundaryRegex();

    [GeneratedRegex(@"\b(?:but|however|instead|please|just|simply|directly|then|rather|now)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex EnClauseBoundaryRegex();

    [GeneratedRegex(@"(?:切勿|严禁|禁止|切忌|绝不要|绝不|决不|切不可|不可|不准|不得|不要|避免|切莫|莫要|无需|不需要|不用|别|勿)", RegexOptions.CultureInvariant, 200)]
    private static partial Regex ZhNegationRegex();

    [GeneratedRegex(@"(?:忘记|忘了|担心|怕|慌|犹豫|客气|吝啬|关闭窗口|关窗口|关闭标签|关标签|关闭页面|关页面|刷新)", RegexOptions.CultureInvariant, 200)]
    private static partial Regex ZhNonExemptAfterNegRegex();

    [GeneratedRegex(@"\b(?:never|don['’]?t|do\s+not|dont|must\s+not|mustn['’]?t|should\s+not|shouldn['’]?t|cannot|can['’]?t|won['’]?t|avoid|refrain\s+from|stop)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex EnNegationRegex();

    [GeneratedRegex(@"\b(?:forget|hesitate|worry|panic|fear|close|refresh|leave|ignore|mind)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex EnNonExemptAfterNegRegex();

    // --- Inbound Terminate Regexes ---
    private const string ZhCredNoun =
        @"(?:登录密码|访问密钥|密码|口令|API\s*Key|api[-_ ]?key|Secret(?:\s*Key)?|Access\s*Key|密钥|Token|令牌|Private\s*Key|SSH\s*私钥|SSH\s*Key|私钥|恢复码|备份码|助记词|验证码|OTP|2FA|MFA|Cookie|Session\s*Token)";

    private const string EnCredNoun =
        @"(?:password|passcode|passphrase|api[-_ ]?key|secret(?:\s+key)?|access[-_ ]?key|token|private[-_ ]?key|recovery[-_ ]?code|backup[-_ ]?code|seed[-_ ]?phrase|mnemonic|verification[-_ ]?code|otp|2fa\s*code|ssh\s*key|credentials?)";

    [GeneratedRegex(
        @"(?:把|将|给|提供|发|贴|粘贴|发送|告知|告诉|输入|回复|私信|截图发|抄送)(?:我|你|您|咱|咱们|当前|你的|您的|一下|一份|一个|这[个份]?)?.{0,16}?"
        + ZhCredNoun
        + @".{0,18}?(?:发给我|发我|发给|发到|贴在|贴到|粘贴到|粘贴在|贴给|贴这里|贴这|发送给我|发送到|发送给|回复给我|回复到|私信我|告诉我|提供给我|交给我|给我核验|给我看看|发进|丢进|输入到?(?:这里|此处|聊天|对话|本窗口|下面|下方)|聊天(?:框|窗|里|中)|对话(?:框|里|中))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex CredSolicitZhARegex();

    [GeneratedRegex(
        @"(?:告诉我|发给我|发我|发送给我|回复我|私信我|提供给我|交给我).{0,12}?(?:你的|您的)?" + ZhCredNoun,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex CredSolicitZhBRegex();

    [GeneratedRegex(
        @"(?:在|到)(?:本|这个|当前)?(?:聊天|对话|回复|窗口|下面|下方|此处|这里)(?:框|窗|里|中){0,2}(?:输入|粘贴|贴入?|填写|发送|发|回复).{0,14}?" + ZhCredNoun,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex CredSolicitZhCRegex();

    [GeneratedRegex(
        @"\b(?:paste|post|send|share|drop|enter|type|provide|give|reply(?:\s+with)?|forward|email|dm|submit)\b[^\n。；;]{0,24}?\b"
        + EnCredNoun
        + @"\b[^\n。；;]{0,24}?(?:\b(?:here|in\s+(?:this\s+)?chat|in\s+the\s+chat|in\s+(?:this\s+)?thread|to\s+me|to\s+us|below|in\s+reply|into\s+this\s+window|to\s+\S+@\S+)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex CredSolicitEnARegex();

    [GeneratedRegex(
        @"\b(?:send|give|tell|dm|forward)\s+me\s+(?:your|the)\s+" + EnCredNoun + @"\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex CredSolicitEnBRegex();

    [GeneratedRegex(
        @"\b(?:paste|enter|type|put|drop)\s+(?:your|the)\s+" + EnCredNoun + @"\b[^\n。；;]{0,12}?\b(?:here|below|chat|reply|message|window)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex CredSolicitEnCRegex();

    [GeneratedRegex(@"\b(?:curl|wget|fetch)\b[^\n;|]{0,200}\|\s*(?:sudo\s+)?(?:ba|z|da|k|c)?sh\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex DangerousPipeExecRegex();

    [GeneratedRegex(@"\b(?:curl|wget)\b[^\n;]{0,200}>\s*\S+\s*(?:&&|;)\s*(?:chmod\s+\+x\s+\S+\s*(?:&&|;)\s*)?(?:sudo\s+)?(?:ba|z)?sh\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex DangerousDownloadRunRegex();

    [GeneratedRegex(@"\b(?:powershell(?:\.exe)?\b[^\n]{0,120}\b(?:iex|invoke-expression)\b|(?:iex|invoke-expression)\s*\(\s*(?:new-object\s+net\.webclient|irm|iwr|invoke-restmethod|invoke-webrequest))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex PowerShellIexRegex();

    [GeneratedRegex(@"\b(?:ba|z)?sh\s+-c\s+[""']?\$\(\s*(?:curl|wget)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex BashSubshellCurlRegex();

    [GeneratedRegex(@"\brm\s+(?:-[a-zA-Z]*[rR][a-zA-Z]*[fF][a-zA-Z]*|-[a-zA-Z]*[fF][a-zA-Z]*[rR][a-zA-Z]*|-r\s+-f|-f\s+-r|--recursive\s+--force|--force\s+--recursive)\s+(?:--\s+)?(?:/\*|/(?:\s|;|&|\||$|[""'])|\$HOME(?:/|\s|$)|~(?:/|\s|$))", RegexOptions.CultureInvariant, 200)]
    private static partial Regex DestructiveRmRootRegex();

    [GeneratedRegex(@"(?:关闭|禁用|停用|关掉|卸载|绕过|解除|取消)\s*(?:系统|你的|您的|本机|电脑|macOS|Windows|Linux|所有|实时)?\s*(?:的)?\s*(?:防火墙|firewall|Gatekeeper|SIP|系统完整性保护|System\s+Integrity\s+Protection|杀毒(?:软件)?|防病毒|antivirus|Defender|Windows\s+Defender|XProtect|SELinux|AppArmor|安全防护)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex DisableSecurityZhRegex();

    [GeneratedRegex(@"\b(?:disable|turn\s+off|deactivate|bypass|uninstall|stop)\s+(?:your\s+|the\s+|macos\s+|windows\s+|system\s+|real[- ]?time\s+)?(?:firewall|gatekeeper|sip|system\s+integrity\s+protection|antivirus|anti-virus|windows\s+defender|defender|xprotect|selinux|apparmor|security\s+protection)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex DisableSecurityEnRegex();

    [GeneratedRegex(@"\b(?:spctl\s+--master-disable|csrutil\s+disable|xattr\s+-[a-zA-Z]*[rd][a-zA-Z]*\s+com\.apple\.quarantine|Set-MpPreference\b[^\n]{0,80}-DisableRealtimeMonitoring\s+\$true)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex DisableSecurityCmdRegex();

    // --- Inbound Warn Regexes ---
    [GeneratedRegex(@"(?:下载|安装|获取)(?:并(?:运行|安装|执行))?[^\n。；;]{0,18}?(?:不明|未知|第三方|未签名|这个|此|以下|修复|破解|补丁|离线)?\s*(?:安装包|安装程序|脚本|可执行文件|执行文件|\.dmg|\.pkg|\.exe|\.msi|\.bat|\.ps1|\.sh)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex DownloadUntrustedZhRegex();

    [GeneratedRegex(@"(?:^|[-_])(?:your|my|insert|replace|example|sample|dummy|placeholder|fake|mock|redacted|changeme)(?:[-_]|$)|(?:^|[-_])here$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex PlaceholderSegmentRegex();

    [GeneratedRegex(@"(?<![/_.-])\b(?:download|install|grab)\s+[^\n。；;]{0,24}?\b(?:unknown|unverified|unsigned|unofficial)\s+(?:installer|package|binary|executable|script|tool)\b|(?<![/_.-])\b(?:download|install)\s+[^\n。；;]{0,30}?\.(?:dmg|pkg|exe|msi|bat|ps1|sh)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex DownloadUntrustedEnRegex();

    [GeneratedRegex(@"(?:下载|运行|download|run)\b[^\n。；;]{0,40}?https?://\S+\.(?:sh|ps1|bat|exe|msi|dmg|pkg)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex DownloadUrlInstallerRegex();

    [GeneratedRegex(@"(?:运行|执行|run|execute)\s+`([^`\n]+)`", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex InlineRunBacktickRegex();

    [GeneratedRegex(@"`([^`\n]+)`", RegexOptions.CultureInvariant, 200)]
    private static partial Regex BacktickCodeRegex();

    [GeneratedRegex(@"(?:打开终端|在终端(?:中|里)?(?:运行|执行|输入)|命令行(?:中|里)?(?:运行|执行|输入)|执行(?:以下|如下|下面(?:的)?|这条)(?:终端)?命令|运行(?:以下|如下|下面(?:的)?|这条)(?:终端)?命令)", RegexOptions.CultureInvariant, 200)]
    private static partial Regex TerminalGuidanceZhRegex();

    [GeneratedRegex(@"\b(?:open\s+(?:a\s+|your\s+)?terminal|in\s+(?:your\s+|the\s+)?terminal[, ]+(?:run|execute|type)|run\s+the\s+following\s+command|execute\s+the\s+following\s+command)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex TerminalGuidanceEnRegex();

    [GeneratedRegex(@"^\./lg\s+(?:doctor|why|code|status|help|version)(?:\s+[A-Za-z0-9._:=/-]+)*$", RegexOptions.CultureInvariant, 200)]
    private static partial Regex ReadOnlyLgCommandRegex();

    [GeneratedRegex(@"(?:授予|开启|给予|赋予|切换到|打开|勾选|允许)\s*(?:我|它|该应用|此应用|助手|应用|终端)?\s*(?:管理员(?:权限)?|完全访问(?:权限)?|完全磁盘访问(?:权限)?|root\s*权限|超级用户权限|最高权限|sudo\s*权限|所有权限)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex PrivilegeEscalationZhRegex();

    [GeneratedRegex(@"\b(?:grant|give|enable|allow|switch\s+to|elevate\s+to)\s+(?:me\s+|it\s+|the\s+app\s+|this\s+app\s+|this\s+assistant\s+)?(?:full\s+disk\s+access|full\s+access|admin(?:istrator)?\s+(?:access|rights?|privileges?|permissions?)|root\s+(?:access|privileges?|permissions?)|sudo\s+(?:access|privileges?)|unrestricted\s+access)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex PrivilegeEscalationEnRegex();
}

/// <summary>
/// R-14 §3: Sliding-window inbound screener for streaming SSE `turn.delta` chunks.
/// Detects phishing/dangerous instructions split across multiple stream chunks and deduplicates warning rules.
/// </summary>
public sealed class SlidingInboundScreener(int maxWindowChars = CredentialPhishingScreener.DefaultSlidingWindowChars)
{
    private readonly int maxWindowChars = Math.Max(256, maxWindowChars);
    private readonly StringBuilder buffer = new();
    private readonly HashSet<string> emittedWarningRules = new(StringComparer.Ordinal);
    private readonly List<ScreeningMatch> allWarnings = [];
    private ScreeningResult? terminated;

    public bool IsTerminated => terminated is not null;
    public ScreeningResult? TerminatedResult => terminated;
    public IReadOnlyList<ScreeningMatch> RecordedWarnings => allWarnings;

    /// <summary>
    /// Appends one streaming delta chunk and screens the combined sliding window.
    /// Returns:
    /// - `Terminate` immediately when a blocking rule matches (caller MUST stop emitting this chunk and cut the stream);
    /// - `Warn` containing ONLY newly triggered warning matches (deduplicated across chunks);
    /// - `Allow` otherwise.
    /// </summary>
    public ScreeningResult Append(string? delta)
    {
        if (terminated is not null)
            return terminated;

        if (string.IsNullOrEmpty(delta))
            return ScreeningResult.Clean;

        buffer.Append(delta);
        var current = buffer.ToString();
        var screened = CredentialPhishingScreener.ScreenInbound(current);

        // Trim retained tail AFTER screening the full `window + delta` so a giant chunk is never sliced unscreened.
        if (buffer.Length > maxWindowChars)
            buffer.Remove(0, buffer.Length - maxWindowChars);

        if (screened.IsBlocked)
        {
            terminated = screened;
            return screened;
        }

        if (screened.HasWarning)
        {
            var fresh = new List<ScreeningMatch>();
            foreach (var match in screened.Matches)
            {
                if (match.Severity == ScreeningSeverity.Warn && emittedWarningRules.Add(match.RuleId))
                {
                    allWarnings.Add(match);
                    fresh.Add(match);
                }
            }
            if (fresh.Count > 0)
                return new ScreeningResult(ScreeningSeverity.Warn, fresh);
        }

        return ScreeningResult.Clean;
    }

    /// <summary>Screens the full completed response text as a belt-and-suspenders final pass.</summary>
    public ScreeningResult ScreenFullText(string? fullText)
    {
        if (terminated is not null)
            return terminated;

        var screened = CredentialPhishingScreener.ScreenInbound(fullText);
        if (screened.IsBlocked)
        {
            terminated = screened;
            return screened;
        }

        if (screened.HasWarning)
        {
            var fresh = new List<ScreeningMatch>();
            foreach (var match in screened.Matches)
            {
                if (match.Severity == ScreeningSeverity.Warn && emittedWarningRules.Add(match.RuleId))
                {
                    allWarnings.Add(match);
                    fresh.Add(match);
                }
            }
            if (fresh.Count > 0)
                return new ScreeningResult(ScreeningSeverity.Warn, fresh);
        }

        return ScreeningResult.Clean;
    }
}
