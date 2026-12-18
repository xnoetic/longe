using System.Security.Cryptography;
using System.Text.Json;
using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

// M4 dependencies across applications: A-44..A-48, A-55..A-57, on real journals and real signatures.
public sealed partial class CenterScenarios
{
    private Dependency Dep(string id, string versions, ECDsa? key = null) => new(Fp(key ?? author),"test." + id,versions);

    private static DependencyIssue[] Issues(HostError error) => (DependencyIssue[])error.Detail!;

    // R-6, R-18. The screen shows the refusal before anything is confirmed.
    private static HostError Offered(ApplicationCenter center, string key, string action)
    {
        var offer = Assert.Single(App(center,key).Installation.Actions,x => x.Action == action);
        Assert.False(offer.Allowed);
        return new HostError(offer.Code,409,offer.Detail);
    }

    // R-21. A command confirmed on a screen opened before another application changed: the commit checks again.
    private static Decision Stale(ApplicationCenter center, string key, string action)
    {
        var state = App(center,key).Installation;
        return new Decision(key,new Command(Guid.NewGuid().ToString("N"),action,state.Revision!.Value,
            state.Generation!.Value,action == "enable" ? state.Digest : null));
    }

    // R-20. Replace the recorded copy so the next start finds it damaged.
    private void Damage(string key)
    {
        var path = Path.Combine(home,"applications",key);
        var record = DevelopmentProfile.Load<Registry>(path,DevelopmentProfile.Registry,1 << 24);
        DevelopmentProfile.Store(path,DevelopmentProfile.Registry,record with { Active = Make("tampered") });
    }

    private async Task<string> Install(ApplicationCenter center, SignedBundle package)
    {
        var choice = Choose(center,package);
        Assert.Equal("applied",(await center.ApplyAsync(choice)).Phase);
        return choice.Key;
    }

    [Fact]
    public async Task A44_DependenciesMustBePresentBeforeConfirmation()
    {
        var tasks = Make("tasks","2.0.0",dependencies:[Dep("notes",">=1.0.0 <2.0.0")]);
        var (runtime,center) = await Open();
        string Reason(SignedBundle package)
        {
            var error = Refused(() => center.Inspect(package));
            Assert.Equal("DEPENDENCY_UNMET",error.Code);
            var issue = Assert.Single(Issues(error));
            var declared = Assert.Single(JsonDocument.Parse(package.Manifest).RootElement.GetProperty("dependencies").EnumerateArray());
            Assert.Equal((declared.GetProperty("packageId").GetString(),declared.GetProperty("versions").GetString()),
                (issue.PackageId,issue.Versions));
            return issue.Reason;
        }
        Assert.Equal("absent",Reason(tasks));
        Assert.Empty(Written());
        var notes = await Install(center,Make("notes"));
        await center.ApplyAsync(Request(center,notes,"disable"));
        Assert.Equal("disabled",Reason(tasks));
        await center.ApplyAsync(Request(center,notes,"enable"));
        await center.ApplyAsync(Choose(center,Make("notes","2.0.0")));
        Assert.Equal("version",Reason(tasks));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Equal("absent",Reason(Make("tasks","2.0.0",dependencies:[Dep("notes",">=1.0.0 <3.0.0",other)])));
        Assert.Equal("absent",Reason(Make("tasks","2.0.0",dependencies:[Dep("notebook",">=1.0.0 <3.0.0")])));
        await Close((runtime,center));

        Damage(notes);
        (runtime,center) = await Open();
        Assert.Equal("repair",Reason(Make("tasks","2.0.0",dependencies:[Dep("notes",">=1.0.0 <3.0.0")])));
        await center.ApplyAsync(Choose(center,Make("notes","1.0.0")));
        Assert.Equal("active",App(center,notes).Installation.State);

        // R-16. Repeated, self-referencing or malformed dependencies are bad packages.
        foreach (var bad in new[]
        {
            Make("tasks",dependencies:[Dep("notes",">=1.0.0 <2.0.0"),Dep("notes",">=1.0.0 <3.0.0")]),
            Make("tasks",dependencies:[Dep("tasks",">=1.0.0 <2.0.0")]),
            Make("tasks",dependencies:[Dep("notes","^1.0.0")]),
            Make("tasks",dependencies:[new Dependency(Fp(author).ToUpperInvariant(),"test.notes",">=1.0.0 <2.0.0")])
        })
            Assert.Equal("BAD_PACKAGE",Refused(() => center.Inspect(bad)).Code);

        // Present now: the same package installs once, and the preview lists it as present.
        var preview = center.Inspect(tasks);
        var listed = Assert.Single(preview.Dependencies!);
        Assert.Equal(("present",false,notes),(listed.Status,listed.OtherPublisher,listed.Key));
        await Install(center,tasks);
        await Close((runtime,center));
    }

