using System.Security.Cryptography;
using System.Text.Json;
using Longe.Core;
using Longe.LocalStorage;
using Longe.PluginArtifacts;
using Xunit;

namespace Longe.Host.Tests;

// M5 #135, D-71, R-90..R-93, A-149..A-155.
// End-to-end Host verification for replaceable workbench modules using zero-secret fixture packages.
public sealed partial class CenterScenarios
{
    private const string WbModels = Admission.WorkbenchModelsInterface;
    private const string WbUsage = Admission.WorkbenchUsageInterface;
    private const string WbTerminal = Admission.WorkbenchTerminalInterface;

    private static ProvidedInterface WbModelsOffer() => new(WbModels,
        [
            new("describeConfig", "read", [], ["title", "summary", "providers"]),
            new("openPanel", "read", ["section"], ["heading", "notice"])
        ]);

    private static ProvidedInterface WbUsageOffer() => new(WbUsage,
        [
            new("describeOverview", "read", [], ["title", "summary", "items"]),
            new("openPanel", "read", ["section"], ["heading", "notice"])
        ]);

    private static ProvidedInterface WbTerminalOffer() => new(WbTerminal,
        [
            new("describeTerminal", "read", [], ["title", "notice"])
        ]);

    private SignedBundle WorkbenchFixture(ECDsa? key = null)
    {
        var manifest = new ApplicationManifest(
            "ai.longe.workbench",
            "Agent 工作台",
            "1.0.0",
            "bundle",
            "index.html",
            ">=2.0.0 <3.0.0",
            ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
            Provides: [WbModelsOffer(), WbUsageOffer(), WbTerminalOffer()],
            Consumes:
            [
                new(WbModels, ["describeConfig", "openPanel"], "one"),
                new(WbUsage, ["describeOverview", "openPanel"], "one"),
                new(WbTerminal, ["describeTerminal"], "one")
            ]);
        return Raw(JsonSerializer.Serialize(manifest, DevelopmentProfile.Json), manifest.Entry, key,
            "<!doctype html><html><body>workbench</body></html>");
    }

    private SignedBundle ModulePkg(string id, string name, ProvidedInterface offer, bool supersedes,
        string version = "1.0.0", ECDsa? key = null, string? html = null)
    {
        var manifest = new ApplicationManifest(
            id,
            name,
            version,
            "bundle",
            "panel.html",
            ">=1.0.0 <2.0.0",
            ["data.read"],
            Provides: [offer],
            Supersedes: supersedes ? [offer.Interface] : null);
        return Raw(JsonSerializer.Serialize(manifest, DevelopmentProfile.Json), manifest.Entry, key,
            html ?? "<!doctype html><html><body>" + name + "</body></html>");
    }

    private WorkbenchModuleStatus ModuleOf(ApplicationCenter center, string kind) =>
        Assert.Single(center.WorkbenchModules().Modules, m => m.Kind == kind);

