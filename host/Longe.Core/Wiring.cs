using System.Text.Json.Serialization;

namespace Longe.Core;

/// <summary>R-33. One interface this application opens: its structure digest, and the revision of this
/// application's own record since which it has been open without a break.</summary>
public sealed record OfferClaim(string Interface, string Digest, long Since);

/// <summary>R-33. One interface this application wants: one provider or several, the operations it needs,
/// and the revision since which it has wanted it without a break.</summary>
public sealed record UseClaim(string Interface, bool Many, string[] Scope, long Since);

/// <summary>R-31, R-33. What wiring needs from an application's own record. Written in the same atomic
/// update as the installation, so an uninstall alone already ends every consent it was part of.</summary>
public sealed record WiringClaims(string[] Capabilities, OfferClaim[] Offers, UseClaim[] Uses)
{
    internal bool Valid(long revision)
    {
        static bool Unique(IEnumerable<string> names, int count) => names.Distinct(StringComparer.Ordinal).Count() == count;
        return Capabilities is { Length: <= 32 } && !Capabilities.Contains(null!) &&
            Offers is { Length: <= 32 } && Uses is { Length: <= 32 } && Offers.Length + Uses.Length > 0 &&
            Offers.All(o => o != null && Interfaces.Named(o.Interface) && Wiring.Hex(o.Digest) && o.Since > 0 && o.Since <= revision) &&
            Uses.All(u => u != null && Interfaces.Named(u.Interface) && u.Scope is { Length: > 0 and <= 32 } &&
                !u.Scope.Contains(null!) && u.Since > 0 && u.Since <= revision) &&
            Unique(Offers.Select(o => o.Interface),Offers.Length) && Unique(Uses.Select(u => u.Interface),Uses.Length);
    }
}

/// <summary>T-46, R-30. The user's decision about one wiring. <c>UserAt</c> and <c>ProviderAt</c> are the
/// revisions of the two records when it was made, never generations. <c>Given</c>: written from the bundled
/// plan (R-35), not decided by the user. Only shown to the owner; no decision reads it.</summary>
public sealed record WiringConsent(string User, string Provider, string Interface, string Digest, string[] Scope,
    string UserKey, string ProviderKey, string[] UserCapabilities, string[] ProviderCapabilities,
    long UserAt, long ProviderAt, long Serial,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Given = false)
{
    internal bool Valid => Identity(User) && Identity(Provider) && User != Provider && Interfaces.Named(Interface) &&
        Wiring.Hex(Digest) && Wiring.Hex(UserKey) && Wiring.Hex(ProviderKey) &&
        Scope is { Length: > 0 and <= 32 } && !Scope.Contains(null!) &&
        UserCapabilities is { Length: <= 32 } && !UserCapabilities.Contains(null!) &&
        ProviderCapabilities is { Length: <= 32 } && !ProviderCapabilities.Contains(null!) &&
        UserAt > 0 && ProviderAt > 0 && Serial >= 0;

    internal static bool Identity(string? value) => value is { Length: > 65 and <= 193 };

    internal WiringLink Link => new(User,Provider,Interface);
}

/// <summary>T-43. Who uses whose interface.</summary>
public sealed record WiringLink(string User, string Provider, string Interface);

/// <summary>T-47, R-34. One line of the takeover list: which application's which interface.</summary>
public sealed record WiringMark(string User, string Interface);

/// <summary>R-30, R-35. Every consent, the wirings already decided once, and the next serial. A serial is never reused.</summary>
public sealed record WiringLedger(long Next, WiringConsent[] Consents, WiringLink[] Settled)
{
    public const string File = "wiring.json";
    public static readonly WiringLedger Empty = new(0,[],[]);

    internal bool Valid => Next is >= 0 and < Registry.MaxInteger && Consents != null && Settled != null &&
        Consents.All(c => c is { Valid: true } && c.Serial < Next) &&
        Consents.Select(c => c.Serial).Distinct().Count() == Consents.Length &&
        Settled.All(l => l != null && WiringConsent.Identity(l.User) && WiringConsent.Identity(l.Provider) && Interfaces.Named(l.Interface));
}

