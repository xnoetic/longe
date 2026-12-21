using System.Text;
using System.Text.RegularExpressions;
using Longe.LocalStorage;

namespace Longe.Agent;

// D-83, D-89, R-22, #153 / #155 / #179. Dual-chain (project + explicitly authorized user directory)
// pinned instruction discovery, locked at task admission (Submit & Plan execution) and preserved across
// Shorten() and #64 turn checkpoints. Strictly non-authorizing reference data (R-5), sharing D-24
// symlink/hardlink & owner-controlled directory checks with ProjectFile.
// #179 adds: per-file load manifest + omitted section headings outline, optional `longe-rules`
// hard-rule extraction with deterministic cross-file conflict abstain, and stale-path scanning.
internal sealed record PinnedRuleConflict(
    string Key,
    string ValueA,
    string SourceA,
    string ValueB,
    string SourceB);

internal sealed record PinnedHardRules(
    string[] ForbidPaths,
    string[] AllowPaths,
    string[] RequireVerify,
    PinnedRuleConflict[] Conflicts);

internal sealed record PinnedInstructionEntry(
    string Scope,
    string RelativePath,
    string FullPath,
    int RawBytes,
    int IncludedBytes,
    bool Truncated,
    bool SkippedLink,
    string? Digest,
    string[]? OmittedHeadings=null,
    int? LastModifiedDays=null);

internal sealed record PinnedInstructionsSnapshot(
    bool UserDirConfigured,
    string? ProjectRoot,
    string? UserRoot,
    int TotalRawBytes,
    int IncludedBytes,
    int BudgetBytes,
    bool Truncated,
    int SkippedLinkCount,
    PinnedInstructionEntry[] Entries,
    string PinnedBlock,
    PinnedHardRules? HardRules=null,
    string[]? StalePaths=null);

// #155 / #179. Sandboxed UI view: never includes raw host paths or technical digests (digests live in Trace only).
internal sealed record InstructionHealthEntry(
    string Scope,
    string RelativePath,
    int RawBytes,
    int IncludedBytes,
    bool Truncated,
    bool SkippedLink,
    bool DiskChanged,
    string[]? OmittedHeadings=null,
    int? LastModifiedDays=null);

internal sealed record InstructionHealthView(
    bool UserDirConfigured,
    bool Locked,
    int LoadedCount,
    int TotalRawBytes,
    int IncludedBytes,
    int BudgetBytes,
    bool Truncated,
    int SkippedLinkCount,
    bool CapacityKnown,
    bool IsExternal,
    double? RatioPercent,
    bool HighShare,
    InstructionHealthEntry[] Entries,
    PinnedHardRules? HardRules=null,
    string[]? StalePaths=null);

internal static partial class PinnedInstructions
{
    internal const int ChainCapBytes = 64 * 1024;
    internal const int DualMaxBytes = 128 * 1024;
    internal const int MaxOmittedHeadings = 24;
    internal const int MaxStalePaths = 24;
    internal static readonly string[] FileNames = ["AGENTS.md", "CLAUDE.md", "AGENTS.local.md", "CLAUDE.local.md"];

