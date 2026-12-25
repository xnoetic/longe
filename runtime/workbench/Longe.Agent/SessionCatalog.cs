using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

// R-4, R-12. These edits share the journal's optimistic version, never its authority.
// In particular this channel cannot grant files, issue a request or change a destination.
internal sealed record OrganizeInput(string Session,long Expected,string Action,string? Text=null,long? At=null);
internal sealed record ForkInput(string Session,long Expected,string Child,long? Through=null);
internal sealed record SearchInput(string Query,int Tag=0);
internal sealed record ReferenceInput(string Session,string Source);
internal sealed record ProjectLink(string Session,string Root,long Expected);
internal sealed record MaterialRef(string Session,string Revision,string Id);

public sealed partial class AgentDesk
{
    private object Organize(OrganizeInput input)
    {
        var s=log.Read(input.Session);
        Fresh(s,input.Expected);
        if (s.Archived && input.Action!="restore") throw new DeskError("READ_ONLY");
        var text=input.Text==null ? "" : Wire.Plain(input.Text,input.Action=="feedback"?2000:128).Trim();
        if (text.Any(c=>char.IsControl(c) && !(input.Action=="feedback" && c is '\n' or '\r' or '\t'))) throw new DeskError("BAD_INPUT");
        Note change=input.Action switch
        {
            "feedback" when text.Length>0=>new("feedback",text),
            "rename" when text.Length>0=>new("rename",text),
            "pin" or "unpin" or "read" or "unread"=>new(input.Action),
            "archive" when !s.Archived && (s.Busy || active.ContainsKey(s.Id))=>throw new DeskError("BUSY"),
            "archive" when !s.Archived=>new("archive"),
            "restore" when s.Archived=>new("restore"),
            "projectName" when s.Workspace!="" && text.Length>0=>new("projectName",text),
            "ungroup" or "group" when s.Workspace!=""=>new(input.Action),
            "agent" when text is "longe" or "liupei" && (s.Busy || active.ContainsKey(s.Id))=>throw new DeskError("BUSY"),
            "agent" when text is "longe" or "liupei"=>Return(s,new("agent",text,Code:text)),
            "rating" when (text is "up" or "down" or "clear") && input.At is long index &&
                index>=1 && index<=s.Seq && s.Events[(int)index-1].Item.Kind is "answer" or "plan"
                =>new("rating",text,References:[index]),
            _=>throw new DeskError("BAD_INPUT")
        };
        log.Append(s,change);
        if (input.Action=="archive")
        {
            access.Remove(s.Id);
            ClearUploadsForSession(s.Id);
        }
        return new SeqView(s.Seq);
    }

    // R-51, S-88. Back from a local agent: its consent is withdrawn first, then the owner picks a model.
    // Taking back needs no confirmation.
    private Note Return(Conversation s,Note change)
    {
        if (LocalAgents.Seat(s.Model)==null) return change;
        var from=(Resolve(s)?.Profile.Label ?? "它")+" 已交班";
        log.Append(s,new Note("route",from,Model:"",References:[],Effort:""));
        access.Remove(s.Id);
        return change;
    }

    private object Fork(ForkInput input)
    {
        var source=log.Read(input.Session);
        Fresh(source,input.Expected);
        if (source.Archived) throw new DeskError("READ_ONLY");
        if (Resolve(source.Model) is { } adapter &&
            !ResolveSnapshot(adapter,View(source).Grant,false,ReadEditor()).AllowsFork)
            throw new DeskError("UNSUPPORTED");
        long boundary=input.Through ?? source.Events.LastOrDefault(Conversation.Ended)?.Seq ??
            throw new DeskError("NO_TURN");
        var child=log.Fork(source,input.Child,boundary);
        return new SessionSeqView(child.Id,child.Seq);
    }

    // Search visible local history only. A previous unsent edit must not return as a result.
    private object Search(SearchInput input)
    {
        var term=Wire.Plain(input.Query,160).Trim();
        var matches=new List<SearchMatchView>();
        bool Match(string? text)=>text?.Contains(term,StringComparison.OrdinalIgnoreCase)==true;
        foreach (var id in log.List())
        {
            Conversation s;
            try { s=log.Read(id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError or
                System.Text.Json.JsonException) { continue; }
            if (s.Tutorial || s.Blank) continue;
            var hit=s.Events.LastOrDefault(e=>(e.Item.Kind is "accepted" or "answer" or "plan" or
                "answered" or "summary" or "receipt" or "published") && Match(e.Item.Text));
            if (hit==null && !Match(s.ListTitle) && !Match(s.Draft) && !Match(s.Project)) continue;
            matches.Add(new SearchMatchView(id,hit?.Seq));
        }
        return new SearchResultsView(matches.ToArray(),input.Tag);
    }

