using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.LocalStorage;
using Longe.Skill.Library;
using Longe.Skill.Library.Local;

namespace Longe.Skill.Worker;

/// <summary>R-9. Only this application's page can move a skill. A location is never a path supplied by the page.</summary>
internal sealed partial class SkillShelf
{
    private readonly IReadOnlyList<SkillDiscoveryLocation> roots = LocalSkillLibrary.DiscoveryRoots();
    private string Bin => Path.Combine(home,"deleted-skills");

    private static string Stamp(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string TargetId(SkillDiscoveryLocation root) => Stamp(root.Provider + "\0" + root.Location);
    private static string InstallationId(DiscoveredSkill skill, SkillDiscoveryLocation entry) =>
        Stamp(skill.Identity + "\0" + skill.FolderIdentity + "\0" + entry.Provider + "\0" + entry.Location);

    // Discovery follows installation links. For writes use only the exact original location, never the
    // resolved source of a link. Moving a shared source would also disable its aliases in other agents.
    private SkillDiscoveryLocation? RootOf(SkillDiscoveryLocation entry) => roots.FirstOrDefault(root =>
        root.Provider == entry.Provider && entry.Location.StartsWith(root.Location + Path.DirectorySeparatorChar,StringComparison.Ordinal));

    // R-9. A single location in a truncated scan is no evidence of exclusive ownership.
    // A malformed document was inspected and cannot hide another installation of a valid skill.
    private static bool CheckedLocations(SkillDiscoverySnapshot seen) =>
        !seen.Issues.Any(issue => issue.Kind != SkillDiscoveryTrouble.Malformed);

    private object InstallationRow(DiscoveredSkill skill, SkillDiscoveryLocation entry, bool checkedLocations)
    {
        var removable = false;
        if (checkedLocations && skill.Installations.Count == 1 && RootOf(entry) is { } root)
        {
            try { CheckChain(root,entry.Location); removable = true; }
            catch (Exception error) when (error is Refusal or IOException or UnauthorizedAccessException) { }
        }
        return new { id=InstallationId(skill,entry),provider=entry.Provider,place=Shown(entry.Location),removable };
    }

    // A-26. Even a trusted system alias above HOME (e.g. macOS /var) does not make links below it writable.
    private void CheckChain(SkillDiscoveryLocation root, string path)
    {
        if (!root.Location.StartsWith(homes[0] + Path.DirectorySeparatorChar,StringComparison.Ordinal) ||
            path != root.Location && !path.StartsWith(root.Location + Path.DirectorySeparatorChar,StringComparison.Ordinal) ||
            path != Path.GetFullPath(path)) throw new Refusal("location");
        for (var current = path; current != homes[0]; current = Path.GetDirectoryName(current) ?? throw new Refusal("location"))
            if (new DirectoryInfo(current).LinkTarget != null) throw new Refusal("link");
    }

    // Discovery stops at a SKILL.md. Never place a skill under another skill, even if the
    // same parent directory still exists and only its role changed since deletion.
    private void CheckContainer(SkillDiscoveryLocation root, string parent)
    {
        CheckChain(root,parent);
        for (var folder = parent; ; folder = Path.GetDirectoryName(folder) ?? throw new Refusal("location"))
        {
            if (OwnerOnlyPath.ValidateFileOrDirectoryIfExists(Path.Combine(folder,Reading.Document))) throw new Refusal("occupied");
            if (folder == root.Location) return;
        }
    }

    private async Task<object> AtLocationsAsync(Func<Task<object>> operation, CancellationToken stop)
    {
        await changing.WaitAsync(stop);
        try { return await operation(); }
        catch (SkillLibraryConflictException) { throw new Refusal("changed"); }
        catch (JsonException) { throw new Refusal("archive"); }
        catch (LocalPathSecurityException error) { throw new Refusal(error.Failure switch
        {
            LocalPathSecurityFailure.ReparsePoint or LocalPathSecurityFailure.ReparsePointTarget => "link",
            LocalPathSecurityFailure.Missing => "gone",
            LocalPathSecurityFailure.IdentityChanged => "changed",
            _ => "unreadable"
        }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        { throw new Refusal("unreadable"); }
        finally { changing.Release(); }
    }

    private async Task<object> InstallAsync(string id, string digest, long revision, string target, string alias, CancellationToken stop)
    {
        var root = roots.FirstOrDefault(r => TargetId(r) == target && r.Provider != "Longe") ?? throw new Refusal("location");
        if (alias.Length is < 1 or > 128 || alias == "node_modules" || Encoding.UTF8.GetByteCount(alias) > 255 ||
            !Rune.IsLetterOrDigit(Rune.GetRuneAt(alias,0)) || alias.EnumerateRunes().Count() > 64 ||
            alias.EnumerateRunes().Any(r => !Rune.IsLetterOrDigit(r) && r.Value is not ('_' or '-'))) throw new Refusal("alias");
        var state = await KeptAsync(stop);
        if (EffectiveRevision(state,BundledLibrarySkills.ReadState(home)) != revision) throw new Refusal("stale");
        LocalContentSnapshot copy;
        if (BundledLibrarySkills.FindById(id) is { } bundled)
        {
            if (digest != bundled.Digest) throw new Refusal("changed");
            copy = LocalContentSnapshot.FromFiles([new(Reading.Document,Encoding.UTF8.GetBytes(bundled.FullText))]);
        }
        else
        {
            var entry = Entry(state,id);
            if (entry.Removed || entry.Current.Digest != digest) throw new Refusal("changed");
            try { copy = await library.ReadContentAsync(id,digest,stop); }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { throw new Refusal("broken"); }
        }

        CheckChain(root,root.Location);
        if (!OwnerOnlyPath.ValidateDirectoryIfExists(root.Location,tightenPermissions:false)) OwnerOnlyPath.EnsureDirectory(root.Location);
        var parent = OwnerOnlyPath.CaptureDirectory(root.Location,tightenPermissions:false);
        var destination = Path.Combine(root.Location,alias);
        CheckContainer(root,root.Location);
        if (OwnerOnlyPath.ValidateFileOrDirectoryIfExists(destination)) throw new Refusal("occupied");

        // Prepare privately. A crash or a second writer cannot expose a partial skill or replace the winner.
        var stage = Path.Combine(home,"install-" + Guid.NewGuid().ToString("N"));
        OwnerOnlyPath.EnsureDirectory(stage);
        var identity = OwnerOnlyPath.CaptureDirectory(stage);
        try
        {
            foreach (var file in copy.Paths)
            {
                var path = Path.Combine(stage,file.Replace('/',Path.DirectorySeparatorChar));
                OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(path)!);
                await WriteNewAsync(path,copy.ReadBytes(file),stop);
            }
            await AtomicDirectory.MoveVerifiedAsync(stage,identity,destination,async (path,ct) =>
            {
                CheckContainer(root,root.Location);
                OwnerOnlyPath.ValidateDirectory(root.Location,parent,tightenPermissions:false);
                await VerifyTreeAsync(path,copy.Digest,ct);
            },stop);
        }
        catch
        {
            if (OwnerOnlyPath.ValidateDirectoryIfExists(stage,tightenPermissions:false)) OwnerOnlyPath.DeletePrivateTree(stage,identity);
            throw;
        }
        return new { place=Shown(destination) };
    }

    private static async Task WriteNewAsync(string path, byte[] bytes, CancellationToken stop)
    {
        await AtomicFile.WriteAsync(path,(stream,ct) => stream.WriteAsync(bytes,ct),AtomicFilePermissions.OwnerOnly,
            AtomicFileTargetExpectation.Missing,stop);
        OwnerOnlyPath.SyncDirectory(Path.GetDirectoryName(path)!);
    }

    private static async ValueTask<string> VerifyTreeAsync(string folder, string digest, CancellationToken stop)
    {
        // Unlike the import snapshot this includes .git and rejects extra empty directories.
        var content = await LocalContentSnapshot.CaptureArtifactDirectoryAsync(folder,stop);
        if (content.Digest != digest || !content.Paths.Contains(Reading.Document)) throw new Refusal("changed");
        return Stamp(string.Join('\0',content.Paths.Where(content.IsExecutable)));
    }

    // The receipt is durable before the single no-replace move. A directory in the bin means deletion
    // finished. An interrupted movement therefore leaves exactly one usable copy, even across a restart.
    private sealed record Receipt(string Target, string Relative, string Parent, string Folder, string Name, string Digest,
        string Executables, long At, Guid Nonce);
    private static string IdentityOf(string path) => OwnerOnlyPath.DescribeIdentity(OwnerOnlyPath.CaptureDirectory(path,tightenPermissions:false));
    private static string ReceiptId(byte[] record) => Convert.ToHexStringLower(SHA256.HashData(record));

    private async Task<object> UninstallAsync(string id, string digest, CancellationToken stop)
    {
        // Never trust a path remembered by a page or an older scan. Locate it among current installations.
        var current = await lookout.DiscoverAsync(stop);
        if (!CheckedLocations(current)) throw new Refusal("unreadable");
        foreach (var skill in current.Skills)
        foreach (var entry in skill.Installations)
        {
            if (InstallationId(skill,entry) != id) continue;
            if (skill.Installations.Count != 1) throw new Refusal("link");
            var root = RootOf(entry) ?? throw new Refusal("location");
            var path = entry.Location;
            CheckChain(root,path);
            var identity = OwnerOnlyPath.CaptureDirectory(path,tightenPermissions:false);
            if (OwnerOnlyPath.DescribeIdentity(identity) != skill.FolderIdentity) throw new Refusal("changed");
            var parent = Path.GetDirectoryName(path)!;
            var record = new Receipt(TargetId(root),Path.GetRelativePath(root.Location,path),IdentityOf(parent),
                skill.FolderIdentity,Short(skill.Declared ?? skill.Name),digest,await VerifyTreeAsync(path,digest,stop),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Guid.NewGuid());
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record,Json);
            var key = ReceiptId(bytes);
            OwnerOnlyPath.EnsureDirectory(Bin);
            OwnerOnlyPath.SyncDirectory(home);
            await WriteNewAsync(Path.Combine(Bin,key + ".json"),bytes,stop);
            await AtomicDirectory.MoveVerifiedAsync(path,identity,Path.Combine(Bin,key),async (folder,ct) =>
            {
                CheckContainer(root,parent);
                if (IdentityOf(parent) != record.Parent) throw new Refusal("changed");
                if (await VerifyTreeAsync(folder,digest,ct) != record.Executables) throw new Refusal("changed");
            },stop);
            return new { id=key,place=Shown(path) };
        }
        throw new Refusal("location");
    }

    private static bool IsId(string id) => id.Length == 64 && id.All(char.IsAsciiHexDigitLower);

    private async Task<(Receipt Record,SkillDiscoveryLocation Root,string Path)> ReadReceiptAsync(string id, CancellationToken stop)
    {
        if (!IsId(id)) throw new Refusal("archive");
        var bytes = (await LocalContentSnapshot.CaptureFileAsync(Path.Combine(Bin,id + ".json"),"record",stop)).ReadBytes("record");
        if (bytes.Length > 32 * 1024 || ReceiptId(bytes) != id) throw new Refusal("archive");
        var record = JsonSerializer.Deserialize<Receipt>(bytes,Json) ?? throw new Refusal("archive");
        var root = roots.FirstOrDefault(r => TargetId(r) == record.Target) ?? throw new Refusal("archive");
        if (record.Relative is not {Length:>0} || Path.IsPathRooted(record.Relative) ||
            record.Relative.Split(Path.DirectorySeparatorChar).Any(part => part is "" or "." or "..")) throw new Refusal("archive");
        var path = Path.Combine(root.Location,record.Relative);
        if (Path.GetRelativePath(root.Location,path) != record.Relative) throw new Refusal("archive");
        return (record,root,path);
    }

    private async Task<object> LocationsAsync(int from, CancellationToken stop)
    {
        var targets = from != 0 ? null : roots.Where(r => r.Provider != "Longe").Select(r =>
            new { id=TargetId(r),provider=r.Provider,place=Shown(r.Location) }).ToArray();
        string[] keys = OwnerOnlyPath.ValidateDirectoryIfExists(Bin,tightenPermissions:false)
            ? Directory.EnumerateDirectories(Bin).Select(path => Path.GetFileName(path)).Where(IsId).Order(StringComparer.Ordinal).ToArray() : [];
        var (deleted,next) = await PageAsync(keys,from,async id =>
        {
            try
            {
                var (record,root,path) = await ReadReceiptAsync(id,stop);
                return new { id,name=record.Name,provider=root.Provider,place=Shown(path),digest=record.Digest,at=record.At };
            }
            // One damaged receipt must not hide the other recoverable skills.
            catch (Exception e) when (e is Refusal or JsonException or IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
            { return null; }
        });
        return new { targets,deleted,next };
    }

    private async Task<object> ReinstallAsync(string id, string digest, CancellationToken stop)
    {
        if (!IsId(id)) throw new Refusal("archive");
        var marker = Path.Combine(Bin,id + ".json");
        var markerIdentity = OwnerOnlyPath.CaptureFile(marker,tightenPermissions:false);
        var (record,root,path) = await ReadReceiptAsync(id,stop);
        if (digest != record.Digest) throw new Refusal("archive");
        var parent = Path.GetDirectoryName(path)!;
        CheckContainer(root,parent);
        if (IdentityOf(parent) != record.Parent) throw new Refusal("archive");
        if (OwnerOnlyPath.ValidateFileOrDirectoryIfExists(path)) throw new Refusal("occupied");
        var archived = Path.Combine(Bin,id);
        var identity = OwnerOnlyPath.CaptureDirectory(archived,tightenPermissions:false);
        if (OwnerOnlyPath.DescribeIdentity(identity) != record.Folder) throw new Refusal("archive");
        await AtomicDirectory.MoveVerifiedAsync(archived,identity,path,async (folder,ct) =>
        {
            CheckContainer(root,parent);
            if (IdentityOf(parent) != record.Parent) throw new Refusal("archive");
            OwnerOnlyPath.ValidateFile(marker,markerIdentity,tightenPermissions:false);
            if (await VerifyTreeAsync(folder,digest,ct) != record.Executables) throw new Refusal("changed");
        },stop);
        // A lost cleanup cannot resurrect the entry: only directories are listed.
        try { OwnerOnlyPath.DeleteFileStrict(marker,markerIdentity); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new { place=Shown(path) };
    }
}
