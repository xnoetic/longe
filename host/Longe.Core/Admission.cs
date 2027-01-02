namespace Longe.Core;

/// <summary>R-14. Three numeric segments, compared in order. Each segment has at most nine
/// ASCII digits and no leading zero. Mapping: Formal.Admission.Ver.</summary>
public readonly record struct Version3(int Major, int Minor, int Patch) : IComparable<Version3>
{
    public int CompareTo(Version3 other) =>
        Major != other.Major ? Major.CompareTo(other.Major) :
        Minor != other.Minor ? Minor.CompareTo(other.Minor) : Patch.CompareTo(other.Patch);

    public static bool operator <(Version3 a, Version3 b) => a.CompareTo(b) < 0;
    public static bool operator >(Version3 a, Version3 b) => a.CompareTo(b) > 0;
    public static bool operator <=(Version3 a, Version3 b) => a.CompareTo(b) <= 0;
    public static bool operator >=(Version3 a, Version3 b) => a.CompareTo(b) >= 0;

    public Version3 NextMajor => new(Major + 1, 0, 0);

    public override string ToString() => $"{Major}.{Minor}.{Patch}";

    // Mapping: parseNum. Non-empty, ASCII digits only, at most nine, no leading zero.
    private static int? Segment(string text) =>
        text.Length is > 0 and <= 9 && text.All(char.IsAsciiDigit) && !(text.Length > 1 && text[0] == '0') ?
            int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : null;

    // Mapping: parseVer.
    public static Version3? Parse(string? text)
    {
        if (text == null) return null;
        var parts = text.Split('.');
        if (parts.Length != 3) return null;
        return Segment(parts[0]) is { } a && Segment(parts[1]) is { } b && Segment(parts[2]) is { } c ?
            new Version3(a, b, c) : null;
    }
}

/// <summary>R-14, R-16. <c>&gt;=lower &lt;upper</c>, one space between. Mapping: Formal.Admission.Range.</summary>
public readonly record struct VersionRange(Version3 Lower, Version3 Upper)
{
    public bool Contains(Version3 version) => version >= Lower && version < Upper;

    public override string ToString() => $">={Lower} <{Upper}";

    // Mapping: parseRange. Only the two-bound form; caret, tilde and lower-only forms do not parse.
    private static VersionRange? Syntax(string? text)
    {
        if (text == null) return null;
        var parts = text.Split(' ');
        if (parts.Length != 2 || !parts[0].StartsWith(">=", StringComparison.Ordinal) ||
            !parts[1].StartsWith('<')) return null;
        return Version3.Parse(parts[0][2..]) is { } lower && Version3.Parse(parts[1][1..]) is { } upper ?
            new VersionRange(lower, upper) : null;
    }

    /// <summary>R-14 (contractRange). Bounded, and never crossing the next major version.</summary>
    public static VersionRange? ParseContract(string? text) =>
        Syntax(text) is { } r && r.Lower < r.Upper && !(r.Lower.NextMajor < r.Upper) ? r : null;

    /// <summary>R-16 (depRange). Bounded; may cross major versions.</summary>
    public static VersionRange? ParseDependency(string? text) =>
        Syntax(text) is { } r && r.Lower < r.Upper ? r : null;
}

/// <summary>One supported contract version and the data version it implies (R-14, R-15).</summary>
public sealed record Contract(Version3 Version, int Data);

/// <summary>R-12. The six declaration kinds Longe does not support, in their fixed reporting order.</summary>
public enum Declaration { Patches, Replaces, Assembly, Sensors, Blueprints, Themes }

/// <summary>Who signed the bytes: the bundled trust root, this profile's local development key, or neither.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(SignerJson))]
public enum Signer { Bundled, Local, Unknown }

/// <summary>The screen reads the signer as "bundled", "local" or "unknown".</summary>
public sealed class SignerJson() : System.Text.Json.Serialization.JsonStringEnumConverter<Signer>(
    System.Text.Json.JsonNamingPolicy.CamelCase, allowIntegerValues: false);