    // S-12. Only the user's deliberate, local insertion into a draft can cross
    // conversations. The app chooses the exact excerpt; no live grant follows it.
    private object Reference(ReferenceInput input)
    {
        var source=log.Read(input.Source);
        var current=log.Read(input.Session);
        if (source.Tutorial!=current.Tutorial || source.Workspace!=current.Workspace ||
            source.Archived || source.ReadOnly || current.Archived || current.ReadOnly)
            throw new DeskError("DENIED");
        return new ReferenceView(source.Title,ContextView.Candidates(source)
            .Where(r=>r.Kind is "answer" or "accepted" or "plan").TakeLast(24).ToArray());
    }

    // S-1. The owner can bind a folder without previewing or sending any contents.
    private object LinkProject(ProjectLink input)
    {
        var s=log.Read(input.Session);
        Fresh(s,input.Expected);
        Idle(s);
        if (s.Tutorial) throw new DeskError("WORKSPACE");
        // S-43, S-53. Prepare refuses any other folder for a conversation that already has a project.
        var root=ProjectSelection.Prepare(new(s.Id,input.Root,[]),s.Model,s.Workspace,Now);
        var view=View(s);
        if (s.Workspace.Length!=0)
        {
            Remember(s.Workspace,root.Root);
            return new SeqView(s.Seq);
        }
        log.Append(s,new Note("project",Workspace:root.Workspace,Project:Path.GetFileName(root.Root),
            Links:ProjectLinks(root)));
        view.BindWorkspace(s.Workspace);
        Remember(s.Workspace,root.Root);
        return new SeqView(s.Seq);
    }

    // D-87, R-22. Persisted owner-only mapping (workspace -> canonical root) so bound projects stay
    // authorized across restarts and dev-signature rotations (D-59) without ever entering the journal
    // or exports. Every load/use still verifies real directory identity on disk.
    // Each binding is Present or Moved. A folder that is only away for a while (an unmounted disk, a rename
    // put back) keeps its entry until it is revoked. The workspace id depends on the folder alone, so a
    // tutorial that opens the same folder gets its own entry: it must neither replace nor hide what the
    // owner bound, because only the owner's entries are saved and a revocation must take those off the disk.
    private enum WorkspaceAvailability { Present, Moved }
    private sealed record WorkspaceBinding(string Root,WorkspaceAvailability Availability);
    private readonly Dictionary<(string Id,bool Tutorial),WorkspaceBinding> workspaces=[];
    private bool rootsUnsaved;
    private string ProjectRootsFile=>Path.Combine(Wire.Absolute(binding.Store),"connection","project-roots-v1.json");

    private bool HasPresentWorkspace(string workspace,bool tutorial)=>
        workspaces.TryGetValue((workspace,tutorial),out var b) && b.Availability==WorkspaceAvailability.Present;

    private bool TryGetPresentWorkspace(string workspace,bool tutorial,out string root)
    {
        if (workspaces.TryGetValue((workspace,tutorial),out var b) && b.Availability==WorkspaceAvailability.Present)
        {
            root=b.Root;
            return true;
        }
        root="";
        return false;
    }

    private void RememberTutorialWorkspace(string workspace,string root)
    {
        workspaces[(workspace,true)]=new(root,WorkspaceAvailability.Present);
    }

    private bool MarkWorkspacePresent(string workspace,bool tutorial,string expectedRoot)
    {
        if (!workspaces.TryGetValue((workspace,tutorial),out var b) || b.Root!=expectedRoot) return false;
        if (b.Availability!=WorkspaceAvailability.Present)
            workspaces[(workspace,tutorial)]=b with { Availability=WorkspaceAvailability.Present };
        return true;
    }

    private void MarkWorkspaceMoved(string workspace,bool tutorial,string expectedRoot)
    {
        if (!workspaces.TryGetValue((workspace,tutorial),out var b) || b.Root!=expectedRoot) return;
        if (b.Availability!=WorkspaceAvailability.Moved)
            workspaces[(workspace,tutorial)]=b with { Availability=WorkspaceAvailability.Moved };
    }

