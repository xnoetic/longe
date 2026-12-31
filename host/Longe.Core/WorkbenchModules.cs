namespace Longe.Core;

// M5 #135, D-71, R-90..R-93. Pure decision rules for the three replaceable workbench modules.
// Mirrors formal/Formal/WorkbenchModules.lean 1:1 and is exhaustively replayed by WorkbenchModulesFormalVectorTests.

public enum WorkbenchModuleKind
{
    Models,
    Usage,
    Terminal
}

public enum ModuleRunState
{
    Active,
    Disabled,
    Repair,
    Removed
}

public sealed record ModuleSlotState(
    int? Consent,
    ModuleRunState ProviderState,
    bool InFlightVoided,
    bool ReselectRequired,
    bool SecretsExposed = false)
{
    public static readonly ModuleSlotState Initial = new(null, ModuleRunState.Active, false, false, false);
}

public abstract record ModuleAction
{
    public sealed record Install(int Incoming, bool Supersedes, int? Seen) : ModuleAction;
    public sealed record ManualSwitch(int? Target) : ModuleAction;
    public sealed record ProviderStatus(ModuleRunState State) : ModuleAction;
    public sealed record ReselectModel : ModuleAction;
}

public static class WorkbenchModuleRules
{
    public const int BuiltinProvider = 0;

    public const string ModelsInterface = Admission.WorkbenchModelsInterface;
    public const string UsageInterface = Admission.WorkbenchUsageInterface;
    public const string TerminalInterface = Admission.WorkbenchTerminalInterface;

    public static readonly IReadOnlyList<string> AllInterfaces =
        [ModelsInterface, UsageInterface, TerminalInterface];

    public static bool IsWorkbenchModule(string interfaceName) =>
        interfaceName is ModelsInterface or UsageInterface or TerminalInterface;

    public static bool IsTerminalInterface(string interfaceName) =>
        interfaceName == TerminalInterface;

    public static WorkbenchModuleKind? ParseKind(string value) => value switch
    {
        "models" => WorkbenchModuleKind.Models,
        "usage" => WorkbenchModuleKind.Usage,
        "terminal" => WorkbenchModuleKind.Terminal,
        _ => null
    };

    public static string KindOf(string interfaceName) => interfaceName switch
    {
        ModelsInterface => "models",
        UsageInterface => "usage",
        TerminalInterface => "terminal",
        _ => throw new ArgumentOutOfRangeException(nameof(interfaceName), interfaceName, null)
    };

    public static string LabelOf(string interfaceName) => interfaceName switch
    {
        ModelsInterface => "模型配置",
        UsageInterface => "用量与额度",
        TerminalInterface => "终端",
        _ => interfaceName
    };

    // R-90, R-91. Only models and usage are replaceable; terminal is closed until R-23 is revised (open question 31).
    public static bool IsReplaceable(WorkbenchModuleKind kind) => kind is WorkbenchModuleKind.Models or WorkbenchModuleKind.Usage;

    public static bool IsReplaceable(string interfaceName) =>
        interfaceName is ModelsInterface or UsageInterface;

    // R-91. Always refuses terminal takeover before confirmation regardless of developer mode or signer.
    public static string AdmitTakeover(WorkbenchModuleKind kind, bool supersedes, bool devMode, bool bundled) =>
        supersedes && !IsReplaceable(kind) ? "TERMINAL_TAKEOVER_FORBIDDEN" : "OK";

    // R-90. Current answering provider: built-in when there is no consent or the taker is disabled/repair/removed.
    public static int EffectiveOwner(ModuleSlotState state) =>
        state.Consent is { } provider && state.ProviderState == ModuleRunState.Active
            ? provider
            : BuiltinProvider;

    // R-90. The takeover target shown in the install preview; null for terminal or unmarked packages.
    public static int? TakeoverTarget(WorkbenchModuleKind kind, ModuleSlotState state, int incoming, bool supersedes)
    {
        if (!supersedes || !IsReplaceable(kind) || incoming == BuiltinProvider) return null;
        var current = EffectiveOwner(state);
        return current == incoming ? null : current;
    }

    // R-92. Changing the effective owner of models voids in-flight calls and requires model reselection.
    private static ModuleSlotState Settle(WorkbenchModuleKind kind, ModuleSlotState before, ModuleSlotState after)
    {
        var changed = EffectiveOwner(before) != EffectiveOwner(after);
        var isModels = kind == WorkbenchModuleKind.Models;
        return after with
        {
            InFlightVoided = isModels && changed,
            ReselectRequired = isModels && (before.ReselectRequired || changed),
            SecretsExposed = false
        };
    }

    // R-90..R-92. Pure step matching Formal.WorkbenchModules.step.
    public static (string Out, ModuleSlotState Next) Step(WorkbenchModuleKind kind, ModuleSlotState state, ModuleAction action)
    {
        switch (action)
        {
            case ModuleAction.Install install:
                if (install.Supersedes && !IsReplaceable(kind))
                    return ("TERMINAL_TAKEOVER_FORBIDDEN", state);
                if (!install.Supersedes)
                    return ("OK", state with { InFlightVoided = false });
                var target = TakeoverTarget(kind, state, install.Incoming, true);
                if (install.Seen != target)
                    return ("TAKEOVER_CHANGED", state);
                if (target == null)
                    return ("OK", state with { InFlightVoided = false });
                return ("OK", Settle(kind, state, state with { Consent = install.Incoming, ProviderState = ModuleRunState.Active }));

            case ModuleAction.ManualSwitch manual:
                if (manual.Target is not { } chosen)
                    return ("OK", Settle(kind, state, state with { Consent = null, ProviderState = ModuleRunState.Active }));
                if (!IsReplaceable(kind))
                    return ("TERMINAL_TAKEOVER_FORBIDDEN", state);
                if (chosen == BuiltinProvider)
                    return ("OK", Settle(kind, state, state with { Consent = null, ProviderState = ModuleRunState.Active }));
                return ("OK", Settle(kind, state, state with { Consent = chosen, ProviderState = ModuleRunState.Active }));

            case ModuleAction.ProviderStatus status:
                if (state.Consent is not { } provider)
                    return ("OK", state with { InFlightVoided = false });
                var updated = status.State == ModuleRunState.Removed
                    ? state with { Consent = null, ProviderState = ModuleRunState.Removed }
                    : state with { Consent = provider, ProviderState = status.State };
                return ("OK", Settle(kind, state, updated));

            case ModuleAction.ReselectModel:
                return ("OK", state with { ReselectRequired = false, InFlightVoided = false });

            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    // R-93, D-71 point 8. Embedded module view liveness requires all three conditions simultaneously.
    public static bool IsModuleViewAlive(bool providerActive, bool providerGenMatch,
        bool hostActive, bool hostGenMatch, bool consentUsable) =>
        providerActive && providerGenMatch && hostActive && hostGenMatch && consentUsable;

    // R-93, D-71 point 8. Per-app quota and global cap for live views.
    public static bool CanOpenView(int appLive, int totalLive,
        int maxPerApp = ViewRegistry.MaxLiveViewsPerApp, int maxGlobal = ViewRegistry.MaxLiveViews) =>
        appLive < maxPerApp && totalLive < maxGlobal;
}