/// <summary>R-31, R-39. One application as wiring sees it now. <c>Serving</c>: a page of the current generation
/// or its worker is there to answer. <c>LastRemoval</c>, the revision of its last uninstall, and <c>Held</c>, its
/// worker does not come up (T-54), only explain.</summary>
public sealed record WiringNode(string Id, string State, bool Pending, bool Serving, long Generation, long Revision,
    string Key, WiringClaims? Claims, long LastRemoval = 0, bool Held = false)
{
    public static WiringNode Blank(string id) => new(id,"removed",false,false,0,0,"",null);
    public OfferClaim? Offer(string name) => Claims?.Offers.FirstOrDefault(o => o.Interface == name);
    public UseClaim? Use(string name) => Claims?.Uses.FirstOrDefault(u => u.Interface == name);
    public string[] Capabilities => Claims?.Capabilities ?? [];
    [JsonIgnore] public bool Up => State == "active" && !Pending && Serving;
}

public enum WiringStatus { Usable, Stopped, Reconfirm, Void }

/// <summary>R-36. An accepted call: which consent, and which generation each side was.</summary>
public sealed record WiringCall(WiringConsent Consent, long UserGeneration, long ProviderGeneration);

/// <summary>R-6. Why a wiring cannot be used now, one item at a time. For the owner only.</summary>
public sealed record WiringReason(string Side, string Reason, string[] Items);

/// <summary>R-29..R-36. Pure wiring decisions, replayed against formal/Formal/Wiring.lean. A world is the
/// applications in a fixed order; an application that is not in it counts as not installed.</summary>
public static class Wiring
{
    internal static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static WiringNode Find(IReadOnlyList<WiringNode> world, string id) =>
        world.FirstOrDefault(n => n.Id == id) ?? WiringNode.Blank(id);

    private static bool Within(IEnumerable<string> now, string[] agreed) => now.All(agreed.Contains);

    /// <summary>R-33 (turnOn). An unchanged declaration keeps its start; everything else starts at this
    /// revision. Going from several providers to one starts again: nobody said which one to keep.</summary>
    public static WiringClaims? Carry(WiringClaims? previous, IReadOnlyList<string> capabilities,
        IReadOnlyList<(string Interface, string Digest)> offers, IReadOnlyList<(string Interface, bool Many, string[] Scope)> uses,
        long revision)
    {
        if (offers.Count + uses.Count == 0) return null;
        return new WiringClaims(capabilities.ToArray(),
            offers.Select(o => new OfferClaim(o.Interface,o.Digest,
                previous?.Offers.FirstOrDefault(p => p.Interface == o.Interface) is { } before && before.Digest == o.Digest ?
                    before.Since : revision)).ToArray(),
            uses.Select(u => new UseClaim(u.Interface,u.Many,u.Scope,
                previous?.Uses.FirstOrDefault(p => p.Interface == u.Interface) is { } before && !(before.Many && !u.Many) ?
                    before.Since : revision)).ToArray());
    }

    internal static WiringClaims? Carry(WiringClaims? previous, ApplicationManifest? app, long revision) =>
        app == null ? null : Carry(previous,app.Capabilities,
            (app.Provides ?? []).Select(p => (p.Interface,Interfaces.Digest(p))).ToArray(),
            (app.Consumes ?? []).Select(c => (c.Interface,c.Many,c.Scope)).ToArray(),revision);

    /// <summary>R-33 (live). Both sides have declared it without a break since the user agreed.</summary>
    public static bool Live(WiringNode user, WiringNode provider, WiringConsent c) =>
        user.Use(c.Interface) is { } use && use.Since <= c.UserAt &&
        provider.Offer(c.Interface) is { } offer && offer.Digest == c.Digest && offer.Since <= c.ProviderAt;

    /// <summary>R-32 (widened). Either side changed key or wants more capabilities, or the user needs more operations.</summary>
    public static bool Widened(WiringNode user, WiringNode provider, WiringConsent c) =>
        user.Key != c.UserKey || provider.Key != c.ProviderKey ||
        !Within(user.Capabilities,c.UserCapabilities) || !Within(provider.Capabilities,c.ProviderCapabilities) ||
        user.Use(c.Interface) is { } use && !Within(use.Scope,c.Scope);

    /// <summary>R-31 (status). Computed for each call from the consent and the two records. Never stored.</summary>
    public static WiringStatus Status(WiringNode user, WiringNode provider, WiringConsent c) =>
        !Live(user,provider,c) ? WiringStatus.Void :
        Widened(user,provider,c) ? WiringStatus.Reconfirm :
        user.Up && provider.Up ? WiringStatus.Usable : WiringStatus.Stopped;

