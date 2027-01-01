using System.Security.Cryptography;
using System.Text;
using Longe.LocalStorage;
using Longe.Skill.Library;

namespace Longe.Skill.Worker;

internal sealed partial class SkillShelf
{
    // R-13. Offsets are meaningful only within one ordered inventory. Include aliases so
    // another window moving a copy cannot silently change a later page's provenance.
    private static string InventoryId(SkillDiscoverySnapshot snapshot)
    {
        var rows = new StringBuilder();
        foreach (var skill in snapshot.Skills)
        {
            rows.Append(skill.Identity).Append(skill.DocumentDigest);
            foreach (var installation in skill.Installations)
                rows.Append(installation.Provider).Append('\0').Append(installation.Location).Append('\0');
            rows.Append('\0');
        }
        return Stamp(rows.ToString());
    }

    // R-11. Resolve only entries in the current user-level catalogue. An app page or a
    // model never supplies a file name. Never pass a physical location across this wire.
    private async Task<object> LocalListAsync(int from, CancellationToken stop)
    {
        var snapshot = await lookout.DiscoverForReviewAsync(stop);
        // R-13. Discovery already merged aliases. Only distinct source directories count as copies.
        var copies = snapshot.Skills.GroupBy(s => s.DocumentDigest).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var (skills,next) = await PageAsync(snapshot.Skills,from,item =>
        {
            var review = item.Review!;
            IReadOnlyList<string> signals = copies.Contains(item.DocumentDigest) ? [..review.Signals,"文档内容相同"] : review.Signals;
            return ValueTask.FromResult<object?>(new
            {
                id=item.Identity,name=Short(item.Declared ?? item.Name,128),description=Short(item.Description),
                digest=item.DocumentDigest,tools=item.Installations.Select(i => i.Provider).Distinct().ToArray(),
                estimatedTokens=review.EstimatedTokens,repeatedTokens=review.RepeatedTokens,signals
            });
        });
        return new { skills,next,partial=snapshot.Issues.Count != 0,inventory=InventoryId(snapshot) };
    }

    private async Task<object> LocalReadAsync(string id, string digest, int from, CancellationToken stop)
    {
        var snapshot = await lookout.DiscoverAsync(stop);
        var entry = snapshot.Skills.FirstOrDefault(s => s.Identity == id && s.DocumentDigest == digest);
        if (entry == null) return new { current=false };
        try
        {
            // Read just the document, including the declaration. Scripts are never opened.
            var file = await LocalContentSnapshot.CaptureFileAsync(Path.Combine(entry.Location,Reading.Document),Reading.Document,stop);
            var bytes = file.ReadBytes(Reading.Document);
            if (bytes.Length > 128 * 1024 || Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest)
                return new { current=false };
            var full = file.ReadText(Reading.Document);
            if (from > full.Length || from < full.Length && char.IsLowSurrogate(full[from])) return new { current=false };
            var (text,next) = Piece(full,from);
            return new { current=true,digest,text,next };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return new { current=false };
        }
    }

    // R-10. Preview is in memory. Only an explicit confirmation from this app may publish
    // the exact bytes which were shown, under the same library revision as an ordinary import.
    private static (LocalContentSnapshot Snapshot, Reading Reading) Draft(string markdown)
    {
        if (Encoding.UTF8.GetByteCount(markdown) > 12 * 1024) throw new Refusal("draftSize");
        var content = LocalContentSnapshot.FromFiles([new(Reading.Document,Encoding.UTF8.GetBytes(markdown))]);
        var reading = Reading.Validate(content);
        if (string.IsNullOrWhiteSpace(reading.Body)) throw new Refusal("draftBody");
        return (content,reading);
    }

    private async Task<object> PreviewDraftAsync(string markdown, CancellationToken stop)
    {
        var (_,reading) = Draft(markdown);
        var state = await KeptAsync(stop);
        var known = Known(state,reading.Digest);
        var taken = known == null ? Taken(await NamesAsync(state,stop),reading.Name,null) : null;
        return new { name=reading.Name,description=Short(reading.Description,2000),version=reading.Version,
            digest=reading.Digest,size=reading.Bytes,known,taken=taken?.Code,detail=taken?.Detail };
    }

    private async Task<SkillLibrarySnapshot> ImportDraftAsync(SkillLibrarySnapshot state, string markdown, string digest, bool enable, CancellationToken stop)
    {
        var (content,reading) = Draft(markdown);
        if (reading.Digest != digest) throw new Refusal("changed");
        if (Known(state,digest) is { } known) throw new Refusal(known);
        await FreeAsync(state,reading.Name,null,stop);
        return await library.AddDraftAsync(content,Guid.NewGuid().ToString("N"),enable,state.Revision,intent,stop);
    }
}