    [Fact]
    public async Task A45_A46_DependedOnApplicationsCannotLeaveTheirDependentsBehind()
    {
        var (runtime,center) = await Open();
        var notes = await Install(center,Make("notes"));
        var tasks = await Install(center,Make("tasks","2.0.0",dependencies:[Dep("notes",">=1.0.0 <2.0.0")]));
        var before = App(center,notes).Installation;
        foreach (var action in new[] { "disable","uninstall" })
            foreach (var error in new[] { Offered(center,notes,action),
                await Assert.ThrowsAsync<HostError>(() => center.ApplyAsync(Stale(center,notes,action))) })
            {
                Assert.Equal("DEPENDED_ON",error.Code);
                var issue = Assert.Single(Issues(error));
                Assert.Equal((tasks,"tasks","test.tasks",Fp(author),">=1.0.0 <2.0.0","enabled",false),
                    (issue.Key,issue.Name,issue.PackageId,issue.Publisher,issue.Versions,issue.Reason,issue.OtherPublisher));
            }
        var after = App(center,notes).Installation;
        Assert.Equal((before.State,before.Revision,before.Generation,before.ReceiptCount),
            (after.State,after.Revision,after.Generation,after.ReceiptCount));
        Assert.Equal(tasks,Assert.Single(App(center,notes).Dependents!).Key);

        // A-46. Upgrading past a dependent's range is refused; a dependent asking for more is unmet.
        var notes2 = Make("notes","2.0.0");
        var refused = Refused(() => center.Inspect(notes2));
        Assert.Equal(("DEPENDED_ON","range"),(refused.Code,Assert.Single(Issues(refused)).Reason));
        Assert.Equal("1.0.0",App(center,notes).Installation.Version);
        var unmet = Refused(() => center.Inspect(Make("tasks","2.1.0",dependencies:[Dep("notes",">=2.0.0 <3.0.0")])));
        Assert.Equal(("DEPENDENCY_UNMET","version"),(unmet.Code,Assert.Single(Issues(unmet)).Reason));
        await center.ApplyAsync(Choose(center,Make("tasks","2.1.0",dependencies:[Dep("notes",">=1.0.0 <3.0.0")])));
        await center.ApplyAsync(Choose(center,notes2));
        Assert.Equal("2.0.0",App(center,notes).Installation.Version);

        // Stopping the dependent first frees the depended-on application.
        await center.ApplyAsync(Request(center,tasks,"disable"));
        await center.ApplyAsync(Request(center,notes,"disable"));
        await center.ApplyAsync(Request(center,notes,"uninstall"));
        Assert.Equal("removed",App(center,notes).Installation.State);
        await Close((runtime,center));
    }

    [Fact]
    public async Task A46_AStoppedDependentLeftOutOfRangeReturnsByReinstalling()
    {
        var (runtime,center) = await Open();
        var notes = await Install(center,Make("notes"));
        var tasks = await Install(center,Make("tasks","2.0.0",dependencies:[Dep("notes",">=1.0.0 <2.0.0")]));
        var page = await center.OpenAsync(tasks);
        await center.CallAsync(new AppCall(tasks,page.Generation,page.Token,"data.write",new DraftEdit("清单",0,page.Generation)));
        await center.ApplyAsync(Request(center,tasks,"disable"));
        await center.ApplyAsync(Choose(center,Make("notes","2.0.0")));
        // D-74 third point. Stopped and out of range: enabling is refused, updating needs it enabled.
        var enable = Offered(center,tasks,"enable");
        Assert.Equal(("DEPENDENCY_UNMET","version",notes),(enable.Code,Assert.Single(Issues(enable)).Reason,Issues(enable)[0].Key));
        Assert.Equal("DISABLED",Refused(() => center.Inspect(Make("tasks","2.1.0",dependencies:[Dep("notes",">=2.0.0 <3.0.0")]))).Code);
        // Uninstall keeps the content; the version that accepts notes 2.x reinstalls with it.
        await center.ApplyAsync(Request(center,tasks,"uninstall"));
        var again = Choose(center,Make("tasks","2.1.0",dependencies:[Dep("notes",">=2.0.0 <3.0.0")]));
        Assert.Equal("reinstall",again.Change.Action);
        await center.ApplyAsync(again);
        Assert.Equal(("active","清单"),(App(center,tasks).Installation.State,center.Export(tasks).Text));
        await Close((runtime,center));
    }

