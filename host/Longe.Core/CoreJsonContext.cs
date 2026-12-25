using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Core;

internal sealed record CanonicalOperation(string Name, string Effect, string[] Input, string[] Output);
internal sealed record ConnectionTag(string Kind, string User, string Interface, long Serial);
internal sealed record SealPayload(string Key, string Action, string Digest, long Revision, long Generation);
internal sealed record TrialStampPayload(string Key, Command Change, Draft Copy);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    NumberHandling = JsonNumberHandling.Strict,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(Draft))]
[JsonSerializable(typeof(Intent))]
[JsonSerializable(typeof(Registry))]
[JsonSerializable(typeof(SignedBundle))]
[JsonSerializable(typeof(PackageSource))]
[JsonSerializable(typeof(AppLabel))]
[JsonSerializable(typeof(AppSummary))]
[JsonSerializable(typeof(CenterView))]
[JsonSerializable(typeof(Preview))]
[JsonSerializable(typeof(Decision))]
[JsonSerializable(typeof(TrialResult))]
[JsonSerializable(typeof(VoidRequest))]
[JsonSerializable(typeof(TrialPage))]
[JsonSerializable(typeof(OpenedApplication))]
[JsonSerializable(typeof(AppCall))]
[JsonSerializable(typeof(ViewOpenRequest))]
[JsonSerializable(typeof(ViewCloseRequest))]
[JsonSerializable(typeof(ViewSummary))]
[JsonSerializable(typeof(ViewsSnapshot))]
[JsonSerializable(typeof(InterfaceOperation))]
[JsonSerializable(typeof(ProvidedInterface))]
[JsonSerializable(typeof(ConsumedInterface))]
[JsonSerializable(typeof(CanonicalOperation))]
[JsonSerializable(typeof(CanonicalOperation[]))]
[JsonSerializable(typeof(Dependency))]
[JsonSerializable(typeof(ApplicationManifest))]
[JsonSerializable(typeof(DependencyIssue))]
[JsonSerializable(typeof(DependencyStatus))]
[JsonSerializable(typeof(AppRef))]
[JsonSerializable(typeof(DeveloperModeRecord))]
[JsonSerializable(typeof(DeveloperModeView))]
[JsonSerializable(typeof(DeveloperSwitch))]
[JsonSerializable(typeof(PackRequest))]
[JsonSerializable(typeof(Packed))]
[JsonSerializable(typeof(AppSource))]
[JsonSerializable(typeof(AppRewrite))]
[JsonSerializable(typeof(ServiceRequest))]
[JsonSerializable(typeof(AppOwner))]
[JsonSerializable(typeof(ServiceBinding))]
[JsonSerializable(typeof(BundledPackage))]
[JsonSerializable(typeof(LaunchPlan))]
[JsonSerializable(typeof(RetainedHistory))]
[JsonSerializable(typeof(OfferClaim))]
[JsonSerializable(typeof(UseClaim))]
[JsonSerializable(typeof(WiringClaims))]
[JsonSerializable(typeof(WiringConsent))]
[JsonSerializable(typeof(WiringLink))]
[JsonSerializable(typeof(WiringMark))]
[JsonSerializable(typeof(WiringLedger))]
[JsonSerializable(typeof(WiringNode))]
[JsonSerializable(typeof(WiringCall))]
[JsonSerializable(typeof(WiringReason))]
[JsonSerializable(typeof(WiringParty))]
[JsonSerializable(typeof(WiringRow))]
[JsonSerializable(typeof(WiringView))]
[JsonSerializable(typeof(TakeoverLine))]
[JsonSerializable(typeof(LosingLine))]
[JsonSerializable(typeof(WiringChange))]
[JsonSerializable(typeof(WiringRequest))]
[JsonSerializable(typeof(WiringConnection))]
[JsonSerializable(typeof(WiringConnection[]))]
[JsonSerializable(typeof(StorageHealthSnapshot))]
[JsonSerializable(typeof(RuntimeView))]
[JsonSerializable(typeof(RunningApp))]
[JsonSerializable(typeof(Command))]
[JsonSerializable(typeof(Receipt))]
[JsonSerializable(typeof(Offer))]
[JsonSerializable(typeof(DataSummary))]
[JsonSerializable(typeof(HostState))]
[JsonSerializable(typeof(DraftEdit))]
[JsonSerializable(typeof(ConnectionTag))]
[JsonSerializable(typeof(SealPayload))]
[JsonSerializable(typeof(TrialStampPayload))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class CoreJsonContext : JsonSerializerContext
{
    private static CoreJsonContext? strictInstance;

    internal static CoreJsonContext Strict => strictInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
    });
}