    public static WiringStatus Status(IReadOnlyList<WiringNode> world, WiringConsent c) =>
        Status(Find(world,c.User),Find(world,c.Provider),c);

    /// <summary>R-30 (mint). A consent exactly as both sides declare it now. Null when one side does not
    /// declare the interface. An application's own interface needs no wiring.</summary>
    public static WiringConsent? Mint(WiringNode user, WiringNode provider, string name, long serial) =>
        user.Id != provider.Id && user.Use(name) is { } use && provider.Offer(name) is { } offer ?
            new WiringConsent(user.Id,provider.Id,name,offer.Digest,use.Scope,user.Key,provider.Key,
                user.Capabilities,provider.Capabilities,user.Revision,provider.Revision,serial) : null;

    // Mapping: replaced. One provider only: every consent of this user on this interface. Several: the same provider's.
    private static bool Replaced(bool many, WiringLink l, WiringConsent c) =>
        c.User == l.User && c.Interface == l.Interface && (!many || c.Provider == l.Provider);

    private static WiringLink[] Settle(WiringLedger ledger, WiringLink link) =>
        ledger.Settled.Contains(link) ? ledger.Settled : [..ledger.Settled,link];

    /// <summary>R-30 (grant). The new consent replaces the old one.</summary>
    public static WiringLedger Grant(WiringLedger ledger, WiringConsent consent, bool many) =>
        new(Math.Max(ledger.Next,checked(consent.Serial + 1)),
            [..ledger.Consents.Where(c => !Replaced(many,consent.Link,c)),consent],Settle(ledger,consent.Link));

    public static WiringLedger? Confirm(IReadOnlyList<WiringNode> world, WiringLedger ledger, WiringLink link, bool given = false) =>
        Mint(Find(world,link.User),Find(world,link.Provider),link.Interface,ledger.Next) is { } consent ?
            Grant(ledger,consent with { Given=given },Find(world,link.User).Use(link.Interface)!.Many) : null;

    /// <summary>R-30 (revoked). Counts as decided, so a default wiring does not come back (R-35).</summary>
    public static WiringLedger Revoke(WiringLedger ledger, WiringLink link) =>
        new(ledger.Next,ledger.Consents.Where(c => !Replaced(true,link,c)).ToArray(),Settle(ledger,link));

    /// <summary>R-34 (current). The provider in place: the wired one, or the user itself when it carries its own.</summary>
    public static (string Provider, string Digest)? Current(IReadOnlyList<WiringNode> world, WiringLedger ledger, string user, string name)
    {
        var consent = ledger.Consents.FirstOrDefault(c => c.User == user && c.Interface == name &&
            Live(Find(world,c.User),Find(world,c.Provider),c));
        if (consent != null) return (consent.Provider,consent.Digest);
        return Find(world,user).Offer(name) is { } own ? (user,own.Digest) : null;
    }

    /// <summary>R-34, D-71 second point (laidOff). The provider in place is disabled or in repair and the user
    /// carries this interface itself: it uses its own meanwhile. A closed page or a pending operation is no such case.</summary>
    public static bool OwnMeanwhile(WiringNode user, WiringNode provider, string name) =>
        provider.State is "disabled" or "repair" && user.Offer(name) != null && user.Use(name) is not { Many: true };

    /// <summary>R-34 (answering). Whose page a call goes to: the provider in place or the user itself, never a third.</summary>
    public static string? Answering(IReadOnlyList<WiringNode> world, WiringLedger ledger, string user, string name) =>
        Current(world,ledger,user,name) is not { } now ? null :
            OwnMeanwhile(Find(world,user),Find(world,now.Provider),name) ? user : now.Provider;

    /// <summary>R-34, D-93 (installs). An application still at generation 0 was never installed: its first trial
    /// failed. Trying again is recorded as a restore and counts as an install.</summary>
    public static bool Installs(string action, long generation) =>
        action is "install" or "reinstall" || action == "restore" && generation == 0;

