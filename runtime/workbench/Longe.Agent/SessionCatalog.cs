using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

// R-4, R-12. These edits share the journal's optimistic version, never its authority.
// In particular this channel cannot grant files, issue a request or change a destination.
internal sealed record OrganizeInput(string Session,long Expected,string Action,string? Text=null,long? At=null);
internal sealed record ArchiveMemberInput(string Session,long Expected);
internal sealed record OrganizationInput(
    string Action,
    long ExpectedOrgRevision,
    string? Name=null,
    string? TagId=null,
    string[]? TagIds=null,
    string? Session=null,
    string[]? Sessions=null,
    string? GroupId=null,
    string? PreferredTagId=null,
    bool? Pinned=null,
    GroupDisbandSnapshot? Snapshot=null,
    ArchiveMemberInput[]? Members=null);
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
        if (log.IsDeletionReserved(s.Id)) throw new DeskError("DELETING");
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
        if (change.Kind=="archive") AppendArchive(s);
        else log.Append(s,change);
        return new SeqView(s.Seq);
    }

    private void AppendArchive(Conversation s)
    {
        // Revoke even if projection failed after the archive record reached durable storage.
        try { log.Append(s,new Note("archive")); }
        catch (Exception ex) when (Journal.Landed(ex))
        {
            RevokeArchivedSession(s.Id);
            throw;
        }
        RevokeArchivedSession(s.Id);
    }

    private void RevokeArchivedSession(string id)
    {
        RevokeWeb(id);
        ForgetChoices(id);
        lock (resourceSync)
        {
            if (resourceGrants.TryGetValue(id, out var grants))
                foreach (var g in grants)
                    if (!g.Revoked) g.MarkRevoked(0, Now);
        }
        ForgetWriteChoices(id);
        lock (resourceWriteSync)
        {
            if (resourceWriteGrants.TryGetValue(id, out var wGrants))
                foreach (var g in wGrants)
                    if (!g.Revoked) g.MarkRevoked(0);
        }
        VoidPendingWriteCards(id, null, revoked: true, generationChanged: false, wiringBroken: false,
            "REVOKED", "会话已归档或恢复，原有写入授权与待决差异卡已作废。");
        access.Remove(id);
        ClearUploadsForSession(id);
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

    // D-106, R-56..R-58 (#261). Pure organization surface (groups, custom tags, pending intents).
    // Never mutates .events logs except archiveGroup after strict pre-flight validation.
    private object Organization(OrganizationInput input)
    {
        if (string.IsNullOrEmpty(input.Action)) throw new DeskError("BAD_INPUT");
        if ((input.Session!=null && Wire.ValidId(input.Session) && log.IsDeletionReserved(input.Session)) ||
            (input.Sessions!=null && input.Sessions.Any(sid=>Wire.ValidId(sid) && log.IsDeletionReserved(sid))) ||
            (input.Members!=null && input.Members.Any(m=>m!=null && Wire.ValidId(m.Session) && log.IsDeletionReserved(m.Session))))
            throw new DeskError("DELETING");
        if (input.Action=="archiveGroup") return ArchiveGroup(input);
        var facts=CollectOrganizationFacts();
        return input.Action switch
        {
            "createTag"=>FromTag(org.CreateTag(input.ExpectedOrgRevision,input.Name ?? "",facts)),
            "renameTag"=>FromTag(org.RenameTag(input.ExpectedOrgRevision,input.TagId ?? "",input.Name ?? "",facts)),
            "reorderTags"=>new OrgRevisionReply(org.ReorderTags(input.ExpectedOrgRevision,input.TagIds ?? throw new DeskError("BAD_INPUT"),facts)),
            "deleteTag"=>FromDeleteTag(org.DeleteTag(input.ExpectedOrgRevision,input.TagId ?? "",facts)),
            "setSessionTags"=>new OrgRevisionReply(org.SetSessionTags(input.ExpectedOrgRevision,input.Session ?? "",input.TagIds ?? [],facts)),
            "setPendingIntent"=>new OrgRevisionReply(org.SetPendingIntent(input.ExpectedOrgRevision,input.Session ?? "",input.GroupId,input.TagIds,facts)),
            "createGroup"=>FromGroup(org.CreateGroup(input.ExpectedOrgRevision,input.Name ?? "",input.Sessions ?? [],input.PreferredTagId,facts)),
            "renameGroup"=>FromGroup(org.RenameGroup(input.ExpectedOrgRevision,input.GroupId ?? "",input.Name ?? "",facts)),
            "pinGroup"=>FromGroup(org.PinGroup(input.ExpectedOrgRevision,input.GroupId ?? "",input.Pinned ?? throw new DeskError("BAD_INPUT"),facts)),
            "setPreferredTag"=>FromGroup(org.SetPreferredTag(input.ExpectedOrgRevision,input.GroupId ?? "",input.TagId ?? input.PreferredTagId,facts)),
            "addToGroup"=>FromGroup(org.AddToGroup(input.ExpectedOrgRevision,input.GroupId ?? "",input.Sessions ?? [],facts)),
            "removeFromGroup"=>FromRemove(org.RemoveFromGroup(input.ExpectedOrgRevision,input.Session ?? "",facts)),
            "disbandGroup"=>FromDisband(org.DisbandGroup(input.ExpectedOrgRevision,input.GroupId ?? "",facts)),
            "restoreGroup"=>FromGroup(org.RestoreGroup(input.ExpectedOrgRevision,input.Snapshot ?? throw new DeskError("BAD_INPUT"),facts)),
            _=>throw new DeskError("BAD_INPUT")
        };
    }

    private static object FromTag((SessionTagRecord Tag,long OrgRevision) r)=>new OrgTagReply(r.Tag,r.OrgRevision);
    private static object FromDeleteTag((long OrgRevision,int AffectedSessions) r)=>new OrgDeleteReply(r.OrgRevision,r.AffectedSessions);
    private static object FromGroup((SessionGroupRecord Group,long OrgRevision) r)=>new OrgGroupReply(r.Group,r.OrgRevision);
    private static object FromRemove((long OrgRevision,bool Disbanded,string GroupId) r)=>new OrgRemoveReply(r.OrgRevision,r.Disbanded,r.GroupId);
    private static object FromDisband((long OrgRevision,GroupDisbandSnapshot Snapshot) r)=>new OrgDisbandReply(r.OrgRevision,r.Snapshot);

    private object ArchiveGroup(OrganizationInput input)
    {
        if (string.IsNullOrEmpty(input.GroupId) || input.Members==null || input.Members.Any(m=>m==null))
            throw new DeskError("BAD_INPUT");
        var seqs=new Dictionary<string,long>(StringComparer.Ordinal);
        var orphans=new HashSet<string>(StringComparer.Ordinal);
        var facts=CollectOrganizationFacts(seqs,orphans);
        var expected=input.Members.Select(m=>new ArchiveMemberExpectation(m.Session,m.Expected)).ToArray();
        var check=org.ValidateArchiveGroup(input.ExpectedOrgRevision,input.GroupId,expected,facts,seqs,orphans);
        if (!check.Ok) throw new DeskError(check.ErrorCode ?? "STALE");

        var archived=new List<string>();
        var failed=new List<OrgFailure>();
        var remaining=new List<string>();
        string? stopped=null;
        for (var i=0;i<check.TargetSessions.Length;i++)
        {
            var sid=check.TargetSessions[i];
            try
            {
                binding.Space.RequireChange();
                var s=log.Read(sid);
                if (s.Archived || s.ReadOnly) throw new DeskError("STALE");
                if (s.Busy || IsSessionBusy(s.Id)) throw new DeskError("BUSY");
                AppendArchive(s);
                archived.Add(sid);
            }
            catch (Exception ex) when (Journal.Landed(ex) &&
                ex is DeskError or IOException or UnauthorizedAccessException or JsonException)
            {
                archived.Add(sid);
                stopped=binding.Space.AllowsChange ? "STORAGE" : StorageRules.Code;
                for (var j=i+1;j<check.TargetSessions.Length;j++) remaining.Add(check.TargetSessions[j]);
                break;
            }
            catch (DeskError e)
            {
                failed.Add(new OrgFailure(sid,e.Code));
                for (var j=i+1;j<check.TargetSessions.Length;j++) remaining.Add(check.TargetSessions[j]);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                var code=binding.Space.Report(ex,"sessions") ? StorageRules.Code : "STORAGE";
                failed.Add(new OrgFailure(sid,code));
                for (var j=i+1;j<check.TargetSessions.Length;j++) remaining.Add(check.TargetSessions[j]);
                break;
            }
        }
        return new OrgArchiveReply(archived, failed, remaining, stopped, input.ExpectedOrgRevision);
    }

    private object Fork(ForkInput input)
    {
        var source=log.Read(input.Session);
        if (log.IsDeletionReserved(source.Id) || (Wire.ValidId(input.Child) && log.IsDeletionReserved(input.Child)))
            throw new DeskError("DELETING");
        Fresh(source,input.Expected);
        if (source.Archived) throw new DeskError("READ_ONLY");
        if (Resolve(source.Model) is { } adapter &&
            !ResolveSnapshot(adapter,View(source).Grant,false,ReadEditor()).AllowsFork)
            throw new DeskError("UNSUPPORTED");
        long boundary=input.Through ?? source.Events.LastOrDefault(Conversation.Ended)?.Seq ??
            throw new DeskError("NO_TURN");
        var child=log.Fork(source,input.Child,boundary);
        // R-56 §4, R-58 §4. Primary Fork has already published; secondary group inheritance never fails Fork.
        ForkOrgSyncResult sync;
        try { sync=org.SyncAfterFork(source.Id,child.Id,CollectOrganizationFacts()); }
        catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException or JsonException)
        {
            sync=new ForkOrgSyncResult(false,null,"STORAGE",0);
        }
        return new OrgForkReply(child.Id, child.Seq, sync.GroupId, sync.GroupAttachSkipped, sync.OrgRevision);
    }

    // Search visible local history only. A previous unsent edit must not return as a result.
    private object Search(SearchInput input)
    {
        var term=Wire.Plain(input.Query,160).Trim();
        var matches=new List<SearchMatchView>();
        bool Match(string? text)=>text?.Contains(term,StringComparison.OrdinalIgnoreCase)==true;
        var loaded=new List<(string Id,Conversation Conv)>();
        var facts=new Dictionary<string,OrganizationSessionFact>(StringComparer.Ordinal);
        foreach (var id in log.List())
        {
            try
            {
                var s=log.Read(id);
                facts[id]=FactFrom(id,s);
                if (!s.Tutorial && !s.Blank) loaded.Add((id,s));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError or
                System.Text.Json.JsonException)
            {
                facts[id]=new OrganizationSessionFact(id,"",false,false,Broken:true,Blank:false,Busy:false,Pending:false,DateTimeOffset.MinValue);
            }
        }
        var orgSnap=org.ReadSnapshot(facts,persistReconcile:false);
        var groupNames=orgSnap.OrganizationBroken
            ? null
            : orgSnap.Groups.ToDictionary(g=>g.Id,g=>g.Name,StringComparer.Ordinal);
        var tagNames=orgSnap.OrganizationBroken
            ? null
            : orgSnap.Tags.ToDictionary(t=>t.Id,t=>t.Name,StringComparer.Ordinal);
        foreach (var (id,s) in loaded)
        {
            var hit=s.Events.LastOrDefault(e=>(e.Item.Kind is "accepted" or "steerDelivered" or "answer" or "plan" or
                "answered" or "summary" or "receipt" or "published") && Match(e.Item.Text));
            var groupMatch=groupNames!=null &&
                orgSnap.Memberships.TryGetValue(id,out var gid) &&
                groupNames.TryGetValue(gid,out var gname) && Match(gname);
            var tagMatch=tagNames!=null &&
                orgSnap.SessionTags.TryGetValue(id,out var tids) &&
                tids.Any(tid=>tagNames.TryGetValue(tid,out var tname) && Match(tname));
            if (hit==null && !Match(s.ListTitle) && !Match(s.Draft) && !Match(s.Project) && !groupMatch && !tagMatch) continue;
            matches.Add(new SearchMatchView(id,hit?.Seq));
        }
        return new SearchResultsView(matches.ToArray(),input.Tag);
    }

    // S-12, D-106 / R-56 §5. Only the user's deliberate, local insertion into a draft can cross
    // conversations. The app chooses the exact excerpt; no live grant follows it.
    private object Reference(ReferenceInput input)
    {
        var source=log.Read(input.Source);
        var current=log.Read(input.Session);
        if (source.ReadOnly || current.ReadOnly) throw new DeskError("DENIED");
        var facts=CollectOrganizationFacts();
        var sourceFact=facts.TryGetValue(source.Id,out var sf) ? sf : FactFrom(source.Id,source);
        var currentFact=facts.TryGetValue(current.Id,out var cf) ? cf : FactFrom(current.Id,current);
        if (!org.CanReference(facts,sourceFact,currentFact))
            throw new DeskError("DENIED");
        return new ReferenceView(source.Title,ContextView.Candidates(source)
            .Where(r=>r.Kind is "answer" or "accepted" or "steerDelivered" or "plan").TakeLast(24).ToArray());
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
        // R-56 §3, R-58 §4. Primary .events project link is already durable; secondary catalog sync never fails it.
        LinkProjectOrgSyncResult sync;
        try { sync=org.SyncAfterLinkProject(s.Id,s.Workspace,CollectOrganizationFacts()); }
        catch (Exception ex) when (ex is DeskError or IOException or UnauthorizedAccessException or JsonException)
        {
            sync=new LinkProjectOrgSyncResult(false,null,null,false,true,0);
        }
        return new OrgLinkReply(s.Seq, sync.Detached, sync.DetachedFromGroupId, sync.DetachedFromGroupName,
            sync.GroupDisbanded, sync.OrganizationSyncPending, sync.OrgRevision);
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
        if (!s.Archived && NeedsWorktreeChoice(s)==null &&
            TryResolveManagedWorktree(s,out var resolved,out _)) return new CurrentFolderView(resolved);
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