    [Fact]
    public async Task A46_RestoringAnEarlierCopyPastADependentsRangeIsRefusedBeforeConfirmation()
    {
        var (runtime,center) = await Open();
        var notes = await Install(center,Make("notes"));
        var first = App(center,notes).Installation.Digest!;
        await center.ApplyAsync(Choose(center,Make("notes","1.5.0")));
        var tasks = await Install(center,Make("tasks","2.0.0",dependencies:[Dep("notes",">=1.5.0 <2.0.0")]));
        await Close((runtime,center));

        Damage(notes);
        (runtime,center) = await Open();
        var state = App(center,notes).Installation;
        Assert.Equal("repair",state.State);
        // R-19, R-21. The copy on record is judged before any confirmation, and again at its trial run.
        foreach (var error in new[] { Offered(center,notes,"restore"),
            Assert.Throws<HostError>(() => center.PrepareTrial(new Decision(notes,new Command(Guid.NewGuid().ToString("N"),
                "restore",state.Revision!.Value,state.Generation!.Value,first)))) })
        {
            Assert.Equal("DEPENDED_ON",error.Code);
            var issue = Assert.Single(Issues(error));
            Assert.Equal((tasks,">=1.5.0 <2.0.0","range",false),(issue.Key,issue.Versions,issue.Reason,issue.OtherPublisher));
        }
        Assert.Equal(state.ReceiptCount,App(center,notes).Installation.ReceiptCount);
        // A stopped dependent does not hold the earlier release back.
        await center.ApplyAsync(Request(center,tasks,"disable"));
        Assert.Equal("1.0.0",Assert.Single(App(center,notes).Installation.Actions,x => x.Action == "restore" && x.Allowed).TargetVersion);
        await center.ApplyAsync(Request(center,notes,"restore"));
        Assert.Equal(("active","1.0.0"),(App(center,notes).Installation.State,App(center,notes).Installation.Version));
        await Close((runtime,center));
    }

