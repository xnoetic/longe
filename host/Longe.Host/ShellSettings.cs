using Longe.Core;

namespace Longe.Host;

internal sealed record ShellPreferences(bool ShowTutorial,long Revision);

// D-27. The loopback port changes at restart. Store the display choice in the owner's
// profile, outside every app's scope, and reject an old tab overwriting a newer choice.
internal sealed class ShellSettings(string home)
{
    private const string Name="shell-preferences-v1.json";
    private readonly Lock gate=new();

    internal ShellPreferences Read()
    {
        lock (gate)
        {
            var info=new FileInfo(Path.Combine(home,Name));
            if (!info.Exists && info.LinkTarget==null && !Directory.Exists(info.FullName)) return new(false,0);
            var value=DevelopmentProfile.Load<ShellPreferences>(home,Name,1024);
            if (value.Revision is <1 or >=9007199254740991L) throw new HostError("READ_ONLY");
            return value;
        }
    }

    internal ShellPreferences Save(ShellPreferences input)
    {
        lock (gate)
        {
            var current=Read();
            if (input.Revision!=current.Revision) throw new HostError("STALE");
            if (input.ShowTutorial==current.ShowTutorial) return current;
            var next=input with {Revision=current.Revision+1};
            DevelopmentProfile.Store(home,Name,next);
            return next;
        }
    }
}

internal sealed record RailView(string Grouping,string Sorting,string Archive,
    IReadOnlyList<string> Sessions,IReadOnlyList<string> Projects,long Revision);

// D-33 / R-12. An order arranged by hand must outlive the loopback port. The profile keeps
// opaque identities only, never a title, a path or a draft.
internal sealed class RailSettings(string home)
{
    private const string Name="shell-rail-v1.json";
    private const int MaxSessions=4000,MaxProjects=1000;
    private readonly Lock gate=new();

    internal RailView Read()
    {
        lock (gate)
        {
            var info=new FileInfo(Path.Combine(home,Name));
            if (!info.Exists && info.LinkTarget==null && !Directory.Exists(info.FullName))
                return new("project","updated","hide",[],[],0);
            var value=DevelopmentProfile.Load<RailView>(home,Name,1024*1024);
            if (value.Revision is <1 or >=9007199254740991L || !Valid(value)) throw new HostError("READ_ONLY");
            return value;
        }
    }

    internal RailView Save(RailView input)
    {
        lock (gate)
        {
            var current=Read();
            if (input.Revision!=current.Revision) throw new HostError("STALE");
            if (!Valid(input)) throw new HostError("BAD_INPUT");
            if (Same(input,current)) return current;
            var next=input with {Revision=current.Revision+1};
            DevelopmentProfile.Store(home,Name,next);
            return next;
        }
    }

    private static bool Same(RailView a,RailView b) =>
        a.Grouping==b.Grouping && a.Sorting==b.Sorting && a.Archive==b.Archive &&
        a.Sessions.SequenceEqual(b.Sessions) && a.Projects.SequenceEqual(b.Projects);

    private static bool Valid(RailView view) =>
        view.Grouping is "project" or "tree" or "single" &&
        view.Sorting is "manual" or "updated" or "created" &&
        view.Archive is "hide" or "all" or "only" &&
        Opaque(view.Sessions,MaxSessions) && Opaque(view.Projects,MaxProjects);

    private static bool Opaque(IReadOnlyList<string>? ids,int limit) =>
        ids!=null && ids.Count<=limit && ids.Distinct().Count()==ids.Count &&
        ids.All(id=>id is {Length:>=16 and <=128} && id.All(char.IsAsciiHexDigitLower));
}
