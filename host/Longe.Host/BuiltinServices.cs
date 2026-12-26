using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Core;
using Longe.LocalStorage;

namespace Longe.Host;

// W03/W11. Both the bundled public key and the code run by the editor are part of the
// installed Host. A file chosen in the browser can never add another trusted key or assembly.
internal sealed class BuiltinServices : IApplicationServices
{
    // R-13. Decode this optional signature separately. Missing or malformed catalogue data
    // must disable the skills without discarding an independently verified workbench.
    internal sealed record Distribution(byte[] PublicKey,SignedBundle Bundle,string Editor,byte[] EditorSignature,
        JsonElement SkillsSignature=default)
    {
        internal bool VerifySkills(VerifiedPackage package,ECDsa key)=>
            SkillsSignature.ValueKind==JsonValueKind.String && SkillsSignature.TryGetBytesFromBase64(out var bytes) &&
            key.VerifyData(AgentDesk.BundledSkillDescriptor(package.Digest),bytes,
                HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
    private readonly string homeDir;
    private readonly StorageHealth? storage;
    private readonly RearviewLedger? rearview;
    private readonly Func<string?>? userInstructionsDir;
    // D-101, workbench R-50 and R-53. Program fills these in once the centre exists; only the bundled workbench gets them.
    internal Func<IReadOnlyCollection<string>>? RunningApps { get; set; }
    internal Func<string?>? Steward { get; set; }
    private readonly string effects;
    private readonly string providers;
    private readonly string applications;
    private readonly string? workbench;
    private readonly string? workbenchDigest;
    private readonly bool skillsVerified;
    private readonly string editor="";
    private enum DeskLeaseState { Active, Draining, Disposed }

    private sealed class BoundDesk(AgentDesk desk)
    {
        private readonly Lock gate=new();
        private DeskLeaseState state=DeskLeaseState.Active;
        private int borrowers;
        private TaskCompletionSource? drained;
        internal AgentDesk Desk { get; }=desk;

        internal (AgentDesk? Desk,IDisposable? Lease) TryBorrow()
        {
            lock (gate)
            {
                if (state!=DeskLeaseState.Active) return (null,null);
                borrowers++;
                return (Desk,new Borrower(this));
            }
        }

        internal async ValueTask ReleaseAndDisposeAsync()
        {
            Task? wait=null;
            lock (gate)
            {
                if (state!=DeskLeaseState.Active) return;
                state=DeskLeaseState.Draining;
                if (borrowers>0)
                {
                    drained=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait=drained.Task;
                }
            }
            if (wait!=null) await wait.ConfigureAwait(false);
            try { await Desk.DisposeAsync().ConfigureAwait(false); }
            finally { lock (gate) state=DeskLeaseState.Disposed; }
        }

        private void ReturnBorrower()
        {
            TaskCompletionSource? notify=null;
            lock (gate)
            {
                if (--borrowers==0 && state==DeskLeaseState.Draining) notify=drained;
            }
            notify?.TrySetResult();
        }

        private sealed class Borrower(BoundDesk owner) : IDisposable
        {
            private int released;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref released,1)==0) owner.ReturnBorrower();
            }
        }
    }

    private readonly object storeGate=new();
    private readonly HashSet<BoundDesk> boundDesks=[];
    private BoundDesk? activeWorkbench;
    private static readonly HashSet<string> Historical=LoadHistorical();
    public IReadOnlyList<BundledPackage> Included { get; }=[];

    internal string WorkbenchStore=>Path.Combine(homeDir,"workbench-sessions-v1");
    internal AgentDesk? ActiveWorkbenchDesk { get { lock (storeGate) return activeWorkbench?.Desk; } }
    internal (AgentDesk? Desk,IDisposable? Lease) BorrowWorkbenchDesk()
    {
        BoundDesk? current;
        lock (storeGate) current=activeWorkbench;
        return current==null ? (null,null) : current.TryBorrow();
    }
    internal string[] SnapshotInFlightTaskIds()
    {
        BoundDesk[] snapshot;
        lock (storeGate) snapshot=[..boundDesks];
        if (snapshot.Length==0) return [];
        var ids=new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in snapshot)
        {
            var (desk,lease)=item.TryBorrow();
            using (lease)
            {
                if (desk==null) continue;
                try
                {
                    foreach (var id in desk.SnapshotInFlightTaskIds()) ids.Add(id);
                }
                catch { }
            }
        }
        return ids.Count==0 ? [] : [..ids.Order(StringComparer.Ordinal)];
    }
    internal IReadOnlyList<string> WorkbenchOwners=>workbench==null ? [..Historical] : Accepted(workbench);
    internal bool HasStorageGate=>storage!=null;

    private const UnixFileMode PrivateDirectoryMode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;

    // D-89 (#179). Production composition root must supply a live StorageHealth rather than falling back to OpenStorage.
    internal static BuiltinServices ForProduction(string home,StorageHealth health,Func<string?>? userInstructionsDir=null,RearviewLedger? rearview=null)
    {
        ArgumentNullException.ThrowIfNull(health);
        return new BuiltinServices(home,health,userInstructionsDir,rearview);
    }

    internal BuiltinServices(string home,StorageHealth? health=null,Func<string?>? userInstructionsDir=null,RearviewLedger? rearview=null)
        : this(home,()=>typeof(BuiltinServices).Assembly.GetManifestResourceStream("Longe.BundledCatalog"),health,userInstructionsDir,rearview) { }

    internal BuiltinServices(string home,Func<Stream?> openCatalog,StorageHealth? health=null,Func<string?>? userInstructionsDir=null,RearviewLedger? rearview=null)
    {
        homeDir=home;
        storage=health;
        this.rearview=rearview;
        this.userInstructionsDir=userInstructionsDir;
        effects=Path.Combine(home,"document-receipts-v1");
        providers=Path.Combine(home,"model-providers-v1");
        applications=Path.Combine(home,"applications");
        try
        {
            var assembly=typeof(BuiltinServices).Assembly;
            using var input=openCatalog();
            if (input==null) return;
            var signed=JsonSerializer.Deserialize<Distribution>(input,DevelopmentProfile.Json);
            if (signed is not {PublicKey.Length:>0,Bundle:not null}) return;
            var package=VerifiedPackage.Inspect(signed.Bundle,signed.PublicKey);
            Included=[new(signed.PublicKey,"Longe · 开发版",signed.Bundle,
                Home:package.Application?.PackageId=="ai.longe.workbench")];
            // R-22. The signed workbench stands on its own, even if the optional skill proof fails.
            if (Included[0].Home) (workbench,workbenchDigest)=(package.Owner,package.Digest);
            var current=assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .SingleOrDefault(m=>m.Key=="Longe.Editor")?.Value;
            using var key=ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(signed.PublicKey,out _);
            if (current!=null && current==signed.Editor && signed.EditorSignature!=null &&
                key.VerifyData(Encoding.UTF8.GetBytes("documents@1/"+current),signed.EditorSignature,
                HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                editor="1.0.0+"+current.ToLowerInvariant();
            skillsVerified=workbench!=null && signed.VerifySkills(package,key);
        }
        catch (Exception error) when (error is HostError or JsonException or CryptographicException or
            InvalidDataException or IOException or ArgumentException or InvalidOperationException)
        {
            // A damaged optional catalogue must not make management, recovery or other apps unavailable.
        }
    }

    private static HashSet<string> LoadHistorical()
    {
        try
        {
            using var input=typeof(BuiltinServices).Assembly.GetManifestResourceStream("Longe.RetiredWorkbenchIdentities");
            if (input==null) return new(StringComparer.Ordinal);
            var values=JsonSerializer.Deserialize<string[]>(input,DevelopmentProfile.Json) ?? [];
            return new(values.Where(v=>v is {Length:>0}),StringComparer.Ordinal);
        }
        catch (Exception error) when (error is JsonException or IOException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    // D-27, D-59. Known public development fixture fingerprints. Export and bundled session
    // history only. No application code, editor capability, grants or approvals are carried.
    public bool Retired(string identity)=>identity!=workbench && Historical.Contains(identity);

    private static string[] Accepted(string identity,IEnumerable<string>? earlier=null)
    {
        var seen=new HashSet<string>(StringComparer.Ordinal){identity};
        if (earlier!=null) foreach (var item in earlier) seen.Add(item);
        foreach (var item in Historical) seen.Add(item);
        return [..seen.Order(StringComparer.Ordinal)];
    }

    // D-59. The bundled workbench's saved sessions/history/attachments/artifacts live in one
    // profile-fixed store. On first use, adopt the most recently written prior partition of the
    // same bundled workbench (current or retired development identity) once; never merge or
    // re-adopt after the fixed store exists. A damaged newest partition is copied as-is.
    public string Store(string home,string identity,string fallback)
    {
        if (workbench==null || identity!=workbench) return fallback;
        var fixedStore=Path.Combine(home,"workbench-sessions-v1");
        lock (storeGate) TakeOver(home,fixedStore);
        return fixedStore;
    }

    private sealed record Candidate(string Sessions,string Key);

    private void TakeOver(string home,string fixedStore)
    {
        if (LocalPathProbe.InspectKind(fixedStore) is not null)
        {
            if (!PrivateDirectory(fixedStore)) throw new IOException("Unsafe workbench session store.");
            return;
        }
        var applications=Path.Combine(home,"applications");
        if (!PrivateDirectory(applications)) return;
        // Phase 1: enumerate recognizable workbench partitions. Non-candidate directories are ignored.
        var candidates=new List<Candidate>();
        foreach (var path in Directory.EnumerateDirectories(applications))
        {
            try
            {
                var key=Path.GetFileName(path);
                if (key.Length!=64 || !key.All(char.IsAsciiHexDigitLower) || !PrivateDirectory(path)) continue;
                var identityFile=Path.Combine(path,"identity.json");
                if (LocalPathProbe.InspectKind(identityFile)!=LocalPathEntryKind.RegularFile) continue;
                OwnerOnlyPath.ValidateFile(identityFile,false);
                var label=DevelopmentProfile.Load<AppLabel>(path,"identity.json",2048);
                if (label.Identity is not {Length: >65 and <=193} identity) continue;
                if (identity!=workbench && !Retired(identity)) continue;
                if (key!=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))) continue;
                var sessions=Path.Combine(path,"sessions-v1");
                if (!PrivateDirectory(sessions)) continue;
                candidates.Add(new(sessions,key));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                InvalidDataException or ArgumentException or InvalidOperationException)
            {
                // Not a recognizable candidate partition.
            }
        }
        if (candidates.Count==0) return;
        storage?.Require(StorageWork.Change);
        // Phase 2: choose the latest candidate and adopt it. Failures here are reported, never
        // silently replaced by an older partition.
        try
        {
            Candidate? selected=null;
            DateTime newest=DateTime.MinValue;
            foreach (var candidate in candidates)
            {
                var time=LatestSessionTime(candidate.Sessions);
                if (selected==null || time>newest || time==newest &&
                    string.CompareOrdinal(candidate.Key,selected.Key)<0)
                {
                    selected=candidate;
                    newest=time;
                }
            }
            CopyPrivateTree(home,selected!.Sessions,fixedStore);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            InvalidDataException or ArgumentException or InvalidOperationException)
        {
            if (storage?.Report(error,"sessions")==true) throw new HostError("STORAGE_PAUSED");
            throw new HostError("UNAVAILABLE",503);
        }
    }

    private static DateTime LatestSessionTime(string directory)
    {
        DateTime? newest=null;
        foreach (var file in Directory.EnumerateFiles(directory,"*.events",SearchOption.TopDirectoryOnly))
        {
            if (LocalPathProbe.InspectKind(file)!=LocalPathEntryKind.RegularFile) continue;
            OwnerOnlyPath.ValidateFile(file,false);
            var time=File.GetLastWriteTimeUtc(file);
            if (newest==null || time>newest) newest=time;
        }
        return newest ?? Directory.GetLastWriteTimeUtc(directory);
    }

    private static bool PrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return false;
        try
        {
            if (LocalPathProbe.InspectKind(path)!=LocalPathEntryKind.Directory) return false;
            var info=new DirectoryInfo(path);
            if (info.LinkTarget!=null) return false;
            if ((info.UnixFileMode & ~PrivateDirectoryMode)!=0) return false;
            if (!LocalPathProbe.Inspect(path).IsTrustedOwnerDirectory) return false;
            OwnerOnlyPath.ValidateDirectory(path,false);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void CopyPrivateTree(string home,string source,string target)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var staging=Path.Combine(home,".workbench-sessions-v1.new-"+Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(staging,PrivateDirectoryMode);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(staging,PrivateDirectoryMode);
            CopyDirectory(source,staging,0);
            Directory.Move(staging,target);
        }
        catch
        {
            if (LocalPathProbe.InspectKind(staging)==LocalPathEntryKind.Directory)
            {
                try { Directory.Delete(staging,true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    private static void CopyDirectory(string source,string destination,int depth)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (depth>32) throw new IOException("Unsafe workbench session directory.");
        var entries=0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            if (++entries>100000) throw new IOException("Unsafe workbench session directory.");
            var kind=LocalPathProbe.InspectKind(entry);
            var name=Path.GetFileName(entry);
            if (string.IsNullOrEmpty(name) || name is "." or "..")
                throw new IOException("Unsafe workbench session entry.");
            var next=Path.Combine(destination,name);
            if (kind==LocalPathEntryKind.Directory)
            {
                if (!PrivateDirectory(entry)) throw new IOException("Unsafe workbench session directory.");
                Directory.CreateDirectory(next,PrivateDirectoryMode);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(next,PrivateDirectoryMode);
                CopyDirectory(entry,next,depth+1);
            }
            else if (kind==LocalPathEntryKind.RegularFile)
            {
                OwnerOnlyPath.ValidateFile(entry,false);
                using (var input=new FileStream(entry,new FileStreamOptions
                    {Mode=FileMode.Open,Access=FileAccess.Read,Share=FileShare.Read}))
                using (var output=new FileStream(next,new FileStreamOptions
                    {Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,UnixCreateMode=PrivateFileMode}))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(next,PrivateFileMode);
            }
            else throw new IOException("Unsafe workbench session entry.");
        }
    }

    public string? Export(AppOwner owner)=>AgentDesk.Export(owner.Store,owner.Identity,
        owner.Identity==workbench ? Accepted(owner.Identity) : null);
    public IScopedServices Bind(ServiceBinding binding)
    {
        var bundled=workbench==binding.Owner.Identity;
        // R-13, R-22. Sharing the history partition does not qualify a different package for tools.
        var currentWorkbench=bundled && workbenchDigest!=null && workbenchDigest==binding.Digest;
        var desk=new AgentDesk(new DeskBinding(binding.Owner.Identity,
            binding.Owner.Store,binding.Generation,binding.Digest,binding.Services,editor,binding.AtBoundary,effects,
            // D-41, D-59. The catalogue inside this Host is what vouches for the workbench, not the throwaway
            // development key it was last signed with. An application installed from a file keeps its own settings.
            // Settings are taken from the partition that saved them, never from the D-59 copy of its sessions:
            // where an earlier key is kept depends on that partition and that signature.
            bundled ? new(providers,[new(binding.Owner.Identity,Path.Combine(applications,binding.Owner.Key,"sessions-v1")),
                ..binding.Earlier.Select(e=>new EarlierStore(e.Identity,e.Store))]) : null,
            bundled ? Accepted(binding.Owner.Identity,binding.Earlier.Select(e=>e.Identity)) : null)
            {Storage=storage==null ? null : new Gate(storage),
             Rearview=rearview==null ? null : new RearviewSinkAdapter(rearview),
             UserInstructionsDir=currentWorkbench ? userInstructionsDir : null,
             RunningApps=currentWorkbench ? ()=>RunningApps?.Invoke() ?? [] : null,
             Steward=currentWorkbench ? ()=>Steward?.Invoke() : null},
            useBundledSkills:currentWorkbench && skillsVerified,useWorkspaceTools:currentWorkbench);
        var bound=new BoundDesk(desk);
        lock (storeGate)
        {
            boundDesks.Add(bound);
            if (bundled) activeWorkbench=bound;
        }
        return new Scope(bound,() =>
        {
            lock (storeGate)
            {
                boundDesks.Remove(bound);
                if (bundled && ReferenceEquals(activeWorkbench,bound)) activeWorkbench=null;
            }
        });
    }

    // R-26, R-27. One answer for every application scope. The scope never sees a size, a path or the cause.
    private sealed class Gate(StorageHealth health) : IStorageGate
    {
        public bool AllowsRequest=>health.Admits(StorageWork.Request);
        public bool AllowsAutomatic=>health.Admits(StorageWork.Automatic);
        public bool AllowsChange=>health.Admits(StorageWork.Change);
        public bool Report(Exception error,string domain)=>health.Report(error,domain);
    }

    // R-51..R-55 (#225). Fail-closed bridge into Host's RearviewLedger.
    private sealed class RearviewSinkAdapter(RearviewLedger ledger) : IRearviewSink
    {
        public string? Begin(string waypoint,string? sessionId=null,string? operationId=null)=>
            ledger.BeginRaw(waypoint,new RearviewLocalColumns(sessionId,operationId));
        public void Mark(string? trailId,string waypoint,RearviewMark mark)=>
            ledger.MarkRaw(trailId,waypoint,mark switch
            {
                RearviewMark.Ok=>RearviewSlotEvent.ObserveOk,
                RearviewMark.Failed=>RearviewSlotEvent.ObserveFail,
                _=>RearviewSlotEvent.ObserveUnknown
            });
        public void Finish(string? trailId)=>ledger.Finish(trailId);
    }

    private sealed class Scope(BoundDesk bound,Action? onDispose=null) : IScopedServices
    {
        private int disposed;
        public object Invoke(string operation,JsonElement input,bool trusted)=>bound.Desk.Invoke(operation,input,trusted);
        public Task<string?> SuggestAsync(string grant,string line,CancellationToken token)=>bound.Desk.SuggestAsync(grant,line,token);
        public Task<object> UsageAsync(JsonElement input,CancellationToken token)=>bound.Desk.UsageAsync(input,token);
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed,1)!=0) return ValueTask.CompletedTask;
            onDispose?.Invoke();
            return bound.ReleaseAndDisposeAsync();
        }
    }
}