    [Fact]
    public async Task A45_A47_RepairNeitherStopsDependentsNorIsStoppedByThem()
    {
        var (runtime,center) = await Open();
        var notes = await Install(center,Make("notes"));
        var tasks = await Install(center,Make("tasks","2.0.0",dependencies:[Dep("notes",">=1.0.0 <2.0.0")]));
        var generation = App(center,tasks).Installation.Generation;
        await Close((runtime,center));

        Damage(notes);
        for (var start = 0; start < 2; start++)
        {
            (runtime,center) = await Open();
            Assert.Equal("repair",App(center,notes).Installation.State);
            var dependent = App(center,tasks);
            Assert.Equal(("active",generation),(dependent.Installation.State,dependent.Installation.Generation));
            var mark = Assert.Single(dependent.Dependencies!);
            Assert.Equal(("repair",notes),(mark.Status,mark.Key));
            if (start == 0) await Close((runtime,center));
        }
        // The dependent still opens and saves; uninstalling the repaired one is refused while it is enabled.
        var page = await center.OpenAsync(tasks);
        Assert.Equal(1,(await center.CallAsync(new AppCall(tasks,page.Generation,page.Token,"data.write",
            new DraftEdit("清单",0,page.Generation)))).Revision);
        Assert.Equal("DEPENDED_ON",Offered(center,notes,"uninstall").Code);
        Assert.Equal("DEPENDED_ON",(await Assert.ThrowsAsync<HostError>(() => center.ApplyAsync(Stale(center,notes,"uninstall")))).Code);
        // Stopped, it cannot come back until the dependency is repaired.
        await center.ApplyAsync(Request(center,tasks,"disable"));
        // An activation from an older screen meets the same check at its trial run (R-21).
        foreach (var enable in new[] { Offered(center,tasks,"enable"),
            Assert.Throws<HostError>(() => center.PrepareTrial(Stale(center,tasks,"enable"))) })
            Assert.Equal(("DEPENDENCY_UNMET","repair",notes),(enable.Code,Assert.Single(Issues(enable)).Reason,Issues(enable)[0].Key));
        await center.ApplyAsync(Choose(center,Make("notes","1.0.1")));
        Assert.Equal("present",Assert.Single(App(center,tasks).Dependencies!).Status);
        Assert.Equal("disabled",App(center,tasks).Installation.State);
        await center.ApplyAsync(Request(center,tasks,"enable"));
        await Close((runtime,center));

        // A dependent under repair does not hold anything; restoring it checks again.
        Damage(tasks);
        (runtime,center) = await Open();
        await center.ApplyAsync(Request(center,notes,"disable"));
        await center.ApplyAsync(Request(center,notes,"uninstall"));
        var restore = Refused(() => center.Inspect(Make("tasks","2.0.1",dependencies:[Dep("notes",">=1.0.0 <2.0.0")])));
        Assert.Equal(("DEPENDENCY_UNMET","absent"),(restore.Code,Assert.Single(Issues(restore)).Reason));
        await Close((runtime,center));
    }

    [Fact]
    public async Task A48_ConflictingCommitsAcrossApplicationsNeverBothTakeEffect()
    {
        var (runtime,center) = await Open();
        var notes = await Install(center,Make("notes"));
        var tasks = Choose(center,Make("tasks","2.0.0",dependencies:[Dep("notes",">=1.0.0 <2.0.0")]));
        var stop = Request(center,notes,"disable");
        var results = await Task.WhenAll(Attempt(center.ApplyAsync(tasks)),Attempt(center.ApplyAsync(stop)));
        var state = center.State().Applications.ToDictionary(a => a.Key,a => a.Installation.State);
        Assert.False(state.GetValueOrDefault(tasks.Key) == "active" && state[notes] == "disabled");
        Assert.Contains(results,r => r is "DEPENDENCY_UNMET" or "DEPENDED_ON");
        Assert.Contains(results,r => r == "applied");
        await Close((runtime,center));

        static async Task<string> Attempt(Task<Receipt> work)
        {
            try { return (await work).Phase; }
            catch (HostError error) { return error.Code; }
        }
    }

    [Fact]
    public async Task A55_EnabledApplicationsNeverDependOnEachOtherInACycle()
    {
        var (runtime,center) = await Open();
        var notes = await Install(center,Make("notes"));
        var tasks = await Install(center,Make("tasks","2.0.0",dependencies:[Dep("notes",">=1.0.0 <2.0.0")]));
        var cycle = Refused(() => center.Inspect(Make("notes","1.1.0",dependencies:[Dep("tasks",">=2.0.0 <3.0.0")])));
        Assert.Equal("DEPENDENCY_CYCLE",cycle.Code);
        Assert.Equal(new[] { notes,tasks }.Order(StringComparer.Ordinal),Issues(cycle).Select(i => i.Key!).Order(StringComparer.Ordinal));
        // In developer mode, a same-version reinstall that closes the loop is refused the same way.
        var same = Refused(() => center.Inspect(Make("notes","1.0.0",dependencies:[Dep("tasks",">=2.0.0 <3.0.0")])));
        Assert.Equal("DEPENDENCY_CYCLE",same.Code);
        // Three applications: notes -> counter -> tasks -> notes.
        var counter = await Install(center,Make("counter",dependencies:[Dep("tasks",">=2.0.0 <3.0.0")]));
        var three = Refused(() => center.Inspect(Make("notes","1.2.0",dependencies:[Dep("counter",">=1.0.0 <2.0.0")])));
        Assert.Equal("DEPENDENCY_CYCLE",three.Code);
        Assert.Equal(3,Issues(three).Length);
        Assert.Contains(counter,Issues(three).Select(i => i.Key));
        await Close((runtime,center));
    }

