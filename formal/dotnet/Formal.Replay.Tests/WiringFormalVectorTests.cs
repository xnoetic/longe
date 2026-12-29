using System.Globalization;
using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-30..R-36. Replay Formal.Wiring on the shipped Longe.Core.Wiring. The installation steps
/// between decisions are replayed on the real records in tests/Longe.Host.Tests/WiringScenarios.cs.</summary>
public sealed class WiringFormalVectorTests
{
    private const string FileName = "wiring-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static string Text(JsonElement value, string field) => value.GetProperty(field).GetString()!;
    private static long Number(JsonElement value, string field) => value.GetProperty(field).GetInt64();
    private static string Name(JsonElement value, string field) => Number(value, field).ToString(CultureInfo.InvariantCulture);
    private static string[] Names(JsonElement value, string field) =>
        value.GetProperty(field).EnumerateArray().Select(e => e.GetInt64().ToString(CultureInfo.InvariantCulture)).ToArray();
    private static JsonElement[] Items(JsonElement value, string field) => value.GetProperty(field).EnumerateArray().ToArray();

    private static WiringNode Node(JsonElement a)
    {
        var offers = Items(a, "offers").Select(o => new OfferClaim(Text(o, "interface"), Name(o, "digest"), Number(o, "since"))).ToArray();
        var uses = Items(a, "uses").Select(u => new UseClaim(Text(u, "interface"), u.GetProperty("many").GetBoolean(),
            Names(u, "scope"), Number(u, "since"))).ToArray();
        var state = Text(a, "state");
        return new WiringNode(Text(a, "id"), state == "absent" ? "removed" : state, a.GetProperty("pending").GetBoolean(),
            a.GetProperty("serving").GetBoolean(), Number(a, "generation"), Number(a, "revision"), Name(a, "key"),
            new WiringClaims(Names(a, "caps"), offers, uses));
    }

    private static WiringConsent Consent(JsonElement c) => new(Text(c, "user"), Text(c, "provider"), Text(c, "interface"),
        Name(c, "digest"), Names(c, "scope"), Name(c, "userKey"), Name(c, "providerKey"), Names(c, "userCaps"),
        Names(c, "providerCaps"), Number(c, "userAt"), Number(c, "providerAt"), Number(c, "serial"));

    private static WiringLedger Ledger(FormalVector v)
    {
        var consents = v.Get("consents").EnumerateArray().Select(Consent).ToArray();
        return new WiringLedger(consents.Select(c => c.Serial + 1).DefaultIfEmpty(0).Max(), consents, []);
    }

    private static List<WiringNode> World(FormalVector v) => v.Get("apps").EnumerateArray().Select(Node).ToList();

    private static WiringLink Link(JsonElement l) => new(Text(l, "user"), Text(l, "provider"), Text(l, "interface"));

    private static string Show(WiringStatus status) => status switch
    {
        WiringStatus.Usable => "usable",
        WiringStatus.Stopped => "stopped",
        WiringStatus.Reconfirm => "reconfirm",
        _ => "void"
    };

    private static (string Interface, string Digest)[] Offers(JsonElement package) =>
        Items(package, "offers").Select(o => (Text(o, "interface"), Name(o, "digest"))).ToArray();
    private static string[] Supersedes(JsonElement package) =>
        Items(package, "supersedes").Select(s => s.GetString()!).ToArray();

