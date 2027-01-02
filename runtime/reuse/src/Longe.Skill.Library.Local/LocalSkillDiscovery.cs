using System.Security.Cryptography;
using Longe.LocalStorage;
using Longe.Workspace;

namespace Longe.Skill.Library.Local;

internal static class LocalSkillDiscovery
{
    internal static IReadOnlyList<SkillDiscoveryLocation> DefaultRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(config) || !Path.IsPathFullyQualified(config)) config = Path.Combine(home, ".config");
        var roots = new List<SkillDiscoveryLocation>
        {
            new("Universal", Path.Combine(home, ".agents", "skills")),
            new("Claude", Path.Combine(home, ".claude", "skills")),
            new("Codex", Path.Combine(home, ".codex", "skills")),
            new("OpenCode", Path.Combine(config, "opencode", "skills")),
            new("Gemini", Path.Combine(home, ".gemini", "skills")),
            new("Cursor", Path.Combine(home, ".cursor", "skills")),
            new("Copilot", Path.Combine(home, ".copilot", "skills")),
            new("Longe", Path.Combine(config, "longe", "skills")),
            new("Longe", Path.Combine(home, ".config", "longe", "skills")),
        };
        AddEnvironment("CODEX_HOME", "Codex");
        AddEnvironment("CLAUDE_CONFIG_DIR", "Claude");
        var appData = OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Application Support")
            : OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) : config;
        roots.Add(new("Cindy", Path.Combine(appData, "Cindy", "codex-home", "skills")));
        roots.Add(new("CindyGlobal", Path.Combine(appData, "CindyGlobal", "codex-home", "skills")));
        // 取不到绝对的用户主目录（HOME 为相对路径，或系统也查不到）时，拼出的根是相对路径，
        // 扫描会跟着当前工作目录走到项目里的技能目录（技能库 R-1 不扫项目）。只留绝对路径的根。
        return roots.Where(item => Path.IsPathFullyQualified(item.Location)).DistinctBy(item => item.Location, PathComparer).ToArray();

        void AddEnvironment(string variable, string provider)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value)) roots.Add(new(provider, Path.Combine(value, "skills")));
        }
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static async ValueTask<SkillDiscoverySnapshot> ScanAsync(IReadOnlyList<SkillDiscoveryLocation> roots,
        CancellationToken cancellation = default, SkillReviewAnalysis? review = null)
        => (await ScanCoreAsync(roots, null, cancellation, review).ConfigureAwait(false)).Snapshot;

    internal static async ValueTask<SkillDocumentPreview> PreviewAsync(IReadOnlyList<SkillDiscoveryLocation> roots, string identity, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        var result = await ScanCoreAsync(roots, identity, cancellation).ConfigureAwait(false);
        return result.Preview ?? throw new KeyNotFoundException("该技能已不可读取，请重新扫描本机技能。");
    }

    private static async ValueTask<(SkillDiscoverySnapshot Snapshot, SkillDocumentPreview? Preview)> ScanCoreAsync(
        IReadOnlyList<SkillDiscoveryLocation> roots, string? previewIdentity, CancellationToken cancellation, SkillReviewAnalysis? review = null)
    {
        SkillDocumentPreview? preview = null;
        // 分类目录遍历有界，遇到 SKILL.md 后不再进入 examples/references 等内容目录。
        const int maximumEntries = 4096;
        const long maximumBytes = 16 * 1024 * 1024;
        var skills = new Dictionary<string, DiscoveredSkill>(PathComparer);
        var issues = new List<SkillDiscoveryIssue>();
        var visitedEntries = 0;
        long bytes = 0;
        var exhausted = false;
        foreach (var root in roots)
        {
            cancellation.ThrowIfCancellationRequested();
            if (exhausted) break;
            await Visit(root.Location, root.Provider, 0, new HashSet<string>(PathComparer)).ConfigureAwait(false);
        }
        return (new(skills.Values.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Location, PathComparer).ToArray(), issues.Distinct().ToArray()), preview);

        async ValueTask Visit(string path, string provider, int depth, HashSet<string> visited)
        {
            cancellation.ThrowIfCancellationRequested();
            if (exhausted) return;
            try
            {
                // 不使用 Directory.Exists 吞掉权限错误；只有缺席的默认根可忽略。
                try { _ = File.GetAttributes(path); }
                catch (Exception error) when (depth == 0 && error is FileNotFoundException or DirectoryNotFoundException) { return; }
                var canonical = WorkspacePaths.CanonicalizeDirectory(path);
                var identity = OwnerOnlyPath.CaptureDirectory(canonical, tightenPermissions: false);
                if (!visited.Add(canonical)) return;
                if (depth == 0 && ++visitedEntries > maximumEntries) { Limit(path); return; }
                var installation = new SkillDiscoveryLocation(provider, path);
                if (skills.TryGetValue(canonical, out var existing))
                {
                    skills[canonical] = existing with { Installations = [.. existing.Installations, installation] };
                    return;
                }
                var document = Path.Combine(canonical, "SKILL.md");
                if (OwnerOnlyPath.ValidateFileIfExists(document, tightenPermissions: false))
                {
                    var content = await LocalContentSnapshot.CaptureFileAsync(document, "SKILL.md", cancellation).ConfigureAwait(false);
                    bytes += content.TotalBytes;
                    if (bytes > maximumBytes) { Limit(path); return; }
                    var name = Path.GetFileName(canonical);
                    var text = content.ReadText("SKILL.md");
                    var parsed = SkillDocument.Parse(text);
                    var summary = parsed.Summarize(name, provider);
                    OwnerOnlyPath.ValidateDirectory(canonical, identity, tightenPermissions: false);
                    var digest = Convert.ToHexStringLower(SHA256.HashData(content.ReadBytes("SKILL.md")));
                    // The UI may use a first-line fallback. Do not disclose a body excerpt to an Agent listing metadata.
                    var description = review == null ? summary.Description : parsed.Description ?? "（未声明）";
                    skills.Add(canonical, new(name, Truncate(summary.Title, 128), Truncate(description, 512), canonical,
                        [installation], LocalSkillLibrary.Identity(new(SkillSourceKind.Local, canonical)), parsed.Name, digest,
                        OwnerOnlyPath.DescribeIdentity(identity), review?.Measure(digest, text, parsed, content.TotalBytes)));
                    // 正文来自与发现记录相同的 exact 文件快照，避免再次按路径读取的竞态。
                    if (skills[canonical].Identity == previewIdentity) preview = new(Truncate(summary.Title, 128), parsed.Body);
                    return;
                }
                var entries = Directory.EnumerateFileSystemEntries(canonical).Take(maximumEntries - visitedEntries + 1).ToArray();
                visitedEntries += entries.Length;
                if (visitedEntries > maximumEntries) { Limit(path); return; }
                OwnerOnlyPath.ValidateDirectory(canonical, identity, tightenPermissions: false);
                foreach (var child in entries.Order(StringComparer.Ordinal))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(child);
                    if (name.StartsWith('.') && name != ".system" || name == "node_modules") continue;
                    try
                    {
                        var attributes = File.GetAttributes(child);
                        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0) continue;
                        if (depth >= 3) { issues.Add(new(child, "目录超出安装根以下 3 层，请手动导入该目录。", SkillDiscoveryTrouble.Deep)); continue; }
                        // 安装入口与实际读取路径分别保留；只在本条祖先链上判环，深入口不吞掉稍后的浅入口。
                        await Visit(Path.Combine(path, name), provider, depth + 1, new HashSet<string>(visited, PathComparer)).ConfigureAwait(false);
                    }
                    catch (Exception error) when (IsReadFailure(error)) { issues.Add(new(child, error.Message, Kind(error))); }
                    if (exhausted) break;
                }
                OwnerOnlyPath.ValidateDirectory(canonical, identity, tightenPermissions: false);
            }
            catch (Exception error) when (IsReadFailure(error)) { issues.Add(new(path, error.Message, Kind(error))); }
        }

        void Limit(string path)
        {
            exhausted = true;
            issues.Add(new(path, "扫描达到目录项或文档大小限制；其余来源可手动导入。", SkillDiscoveryTrouble.Limit));
        }
    }

    private static bool IsReadFailure(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or WorkspaceException;
    private static SkillDiscoveryTrouble Kind(Exception error) => error is InvalidDataException or System.Text.DecoderFallbackException ? SkillDiscoveryTrouble.Malformed : SkillDiscoveryTrouble.Unreadable;
    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length] + "…";
}