    [Fact]
    public async Task A56_A57_PublishersAndDeveloperModeAcrossDependencies()
    {
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var desk1 = Make("desk","1.0.0",scopes:["sessions@1"],api:2,data:2,other:publisher);
        var desk2 = Make("desk","2.0.0",scopes:["sessions@1"],api:2,data:2,other:publisher);
        var weekly = Make("weekly",dependencies:[Dep("diary",">=1.0.0 <2.0.0")],other:publisher);
        var provider = new ExampleProvider
        {
            Included = new[] { desk1,desk2,weekly }.Select(b => new BundledPackage(publisher.ExportSubjectPublicKeyInfo(),"受信发布者",b)).ToArray()
        };
        var (runtime,center) = await Open(provider);
        var desk = await Install(center,desk1);
        // A-57. Another publisher's dependency is marked and confirmed with the install, once.
        var reading = Make("reading",dependencies:[Dep("desk",">=1.0.0 <2.0.0",publisher)]);
        var marked = Assert.Single(center.Inspect(reading).Dependencies!);
        Assert.Equal(("present",true,Fp(publisher)),(marked.Status,marked.OtherPublisher,marked.Publisher));
        var readingKey = await Install(center,reading);
        var blocked = Refused(() => center.Inspect(desk2));
        Assert.Equal("DEPENDED_ON",blocked.Code);
        var who = Assert.Single(Issues(blocked));
        Assert.Equal((readingKey,"reading",Fp(author),">=1.0.0 <2.0.0","range",true),
            (who.Key,who.Name,who.Publisher,who.Versions,who.Reason,who.OtherPublisher));
        await center.ApplyAsync(Choose(center,Make("reading","1.1.0",dependencies:[Dep("desk",">=1.0.0 <3.0.0",publisher)])));
        await center.ApplyAsync(Choose(center,desk2));
        Assert.Equal("2.0.0",App(center,desk).Installation.Version);
        // The same package ID from another publisher is a different application.
        Assert.Equal("absent",Assert.Single(Issues(Refused(() => center.Inspect(
            Make("reading2",dependencies:[Dep("desk",">=1.0.0 <3.0.0")]))))).Reason);

        // A-56. A trusted publisher's application cannot depend on one installed through developer mode.
        var diary = await Install(center,Make("diary"));
        var refused = Refused(() => center.Inspect(weekly));
        Assert.Equal(("DEPENDENCY_UNMET","developer"),(refused.Code,Assert.Single(Issues(refused)).Reason));
        // Two applications installed through developer mode may depend on each other's presence,
        // and closing the mode stops both.
        var journal = await Install(center,Make("journal",dependencies:[Dep("diary",">=1.0.0 <2.0.0")]));
        await center.SwitchDeveloperModeAsync(new DeveloperSwitch(false,true));
        Assert.Equal(("disabled","disabled"),(App(center,diary).Installation.State,App(center,journal).Installation.State));
        Assert.Equal("active",App(center,desk).Installation.State);
        await Close((runtime,center));
    }

    [Fact]
    public async Task A56_ATrustedDependencyCannotBecomeADeveloperModeApplication()
    {
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var notes = Make("notes",other:publisher);
        var tasks = Make("tasks",dependencies:[Dep("notes",">=1.0.0 <2.0.0",publisher)],other:publisher);
        var trial = Make("notes","1.1.0",experimental:["longe.test.preview"],other:publisher);
        var provider = new ExampleProvider
        {
            Included = new[] { notes,tasks,trial }.Select(b => new BundledPackage(publisher.ExportSubjectPublicKeyInfo(),"受信发布者",b)).ToArray()
        };
        var (runtime,center) = await Open(provider,["longe.test.preview"]);
        var notesKey = await Install(center,notes);
        var tasksKey = await Install(center,tasks);
        var error = Refused(() => center.Inspect(trial));
        Assert.Equal("DEPENDED_ON",error.Code);
        Assert.Equal((tasksKey,"developer"),(Assert.Single(Issues(error)).Key,Assert.Single(Issues(error)).Reason));
        Assert.Equal("1.0.0",App(center,notesKey).Installation.Version);
        await Close((runtime,center));
    }
}
