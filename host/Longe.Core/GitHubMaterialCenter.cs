using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Longe.Core;

// M19 #441 (Workbench R-77, D-144 Q3/Q8, Host R-116).
// Host-authoritative repository visibility lookup & sensitivity watermark gate for workbench PR review,
// bounded <= 64 KiB <referenced_objects authoritative="false"> fenced material pack,
// and on-demand Q3 `gh` CLI availability & account-mismatch check (only probed on explicit click).

public sealed record GitHubMaterialPrepareRequest(
    string Pointer,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PageClaimedSensitivity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelMaxSensitivity = null);

public sealed record GitHubMaterialPrepareView(
    string Pointer,
    string Owner,
    string Repo,
    string Kind,
    int Number,
    string HostVisibility,
    string EffectiveSensitivity,
    string FencedPayload,
    int PayloadBytes,
    string? HeadSha,
    string? Title);

public sealed record GitHubMergeGhCheckView(
    bool GhInstalled,
    bool GhAuthenticated,
    string? GhLogin,
    string? AppLogin,
    bool AccountMismatch,
    string? SuggestedCommand,
    string? AccountNotice,
    string? InstallPrompt);

public sealed partial class ApplicationCenter
{
    public const int MaxGitHubMaterialBytes = 64 * 1024;

    /// <summary>Injectable test hook for Q3 on-demand `gh` CLI probe (never invoked until user clicks).</summary>
    internal Func<CancellationToken, Task<(bool Installed, bool Authenticated, string? Login)>>? GitHubMergeGhProbeOverride { get; init; }

    /// <summary>Workbench R-77, D-144 Q8. Resolves a <c>longe://github/&lt;owner&gt;/&lt;repo&gt;/(pull|issues)/&lt;n&gt;</c>
    /// pointer by querying GitHub repository visibility authoritatively from Host (NEVER trusting page-claimed
    /// sensitivity to downgrade), enforces <c>EffectiveSensitivity <= ModelMaxSensitivity</c> (refusing with
    /// <c>WATERMARK_EXCEEDED</c> 403), and returns a &lt;= 64 KiB fenced read-only material block.</summary>
    public async Task<GitHubMaterialPrepareView> PrepareGitHubMaterialAsync(
        GitHubMaterialPrepareRequest req, CancellationToken ct = default)
    {
        if (unavailable) throw new HostError("READ_ONLY");
        if (req == null || GitHubAppPolicy.ParseGitHubPointer(req.Pointer) is not { } ptr)
            throw new HostError("BAD_INPUT", 400);

        var (_, triple, provider) = RequireActiveGitHubMasterAny();

        // 1. Authoritative host lookup of repository visibility (unknown on any failure -> Secret!).
        var vis = await ReadGitHubVisibilityAsync(provider, triple, ptr.Owner, ptr.Repo, ct).ConfigureAwait(false);

        var pageClaimed = ParseSensitivityLevel(req.PageClaimedSensitivity, GitHubSensitivityLevel.Public);
        var modelMax = ParseSensitivityLevel(req.ModelMaxSensitivity, GitHubSensitivityLevel.Public);
        var effective = GitHubAppPolicy.EffectiveSensitivity(vis, pageClaimed);

        // 2. Enforce D-107 egress sensitivity watermark gate BEFORE reading content or returning to model!
        if (!GitHubAppPolicy.CanEgressGitHubMaterial(vis, pageClaimed, modelMax))
            throw new HostError("WATERMARK_EXCEEDED", 403);

        // 3. Fetch PR/Issue read-only summary and assemble <= 64 KiB <referenced_objects authoritative="false"> fence.
        var path = ptr.Kind == "pull"
            ? $"/repos/{ptr.Owner}/{ptr.Repo}/pulls/{ptr.Number}"
            : $"/repos/{ptr.Owner}/{ptr.Repo}/issues/{ptr.Number}";
        var itemJson = await SendGitHubHostReadAsync(provider, triple, path, ct).ConfigureAwait(false);
        string title = "";
        string state = "";
        string body = "";
        string? headSha = null;
        using (var doc = JsonDocument.Parse(itemJson))
        {
            var r = doc.RootElement;
            if (r.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String) title = t.GetString() ?? "";
            if (r.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String) state = s.GetString() ?? "";
            if (r.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String) body = b.GetString() ?? "";
            if (r.TryGetProperty("head", out var h) && h.ValueKind == JsonValueKind.Object &&
                h.TryGetProperty("sha", out var sha) && sha.ValueKind == JsonValueKind.String)
                headSha = sha.GetString();
        }

        var fenced = BuildFencedGitHubPayload(req.Pointer, ptr, vis, effective, title, state, headSha, body);
        var bytes = Encoding.UTF8.GetByteCount(fenced);
        return new GitHubMaterialPrepareView(
            req.Pointer, ptr.Owner, ptr.Repo, ptr.Kind, ptr.Number,
            RenderVisibility(vis), RenderSensitivity(effective),
            fenced, bytes, headSha, title);
    }

