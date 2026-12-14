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
            if (!info.Exists && info.LinkTarget==null && !Directory.Exists(info.FullName)) return new(true,0);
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
