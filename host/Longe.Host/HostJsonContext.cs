using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Longe.Core;
using Longe.Terminal;

namespace Longe.Host;

internal sealed record EndpointRecord(int Port, string Instance);
internal sealed record ErrorPayload(string Code);
internal sealed record ErrorDetailPayload(string Code, JsonElement Detail);
internal sealed record HealthPayload(bool Ok, string Environment, string Instance, string? Version, string Revision, string? Proof);
internal sealed record WhoAmIPayload(string Subject, string Environment, string Instance, string Client);
internal sealed record TicketPayload(string Ticket);
internal sealed record SessionPayload(string Session);
internal sealed record OkPayload(bool Ok);
internal sealed record FolderPayload(string Folder);
internal sealed record RootPayload(string Root);
internal sealed record TextPayload(string Text);
internal sealed record CallDataPayload(string Text, long Revision);
internal sealed record ViewRegisteredPayload(ViewSummary View, string Ticket);
internal sealed record ShelfItemPayload(
    string Id, string PackageId, string Name, string Version, string[] Capabilities,
    string? Agent, bool? Ready, string? Destination);
internal sealed record TerminalListPayload(
    IReadOnlyList<ShellChoice> Shells, string? Shell, AssistView Assist, string Home);
internal sealed record TerminalShellUpdatedPayload(string? Shell, IReadOnlyList<ShellChoice> Shells);
internal sealed record TerminalActionPayload(string Action);
internal sealed record TerminalEnablePayload(string Action, string? Model, string? Destination);
internal sealed record TerminalFolderQueryPayload(string Session);
internal sealed record UsageErrorDetailPayload(string Code, string Message);
internal sealed record UsageErrorPayload(string Code, string Message, UsageErrorDetailPayload Error);
internal sealed record WiringMessage(
    string Op, string? Session = null, string? Page = null, string? Key = null,
    long Generation = 0, string? Token = null, long Id = 0, string? Interface = null,
    string? Operation = null, string? Input = null, string? Connection = null, string? Output = null);
internal sealed record WiringFrame(
    string Kind, string? Page = null, long? Id = null, string? Interface = null,
    string? Operation = null, string? Input = null, string? Output = null, string? Error = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    NumberHandling = JsonNumberHandling.Strict,
    RespectRequiredConstructorParameters = true)]