    [Fact]
    public async Task A154_TerminalTakeoverIsHardRefusedBeforeConfirmation()
    {
        // R-91, D-71 point 3. Closed to takeover regardless of developer mode or signer.
        foreach (var devMode in new[] { false, true })
        {
            var factsHost = new HostFacts(devMode, Admission.Registered, Admission.Registry);
            foreach (var signer in new[] { Signer.Bundled, Signer.Local, Signer.Unknown })
            {
                if (!Admission.Trusted(factsHost, signer)) continue;
                var facts = new PackageFacts(
                    Envelope: true,
                    Signer: signer,
                    Declarations: [],
                    Outdated: false,
                    Fields: true,
                    Contract: ">=1.0.0 <2.0.0",
                    Capabilities: ["data.read"],
                    Experimental: [])
                {
                    Provides = [WbTerminal],
                    Supersedes = [WbTerminal]
                };
                var verdict = Admission.Inspect(factsHost, facts);
                Assert.Equal("TERMINAL_TAKEOVER_FORBIDDEN", verdict.Code);
                Assert.Equal([WbTerminal], verdict.Detail);
            }
        }

        // End-to-end on ApplicationCenter: zero directory, zero record, zero receipt written.
        var host = await Open();
        var center = host.Center;
        try
        {
            var benchKey = await Put(center, WorkbenchFixture());
            var beforeApps = center.State().Applications.Length;

            var taker = ModulePkg("dev.longe.m5.terminal.bad", "终端接替测试", WbTerminalOffer(), supersedes: true);
            var err = Refused(() => center.Inspect(taker));
            Assert.Equal("TERMINAL_TAKEOVER_FORBIDDEN", err.Code);
            Assert.Equal(beforeApps, center.State().Applications.Length);
            Assert.True(ModuleOf(center, "terminal").Own);
            Assert.False(ModuleOf(center, "terminal").Replaceable);

            // Packing with local key also hard-refuses terminal takeover before signing anything.
            var badManifest = JsonSerializer.Serialize(new ApplicationManifest(
                "dev.longe.m5.terminal.pack", "终端接替打包", "1.0.0", "bundle", "panel.html",
                ">=1.0.0 <2.0.0", ["data.read"],
                Provides: [WbTerminalOffer()], Supersedes: [WbTerminal]), DevelopmentProfile.Json);
            var snapshot = LocalContentSnapshot.FromFiles(new Dictionary<string, byte[]>
            {
                [PluginArtifactArchive.ManifestPath] = System.Text.Encoding.UTF8.GetBytes(badManifest),
                ["panel.html"] = System.Text.Encoding.UTF8.GetBytes("<!doctype html><html><body>bad</body></html>")
            });
            var packErr = Refused(() => LocalKey.Pack(home, snapshot, HostFacts.Open, owner: true));
            Assert.Equal("TERMINAL_TAKEOVER_FORBIDDEN", packErr.Code);

            // Unmarked provider for terminal IS admitted, leaves workbench terminal built-in, and manual confirm is refused.
            var unmarked = ModulePkg("dev.longe.m5.terminal.unmarked", "终端未标", WbTerminalOffer(), supersedes: false);
            var unmarkedPreview = center.Inspect(unmarked);
            Assert.Empty(unmarkedPreview.Takeover);
            var unmarkedKey = await Put(center, unmarked);
            Assert.True(ModuleOf(center, "terminal").Own);
            Assert.Equal("builtin", ModuleOf(center, "terminal").Status);

            var confirmErr = Assert.Throws<HostError>(() => Confirm(center, benchKey, unmarkedKey, WbTerminal));
            Assert.Equal("TERMINAL_TAKEOVER_FORBIDDEN", confirmErr.Code);
            Assert.True(ModuleOf(center, "terminal").Own);
        }
        finally
        {
            await Close(host);
        }
    }