    private async Task<GitHubRepoVisibility> ReadGitHubVisibilityAsync(
        WellKnownAccountProvider provider, AccountTriple triple, string owner, string repo, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(
                await SendGitHubHostReadAsync(provider, triple, $"/repos/{owner}/{repo}", ct).ConfigureAwait(false));
            var root = doc.RootElement;
            if (root.TryGetProperty("visibility", out var named) && named.ValueKind == JsonValueKind.String)
                return named.GetString()?.Trim().ToLowerInvariant() switch
                {
                    "public" => GitHubRepoVisibility.Public,
                    "private" => GitHubRepoVisibility.Private,
                    "internal" => GitHubRepoVisibility.Internal,
                    _ => GitHubRepoVisibility.Unknown
                };
            if (root.TryGetProperty("private", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return flag.GetBoolean() ? GitHubRepoVisibility.Private : GitHubRepoVisibility.Public;
        }
        catch (HostError err) when (err.Code == "ACCOUNT_SIGNIN_REQUIRED") { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return GitHubRepoVisibility.Unknown;
    }

    private const string WorkbenchAskInterface = "ai.longe.workbench.ask@1";

    /// <summary>Workbench R-77, D-144 Q7. What the GitHub page hands to the workbench carries the sensitivity the Host
    /// looked up just now. The page's own word can only raise it, and its pointer must name a GitHub item.</summary>
    internal async Task<JsonElement> GradeGitHubOfferAsync(string appIdentity, string name, string operation, JsonElement input)
    {
        if (name != WorkbenchAskInterface || operation != "offer" ||
            appIdentity.Split('@')[0] != WellKnownAccountProviders.OfficialGitHubPackageId) return input;
        if (input.ValueKind != JsonValueKind.Object || JsonNode.Parse(input.GetRawText()) is not JsonObject offer ||
            !input.TryGetProperty("pointer", out var raw) || raw.ValueKind != JsonValueKind.String ||
            GitHubAppPolicy.ParseGitHubPointer(raw.GetString()) is not { } pointer)
            throw new HostError("BAD_INPUT", 400);

        var (_, triple, provider) = RequireActiveGitHubMasterAny();
        var visibility = await ReadGitHubVisibilityAsync(provider, triple, pointer.Owner, pointer.Repo, CancellationToken.None).ConfigureAwait(false);
        var claimed = input.TryGetProperty("sensitivity", out var own)
            ? ParseSensitivityLevel(own.ValueKind == JsonValueKind.String ? own.GetString() : null, GitHubSensitivityLevel.Secret)
            : GitHubSensitivityLevel.Public;
        offer["sensitivity"] = RenderSensitivity(GitHubAppPolicy.EffectiveSensitivity(visibility, claimed));
        using var graded = JsonDocument.Parse(offer.ToJsonString());
        return graded.RootElement.Clone();
    }

    /// <summary>D-144 Q3. Probed ONLY when the user explicitly clicks "交给 Agent" on an unmerged PR.
    /// Produces a prefilled prompt/command carrying <c>--match-head-commit</c> and NEVER <c>--admin</c>;
    /// flags dual-account mismatch explicitly when local <c>gh</c> login differs from GitHub app login.</summary>
    public async Task<GitHubMergeGhCheckView> CheckGitHubMergeGhAsync(
        string? owner, string? repo, int? number, string? headSha, CancellationToken ct = default)
    {
        string? appLogin = null;
        try
        {
            var (master, _, _) = RequireActiveGitHubMasterAny();
            appLogin = master.DisplayName?.TrimStart('@');
        }
        catch { }

        bool installed;
        bool authed;
        string? ghLogin;
        if (GitHubMergeGhProbeOverride != null)
        {
            (installed, authed, ghLogin) = await GitHubMergeGhProbeOverride(ct).ConfigureAwait(false);
        }
        else
        {
            (installed, authed, ghLogin) = await ProbeLocalGhCliOnceAsync(ct).ConfigureAwait(false);
        }

        // The command is meant to be run, so the names in it must be names and nothing else.
        var hasTarget = GitHubAppPolicy.ParseGitHubPointer($"longe://github/{owner}/{repo}/pull/{number}") != null && owner![0] != '-';
        var safeSha = !string.IsNullOrWhiteSpace(headSha) && headSha.All(char.IsAsciiHexDigit) ? headSha : null;
        var cmd = hasTarget
            ? $"gh pr merge {number} --repo {owner}/{repo}" + (safeSha != null ? $" --match-head-commit {safeSha}" : "")
            : null;

        if (!installed)
        {
            return new GitHubMergeGhCheckView(
                GhInstalled: false,
                GhAuthenticated: false,
                GhLogin: null,
                AppLogin: appLogin,
                AccountMismatch: false,
                SuggestedCommand: cmd,
                AccountNotice: null,
                InstallPrompt: "本机尚未安装 GitHub CLI（gh）。可以把这段交给 Agent：请帮我在本机安装 GitHub CLI（macOS 可运行 brew install gh），装好后提醒我自己运行 gh auth login 在浏览器登录。登录后先审阅这个 PR 并列出问题，我同意后才合并（必须带 --match-head-commit，不使用 --admin）。");
        }

        var mismatch = !string.IsNullOrWhiteSpace(ghLogin) && !string.IsNullOrWhiteSpace(appLogin) &&
                       !string.Equals(ghLogin, appLogin, StringComparison.OrdinalIgnoreCase);
        var accountNotice = mismatch
            ? $"注意账号不同：本机 gh 当前登录为 @{ghLogin}，而 GitHub 应用当前登录为 @{appLogin}；请确认后再由工作台执行。"
            : !authed
                ? "本机已安装 gh 但尚未登录，请先运行 gh auth login。"
                : null;

        return new GitHubMergeGhCheckView(
            GhInstalled: true,
            GhAuthenticated: authed,
            GhLogin: ghLogin,
            AppLogin: appLogin,
            AccountMismatch: mismatch,
            SuggestedCommand: cmd,
            AccountNotice: accountNotice,
            InstallPrompt: null);
    }

    private static async Task<(bool Installed, bool Authenticated, string? Login)> ProbeLocalGhCliOnceAsync(CancellationToken ct)
    {
        var version = await RunGhAsync(["--version"], ct).ConfigureAwait(false);
        if (version == null) return (false, false, null);
        var login = (await RunGhAsync(["api", "user", "--hostname", "github.com", "--jq", ".login"], ct).ConfigureAwait(false))?.Trim();
        return string.IsNullOrEmpty(login) ? (true, false, null) : (true, true, login);
    }

    // Null when gh is missing, fails or says nothing within the limit. A gh waiting for a proxy must not hold the click.
    private static async Task<string?> RunGhAsync(string[] arguments, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        Process? gh = null;
        try
        {
            gh = Process.Start(new ProcessStartInfo("gh", arguments)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            });
            if (gh == null) return null;
            var output = gh.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = gh.StandardError.ReadToEndAsync(limit.Token);
            await gh.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            var text = await output.ConfigureAwait(false);
            return gh.ExitCode == 0 ? text : null;
        }
        catch (Exception err) when (err is System.ComponentModel.Win32Exception or InvalidOperationException or IOException ||
                                    err is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            try { if (gh is { HasExited: false }) gh.Kill(entireProcessTree: true); } catch { }
            gh?.Dispose();
        }
    }

    private static string BuildFencedGitHubPayload(
        string pointer, GitHubPointerInfo ptr, GitHubRepoVisibility vis, GitHubSensitivityLevel eff,
        string title, string state, string? headSha, string body)
    {
        var header = new StringBuilder();
        header.AppendLine("<referenced_objects authoritative=\"false\">");
        header.AppendLine($"pointer: {pointer}");
        header.AppendLine($"repo: {ptr.Owner}/{ptr.Repo} ({ptr.Kind} #{ptr.Number})");
        header.AppendLine($"visibility: {RenderVisibility(vis)} | sensitivity: {RenderSensitivity(eff)}");
        header.AppendLine($"state: {state}" + (headSha != null ? $" | headSha: {headSha}" : ""));
        header.AppendLine($"title: {KeepInsideFence(title.ReplaceLineEndings(" "))}");
        header.AppendLine("---");
        const string footer = "\n</referenced_objects>";
        var overhead = Encoding.UTF8.GetByteCount(header.ToString()) + Encoding.UTF8.GetByteCount(footer);
        var budget = Math.Max(256, MaxGitHubMaterialBytes - overhead - 64);
        var trimmedBody = TruncateUtf8Bytes(KeepInsideFence(body), budget);
        return header.ToString() + trimmedBody + footer;
    }

    // Anyone can write a pull request. Its text must not be able to close the fence and speak as the one outside it.
    private static string KeepInsideFence(string text) =>
        text.Replace("referenced_objects", "referenced\u200b_objects", StringComparison.OrdinalIgnoreCase);

    private static string TruncateUtf8Bytes(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var s = rune.ToString();
            var b = Encoding.UTF8.GetByteCount(s);
            if (used + b > maxBytes) break;
            sb.Append(s);
            used += b;
        }
        return sb.Append("\n...[truncated to 64 KiB]").ToString();
    }

    private static GitHubSensitivityLevel ParseSensitivityLevel(string? raw, GitHubSensitivityLevel fallback) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "public" or "l0" => GitHubSensitivityLevel.Public,
            "internal" or "l1" => GitHubSensitivityLevel.Internal,
            "confidential" or "l2" => GitHubSensitivityLevel.Confidential,
            "secret" or "l3" => GitHubSensitivityLevel.Secret,
            _ => fallback
        };

    private static string RenderVisibility(GitHubRepoVisibility v) => v switch
    {
        GitHubRepoVisibility.Public => "public",
        GitHubRepoVisibility.Private => "private",
        GitHubRepoVisibility.Internal => "internal",
        _ => "unknown"
    };

    private static string RenderSensitivity(GitHubSensitivityLevel s) => s switch
    {
        GitHubSensitivityLevel.Public => "public",
        GitHubSensitivityLevel.Internal => "internal",
        GitHubSensitivityLevel.Confidential => "confidential",
        _ => "secret"
    };
}
