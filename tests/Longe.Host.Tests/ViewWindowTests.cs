using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Xunit;

namespace Longe.Host.Tests;

// M3 #48, Host S-10, Workbench R-15. Host-issued view identity, subscription-only transitions,
// generation revocation across disable/uninstall/upgrade/reinstall, and non-resurrection.
public sealed class ViewWindowTests : IDisposable
{
    private readonly string home = Path.Combine(Path.GetTempPath(), "longe-views-" + Guid.NewGuid().ToString("N"));
    private readonly ECDsa author = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public ViewWindowTests()
    {
        DevelopmentProfile.InitializeHost(home);
        File.WriteAllBytes(Path.Combine(home, VerifiedPackage.TrustFile), author.ExportSubjectPublicKeyInfo());
        // R-22. Packages here are signed by the profile's development key.
        DevelopmentProfile.Store(home, DeveloperModeRecord.File, new DeveloperModeRecord(true, []));
    }

    public void Dispose()
    {
        author.Dispose();
        if (Directory.Exists(home)) Directory.Delete(home, true);
    }

    private SignedBundle Make(string id, string version = "1.0.0", string[]? scopes = null, int api = 1)
    {
        var app = new ApplicationManifest("test." + id, id, version, "bundle", id + ".html", CenterScenarios.Range(api, 1),
            scopes ?? ["data.read", "data.write"]);
        var json = JsonSerializer.Serialize(app, DevelopmentProfile.Json);
        var files = new Dictionary<string, byte[]>
        {
            [PluginArtifactArchive.ManifestPath] = Encoding.UTF8.GetBytes(json),
            [app.Entry] = Encoding.UTF8.GetBytes("<!doctype html><html><body>" + id + "</body></html>")
        };
        var bytes = PluginArtifactArchive.Encode(LocalContentSnapshot.FromFiles(files));
        var signature = author.SignData(bytes, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new SignedBundle(json, Convert.ToBase64String(signature), Archive: Convert.ToBase64String(bytes));
    }

    private static Decision InstallDecision(ApplicationCenter center, SignedBundle package)
    {
        var preview = center.Inspect(package);
        var decision = new Decision(preview.Key, new Command(Guid.NewGuid().ToString("N"), preview.Action,
            preview.Revision, preview.Generation, preview.Digest), package, preview.Seal);
        var trial = center.PrepareTrial(decision);
        return decision with { Trial = new TrialResult(trial.Stamp, true) };
    }

    private static Decision StateDecision(ApplicationCenter center, string key, string action)
    {
        var state = Assert.Single(center.State().Applications, x => x.Key == key).Installation;
        var choice = Assert.Single(state.Actions, x => x.Action == action && x.Allowed);
        var decision = new Decision(key, new Command(Guid.NewGuid().ToString("N"), action,
            state.Revision!.Value, state.Generation!.Value, choice.Digest));
        if (choice.Digest == null) return decision;
        var trial = center.PrepareTrial(decision);
        return decision with { Trial = new TrialResult(trial.Stamp, true) };
    }

    [Fact]
    public async Task S10_MetadataRegistrationIsNotDisplayedUntilAttachedAndCannotResurrectAfterClose()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();

        var notes = Make("notes");
        var key = center.Inspect(notes).Key;
        Assert.Equal("applied", (await center.ApplyAsync(InstallDecision(center, notes))).Phase);

        var pending = center.RegisterView(new ViewOpenRequest(key, "application", key));
        Assert.Equal("pending", pending.Phase);
        Assert.Equal(1, pending.Generation);
        Assert.Equal(1, center.Views().Pending);
        Assert.Equal(0, center.Views().Active);

        // Counterexample (window-hosting.client.spec.ts): pending metadata is NOT displayed.
        Assert.Equal("DENIED", Assert.Throws<HostError>(() => center.VerifyView(pending.ViewId)).Code);

        // Attaching transitions pending -> active; duplicate attach is idempotent.
        var active = center.AttachView(pending.ViewId);
        Assert.Equal("active", active.Phase);
        Assert.Equal(1, center.Views().Active);
        Assert.Equal("active", center.AttachView(pending.ViewId).Phase);
        Assert.Equal("active", center.VerifyView(pending.ViewId).Phase);

        // Closing releases the active subscription and refuses late attach/deliver resurrection.
        var closed = center.CloseView(pending.ViewId, "window_closed");
        Assert.Equal("closed", closed.Phase);
        Assert.Equal("window_closed", closed.Reason);
        Assert.Equal(0, center.Views().Active);
        Assert.Equal("NO_VIEW", Assert.Throws<HostError>(() => center.AttachView(pending.ViewId)).Code);
        Assert.Equal("NO_VIEW", Assert.Throws<HostError>(() => center.VerifyView(pending.ViewId)).Code);
    }