    // One step of the single writer. Only the record's own counters move here; every decision is the shipped one.
    private static (string Outcome, WiringLedger Ledger) Step(List<WiringNode> world, WiringLedger ledger, JsonElement act)
    {
        WiringNode Get(string id) => world.FirstOrDefault(n => n.Id == id) ?? WiringNode.Blank(id);
        void Set(WiringNode node)
        {
            var at = world.FindIndex(n => n.Id == node.Id);
            if (at < 0) world.Add(node); else world[at] = node;
        }
        switch (Text(act, "act"))
        {
            case "activate":
                var package = act.GetProperty("package");
                var (offers, before) = (Offers(package), Get(Text(act, "app")));
                var taken = Wiring.Taken(world, ledger, before.Id, offers, Supersedes(package), Text(act, "how"));
                if (!taken.SequenceEqual(Items(act, "seen").Select(m => new WiringMark(Text(m, "user"), Text(m, "interface")))))
                    return ("TAKEOVER_CHANGED", ledger);
                var after = before with
                {
                    State = "active", Pending = false, Serving = false, Generation = before.Generation + 1,
                    Revision = before.Revision + 1, Key = Name(package, "key"),
                    Claims = Wiring.Carry(before.Claims, Names(package, "caps"), offers, Items(package, "uses").Select(u =>
                        (Text(u, "interface"), u.GetProperty("many").GetBoolean(), Names(u, "scope"))).ToArray(), before.Revision + 1)
                };
                Set(after);
                return ("OK", taken.Aggregate(ledger, (l, m) =>
                    Wiring.Grant(l, Wiring.Mint(Get(m.User), after, m.Interface, l.Next)!, many: false)));
            case "deactivate":
                var node = Get(Text(act, "app"));
                var removed = act.GetProperty("removed").GetBoolean();
                Set(node with
                {
                    State = removed ? "removed" : "disabled", Pending = false, Serving = false, Revision = node.Revision + 1,
                    Claims = removed ? null : node.Claims, LastRemoval = removed ? node.Revision + 1 : node.LastRemoval
                });
                return ("OK", ledger);
            case "damage":
                var broken = Get(Text(act, "app"));
                Set(broken with { State = "repair", Serving = false, Revision = broken.Revision + 1 });
                return ("OK", ledger);
            case "page":
                Set(Get(Text(act, "app")) with { Serving = act.GetProperty("open").GetBoolean() });
                return ("OK", ledger);
            case "confirm":
                return Wiring.Confirm(world, ledger, Link(act.GetProperty("link"))) is { } confirmed ?
                    ("OK", confirmed) : ("INTERFACE_NOT_DECLARED", ledger);
            case "revoke":
                return ("OK", Wiring.Revoke(ledger, Link(act.GetProperty("link"))));
            case "boot":
                return ("OK", Wiring.Boot(world, ledger, Items(act, "plan").Select(Link)));
            default:
                throw new InvalidDataException(act.ToString());
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(v => v.Name == name);
        switch (op)
        {
            case "status":
                var world = World(v);
                var consent = Ledger(v).Consents.Single();
                var status = Wiring.Status(world, consent);
                Assert.Equal(v.GetString("expected"), Show(status));
                // R-6. Exactly the wirings that cannot be used carry a reason.
                Assert.Equal(status == WiringStatus.Usable, Wiring.Explain(world.Single(n => n.Id == consent.User),
                    world.Single(n => n.Id == consent.Provider), consent).Length == 0);
                break;
            case "taken":
                var package = v.Get("package");
                Assert.Equal(v.GetString("expected"), string.Join(",", Wiring.Taken(World(v), Ledger(v), v.GetString("app"),
                    Offers(package), Supersedes(package), v.GetString("how")).Select(m => m.User + ":" + m.Interface)));
                break;
            case "answer":
                Assert.Equal(v.GetString("expected"), Wiring.Answering(World(v), Ledger(v), v.GetString("user"), v.GetString("interface")) ?? "");
                break;
            case "play":
                var (apps, ledger, outcomes) = (new List<WiringNode>(), WiringLedger.Empty, new List<string>());
                foreach (var act in v.Get("actions").EnumerateArray())
                {
                    (var outcome, ledger) = Step(apps, ledger, act);
                    outcomes.Add(outcome);
                }
                Assert.Equal(v.GetString("expected"), string.Join(",", outcomes) + "|" + string.Join(",", ledger.Consents.Select(c =>
                    $"{c.User}>{c.Provider}:{c.Interface}#{c.Serial}={Show(Wiring.Status(apps, c))}")));
                break;
            case "deliver":
                var call = v.Get("call");
                var expectedCall = new WiringCall(Consent(call.GetProperty("consent")), Number(call, "userGeneration"), Number(call, "providerGeneration"));
                var before = v.Get("before");
                var appsBefore = before.GetProperty("apps").EnumerateArray().Select(Node).ToList();
                var consentsBefore = before.GetProperty("consents").EnumerateArray().Select(Consent).ToArray();
                var ledgerBefore = new WiringLedger(consentsBefore.Select(c => c.Serial + 1).DefaultIfEmpty(0).Max(), consentsBefore, []);
                // R-36. Replay both Wiring.Begin on the accepting state and every subsequent step in `after`.
                var started = Wiring.Begin(appsBefore.Single(n => n.Id == expectedCall.Consent.User),
                    appsBefore.Single(n => n.Id == expectedCall.Consent.Provider), ledgerBefore, expectedCall.Consent);
                Assert.NotNull(started);
                Assert.Equal((expectedCall.Consent.Serial, expectedCall.UserGeneration, expectedCall.ProviderGeneration),
                    (started!.Consent.Serial, started.UserGeneration, started.ProviderGeneration));
                foreach (var act in v.Get("after").EnumerateArray())
                    (_, ledgerBefore) = Step(appsBefore, ledgerBefore, act);
                var expectedDeliver = v.GetBoolean("expected");
                Assert.Equal(expectedDeliver, Wiring.Delivers(appsBefore.Single(n => n.Id == started.Consent.User),
                    appsBefore.Single(n => n.Id == started.Consent.Provider), ledgerBefore, started));
                var now = World(v);
                Assert.Equal(expectedDeliver, Wiring.Delivers(now.Single(n => n.Id == expectedCall.Consent.User),
                    now.Single(n => n.Id == expectedCall.Consent.Provider), Ledger(v), expectedCall));
                break;
            case "dispatch":
                var dWorld = World(v);
                var dLedger = Ledger(v);
                var dConsent = Consent(v.Get("consent"));
                var dRequester = v.GetString("requester");
                // Formal.Wiring.dispatch ignores claimedCaller and gives identical results on page and worker channels.
                var dUser = dWorld.FirstOrDefault(n => n.Id == dConsent.User) ?? WiringNode.Blank(dConsent.User);
                var dProvider = dWorld.FirstOrDefault(n => n.Id == dConsent.Provider) ?? WiringNode.Blank(dConsent.Provider);
                var dispatched = Wiring.Dispatch(dUser, dProvider, dLedger, dConsent, dRequester);
                var actual = dispatched == null ? "" : $"{dispatched.CallerIdentity}>{dispatched.Provider}:{dispatched.Interface}";
                Assert.Equal(v.GetString("expected"), actual);
                if (dispatched != null)
                {
                    Assert.Equal(dRequester, dispatched.CallerIdentity);
                    Assert.Equal(dConsent.User, dispatched.CallerIdentity);
                }
                break;
            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed() =>
        Assert.Equal(new[] { "status", "taken", "answer", "play", "deliver", "dispatch" }, FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray());
}