/// <summary>R-11. Only this Longe's facts: developer mode, registered experimental interfaces,
/// supported contract versions and developer-mode loopback allowlist. Never another application's state.</summary>
public sealed record HostFacts(bool Mode, IReadOnlyCollection<string> Registered, IReadOnlyList<Contract> Contracts)
{
    /// <summary>R-29. Interfaces named by Longe itself. None is registered yet.</summary>
    public IReadOnlyCollection<string> Interfaces { get; init; } = Admission.Interfaces;
    /// <summary>R-77. Exact loopback origins explicitly allowed in developer mode for local mock servers.</summary>
    public IReadOnlyCollection<string> LoopbackOrigins { get; init; } = [];
    /// <summary>R-22. Developer mode off, with this Longe's registries.</summary>
    public static HostFacts Closed => new(false, Admission.Registered, Admission.Registry);
    public static HostFacts Open => new(true, Admission.Registered, Admission.Registry);
}

/// <summary>What the bytes say, as established by the envelope, signature and strict JSON checks.</summary>
public sealed record PackageFacts(bool Envelope, Signer Signer, IReadOnlyList<Declaration> Declarations,
    bool Outdated, bool Fields, string Contract, IReadOnlyList<string> Capabilities, IReadOnlyList<string> Experimental)
{
    /// <summary>R-111. Declared packageId from the strict manifest (empty when manifest could not be parsed).</summary>
    public string PackageId { get; init; } = "";
    // R-29. The interface names in the three optional fields.
    public IReadOnlyList<string> Provides { get; init; } = [];
    public IReadOnlyList<string> Consumes { get; init; } = [];
    public IReadOnlyList<string> Supersedes { get; init; } = [];
    /// <summary>R-37. The manifest names a worker.</summary>
    public bool Worker { get; init; }
    /// <summary>R-77. The manifest declares network destinations.</summary>
    public IReadOnlyList<NetworkDestination> Network { get; init; } = [];
    /// <summary>R-82. The manifest declares normalized remote account slots.</summary>
    public IReadOnlyList<NormalizedAccountSlot> Accounts { get; init; } = [];
}

/// <summary>Accepted with its contract, or rejected with a code and its itemized detail.</summary>
public sealed record AdmissionVerdict(Contract? Accepted, string Code, IReadOnlyList<string> Detail)
{
    internal static AdmissionVerdict Accept(Contract contract) => new(contract, "OK", []);
    internal static AdmissionVerdict Reject(string code, IReadOnlyList<string>? detail = null) => new(null, code, detail ?? []);
}

/// <summary>R-11..R-15, R-22, R-24, R-29, R-37. The single admission decision shared by preview, commit, trial,
/// startup re-check, enable, the bundled catalogue and packing. Mapping: Formal.Admission.</summary>
public static class Admission
{
    /// <summary>R-14. 1.0.0 is the former api 1 / data 1, 2.0.0 the former api 2 / data 2.</summary>
    public static readonly IReadOnlyList<Contract> Registry = [new(new(1, 0, 0), 1), new(new(2, 0, 0), 2)];

    /// <summary>M4-25 is open: no experimental interface is registered yet.</summary>
    public static readonly IReadOnlyCollection<string> Registered = [];

    /// <summary>R-29, D-64 third point, D-105, D-71, M15 #333, #336 (M15-4 optional search + ranged readItem on @1), #338.
    /// Formal interfaces named by Longe itself.</summary>
    public const string ResourceReadInterface = "longe.resource.read@1";
    public const string WorkbenchModelsInterface = "longe.workbench.models@1";
    public const string WorkbenchUsageInterface = "longe.workbench.usage@1";
    public const string WorkbenchTerminalInterface = "longe.workbench.terminal@1";
    public const string NoteCaptureInterface = "longe.note.capture@1";
    public const string ResourceWriteInterface = "longe.resource.write@1";
    public const string CalendarReminderInterface = "longe.calendar.reminder@1";
    public static readonly IReadOnlyCollection<string> Interfaces = [ResourceReadInterface, NoteCaptureInterface, ResourceWriteInterface,
         CalendarReminderInterface, WorkbenchModelsInterface, WorkbenchUsageInterface, WorkbenchTerminalInterface];

