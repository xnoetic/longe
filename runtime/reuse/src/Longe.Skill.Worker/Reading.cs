using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Longe.LocalStorage;

namespace Longe.Skill.Worker;

/// <summary>Why something was not done. The page has the words for each code; nothing was changed.</summary>
internal sealed class Refusal(string code, string? detail = null) : Exception
{
    internal string Code => code;
    internal string? Detail => detail;
}

/// <summary>One skill folder, read as a whole: what the library shows of it and what it hands on. The other files
/// are kept as digests, which is all a comparison needs.</summary>
internal sealed record Reading(string Digest, string DocumentDigest, string Name, string Description, string? Version, string Text, string Body,
    long Bytes, IReadOnlyDictionary<string,string> Files)
{
    internal const string Document = "SKILL.md";
    // R-1. The whole of it goes to the model.
    private const int MaxDocument = 128 * 1024, MaxName = 64;

    /// <summary>R-1. Reads a folder on this computer the way importing it would. Refuses what may not come in.</summary>
    internal static async Task<Reading> LookAsync(string folder, CancellationToken stop)
    {
        // Said before anything is read: somebody may have pointed at a folder with everything in it.
        if (Directory.Exists(folder) && !File.Exists(Path.Combine(folder,Document))) throw new Refusal("absent");
        LocalContentSnapshot content;
        try { content = await LocalContentSnapshot.CaptureDirectoryAsync(folder,stop); }
        catch (LocalPathSecurityException error)
        {
            throw new Refusal(error.Failure switch
            {
                LocalPathSecurityFailure.Missing => "gone",
                LocalPathSecurityFailure.ReparsePoint or LocalPathSecurityFailure.ReparsePointTarget or LocalPathSecurityFailure.UnexpectedType => "link",
                _ => "unreadable",
            });
        }
        catch (InvalidDataException) { throw new Refusal("size"); }
        catch (ArgumentException) { throw new Refusal("filename"); }
        catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException) { throw new Refusal("gone"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { throw new Refusal("unreadable"); }

        return Validate(content);
    }

    internal static Reading Validate(LocalContentSnapshot content)
    {
        if (!content.Paths.Contains(Document)) throw new Refusal("absent");
        if (content.ReadBytes(Document).Length > MaxDocument) throw new Refusal("long");
        var reading = Of(content) ?? throw new Refusal("malformed");
        if (reading.Name.Length == 0 || reading.Description.Length == 0) throw new Refusal("undeclared");
        if (!Sound(reading.Name)) throw new Refusal("name");
        return reading;
    }

    /// <summary>What came in earlier is not judged again by limits that may have changed since. Null when the
    /// document cannot be read.</summary>
    internal static Reading? Of(LocalContentSnapshot content)
    {
        try
        {
            var text = content.ReadText(Document);
            var document = SkillDocument.Parse(text);
            // The engine refuses to store what this refuses.
            document.Summarize("skill","library");
            return new Reading(content.Digest,Convert.ToHexStringLower(SHA256.HashData(content.ReadBytes(Document))),document.Name ?? "",document.Description ?? "",document.Version,text,document.Body,content.TotalBytes,
                content.Paths.Where(path => path != Document).ToDictionary(path => path,
                    path => Convert.ToHexStringLower(SHA256.HashData(content.ReadBytes(path))),StringComparer.Ordinal));
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or FileNotFoundException) { return null; }
    }

    // Two names that look alike have to be alike.
    private static bool Sound(string name) => name.Length <= 4 * MaxName && new StringInfo(name).LengthInTextElements <= MaxName &&
        name.EnumerateRunes().All(rune => Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse));
}
