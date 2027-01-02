using System.Text.Json;
using Longe.Agent.Core.AgUi;

namespace Longe.Agent;

// M17 (#404) — Workbench R-69, S-103.
// AgentDesk surface wiring for registering and consuming approved external AG-UI 1.0 agents.
// Registration and per-turn confirmed sends are strictly restricted to trusted `/api/authority` calls;
// untrusted `/api/service` may only list registered endpoints and read-only display transcripts.

internal sealed record ExternalAgUiListInput(string? Session = null);

internal sealed record ExternalAgUiRegisterInput(
    string Action, // register | revoke
    string Id,
    string? Name = null,
    string? EndpointUrl = null,
    string? ProtocolVersion = AgUiProtocolConstants.SupportedProtocolVersion,
    bool Streaming = true,
    bool Interview = false,
    bool Cancel = false,
    bool Recovery = false,
    string? StopEndpointPath = null,
    bool TrustedLongeSource = false,
    string? BearerTokenHeader = null);

internal sealed record ExternalAgUiSendInput(
    string Session,
    string EndpointId,
    string RunId,
    string SelectedText,
    bool OwnerConfirmed,
    string ConfirmedEndpointId,
    string ConfirmedEndpointUrl,
    string ConfirmedTextSha256,
    bool IncludesExtraUnconfirmedMaterial = false,
    string? RemoteThreadId = null);

internal sealed record ExternalAgUiStopInput(string Session, string RunId);

internal sealed record ExternalAgUiListReply(
    ExternalAgUiEndpoint[] Endpoints,
    ExternalAgUiDisplayRecord[] Transcripts);

public sealed partial class AgentDesk
{
    private readonly ExternalAgUiConsumer externalAgUi = new(timeProvider: TimeProvider.System);

    private ExternalAgUiListReply ExternalAgUiList(ExternalAgUiListInput input)
    {
        var transcripts = string.IsNullOrWhiteSpace(input.Session)
            ? []
            : externalAgUi.ListTranscripts(log.Read(Wire.RequireId(input.Session)).Id).ToArray();
        // Mask any bearer token header on read responses.
        var endpoints = externalAgUi.ListEndpoints()
            .Select(e => e with { BearerTokenHeader = null })
            .ToArray();
        return new ExternalAgUiListReply(endpoints, transcripts);
    }

    private object ExternalAgUiRegister(ExternalAgUiRegisterInput input)
    {
        if (string.Equals(input.Action, "revoke", StringComparison.OrdinalIgnoreCase))
        {
            var revoked = externalAgUi.RevokeEndpoint(input.Id, fromTrustedSurface: true);
            return new ExternalAgUiListReply(
                externalAgUi.ListEndpoints().Select(e => e with { BearerTokenHeader = null }).ToArray(),
                []);
        }

        if (!string.Equals(input.Action, "register", StringComparison.OrdinalIgnoreCase))
            throw new DeskError("BAD_INPUT");

        // R-69/R-70. The UI cannot make a third party a trusted Longe renderer or attach credentials.
        if (input.TrustedLongeSource || input.BearerTokenHeader != null || input.Interview || input.Recovery || !input.Streaming)
            throw new DeskError("DENIED");
        var ep = new ExternalAgUiEndpoint(
            Id: input.Id,
            Name: input.Name ?? string.Empty,
            EndpointUrl: input.EndpointUrl ?? string.Empty,
            Capabilities: new ExternalAgUiCapabilityManifest(
                ProtocolVersion: input.ProtocolVersion ?? AgUiProtocolConstants.SupportedProtocolVersion,
                Streaming: input.Streaming,
                Interview: input.Interview,
                Cancel: input.Cancel,
                Recovery: input.Recovery,
                StopEndpointPath: input.StopEndpointPath),
            TrustedLongeSource: input.TrustedLongeSource,
            Enabled: true,
            Revoked: false,
            BearerTokenHeader: input.BearerTokenHeader);

        var saved = externalAgUi.RegisterEndpoint(ep, fromTrustedSurface: true);
        return saved with { BearerTokenHeader = null };
    }

    public async Task<object> ExternalAgUiHostAsync(string operation, JsonElement input, CancellationToken token)
    {
        if (operation is not ("externalAgUiSend" or "externalAgUiStop")) throw new DeskError("DENIED");
        AuthorizeOperation(operation, true);
        Task<object> pending;
        lock (sync)
        {
            if (closed) throw new DeskError("DENIED");
            token.ThrowIfCancellationRequested();
            pending = DispatchExternalAsync(operation, input, token);
            workers.Add(pending);
        }
        try { return await pending.ConfigureAwait(false); }
        finally { lock (sync) workers.Remove(pending); }
    }

    private async Task<object> DispatchExternalAsync(string operation, JsonElement input, CancellationToken token)
    {
        object result = operation == "externalAgUiSend"
            ? await ExternalAgUiSendAsync(input.Input<ExternalAgUiSendInput>(), token).ConfigureAwait(false)
            : await ExternalAgUiStopAsync(input.Input<ExternalAgUiStopInput>(), token).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(result, AgentJsonContext.GetStrictTypeInfo(result.GetType()));
    }

    private Task<ExternalAgUiDisplayRecord> ExternalAgUiSendAsync(ExternalAgUiSendInput input, CancellationToken token)
    {
        var sessionId = Wire.RequireId(input.Session);
        var session = log.Read(sessionId);
        if (session.Tutorial || session.ReadOnly || session.Archived || input.RemoteThreadId != null)
            throw new DeskError("DENIED");
        if (string.IsNullOrWhiteSpace(input.RunId) || input.RunId.Length > 128 || input.RunId.Contains(':') ||
            string.IsNullOrWhiteSpace(input.SelectedText) || input.SelectedText.Length > 32_768)
            throw new DeskError("BAD_INPUT");
        var req = new ExternalAgUiSendRequest(
            SessionId: sessionId,
            EndpointId: input.EndpointId,
            RunId: input.RunId,
            SelectedText: input.SelectedText,
            Confirmation: new ExternalAgUiHandoffConfirmation(
                FromTrustedSurface: true,
                OwnerConfirmed: input.OwnerConfirmed,
                ConfirmedEndpointId: input.ConfirmedEndpointId,
                ConfirmedEndpointUrl: input.ConfirmedEndpointUrl,
                ConfirmedTextSha256: input.ConfirmedTextSha256),
            IncludesExtraUnconfirmedMaterial: input.IncludesExtraUnconfirmedMaterial,
            RemoteThreadId: input.RemoteThreadId);
        return externalAgUi.SendAsync(req, token);
    }

    private Task<ExternalAgUiStopOutcome> ExternalAgUiStopAsync(ExternalAgUiStopInput input, CancellationToken token)
    {
        var sessionId = Wire.RequireId(input.Session);
        return externalAgUi.StopRunAsync(sessionId, input.RunId, fromTrustedSurface: true, token);
    }
}