    [GeneratedRegex(@"^(#{1,4})\s+(.+?)\s*$",RegexOptions.CultureInvariant)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"`([A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-/]+)`",RegexOptions.CultureInvariant)]
    private static partial Regex BacktickPathRegex();

    private sealed record DiscoveredFile(
        string Scope,
        string RelativePath,
        string FullPath,
        string? FullDecodedText,
        string? Text,
        int RawBytes,
        bool SkippedLink,
        bool ChainClipped,
        string? Digest,
        int? LastModifiedDays);

    internal static int BudgetFor(int effectiveMaxInput)
    {
        if (effectiveMaxInput <= 0) return DualMaxBytes;
        return Math.Min(DualMaxBytes, (int)Math.Floor(effectiveMaxInput * 0.15));
    }

    internal static PinnedInstructionsSnapshot? Discover(string? projectRoot, string? userDir, int effectiveMaxInput)
    {
        var hasProject = !string.IsNullOrWhiteSpace(projectRoot);
        var hasUser = !string.IsNullOrWhiteSpace(userDir);
        if (!hasProject && !hasUser) return null;

        var discovered = new List<DiscoveredFile>();
        string? validProjectRoot = null;
        string? validUserRoot = null;

        // Priority order per D-83: project chain FIRST (nearest prioritized), user chain SECOND.
        if (hasProject)
        {
            try
            {
                validProjectRoot = ProjectFile.RootPath(projectRoot!);
                ScanDirectory(discovered, validProjectRoot, "project");
            }
            catch (Exception e) when (e is DeskError or IOException or UnauthorizedAccessException) { }
        }

        if (hasUser)
        {
            try
            {
                validUserRoot = ProjectFile.RootPath(userDir!);
                if (validUserRoot != validProjectRoot)
                    ScanDirectory(discovered, validUserRoot, "user");
            }
            catch (Exception e) when (e is DeskError or IOException or UnauthorizedAccessException) { }
        }

        // #179. Extract structured `longe-rules` hard-rule blocks across ALL discovered files (before truncation)
        // so cross-file conflicts are never hidden by window clipping.
        var hardRules = ExtractHardRules(discovered);
        var stalePaths = validProjectRoot != null ? ScanStalePaths(validProjectRoot, discovered) : [];

        var budget = BudgetFor(effectiveMaxInput);
        var remaining = budget;
        var entries = new List<PinnedInstructionEntry>(discovered.Count);
        var block = new StringBuilder();
        var anyTruncated = false;
        var skippedLinks = 0;
        var totalRawBytes = 0;
        var totalIncludedBytes = 0;
        var includedFiles = 0;

        foreach (var item in discovered)
        {
            if (item.SkippedLink)
            {
                skippedLinks++;
                entries.Add(new(item.Scope, item.RelativePath, item.FullPath, 0, 0, false, true, null));
                continue;
            }

            totalRawBytes += item.RawBytes;
            var text = item.Text ?? "";
            var textBytes = Wire.Utf8.GetByteCount(text);
            var truncated = item.ChainClipped;

            string slice;
            int sliceBytes;
            if (remaining <= 0)
            {
                slice = "";
                sliceBytes = 0;
                if (textBytes > 0) truncated = true;
            }
            else if (textBytes <= remaining)
            {
                slice = text;
                sliceBytes = textBytes;
            }
            else
            {
                slice = ClipUtf8(text, remaining);
                sliceBytes = Wire.Utf8.GetByteCount(slice);
                truncated = true;
            }

            remaining = Math.Max(0, remaining - sliceBytes);
            totalIncludedBytes += sliceBytes;
            if (truncated) anyTruncated = true;

            // #179. Extract omitted Markdown headings from the unincluded suffix so model & human know what was cut.
            string[]? omittedHeadings = null;
            if (truncated && !string.IsNullOrEmpty(item.FullDecodedText))
            {
                var suffix = slice.Length < item.FullDecodedText.Length
                    ? item.FullDecodedText[slice.Length..]
                    : "";
                var headings = ExtractHeadings(suffix);
                if (headings.Length > 0) omittedHeadings = headings;
            }

            entries.Add(new(item.Scope, item.RelativePath, item.FullPath, item.RawBytes, sliceBytes,
                truncated, false, item.Digest, omittedHeadings, item.LastModifiedDays));

            if (sliceBytes > 0)
            {
                if (includedFiles == 0)
                {
                    block.AppendLine();
                    block.AppendLine("【已钉固指令文件（仅作项目与用户工作约束参考，不授予任何文件读取、写入、命令执行或改档权限）】");
                }
                includedFiles++;
                var scopeLabel = item.Scope == "project" ? "项目" : "用户";
                block.Append("### [").Append(scopeLabel).Append("] ").Append(item.RelativePath);
                if (truncated) block.Append($"（已截断：载入 {sliceBytes}/{item.RawBytes} 字节，省略 {Math.Max(0, item.RawBytes - sliceBytes)} 字节）");
                block.AppendLine();
                block.AppendLine(slice.TrimEnd());
            }
        }

        // #179. Always append a per-file manifest + omitted section outline whenever files exist and
        // truncation, skipped links, or hard-rule conflicts occurred.
        if (entries.Count > 0 && (anyTruncated || skippedLinks > 0 || (hardRules?.Conflicts.Length ?? 0) > 0))
        {
            if (includedFiles == 0)
            {
                block.AppendLine();
                block.AppendLine("【已钉固指令文件（仅作项目与用户工作约束参考，不授予任何文件读取、写入、命令执行或改档权限）】");
            }
            block.AppendLine();
            block.AppendLine("【指令文件载入清单】");
            foreach (var e in entries)
            {
                var scopeLabel = e.Scope == "project" ? "项目" : "用户";
                var readHint = e.Scope == "project" && validProjectRoot != null ? "，可用 read_file 按需读取" : "";
                if (e.SkippedLink)
                {
                    block.AppendLine($"- [{scopeLabel}] {e.RelativePath}：软链接/多硬链接，已跳过");
                }
                else if (e.IncludedBytes == 0)
                {
                    var outline = e.OmittedHeadings is { Length: > 0 }
                        ? "；章节大纲：" + string.Join(" / ", e.OmittedHeadings.Take(8))
                        : "";
                    block.AppendLine($"- [{scopeLabel}] {e.RelativePath}：未载入（0/{e.RawBytes} 字节，超出窗口预算{readHint}{outline}）");
                }
                else if (e.Truncated)
                {
                    var omitted = Math.Max(0, e.RawBytes - e.IncludedBytes);
                    var outline = e.OmittedHeadings is { Length: > 0 }
                        ? "；未载入章节：" + string.Join(" / ", e.OmittedHeadings.Take(8))
                        : "";
                    block.AppendLine($"- [{scopeLabel}] {e.RelativePath}：已截断（{e.IncludedBytes}/{e.RawBytes} 字节，省略 {omitted} 字节{readHint}{outline}）");
                }
                else
                {
                    block.AppendLine($"- [{scopeLabel}] {e.RelativePath}：完整载入（{e.IncludedBytes} 字节）");
                }
            }
            if (hardRules is { Conflicts.Length: > 0 })
            {
                block.AppendLine();
                block.AppendLine("【硬规则冲突 · 请先请用户裁定，不得自行挑一条覆盖（abstain）】");
                foreach (var c in hardRules.Conflicts)
                    block.AppendLine($"- 规则 `{c.Key}` 冲突：{c.SourceA} 要求 `{c.ValueA}`，而 {c.SourceB} 要求 `{c.ValueB}`");
            }
        }

        return new PinnedInstructionsSnapshot(
            UserDirConfigured: hasUser,
            ProjectRoot: validProjectRoot,
            UserRoot: validUserRoot,
            TotalRawBytes: totalRawBytes,
            IncludedBytes: totalIncludedBytes,
            BudgetBytes: budget,
            Truncated: anyTruncated,
            SkippedLinkCount: skippedLinks,
            Entries: [..entries],
            PinnedBlock: block.ToString().TrimEnd(),
            HardRules: hardRules,
            StalePaths: stalePaths.Length > 0 ? stalePaths : null);
    }

    // #179. Parse optional fenced ```longe-rules blocks and detect deterministic cross-file conflicts.
    private static PinnedHardRules? ExtractHardRules(List<DiscoveredFile> files)
    {
        var forbid = new Dictionary<string, string>(StringComparer.Ordinal);
        var allow = new Dictionary<string, string>(StringComparer.Ordinal);
        var requireVerify = new List<string>();
        var kvRules = new Dictionary<string, (string Value, string Source)>(StringComparer.Ordinal);
        var conflicts = new List<PinnedRuleConflict>();

        foreach (var f in files)
        {
            if (f.SkippedLink || string.IsNullOrEmpty(f.FullDecodedText)) continue;
            var source = $"[{(f.Scope == "project" ? "项目" : "用户")}] {f.RelativePath}";
            var inBlock = false;
            foreach (var rawLine in f.FullDecodedText.Split('\n'))
            {
                var t = rawLine.Trim();
                if (!inBlock)
                {
                    if (t.Equals("```longe-rules", StringComparison.OrdinalIgnoreCase) ||
                        t.Equals("~~~longe-rules", StringComparison.OrdinalIgnoreCase))
                        inBlock = true;
                    continue;
                }
                if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal))
                {
                    inBlock = false;
                    continue;
                }
                if (t.Length == 0 || t.StartsWith('#')) continue;

                var colon = t.IndexOf(':');
                if (colon > 0)
                {
                    var key = t[..colon].Trim().ToLowerInvariant();
                    var val = t[(colon + 1)..].Trim();
                    if (val.Length == 0) continue;
                    if (key is "forbid_path" or "forbid_paths")
                    {
                        var norm = ProjectPlan.NormalizeRelPath(val);
                        if (norm.Length > 0)
                        {
                            if (allow.TryGetValue(norm, out var allowSrc))
                                conflicts.Add(new($"path:{norm}", "allow_path", allowSrc, "forbid_path", source));
                            forbid.TryAdd(norm, source);
                        }
                        continue;
                    }
                    if (key is "allow_path" or "allow_paths")
                    {
                        var norm = ProjectPlan.NormalizeRelPath(val);
                        if (norm.Length > 0)
                        {
                            if (forbid.TryGetValue(norm, out var forbidSrc))
                                conflicts.Add(new($"path:{norm}", "forbid_path", forbidSrc, "allow_path", source));
                            allow.TryAdd(norm, source);
                        }
                        continue;
                    }
                    if (key is "require_verify" or "verify_command")
                    {
                        if (!requireVerify.Contains(val, StringComparer.Ordinal)) requireVerify.Add(val);
                        continue;
                    }
                    // Generic key: value rule (YAML-style), checked deterministically for cross-file conflicts.
                    if (kvRules.TryGetValue(key, out var prevColon))
                    {
                        if (!string.Equals(prevColon.Value, val, StringComparison.Ordinal))
                            conflicts.Add(new(key, prevColon.Value, prevColon.Source, val, source));
                    }
                    else
                    {
                        kvRules[key] = (val, source);
                    }
                    continue;
                }

                // Generic deterministic key=value rule: `rule <key> = <value>` or `<key> = <value>`.
                var eq = t.IndexOf('=');
                if (eq > 0)
                {
                    var rawKey = t[..eq].Trim();
                    if (rawKey.StartsWith("rule ", StringComparison.OrdinalIgnoreCase))
                        rawKey = rawKey[5..].Trim();
                    var val = t[(eq + 1)..].Trim();
                    if (rawKey.Length == 0 || val.Length == 0) continue;
                    if (kvRules.TryGetValue(rawKey, out var prev))
                    {
                        if (!string.Equals(prev.Value, val, StringComparison.Ordinal))
                            conflicts.Add(new(rawKey, prev.Value, prev.Source, val, source));
                    }
                    else
                    {
                        kvRules[rawKey] = (val, source);
                    }
                }
            }
        }

        if (forbid.Count == 0 && allow.Count == 0 && requireVerify.Count == 0 && conflicts.Count == 0)
            return null;
        return new PinnedHardRules(
            [..forbid.Keys.Order(StringComparer.Ordinal)],
            [..allow.Keys.Order(StringComparer.Ordinal)],
            [..requireVerify],
            [..conflicts]);
    }

    // #179. Deterministic check for backticked project-relative file/dir references that no longer exist on disk.
    private static string[] ScanStalePaths(string projectRoot, List<DiscoveredFile> files)
    {
        var stale = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files)
        {
            if (f.SkippedLink || f.Scope != "project" || string.IsNullOrEmpty(f.FullDecodedText)) continue;
            var inFence = false;
            foreach (var line in f.FullDecodedText.Split('\n'))
            {
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }
                if (inFence) continue;
                foreach (Match m in BacktickPathRegex().Matches(line))
                {
                    var raw = m.Groups[1].Value.Trim();
                    // Ignore URLs, placeholders, or glob patterns.
                    if (raw.Contains("://", StringComparison.Ordinal) || raw.Contains('*') ||
                        raw.Contains('<') || raw.Contains('>') || raw.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
                        raw.StartsWith('/'))
                        continue;
                    var norm = ProjectPlan.NormalizeRelPath(raw);
                    if (norm.Length == 0 || norm.Split('/').Any(p => p is "" or "." or "..")) continue;
                    // Only check paths that look like concrete repo files (contain an extension or known root prefix).
                    var ext = Path.GetExtension(norm);
                    if (string.IsNullOrEmpty(ext) || ext.Length > 8) continue;
                    var full = Path.Combine(projectRoot, norm);
                    if (!File.Exists(full) && !Directory.Exists(full))
                    {
                        stale.Add($"{f.RelativePath} → {norm}");
                        if (stale.Count >= MaxStalePaths) return [..stale.Order(StringComparer.Ordinal)];
                    }
                }
            }
        }
        return [..stale.Order(StringComparer.Ordinal)];
    }

    private static string[] ExtractHeadings(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var list = new List<string>();
        var inFence = false;
        foreach (var raw in text.Split('\n'))
        {
            var t = raw.TrimStart();
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence) continue;
            var m = HeadingRegex().Match(t);
            if (!m.Success) continue;
            var heading = m.Groups[2].Value.Trim();
            if (heading.Length > 0)
            {
                list.Add(heading.Length > 60 ? heading[..60] + "…" : heading);
                if (list.Count >= MaxOmittedHeadings) break;
            }
        }
        return [..list];
    }

    // R-22, S-10, S-17. What the session record keeps in place of the pinned block: which files were pinned,
    // how much of each and whether links were skipped, never the file text itself.
    internal static string Describe(PinnedInstructionsSnapshot snapshot)
    {
        var sb = new StringBuilder("【已钉固指令文件，正文不入会话记录】");
        foreach (var e in snapshot.Entries)
        {
            var scope = e.Scope == "project" ? "项目" : "用户";
            sb.Append('\n').Append('[').Append(scope).Append("] ").Append(e.RelativePath);
            if (e.SkippedLink) { sb.Append("：链接，已跳过"); continue; }
            sb.Append('：').Append(e.IncludedBytes).Append('/').Append(e.RawBytes).Append(" 字节");
            if (e.Truncated) sb.Append("，已截断");
        }
        if (snapshot.SkippedLinkCount > 0) sb.Append("\n跳过链接 ").Append(snapshot.SkippedLinkCount).Append(" 个");
        if (snapshot.HardRules is { Conflicts.Length: > 0 } hr)
            sb.Append("\n硬规则冲突 ").Append(hr.Conflicts.Length).Append(" 处");
        return sb.ToString();
    }

    // Check whether an entry's current on-disk file changed since the locked snapshot (for #155).
    internal static bool HasDiskChanged(PinnedInstructionEntry entry)
    {
        if (entry.SkippedLink || string.IsNullOrEmpty(entry.Digest)) return false;
        try
        {
            if (LocalPathProbe.InspectKind(entry.FullPath) != LocalPathEntryKind.RegularFile) return true;
            if (ProjectFile.Linked(entry.FullPath)) return true;
            var root = Path.GetDirectoryName(entry.FullPath);
            var name = Path.GetFileName(entry.FullPath);
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(name)) return false;
            var current = ProjectFile.Read(root, name);
            return !string.Equals(current.Digest, entry.Digest, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is DeskError or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    internal static InstructionHealthView ToHealthView(
        PinnedInstructionsSnapshot snapshot,
        bool locked,
        int effectiveMaxInput,
        bool isExternal)
    {
        var capacityKnown = effectiveMaxInput > 0;
        double? ratio = capacityKnown
            ? Math.Round(100.0 * snapshot.IncludedBytes / effectiveMaxInput, 1, MidpointRounding.AwayFromZero)
            : null;
        var entries = snapshot.Entries.Select(e => new InstructionHealthEntry(
            e.Scope,
            e.RelativePath,
            e.RawBytes,
            e.IncludedBytes,
            e.Truncated,
            e.SkippedLink,
            locked && HasDiskChanged(e),
            e.OmittedHeadings,
            e.LastModifiedDays)).ToArray();
        var loadedCount = entries.Count(e => !e.SkippedLink && e.IncludedBytes > 0);
        return new InstructionHealthView(
            UserDirConfigured: snapshot.UserDirConfigured,
            Locked: locked,
            LoadedCount: loadedCount,
            TotalRawBytes: snapshot.TotalRawBytes,
            IncludedBytes: snapshot.IncludedBytes,
            BudgetBytes: snapshot.BudgetBytes,
            Truncated: snapshot.Truncated,
            SkippedLinkCount: snapshot.SkippedLinkCount,
            CapacityKnown: capacityKnown,
            IsExternal: isExternal,
            RatioPercent: ratio,
            HighShare: capacityKnown && ratio >= 15.0,
            Entries: entries,
            HardRules: snapshot.HardRules,
            StalePaths: snapshot.StalePaths);
    }

    internal static string[]? TraceDigests(PinnedInstructionsSnapshot? snapshot)
    {
        if (snapshot == null || snapshot.Entries.Length == 0) return null;
        return snapshot.Entries.Select(e => e.SkippedLink
            ? $"{e.Scope}:{e.RelativePath} (skipped:link)"
            : $"{e.Scope}:{e.RelativePath} ({e.IncludedBytes}/{e.RawBytes} B{(e.Truncated ? ", truncated" : "")}) sha256={e.Digest}").ToArray();
    }

    private static void ScanDirectory(List<DiscoveredFile> collected, string root, string scope)
    {
        var seenDigests = new HashSet<string>(StringComparer.Ordinal);
        var chainRemaining = ChainCapBytes;
        var nowUtc = DateTime.UtcNow;

        foreach (var name in FileNames)
        {
            var path = Path.Combine(root, name);
            var kind = LocalPathProbe.InspectKind(path);
            if (kind == null) continue;

            // D-24: never follow symlinks or read multi-hardlink instruction files.
            if (ProjectFile.Linked(path))
            {
                collected.Add(new(scope, name, path, null, null, 0, SkippedLink: true, ChainClipped: false, Digest: null, LastModifiedDays: null));
                continue;
            }
            if (kind != LocalPathEntryKind.RegularFile) continue;

            ProjectFile file;
            string decoded;
            int? ageDays = null;
            try
            {
                file = ProjectFile.Read(root, name);
                decoded = DecodeUtf8Text(file.Bytes);
                var mtime = File.GetLastWriteTimeUtc(file.Path);
                if (mtime.Year > 1980) ageDays = Math.Max(0, (int)Math.Floor((nowUtc - mtime).TotalDays));
            }
            catch (Exception e) when (e is DeskError or IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (!seenDigests.Add(file.Digest)) continue;

            var rawBytes = Wire.Utf8.GetByteCount(decoded);
            var chainClipped = false;
            string text;
            if (chainRemaining <= 0)
            {
                text = "";
                chainClipped = rawBytes > 0;
            }
            else if (rawBytes <= chainRemaining)
            {
                text = decoded;
                chainRemaining -= rawBytes;
            }
            else
            {
                text = ClipUtf8(decoded, chainRemaining);
                chainRemaining = Math.Max(0, chainRemaining - Wire.Utf8.GetByteCount(text));
                chainClipped = true;
            }

            collected.Add(new(scope, name, file.Path, decoded, text, rawBytes, SkippedLink: false,
                ChainClipped: chainClipped, Digest: file.Digest, LastModifiedDays: ageDays));
        }
    }

    internal static string DecodeUtf8Text(byte[] bytes)
    {
        string text;
        try { text = Wire.Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new DeskError("NOT_TEXT"); }
        if (text.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\t' or '\n')))
            throw new DeskError("NOT_TEXT");
        return text.TrimStart('\ufeff').Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    internal static string ClipUtf8(string text, int maxBytes)
    {
        if (maxBytes <= 0 || string.IsNullOrEmpty(text)) return "";
        if (Wire.Utf8.GetByteCount(text) <= maxBytes) return text;
        int chars = 0, bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > maxBytes) break;
            bytes += rune.Utf8SequenceLength;
            chars += rune.Utf16SequenceLength;
        }
        return text[..chars];
    }
}
