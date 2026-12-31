using System.Text.Json;
using Formal.Vectors;
using Longe.Core;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Host R-95..R-97, Shiye R-23..R-24, Workbench R-66 (#340).
/// Replay Formal.ExternalPublish on the shipped Longe.Core.ExternalPublishPolicy.</summary>
public sealed class ExternalPublishFormalVectorTests
{
    private const string FileName = "external-publish-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    private static ExternalPublishChannel ParseChannel(string name) => name switch
    {
        "ordinary_request" => ExternalPublishChannel.OrdinaryRequest,
        "agent_tool" => ExternalPublishChannel.AgentTool,
        "typeset_consent" => ExternalPublishChannel.TypesetConsent,
        "trusted_publish_ui" => ExternalPublishChannel.TrustedPublishUi,
        _ => throw new InvalidDataException(name)
    };

    private static ExternalPublishAction ParseAction(string name) => name switch
    {
        "submit_and_publish" => ExternalPublishAction.SubmitAndPublish,
        "publish_only" => ExternalPublishAction.PublishOnly,
        "change_groups" => ExternalPublishAction.ChangeGroups,
        "withdraw" => ExternalPublishAction.Withdraw,
        _ => throw new InvalidDataException(name)
    };

    private static ExternalPublishTicketState ParseTicketState(string name) => name switch
    {
        "pending" => ExternalPublishTicketState.Pending,
        "confirmed" => ExternalPublishTicketState.Confirmed,
        "consumed" => ExternalPublishTicketState.Consumed,
        "invalidated" => ExternalPublishTicketState.Invalidated,
        "unknown_outcome" => ExternalPublishTicketState.UnknownOutcome,
        "settled" => ExternalPublishTicketState.Settled,
        _ => throw new InvalidDataException(name)
    };

    private static ExternalPublishDropStage ParseDropStage(string name) => name switch
    {
        "submit" => ExternalPublishDropStage.Submit,
        "publish" => ExternalPublishDropStage.Publish,
        _ => throw new InvalidDataException(name)
    };

    private static ExternalPublishRemoteFound ParseRemoteFound(string name) => name switch
    {
        "already_live" => ExternalPublishRemoteFound.AlreadyLive,
        "in_review" => ExternalPublishRemoteFound.InReview,
        "ready_unpublished" => ExternalPublishRemoteFound.ReadyUnpublished,
        "not_found" => ExternalPublishRemoteFound.NotFound,
        _ => throw new InvalidDataException(name)
    };

    private static ExternalPublishBinding ParseBinding(JsonElement el) =>
        new(el.GetProperty("appId").GetInt64(),
            el.GetProperty("manuscriptId").GetInt64(),
            el.GetProperty("destinationId").GetInt64(),
            el.GetProperty("accountId").GetInt64(),
            ParseAction(el.GetProperty("action").GetString()!),
            el.GetProperty("digest").GetInt64(),
            el.GetProperty("groups").EnumerateArray().Select(x => x.GetInt64()).ToArray(),
            el.GetProperty("noticeHash").GetInt64());

    private static ExternalPublishTicket? ParseTicket(JsonElement el) =>
        el.ValueKind == JsonValueKind.Null
            ? null
            : new ExternalPublishTicket(
                el.GetProperty("ticketId").GetInt64(),
                ParseBinding(el.GetProperty("binding")),
                el.GetProperty("noticeChecked").GetBoolean(),
                ParseTicketState(el.GetProperty("state").GetString()!),
                el.GetProperty("submitCount").GetInt32(),
                el.GetProperty("publishCount").GetInt32(),
                el.GetProperty("submitSucceeded").GetBoolean(),
                el.GetProperty("reconciled").GetBoolean());

    private static ExternalPublishEvent ParseEvent(JsonElement el) => el.GetProperty("event").GetString() switch
    {
        "openDialog" => new ExternalPublishEvent.OpenDialog(
            el.GetProperty("ticketId").GetInt64(),
            ParseBinding(el.GetProperty("binding"))),
        "draftEdited" => new ExternalPublishEvent.DraftEdited(el.GetProperty("newDigest").GetInt64()),
        "confirmDialog" => new ExternalPublishEvent.ConfirmDialog(
            el.GetProperty("noticeChecked").GetBoolean(),
            el.GetProperty("liveDigest").GetInt64()),
        "cancelDialog" => new ExternalPublishEvent.CancelDialog(),
        "executeStep1" => new ExternalPublishEvent.ExecuteStep1(
            ParseChannel(el.GetProperty("channel").GetString()!),
            el.GetProperty("preflightOk").GetBoolean(),
            el.GetProperty("appActive").GetBoolean(),
            el.GetProperty("accountReady").GetBoolean(),
            el.GetProperty("liveDigest").GetInt64(),
            ParseBinding(el.GetProperty("sendBinding"))),
        "step1Succeeded" => new ExternalPublishEvent.Step1Succeeded(),
        "executeStep2Publish" => new ExternalPublishEvent.ExecuteStep2Publish(
            ParseBinding(el.GetProperty("sendBinding"))),
        "step2Succeeded" => new ExternalPublishEvent.Step2Succeeded(),
        "networkDropped" => new ExternalPublishEvent.NetworkDropped(
            ParseDropStage(el.GetProperty("stage").GetString()!)),
        "autoRetryAttempt" => new ExternalPublishEvent.AutoRetryAttempt(),
        "queryRemote" => new ExternalPublishEvent.QueryRemote(
            ParseRemoteFound(el.GetProperty("found").GetString()!)),
        var other => throw new InvalidDataException("Unknown event: " + other)
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "admit":
                var verdict = ExternalPublishPolicy.AdmitConfirmedSend(
                    ParseChannel(v.GetString("channel")),
                    v.GetBoolean("requiresConfirm"),
                    v.GetBoolean("preflightOk"),
                    v.GetBoolean("appActive"),
                    v.GetBoolean("accountReady"),
                    ParseTicket(v.Get("ticket")),
                    v.Get("liveDigest").GetInt64(),
                    ParseBinding(v.Get("sendBinding")));
                Assert.Equal(v.GetString("expected"), verdict.WireName());
                break;

            case "sequence":
                var init = new ExternalPublishMachineState(null, v.Get("initialDigest").GetInt64());
                var events = v.Get("events").EnumerateArray().Select(ParseEvent).ToArray();
                var (fin, outcomes) = ExternalPublishPolicy.Run(init, events);
                var expected = v.Get("expected");
                var expectedOutcomes = expected.GetProperty("outcomes").EnumerateArray().Select(e => e.GetString()!).ToArray();
                Assert.Equal(expectedOutcomes, outcomes.Select(o => o.Wire).ToArray());
                var finalText = fin.Ticket == null
                    ? "none"
                    : $"{ExternalPublishPolicy.TicketStateWire(fin.Ticket.State)}:{fin.Ticket.SubmitCount}:{fin.Ticket.PublishCount}";
                Assert.Equal(expected.GetProperty("final").GetString(), finalText);
                break;

            case "freshness":
                Assert.Equal(
                    v.Get("expected").GetBoolean(),
                    ExternalPublishPolicy.PublishedMatchesCurrent(
                        v.Get("publishedDigest").GetInt64(),
                        v.Get("currentDigest").GetInt64()));
                break;

            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed()
    {
        var ops = FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray();
        Assert.Equal(new[] { "admit", "sequence", "freshness" }, ops);
    }
}