    [Fact]
    public async Task S10_PopupRefusalCancelsPendingViewImmediatelyWithoutAffectingApp()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();

        var notes = Make("notes");
        var key = center.Inspect(notes).Key;
        Assert.Equal("applied", (await center.ApplyAsync(InstallDecision(center, notes))).Phase);

        var opened = await center.OpenAsync(key);
        var pending = center.RegisterView(new ViewOpenRequest(key, "application", key));
        var cancelled = center.CloseView(pending.ViewId, "popup_blocked");
        Assert.Equal("closed", cancelled.Phase);
        Assert.Equal("popup_blocked", cancelled.Reason);
        Assert.Equal(0, center.Views().Pending);
        Assert.Equal(0, center.Views().Active);

        // Original view/app remains live and writable after popup refusal.
        var saved = await center.CallAsync(new AppCall(key, opened.Generation, opened.Token, "data.write",
            new DraftEdit("保留的草稿", 0, opened.Generation)));
        Assert.Equal("保留的草稿", saved.Text);
    }

    [Fact]
    public async Task S10_DisableUninstallAndReinstallRevokeOldViewsWhileHealthyPeerContinues()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();

        var notes = Make("notes");
        var tasks = Make("tasks");
        var notesKey = center.Inspect(notes).Key;
        var tasksKey = center.Inspect(tasks).Key;
        Assert.Equal("applied", (await center.ApplyAsync(InstallDecision(center, notes))).Phase);
        Assert.Equal("applied", (await center.ApplyAsync(InstallDecision(center, tasks))).Phase);

        var tasksOpen = await center.OpenAsync(tasksKey);
        var notesView1 = center.AttachView(center.RegisterView(new ViewOpenRequest(notesKey, "application", notesKey)).ViewId);
        var notesPending = center.RegisterView(new ViewOpenRequest(notesKey, "application", notesKey));
        var tasksView = center.AttachView(center.RegisterView(new ViewOpenRequest(tasksKey, "application", tasksKey)).ViewId);
        Assert.Equal(2, center.Views().Active);
        Assert.Equal(1, center.Views().Pending);

        // Disable notes: BOTH active and pending views of notes revoke; tasks view stays active.
        Assert.Equal("applied", (await center.ApplyAsync(StateDecision(center, notesKey, "disable"))).Phase);
        Assert.Equal("revoked", center.GetView(notesView1.ViewId).Phase);
        Assert.Equal("disabled", center.GetView(notesView1.ViewId).Reason);
        Assert.Equal("revoked", center.GetView(notesPending.ViewId).Phase);
        Assert.Equal("DENIED", Assert.Throws<HostError>(() => center.AttachView(notesPending.ViewId)).Code);
        Assert.Equal("DENIED", Assert.Throws<HostError>(() => center.VerifyView(notesView1.ViewId)).Code);

        // Closing an already-revoked view preserves the first terminal reason ("disabled").
        var afterClose = center.CloseView(notesView1.ViewId, "window_closed");
        Assert.Equal("revoked", afterClose.Phase);
        Assert.Equal("disabled", afterClose.Reason);

        // Peer app continues saving and its view stays active.
        Assert.Equal("active", center.VerifyView(tasksView.ViewId).Phase);
        var peerSaved = await center.CallAsync(new AppCall(tasksKey, tasksOpen.Generation, tasksOpen.Token,
            "data.write", new DraftEdit("待办照常保存", 0, tasksOpen.Generation)));
        Assert.Equal("待办照常保存", peerSaved.Text);

        // Re-enable -> uninstall -> reinstall notes: old generation views stay revoked across generations.
        Assert.Equal("applied", (await center.ApplyAsync(StateDecision(center, notesKey, "enable"))).Phase);
        var notesView2 = center.AttachView(center.RegisterView(new ViewOpenRequest(notesKey, "application", notesKey)).ViewId);
        Assert.Equal(2, notesView2.Generation);

        Assert.Equal("applied", (await center.ApplyAsync(StateDecision(center, notesKey, "uninstall"))).Phase);
        Assert.Equal("revoked", center.GetView(notesView2.ViewId).Phase);
        Assert.Equal("uninstalled", center.GetView(notesView2.ViewId).Reason);

        Assert.Equal("applied", (await center.ApplyAsync(InstallDecision(center, notes))).Phase);
        Assert.Equal("DENIED", Assert.Throws<HostError>(() => center.AttachView(notesView2.ViewId)).Code);
        var notesView3 = center.AttachView(center.RegisterView(new ViewOpenRequest(notesKey, "application", notesKey)).ViewId);
        Assert.Equal(3, notesView3.Generation);
        Assert.Equal("active", center.VerifyView(tasksView.ViewId).Phase);
    }

    [Fact]
    public async Task S10_RejectsInvalidObjectKindWorkspaceOrUnscopedSessionViews()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();

        var notes = Make("notes");
        var key = center.Inspect(notes).Key;
        Assert.Equal("applied", (await center.ApplyAsync(InstallDecision(center, notes))).Phase);

        var sessionId = Guid.NewGuid().ToString("N");
        // Plain v1 app without sessions@1 cannot open workbench session/tools/review views.
        Assert.Equal("DENIED", Assert.Throws<HostError>(() =>
            center.RegisterView(new ViewOpenRequest(key, "session", sessionId))).Code);
        // Unknown kind, free-text workspace, or invalid tutorial topic are rejected.
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() =>
            center.RegisterView(new ViewOpenRequest(key, "unknown", key))).Code);
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() =>
            center.RegisterView(new ViewOpenRequest(ViewRegistry.TutorialAppKey, "tutorial", "secret-text"))).Code);
        Assert.Equal("BAD_INPUT", Assert.Throws<HostError>(() =>
            center.RegisterView(new ViewOpenRequest(ViewRegistry.TutorialAppKey, "tutorial", "lesson", Gap: 5))).Code);
        Assert.False(ViewRegistry.ValidWorkspace("/Users/example/secret"));
        Assert.True(ViewRegistry.ValidWorkspace(new string('a', 32)));
        Assert.True(ViewRegistry.ValidWorkspace(new string('f', 64)));

        // Valid tutorial view uses generation 0 and releases cleanly.
        var tutorial = center.RegisterView(new ViewOpenRequest(ViewRegistry.TutorialAppKey, "tutorial", "lesson", Gap: 10));
        Assert.Equal(0, tutorial.Generation);
        Assert.Equal(10, tutorial.Gap);
        Assert.Equal("active", center.AttachView(tutorial.ViewId).Phase);
        Assert.Equal("closed", center.CloseView(tutorial.ViewId, "reattached").Phase);
        Assert.Equal(0, center.Views().Active);
    }

    [Fact]
    public async Task S10_RepeatedDetachAttachAndCloseLeavesZeroActiveViews()
    {
        await using var runtime = new HostRuntime();
        await runtime.StartAsync();
        await using var center = new ApplicationCenter(home, runtime);
        await center.StartAsync();

        var notes = Make("notes");
        var key = center.Inspect(notes).Key;
        Assert.Equal("applied", (await center.ApplyAsync(InstallDecision(center, notes))).Phase);

        for (var i = 0; i < 12; i++)
        {
            var registered = center.RegisterView(new ViewOpenRequest(key, "application", key));
            Assert.Equal("active", center.AttachView(registered.ViewId).Phase);
            Assert.Equal("closed", center.CloseView(registered.ViewId, i % 2 == 0 ? "reattached" : "window_closed").Phase);
        }

        var snapshot = center.Views();
        Assert.Equal(0, snapshot.Pending);
        Assert.Equal(0, snapshot.Active);
        Assert.Equal(12, snapshot.Closed);
        Assert.Empty(snapshot.Views);
    }
}
