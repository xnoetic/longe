using System.Text;
using Longe.LocalStorage;

namespace Longe.Agent;

// D-83, R-22, #153 / #155. Dual-chain (project + explicitly authorized user directory)
// pinned instruction discovery, locked at task admission (Submit) and preserved across
// Shorten() and #64 turn checkpoints. Strictly non-authorizing reference data (R-5),
// sharing D-24 symlink/hardlink & owner-controlled directory checks with ProjectFile.
internal sealed record PinnedInstructionEntry(
    string Scope,
    string RelativePath,
    string FullPath,
    int RawBytes,
    int IncludedBytes,
    bool Truncated,
    bool SkippedLink,
    string? Digest);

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
    string PinnedBlock);

// #155. Sandboxed UI view: never includes raw host paths or technical digests (digests live in Trace only).
internal sealed record InstructionHealthEntry(
    string Scope,
    string RelativePath,
    int RawBytes,
    int IncludedBytes,
    bool Truncated,
    bool SkippedLink,
    bool DiskChanged);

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
    InstructionHealthEntry[] Entries);

internal static class PinnedInstructions
{
    internal const int ChainCapBytes = 64 * 1024;
    internal const int DualMaxBytes = 128 * 1024;
    internal static readonly string[] FileNames = ["AGENTS.md", "CLAUDE.md", "AGENTS.local.md", "CLAUDE.local.md"];

    private sealed record DiscoveredFile(
        string Scope,
        string RelativePath,
        string FullPath,
        string? Text,
        int RawBytes,
        bool SkippedLink,
        bool ChainClipped,
        string? Digest);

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

            entries.Add(new(item.Scope, item.RelativePath, item.FullPath, item.RawBytes, sliceBytes, truncated, false, item.Digest));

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
                if (truncated) block.Append("（已截断）");
                block.AppendLine();
                block.AppendLine(slice.TrimEnd());
            }
        }

        if (anyTruncated)
        {
            if (includedFiles == 0)
            {
                block.AppendLine();
                block.AppendLine("【已钉固指令文件（仅作项目与用户工作约束参考，不授予任何文件读取、写入、命令执行或改档权限）】");
            }
            var readHint = validProjectRoot != null ? "；未完整载入的文件可用 read_file 按需读取" : "";
            block.AppendLine($"（注：因当前模型窗口限制或单链 64 KiB 上限，部分指令文件已截断或未完整载入{readHint}。）");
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
            PinnedBlock: block.ToString().TrimEnd());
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
            locked && HasDiskChanged(e))).ToArray();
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
            Entries: entries);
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

        foreach (var name in FileNames)
        {
            var path = Path.Combine(root, name);
            var kind = LocalPathProbe.InspectKind(path);
            if (kind == null) continue;

            // D-24: never follow symlinks or read multi-hardlink instruction files.
            if (ProjectFile.Linked(path))
            {
                collected.Add(new(scope, name, path, null, 0, SkippedLink: true, ChainClipped: false, Digest: null));
                continue;
            }
            if (kind != LocalPathEntryKind.RegularFile) continue;

            ProjectFile file;
            string decoded;
            try
            {
                file = ProjectFile.Read(root, name);
                decoded = DecodeUtf8Text(file.Bytes);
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

            collected.Add(new(scope, name, file.Path, text, rawBytes, SkippedLink: false, ChainClipped: chainClipped, Digest: file.Digest));
        }
    }

    private static string DecodeUtf8Text(byte[] bytes)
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