// Host-local DTOs
[JsonSerializable(typeof(LocalServer.Exchange))]
[JsonSerializable(typeof(EndpointRecord))]
[JsonSerializable(typeof(ErrorPayload))]
[JsonSerializable(typeof(ErrorDetailPayload))]
[JsonSerializable(typeof(HealthPayload))]
[JsonSerializable(typeof(WhoAmIPayload))]
[JsonSerializable(typeof(TicketPayload))]
[JsonSerializable(typeof(SessionPayload))]
[JsonSerializable(typeof(OkPayload))]
[JsonSerializable(typeof(FolderPayload))]
[JsonSerializable(typeof(RootPayload))]
[JsonSerializable(typeof(TextPayload))]
[JsonSerializable(typeof(CallDataPayload))]
[JsonSerializable(typeof(ViewRegisteredPayload))]
[JsonSerializable(typeof(ShelfItemPayload))]
[JsonSerializable(typeof(ShelfItemPayload[]))]
[JsonSerializable(typeof(DeskRoutes.Pick))]
[JsonSerializable(typeof(BuiltinServices.Distribution))]
[JsonSerializable(typeof(ShellPreferences))]
[JsonSerializable(typeof(ShellPreferencesPatch))]
[JsonSerializable(typeof(RailView))]
[JsonSerializable(typeof(StorageScanInput))]
[JsonSerializable(typeof(StorageCleanInput))]
[JsonSerializable(typeof(StorageLastCleanup))]
[JsonSerializable(typeof(StorageOverview))]
[JsonSerializable(typeof(StorageCategorySummary))]
[JsonSerializable(typeof(ArchivedAttachmentCandidate))]
[JsonSerializable(typeof(StorageScanResult))]
[JsonSerializable(typeof(StorageCleanResult))]
[JsonSerializable(typeof(StorageAuditResult))]
[JsonSerializable(typeof(TerminalPreferences))]
[JsonSerializable(typeof(TerminalProject))]
[JsonSerializable(typeof(OpenTerminal))]
[JsonSerializable(typeof(TerminalInput))]
[JsonSerializable(typeof(TerminalSize))]
[JsonSerializable(typeof(TerminalClaim))]
[JsonSerializable(typeof(TerminalRef))]
[JsonSerializable(typeof(TerminalSources))]
[JsonSerializable(typeof(TerminalShellChoice))]
[JsonSerializable(typeof(TerminalModel))]
[JsonSerializable(typeof(TerminalListPayload))]
[JsonSerializable(typeof(TerminalShellUpdatedPayload))]
[JsonSerializable(typeof(TerminalActionPayload))]
[JsonSerializable(typeof(TerminalEnablePayload))]
[JsonSerializable(typeof(TerminalFolderQueryPayload))]
[JsonSerializable(typeof(TerminalView))]
[JsonSerializable(typeof(AssistView))]
[JsonSerializable(typeof(TerminalFrame))]
[JsonSerializable(typeof(ShellChoice))]
[JsonSerializable(typeof(UsageErrorDetailPayload))]
[JsonSerializable(typeof(UsageErrorPayload))]
[JsonSerializable(typeof(WiringMessage))]
[JsonSerializable(typeof(WiringFrame))]
// Core DTOs flowing through Host HTTP endpoints
[JsonSerializable(typeof(CenterView))]
[JsonSerializable(typeof(StorageHealthSnapshot))]
[JsonSerializable(typeof(CatalogueEntry))]
[JsonSerializable(typeof(CatalogueEntry[]))]
[JsonSerializable(typeof(AppSummary))]
[JsonSerializable(typeof(AppLabel))]
[JsonSerializable(typeof(AppSource))]
[JsonSerializable(typeof(AppRewrite))]
[JsonSerializable(typeof(ApplicationManifest))]
[JsonSerializable(typeof(ServiceRequest))]
[JsonSerializable(typeof(SignedBundle))]
[JsonSerializable(typeof(Receipt))]
[JsonSerializable(typeof(Preview))]
[JsonSerializable(typeof(DeveloperModeView))]
[JsonSerializable(typeof(DeveloperSwitch))]
[JsonSerializable(typeof(PackRequest))]
[JsonSerializable(typeof(Packed))]
[JsonSerializable(typeof(Decision))]
[JsonSerializable(typeof(TrialPage))]
[JsonSerializable(typeof(VoidRequest))]
[JsonSerializable(typeof(OpenedApplication))]
[JsonSerializable(typeof(AppCall))]
[JsonSerializable(typeof(ViewsSnapshot))]
[JsonSerializable(typeof(ViewSummary))]
[JsonSerializable(typeof(ViewOpenRequest))]
[JsonSerializable(typeof(ViewCloseRequest))]
[JsonSerializable(typeof(WiringView))]
[JsonSerializable(typeof(WiringChange))]
[JsonSerializable(typeof(WiringConnection))]
[JsonSerializable(typeof(WiringConnection[]))]
[JsonSerializable(typeof(Draft))]
[JsonSerializable(typeof(Command))]
[JsonSerializable(typeof(IncompatibleContractDetail))]
[JsonSerializable(typeof(DeveloperModeRefusalDetail))]
[JsonSerializable(typeof(DataVersionChangedDetail))]
[JsonSerializable(typeof(TakeoverLine))]
[JsonSerializable(typeof(TakeoverLine[]))]
[JsonSerializable(typeof(DependencyIssue))]
[JsonSerializable(typeof(DependencyIssue[]))]
[JsonSerializable(typeof(AppRef))]
[JsonSerializable(typeof(AppRef[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class HostJsonContext : JsonSerializerContext
{
    private static HostJsonContext? strictInstance;
    private static HostJsonContext? compactInstance;
    private static HostJsonContext? webInstance;

    internal static HostJsonContext Strict => strictInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    });

    internal static HostJsonContext Compact => compactInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });

    internal static HostJsonContext Web => webInstance ??= new(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    internal static JsonTypeInfo ResolveStrict(Type type) =>
        Strict.GetTypeInfo(type)
        ?? CoreJsonContext.Strict.GetTypeInfo(type)
        ?? throw new NotSupportedException($"Type '{type.FullName}' is not registered in HostJsonContext or CoreJsonContext.");
}