    private void RestoreProjectRoots()
    {
        try
        {
            if (LocalPathProbe.InspectKind(ProjectRootsFile)==null) return;
            var saved=JsonSerializer.Deserialize(Wire.Read(ProjectRootsFile,256*1024),AgentJsonContext.Strict.DictionaryStringString);
            if (saved==null) return;
            foreach (var (workspace,rawRoot) in saved)
            {
                if (workspace is not {Length:64} || !workspace.All(char.IsAsciiHexDigitLower) || string.IsNullOrWhiteSpace(rawRoot)) continue;
                var availability=new ProjectBrowser(rawRoot,workspace).Present()
                    ? WorkspaceAvailability.Present : WorkspaceAvailability.Moved;
                workspaces[(workspace,false)]=new(rawRoot,availability);
            }
        }
        catch (Exception ex) when (ex is DeskError or JsonException or IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException) { }
    }

    private void Remember(string workspace,string root)
    {
        workspaces[(workspace,false)]=new(root,WorkspaceAvailability.Present);
        // Losing this write only means the owner is asked again after a restart.
        PersistProjectRoots();
    }

    // The same directory is back at the same place. Anything else stays closed until the owner chooses.
    private void Reopen(string workspace)
    {
        if (!workspaces.TryGetValue((workspace,false),out var b) || b.Availability==WorkspaceAvailability.Present)
            return;
        if (new ProjectBrowser(b.Root,workspace).Present())
            workspaces[(workspace,false)]=b with { Availability=WorkspaceAvailability.Present };
    }

    private bool PersistProjectRoots()
    {
        try
        {
            var persisted=workspaces.Where(kv=>!kv.Key.Tutorial)
                .ToDictionary(kv=>kv.Key.Id,kv=>kv.Value.Root,StringComparer.Ordinal);
            OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(ProjectRootsFile)!);
            Wire.Write(ProjectRootsFile,JsonSerializer.SerializeToUtf8Bytes(persisted,AgentJsonContext.Strict.DictionaryStringString));
            rootsUnsaved=false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError) { rootsUnsaved=true;return false; }
    }

    // A revocation must hold after a restart. When the shorter list cannot be written (a full disk), drop
    // the whole record: every project is then asked for again, and none opens by itself.
    private bool ForgetRoot(string workspace)
    {
        workspaces.Remove((workspace,true));
        var removedBound=workspaces.Remove((workspace,false));
        if (!removedBound && !rootsUnsaved) return true;
        if (PersistProjectRoots()) return true;
        try { File.Delete(ProjectRootsFile); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Compare only explicit selections in this owner scope. No discovery, path lookup or
    // file access. Only relationships between project identities enter the journal.
    private ProjectRelation[]? ProjectLinks(ProjectSelection selected)
    {
        var id=selected.Workspace;
        var path=selected.Root;
        var slash=Path.DirectorySeparatorChar;
        List<ProjectRelation> links=[];
        foreach (var ((other,tutorial),known) in workspaces)
        {
            if (tutorial || known.Availability!=WorkspaceAvailability.Present || other==id) continue;
            var parent=path.StartsWith(known.Root+slash,StringComparison.Ordinal);
            if (!parent && !known.Root.StartsWith(path+slash,StringComparison.Ordinal)) continue;
            int distance=Math.Abs(path.Count(c=>c==slash)-known.Root.Count(c=>c==slash));
            links.Add(parent ? new(other,id,distance) : new(id,other,distance));
        }
        return links.Count==0 ? null : links.ToArray();
    }

    private object CurrentFolder(SessionInput input)
    {
        var s=log.Read(input.Session);
        if (!TryGetPresentWorkspace(s.Workspace,s.Tutorial,out var root)) return new CurrentFolderView();
        try
        {
            ProjectSelection.Prepare(new(s.Id,root,[]),s.Model,s.Workspace,Now);
            return new CurrentFolderView(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError)
        { MarkWorkspaceMoved(s.Workspace,s.Tutorial,root);return new CurrentFolderView(); }
    }

    // R-5. Reading from a preview is not a grant. Only return the explicitly selected
    // paragraphs, and recheck the version of the original before delivery.
    private object ViewMaterial(MaterialRef input)
    {
        var s=log.Read(input.Session);
        var grant=View(s).Grant;
        if (grant.Revision!=input.Revision || s.Archived) throw new DeskError("STALE");
        var material=grant.Read(Wire.RequireId(input.Id));
        return new MaterialView(material.Source,material.Text);
    }
}