    /// <summary>R-34 (taken). The takeover list. Only an install takes over.</summary>
    public static WiringMark[] Taken(IReadOnlyList<WiringNode> world, WiringLedger ledger, string id,
        IReadOnlyList<(string Interface, string Digest)> offers, IReadOnlyCollection<string> supersedes, string action) =>
        !Installs(action,Find(world,id).Generation) || supersedes.Count == 0 ? [] : world.Where(u => u.Id != id).SelectMany(u => offers
            .Where(o => supersedes.Contains(o.Interface) && u.Use(o.Interface) is { Many: false } &&
                Current(world,ledger,u.Id,o.Interface) is { } now && now.Provider != id && now.Digest == o.Digest)
            .Select(o => new WiringMark(u.Id,o.Interface))).ToArray();

    /// <summary>R-35 (fresh). Never decided. With one provider only, any decision on the interface counts.</summary>
    public static bool Fresh(IReadOnlyList<WiringNode> world, WiringLedger ledger, WiringLink link) =>
        !ledger.Settled.Any(t => t.User == link.User && t.Interface == link.Interface &&
            (Find(world,link.User).Use(link.Interface) is not { Many: true } || t.Provider == link.Provider));

    /// <summary>R-35 (boot). The bundled plan gives each wiring once, when both sides declare it.</summary>
    public static WiringLedger Boot(IReadOnlyList<WiringNode> world, WiringLedger ledger, IEnumerable<WiringLink> plan) =>
        plan.Aggregate(ledger,(l,link) => Fresh(world,l,link) ? Confirm(world,l,link,given:true) ?? l : l);

    /// <summary>R-36 (begin). Accepted only while usable.</summary>
    public static WiringCall? Begin(WiringNode user, WiringNode provider, WiringLedger ledger, WiringConsent c) =>
        ledger.Consents.Any(x => x.Serial == c.Serial) && Status(user,provider,c) == WiringStatus.Usable ?
            new WiringCall(c,user.Generation,provider.Generation) : null;

    /// <summary>R-36 (delivers). Checked again when the result comes back: the same consent, usable now, and
    /// both sides still the generation that was accepted.</summary>
    public static bool Delivers(WiringNode user, WiringNode provider, WiringLedger ledger, WiringCall call) =>
        ledger.Consents.Any(c => c.Serial == call.Consent.Serial) &&
        Status(user,provider,call.Consent) == WiringStatus.Usable &&
        user.Generation == call.UserGeneration && provider.Generation == call.ProviderGeneration;

    /// <summary>R-6, R-31..R-33. Why this wiring cannot be used now. Empty when it can.</summary>
    public static WiringReason[] Explain(WiringNode user, WiringNode provider, WiringConsent c)
    {
        var reasons = new List<WiringReason>();
        void Add(string side, string reason, IEnumerable<string>? items = null) => reasons.Add(new(side,reason,items?.ToArray() ?? []));
        switch (Status(user,provider,c))
        {
            case WiringStatus.Void:
                if (user.LastRemoval > c.UserAt || user.State is "fresh" or "removed") Add("user","uninstalled");
                else if (user.Use(c.Interface) is not { } use) Add("user","undeclared");
                else if (use.Since > c.UserAt) Add("user",use.Many ? "undeclared" : "narrowed");
                if (provider.LastRemoval > c.ProviderAt || provider.State is "fresh" or "removed") Add("provider","uninstalled");
                else if (provider.Offer(c.Interface) is not { } offer) Add("provider","withdrawn");
                else if (offer.Digest != c.Digest) Add("provider","changed");
                else if (offer.Since > c.ProviderAt) Add("provider","withdrawn");
                break;
            case WiringStatus.Reconfirm:
                if (user.Key != c.UserKey) Add("user","key");
                if (provider.Key != c.ProviderKey) Add("provider","key");
                if (user.Capabilities.Except(c.UserCapabilities).ToArray() is { Length: > 0 } more) Add("user","capabilities",more);
                if (provider.Capabilities.Except(c.ProviderCapabilities).ToArray() is { Length: > 0 } wider) Add("provider","capabilities",wider);
                if (user.Use(c.Interface)!.Scope.Except(c.Scope).ToArray() is { Length: > 0 } scope) Add("user","scope",scope);
                break;
            case WiringStatus.Stopped:
                foreach (var (side,node) in new[] { ("provider",provider),("user",user) })
                    if (!node.Up) Add(side,node.Pending ? "pending" : node.State == "disabled" ? "disabled" :
                        node.State == "repair" ? "repair" : node.Held ? "held" : "closed");
                break;
        }
        return reasons.ToArray();
    }
}