    public static readonly IReadOnlyList<Declaration> Order =
        [Declaration.Patches, Declaration.Replaces, Declaration.Assembly, Declaration.Sensors,
         Declaration.Blueprints, Declaration.Themes];

    public static string Name(Declaration declaration) => declaration switch
    {
        Declaration.Patches => "patches",
        Declaration.Replaces => "replaces",
        Declaration.Assembly => "assembly",
        Declaration.Sensors => "sensorPresets",
        Declaration.Blueprints => "blueprintTemplates",
        Declaration.Themes => "themes",
        _ => throw new ArgumentOutOfRangeException(nameof(declaration))
    };

    /// <summary>R-12 (listed). Exactly the kinds present, in the fixed order, without repeats.</summary>
    public static IReadOnlyList<Declaration> Listed(IEnumerable<Declaration> present)
    {
        var set = present.ToHashSet();
        return Order.Where(set.Contains).ToArray();
    }

    /// <summary>R-14 (select). The supported contract version inside the range.</summary>
    public static Contract? Select(IReadOnlyList<Contract> contracts, VersionRange range) =>
        contracts.FirstOrDefault(c => range.Contains(c.Version));

    private static readonly string[] Services = ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"];

    /// <summary>R-14 (allowed). The closed capability set of each contract version, no repeats.</summary>
    public static bool Allowed(Version3 version, IReadOnlyList<string> capabilities)
    {
        if (capabilities.Distinct(StringComparer.Ordinal).Count() != capabilities.Count) return false;
        if (version == new Version3(1, 0, 0))
            return capabilities.Count <= 2 && capabilities.All(c => c is "data.read" or "data.write");
        if (version == new Version3(2, 0, 0))
            return capabilities.Count is > 0 and <= 5 && capabilities.Contains("sessions@1") &&
                capabilities.All(Services.Contains) &&
                (!capabilities.Contains("documents@1") || capabilities.Contains("materials@1") && capabilities.Contains("agent@1")) &&
                (!capabilities.Contains("models@1") || capabilities.Contains("agent@1"));
        return false;
    }

    /// <summary>R-22 (trusted). The local development key is trusted only while developer mode is on.</summary>
    public static bool Trusted(HostFacts host, Signer signer) => signer switch
    {
        Signer.Bundled => true,
        Signer.Local => host.Mode,
        _ => false
    };

    /// <summary>R-22 (experimentalOk). Experimental interfaces only with developer mode on, and only registered ones.</summary>
    public static bool ExperimentalAllowed(HostFacts host, IReadOnlyList<string> experimental) =>
        experimental.Count == 0 || host.Mode && experimental.All(host.Registered.Contains);

    /// <summary>R-37 (workerOk). Only an application signed by the bundled trust root may bring a worker,
    /// whether or not developer mode is on.</summary>
    public static bool WorkerAllowed(PackageFacts p) => !p.Worker || p.Signer == Signer.Bundled;

    private static bool LoopbackOriginAllowed(HostFacts host, Signer signer, string origin) =>
        !AppNetworkPolicy.IsLoopbackOrigin(origin) ||
        host.Mode && signer == Signer.Local && host.LoopbackOrigins.Contains(origin);

    /// <summary>R-77, R-82 (loopbackOk). Loopback destinations and loopback account issuers are allowed
    /// only for local-key packages when developer mode is on and each exact loopback origin is on this profile's allowlist.</summary>
    public static bool LoopbackAllowed(HostFacts host, PackageFacts p) =>
        p.Network.All(d => LoopbackOriginAllowed(host, p.Signer, d.Origin)) &&
        p.Accounts.All(a => LoopbackOriginAllowed(host, p.Signer, a.Issuer));

    private static string[] DisallowedLoopbackOrigins(HostFacts host, PackageFacts p) =>
        p.Network.Select(d => d.Origin)
            .Concat(p.Accounts.Select(a => a.Issuer))
            .Where(o => AppNetworkPolicy.IsLoopbackOrigin(o) && !LoopbackOriginAllowed(host, p.Signer, o))
            .Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>R-91, D-71 third point. Terminal replacement is closed until workbench R-23 is revised.</summary>
    public static bool TerminalTakeoverAllowed(PackageFacts p) => !p.Supersedes.Contains(WorkbenchTerminalInterface);