    [Fact]
    public async Task A149_A150_A151_A152_A153_ReplaceableModuleLifecycleAndNotifications()
    {
        var events = new List<(string Interface, string? ProviderKey, bool Own, string Reason)>();
        var host = await Open();
        var center = host.Center;
        try
        {
            center.OnWorkbenchModuleChanged = (iface, providerKey, own, reason) =>
                events.Add((iface, providerKey, own, reason));

            var benchKey = await Put(center, WorkbenchFixture());
            Assert.True(ModuleOf(center, "models").Own);
            Assert.True(ModuleOf(center, "usage").Own);
            Assert.True(ModuleOf(center, "terminal").Own);
            Assert.Empty(events);

            // A-151: unmarked provider for models leaves all three workbench modules unchanged.
            var unmarkedPkg = ModulePkg("dev.longe.m5.models.unmarked", "未标模型面板", WbModelsOffer(), supersedes: false);
            var unmarkedPreview = center.Inspect(unmarkedPkg);
            Assert.Empty(unmarkedPreview.Takeover);
            var unmarkedKey = await Put(center, unmarkedPkg);
            Assert.True(ModuleOf(center, "models").Own);
            Assert.True(ModuleOf(center, "usage").Own);
            Assert.True(ModuleOf(center, "terminal").Own);
            Assert.Empty(events);

            // A-149: marked taker A shows takeover of built-in models in preview, cancelling changes nothing, confirming switches.
            var takerAPkg = ModulePkg("dev.longe.m5.models.a", "模型面板甲", WbModelsOffer(), supersedes: true);
            var previewA = center.Inspect(takerAPkg);
            var lineA = Assert.Single(previewA.Takeover);
            Assert.Equal(WbModels, lineA.Interface);
            Assert.True(lineA.Own);
            Assert.True(ModuleOf(center, "models").Own);

            var takerAKey = await Put(center, takerAPkg);
            var afterA = ModuleOf(center, "models");
            Assert.False(afterA.Own);
            Assert.Equal(takerAKey, afterA.Provider!.Key);
            Assert.Single(events, e => e.Interface == WbModels && e.ProviderKey == takerAKey && !e.Own);

            // A-150: second marked taker B lists taker A as being replaced, stale seen list returns TAKEOVER_CHANGED.
            var takerBPkg = ModulePkg("dev.longe.m5.models.b", "模型面板乙", WbModelsOffer(), supersedes: true);
            var previewB = center.Inspect(takerBPkg);
            var lineB = Assert.Single(previewB.Takeover);
            Assert.Equal(WbModels, lineB.Interface);
            Assert.False(lineB.Own);
            Assert.Equal(takerAKey, lineB.From.Key);

            var staleDecision = Report(center, new Decision(previewB.Key,
                new Command(Guid.NewGuid().ToString("N"), previewB.Action, previewB.Revision, previewB.Generation, previewB.Digest),
                takerBPkg, previewB.Seal, Takeover: []));
            var staleErr = await Assert.ThrowsAsync<HostError>(() => center.ApplyAsync(staleDecision));
            Assert.Equal("TAKEOVER_CHANGED", staleErr.Code);
            Assert.Equal(takerAKey, ModuleOf(center, "models").Provider!.Key);

            var takerBKey = await Put(center, takerBPkg);
            Assert.Equal(takerBKey, ModuleOf(center, "models").Provider!.Key);
            Assert.Equal("active", App(center, takerAKey).Installation.State);
            Assert.Equal(2, events.Count(e => e.Interface == WbModels));

            // A-151: manual switch back to unmarked provider and back to built-in.
            Confirm(center, benchKey, unmarkedKey, WbModels);
            Assert.Equal(unmarkedKey, ModuleOf(center, "models").Provider!.Key);
            Assert.Equal(3, events.Count(e => e.Interface == WbModels));

            // A-152: disable falls back to built-in while keeping consent; re-enable resumes taker automatically.
            Assert.Equal("applied", (await Do(center, unmarkedKey, "disable")).Phase);
            var fallback = ModuleOf(center, "models");
            Assert.True(fallback.Own);
            Assert.Equal("fallback", fallback.Status);
            Assert.Equal(unmarkedKey, fallback.Idle!.Key);
            Assert.Equal(4, events.Count(e => e.Interface == WbModels));

            Assert.Equal("applied", (await Do(center, unmarkedKey, "enable")).Phase);
            Assert.False(ModuleOf(center, "models").Own);
            Assert.Equal(unmarkedKey, ModuleOf(center, "models").Provider!.Key);
            Assert.Equal(5, events.Count(e => e.Interface == WbModels));

            // A-152: uninstall falls back to built-in and voids consent (never auto-assigns taker A or B).
            Assert.Equal("applied", (await Do(center, unmarkedKey, "uninstall")).Phase);
            var afterRemove = ModuleOf(center, "models");
            Assert.True(afterRemove.Own);
            Assert.Equal("builtin", afterRemove.Status);
            Assert.Null(afterRemove.Idle);
            Assert.Equal(6, events.Count(e => e.Interface == WbModels));

            // Usage module takeover works independently without touching models or terminal.
            var usagePkg = ModulePkg("dev.longe.m5.usage.a", "用量面板甲", WbUsageOffer(), supersedes: true);
            var usageKey = await Put(center, usagePkg);
            Assert.False(ModuleOf(center, "usage").Own);
            Assert.Equal(usageKey, ModuleOf(center, "usage").Provider!.Key);
            Assert.True(ModuleOf(center, "models").Own);
            Assert.True(ModuleOf(center, "terminal").Own);
            Assert.Single(events, e => e.Interface == WbUsage && e.ProviderKey == usageKey && !e.Own);

            // Manual revoke returns usage to built-in.
            var wbState = App(center, benchKey).Installation;
            var usState = App(center, usageKey).Installation;
            center.RevokeWiring(new WiringChange(benchKey, usageKey, WbUsage, wbState.Revision!.Value, usState.Revision!.Value));
            Assert.True(ModuleOf(center, "usage").Own);
            Assert.Equal("builtin", ModuleOf(center, "usage").Status);
        }
        finally
        {
            await Close(host);
        }
    }

