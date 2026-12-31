using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Skill.Worker;

/// <summary>M15-11 (#339 Part 2), Skills R-8 / S-6 / A-23..A-24.
/// Read-only bundled library skills embedded directly inside <c>Longe.Skill.Worker.dll</c>
/// (e.g. 「灯下排版」). Ships enabled by default without writing any files to the private directory
/// until the user explicitly toggles a bundled skill on or off.</summary>
internal sealed record BundledLibrarySkill(
    string Id,
    string Slug,
    string Name,
    string Description,
    string Version,
    string Digest,
    string FullText,
    string Body);

internal sealed record BundledSkillStateDoc(long Revision, string[] DisabledIds);

internal static class BundledLibrarySkills
{
    internal static string BundledIdForSlug(string slug) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("longe:bundled-skill:" + slug)));

    internal static readonly string DengxiaTypesetId = BundledIdForSlug("dengxia-typeset");

    internal static readonly BundledLibrarySkill[] All = LoadAll();

    internal static readonly string[] ReservedNames = All
        .SelectMany(s => new[] { s.Name, s.Slug })
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    internal static BundledLibrarySkill? FindById(string id) =>
        All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));

    internal static BundledLibrarySkill? FindByDigest(string digest) =>
        All.FirstOrDefault(s => string.Equals(s.Digest, digest, StringComparison.Ordinal));

    internal static BundledSkillStateDoc ReadState(string home)
    {
        var path = Path.Combine(home, "bundled-state.json");
        if (!File.Exists(path)) return new BundledSkillStateDoc(0, []);
        try
        {
            var raw = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<BundledSkillStateDoc>(raw);
            return parsed == null ? new BundledSkillStateDoc(0, []) : parsed with { DisabledIds = parsed.DisabledIds ?? [] };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new BundledSkillStateDoc(0, []);
        }
    }

    internal static BundledSkillStateDoc SaveToggle(string home, BundledSkillStateDoc current, string id, bool enable)
    {
        var set = current.DisabledIds.ToHashSet(StringComparer.Ordinal);
        if (enable) set.Remove(id);
        else set.Add(id);
        var next = new BundledSkillStateDoc(current.Revision + 1, set.OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Directory.CreateDirectory(home);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        AtomicFile.WriteAsync(
            Path.Combine(home, "bundled-state.json"),
            (s, ct) => s.WriteAsync(bytes, ct),
            AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Any).AsTask().GetAwaiter().GetResult();
        return next;
    }

    private static BundledLibrarySkill[] LoadAll()
    {
        var asm = typeof(BundledLibrarySkills).Assembly;
        var list = new List<BundledLibrarySkill>();
        foreach (var resourceName in asm.GetManifestResourceNames().OrderBy(n => n, StringComparer.Ordinal))
        {
            if (!resourceName.EndsWith("SKILL.md", StringComparison.Ordinal)) continue;
            using var stream = asm.GetManifestResourceStream(resourceName);
            if (stream == null) continue;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            var fullText = Encoding.UTF8.GetString(bytes);
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var (name, description, version, body) = ParseFrontmatter(fullText);
            var slug = resourceName.Contains("dengxia-typeset", StringComparison.OrdinalIgnoreCase)
                ? "dengxia-typeset"
                : name;
            var id = BundledIdForSlug(slug);
            list.Add(new BundledLibrarySkill(id, slug, name, description, version, digest, fullText, body));
        }
        return [.. list];
    }

    private static (string Name, string Description, string Version, string Body) ParseFrontmatter(string text)
    {
        var normalized = text.Replace("\r\n", "\n");
        var name = "灯下排版";
        var description = "";
        var version = "1.0.0";
        var body = normalized;
        if (normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            var endIdx = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
            if (endIdx > 0)
            {
                var head = normalized[4..endIdx];
                body = normalized[(endIdx + 5)..].TrimStart('\n');
                foreach (var rawLine in head.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.StartsWith("name:", StringComparison.Ordinal))
                        name = Unquote(line[5..]);
                    else if (line.StartsWith("description:", StringComparison.Ordinal))
                        description = Unquote(line[12..]);
                    else if (line.StartsWith("version:", StringComparison.Ordinal))
                        version = Unquote(line[8..]);
                }
            }
        }
        return (name, description, version, body);
    }

    private static string Unquote(string raw)
    {
        var s = raw.Trim();
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            return s[1..^1];
        return s;
    }
}