    /// <summary>R-111, D-144 Q2. Built-in account providers (https://github.com) are strictly bound to
    /// the official bundled package (ai.longe.github signed by the bundled trust root).</summary>
    public static bool BuiltInAccountProviderAllowed(PackageFacts p)
    {
        foreach (var slot in p.Accounts)
        {
            if (WellKnownAccountProviders.TryGet(slot.Issuer) is { } builtIn)
            {
                if (p.Signer != Signer.Bundled ||
                    !string.Equals(p.PackageId, builtIn.AllowedPackageId, StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }

    private static bool HasForbiddenGraphQlMutation(PackageFacts p) =>
        p.Network.Any(d => d.Queries is { Length: > 0 } queries &&
            queries.Any(q => GraphQlPolicy.ClassifyDocument(q?.Document) is
                GraphQlOpKind.Mutation or GraphQlOpKind.Subscription or GraphQlOpKind.MultiOp));

    private static bool Distinct(IReadOnlyList<string> names) =>
        names.Distinct(StringComparer.Ordinal).Count() == names.Count;

    /// <summary>R-29 (formed). Every interface name is well written, none twice in one field, and the
    /// application only supersedes what it provides.</summary>
    public static bool Formed(PackageFacts p) =>
        p.Provides.Concat(p.Consumes).Concat(p.Supersedes).All(Core.Interfaces.Named) &&
        Distinct(p.Provides) && Distinct(p.Consumes) && Distinct(p.Supersedes) &&
        p.Supersedes.All(p.Provides.Contains);

    /// <summary>R-29 (known). Names starting with <c>longe.</c> must be registered by this Longe.</summary>
    public static bool Known(IReadOnlyCollection<string> interfaces, PackageFacts p) =>
        p.Provides.Concat(p.Consumes).All(name => !Core.Interfaces.Reserved(name) || interfaces.Contains(name));

    // Mapping: formalCheck. Independent of developer mode and of the experimental registry.
    private static AdmissionVerdict FormalCheck(HostFacts host, PackageFacts p)
    {
        if (p.Declarations.Count > 0)
            return AdmissionVerdict.Reject("UNSUPPORTED_DECLARATION", Listed(p.Declarations).Select(Name).ToArray());
        if (p.Outdated) return AdmissionVerdict.Reject("OUTDATED_MANIFEST");
        if (HasForbiddenGraphQlMutation(p)) return AdmissionVerdict.Reject("GRAPHQL_MUTATION_FORBIDDEN");
        if (VersionRange.ParseContract(p.Contract) is not { } range || !p.Fields || !Formed(p) ||
            !AppNetworkPolicy.NetworkFormed(p.Network) || !AppAccountPolicy.AccountsFormed(p.Network, p.Accounts))
            return AdmissionVerdict.Reject("BAD_PACKAGE");
        if (Select(host.Contracts, range) is not { } contract) return AdmissionVerdict.Reject("INCOMPATIBLE");
        return Allowed(contract.Version, p.Capabilities) && Known(host.Interfaces, p) ? AdmissionVerdict.Accept(contract) :
            AdmissionVerdict.Reject("UNSUPPORTED_PERMISSION");
    }

    /// <summary>R-11 (inspect). Envelope, signature, the mode-independent middle, then experimental
    /// interfaces, then the worker, then built-in account provider binding, then loopback destinations. Answers the first check that fails.</summary>
    public static AdmissionVerdict Inspect(HostFacts host, PackageFacts p)
    {
        if (!p.Envelope) return AdmissionVerdict.Reject("BAD_PACKAGE");
        if (!Trusted(host, p.Signer)) return AdmissionVerdict.Reject("BAD_SIGNATURE");
        var middle = FormalCheck(host, p);
        if (middle.Accepted == null) return middle;
        if (!ExperimentalAllowed(host, p.Experimental)) return AdmissionVerdict.Reject("UNSUPPORTED_PERMISSION");
        if (!WorkerAllowed(p)) return AdmissionVerdict.Reject("WORKER_NOT_ALLOWED");
        if (!TerminalTakeoverAllowed(p)) return AdmissionVerdict.Reject("TERMINAL_TAKEOVER_FORBIDDEN", [WorkbenchTerminalInterface]);
        if (!BuiltInAccountProviderAllowed(p)) return AdmissionVerdict.Reject("ACCOUNT_PROVIDER_APP_FORBIDDEN");
        return LoopbackAllowed(host, p) ? middle :
            AdmissionVerdict.Reject("NETWORK_LOOPBACK_NOT_ALLOWED", DisallowedLoopbackOrigins(host, p));
    }

    /// <summary>R-15 (update). An upgrade or restore keeps the data version implied by the contract.</summary>
    public static AdmissionVerdict Update(HostFacts host, Contract current, PackageFacts p)
    {
        var verdict = Inspect(host, p);
        if (verdict.Accepted is not { } candidate) return verdict;
        return candidate.Data == current.Data ? verdict :
            AdmissionVerdict.Reject("DATA_VERSION_CHANGED", [current.Data.ToString(System.Globalization.CultureInfo.InvariantCulture),
                candidate.Data.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
    }

    /// <summary>R-78 (updateNetwork). Upgrade or same-version replace requiring explicit reconfirmation
    /// when declared network destinations widen.</summary>
    public static AdmissionVerdict UpdateNetwork(HostFacts host, Contract current,
        IReadOnlyList<NetworkDestination> currentNetwork, PackageFacts p, bool networkReconfirmed)
    {
        var verdict = Update(host, current, p);
        if (verdict.Accepted == null) return verdict;
        return AppNetworkPolicy.IsWidened(currentNetwork, p.Network) && !networkReconfirmed
            ? AdmissionVerdict.Reject("NETWORK_RECONFIRM")
            : verdict;
    }

    /// <summary>R-82, D-119 (updateAccounts). Upgrade or same-version replace requiring explicit reconfirmation
    /// when declared account slots widen or change <c>issuer</c>/<c>clientId</c>/<c>destination</c>/<c>audience</c>.</summary>
    public static AdmissionVerdict UpdateAccounts(HostFacts host, Contract current,
        IReadOnlyList<NetworkDestination> currentNetwork,
        IReadOnlyList<NormalizedAccountSlot> currentAccounts,
        PackageFacts p, bool networkReconfirmed, bool accountReconfirmed)
    {
        var verdict = UpdateNetwork(host, current, currentNetwork, p, networkReconfirmed);
        if (verdict.Accepted == null) return verdict;
        return AppAccountPolicy.IsAccountsWidened(currentAccounts, p.Accounts) && !accountReconfirmed
            ? AdmissionVerdict.Reject("ACCOUNT_RECONFIRM")
            : verdict;
    }

    /// <summary>R-15, D-74 second point (reinstall). After an uninstall the candidate keeps the data version of
    /// the content left behind. Unknown counts as different when content was saved; with nothing saved, nothing to keep.</summary>
    public static AdmissionVerdict Reinstall(HostFacts host, int? retained, bool saved, PackageFacts p)
    {
        var verdict = Inspect(host, p);
        if (verdict.Accepted is not { } candidate) return verdict;
        var text = candidate.Data.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return retained is { } kept ?
            (kept == candidate.Data ? verdict : AdmissionVerdict.Reject("DATA_VERSION_CHANGED",
                [kept.ToString(System.Globalization.CultureInfo.InvariantCulture), text])) :
            saved ? AdmissionVerdict.Reject("DATA_VERSION_CHANGED", ["unknown", text]) : verdict;
    }

    /// <summary>R-24 (pack). Only the owner in the trusted UI, only with developer mode on. The same
    /// decision as installing, with the local development key as signer. A failure signs nothing.</summary>
    public static (Contract? Signed, AdmissionVerdict? Rejected) Pack(HostFacts host, bool owner, PackageFacts folder)
    {
        if (!owner || !host.Mode) return (null, null);
        var verdict = Inspect(host, folder with { Envelope = true, Signer = Signer.Local });
        return verdict.Accepted is { } contract ? (contract, null) : (null, verdict);
    }
}