    [Fact]
    public async Task A155_EmbeddedModuleViewsEnforceTripleLivenessAndPerAppQuota()
    {
        // R-93, D-71 point 8.
        var host = await Open();
        var center = host.Center;
        try
        {
            var benchKey = await Put(center, WorkbenchFixture());
            var takerPkg = ModulePkg("dev.longe.m5.models.view", "视图模型面板", WbModelsOffer(), supersedes: true);
            var takerKey = await Put(center, takerPkg);
            var mod = ModuleOf(center, "models");
            Assert.NotNull(mod.ConsentSerial);

            // Terminal module views are never allowed.
            Assert.Equal("BAD_INPUT", Refused(() =>
                center.RegisterView(new ViewOpenRequest(takerKey, "module", "terminal", HostAppKey: benchKey, ConsentSerial: mod.ConsentSerial))).Code);

            // Per-app quota: max 8 live views per app, without starving another app.
            var opened = new List<ViewSummary>();
            for (var i = 0; i < ViewRegistry.MaxLiveViewsPerApp; i++)
            {
                var v = center.RegisterView(new ViewOpenRequest(takerKey, "module", "models", HostAppKey: benchKey, ConsentSerial: mod.ConsentSerial));
                var attached = center.AttachView(v.ViewId);
                Assert.Equal("active", attached.Phase);
                opened.Add(attached);
            }
            Assert.Equal("UNAVAILABLE", Refused(() =>
                center.RegisterView(new ViewOpenRequest(takerKey, "module", "models", HostAppKey: benchKey, ConsentSerial: mod.ConsentSerial))).Code);

            // Another app (workbench) still opens its own view freely.
            var benchView = center.RegisterView(new ViewOpenRequest(benchKey, "application", benchKey));
            Assert.Equal("active", center.AttachView(benchView.ViewId).Phase);

            // Revoking the consent immediately revokes every live embedded module view.
            var wbRev = App(center, benchKey).Installation.Revision!.Value;
            var tkRev = App(center, takerKey).Installation.Revision!.Value;
            center.RevokeWiring(new WiringChange(benchKey, takerKey, WbModels, wbRev, tkRev));
            foreach (var v in opened)
            {
                Assert.Equal("revoked", center.GetView(v.ViewId).Phase);
                Assert.Equal("DENIED", Refused(() => center.VerifyView(v.ViewId)).Code);
            }

            // Re-confirming allows a fresh module view; changing workbench host generation revokes it too.
            Confirm(center, benchKey, takerKey, WbModels);
            var nextSerial = ModuleOf(center, "models").ConsentSerial!.Value;
            var fresh = center.RegisterView(new ViewOpenRequest(takerKey, "module", "models", HostAppKey: benchKey, ConsentSerial: nextSerial));
            Assert.Equal("active", center.AttachView(fresh.ViewId).Phase);

            Assert.Equal("applied", (await Do(center, benchKey, "disable")).Phase);
            Assert.Equal("revoked", center.GetView(fresh.ViewId).Phase);
        }
        finally
        {
            await Close(host);
        }
    }
}
