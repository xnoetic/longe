namespace Longe.Core;

// M15-12 / M15-13 (#340), Host R-95..R-97, Shiye R-23..R-24, Workbench R-66.
// Executable 1:1 C# mirror of `Formal.ExternalPublish` (Lean 4) used both by Host runtime enforcement
// and by deterministic Lean vector replay in `Formal.Replay.Tests`.

public enum ExternalPublishChannel
{
    OrdinaryRequest,
    AgentTool,
    TypesetConsent,
    TrustedPublishUi
}

public enum ExternalPublishAction
{
    SubmitAndPublish,
    PublishOnly,
    ChangeGroups,
    Withdraw
}

public enum ExternalPublishTicketState
{
    Pending,
    Confirmed,
    Consumed,
    Invalidated,
    UnknownOutcome,
    Settled
}

public enum ExternalPublishDropStage
{
    Submit,
    Publish
}

public enum ExternalPublishRemoteFound
{
    AlreadyLive,
    InReview,
    ReadyUnpublished,
    NotFound
}

public enum ExternalPublishVerdictKind
{
    AllowSend,
    DenyRequiresConfirmation,
    DenyAppInactive,
    DenyAccountNotReady,
    DenyPreflightFailed,
    DenyNoConfirmation,
    DenyNotConfirmed,
    DenyNoticeUnchecked,
    DenyConfirmationInvalidated,
    DenyConfirmationConsumed,
    DenyOutcomeUnknownMustQuery,
    DenyDraftChangedReconfirm,
    DenyBindingMismatch,
    DenyAlreadySubmitted
}

public sealed record ExternalPublishBinding(
    long AppId,
    long ManuscriptId,
    long DestinationId,
    long AccountId,
    ExternalPublishAction Action,
    long Digest,
    long[] Groups,
    long NoticeHash)
{
    public bool Matches(ExternalPublishBinding other) =>
        AppId == other.AppId &&
        ManuscriptId == other.ManuscriptId &&
        DestinationId == other.DestinationId &&
        AccountId == other.AccountId &&
        Action == other.Action &&
        Digest == other.Digest &&
        NoticeHash == other.NoticeHash &&
        Groups.SequenceEqual(other.Groups);
}

public sealed record ExternalPublishTicket(
    long TicketId,
    ExternalPublishBinding Binding,
    bool NoticeChecked,
    ExternalPublishTicketState State,
    int SubmitCount,
    int PublishCount,
    bool SubmitSucceeded,
    bool Reconciled);

public sealed record ExternalPublishVerdict(ExternalPublishVerdictKind Kind, ExternalPublishBinding? Allowed = null)
{
    public string WireName() => Kind switch
    {
        ExternalPublishVerdictKind.AllowSend => "allow_send",
        ExternalPublishVerdictKind.DenyRequiresConfirmation => "deny_requires_confirmation",
        ExternalPublishVerdictKind.DenyAppInactive => "deny_app_inactive",
        ExternalPublishVerdictKind.DenyAccountNotReady => "deny_account_not_ready",
        ExternalPublishVerdictKind.DenyPreflightFailed => "deny_preflight_failed",
        ExternalPublishVerdictKind.DenyNoConfirmation => "deny_no_confirmation",
        ExternalPublishVerdictKind.DenyNotConfirmed => "deny_not_confirmed",
        ExternalPublishVerdictKind.DenyNoticeUnchecked => "deny_notice_unchecked",
        ExternalPublishVerdictKind.DenyConfirmationInvalidated => "deny_confirmation_invalidated",
        ExternalPublishVerdictKind.DenyConfirmationConsumed => "deny_confirmation_consumed",
        ExternalPublishVerdictKind.DenyOutcomeUnknownMustQuery => "deny_outcome_unknown_must_query",
        ExternalPublishVerdictKind.DenyDraftChangedReconfirm => "deny_draft_changed_reconfirm",
        ExternalPublishVerdictKind.DenyBindingMismatch => "deny_binding_mismatch",
        ExternalPublishVerdictKind.DenyAlreadySubmitted => "deny_already_submitted",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind))
    };
}

public sealed record ExternalPublishMachineState(ExternalPublishTicket? Ticket, long CurrentDigest);

public abstract record ExternalPublishEvent
{
    public sealed record OpenDialog(long TicketId, ExternalPublishBinding Binding) : ExternalPublishEvent;
    public sealed record DraftEdited(long NewDigest) : ExternalPublishEvent;
    public sealed record ConfirmDialog(bool NoticeChecked, long LiveDigest) : ExternalPublishEvent;
    public sealed record CancelDialog : ExternalPublishEvent;
    public sealed record ExecuteStep1(
        ExternalPublishChannel Channel,
        bool PreflightOk,
        bool AppActive,
        bool AccountReady,
        long LiveDigest,
        ExternalPublishBinding SendBinding) : ExternalPublishEvent;
    public sealed record Step1Succeeded : ExternalPublishEvent;
    public sealed record ExecuteStep2Publish(ExternalPublishBinding SendBinding) : ExternalPublishEvent;
    public sealed record Step2Succeeded : ExternalPublishEvent;
    public sealed record NetworkDropped(ExternalPublishDropStage Stage) : ExternalPublishEvent;
    public sealed record AutoRetryAttempt : ExternalPublishEvent;
    public sealed record QueryRemote(ExternalPublishRemoteFound Found) : ExternalPublishEvent;
}

public sealed record ExternalPublishStepOutcome(string Wire);

/// <summary>Host R-95..R-97, Shiye R-23..R-24, Workbench R-66. Pure policy & state machine mirroring
/// <c>Formal.ExternalPublish</c>.</summary>
public static class ExternalPublishPolicy
{
    public static bool ActionChecksDraftDigest(ExternalPublishAction action) =>
        action is ExternalPublishAction.SubmitAndPublish or ExternalPublishAction.PublishOnly;

    /// <summary>Mapping: <c>Formal.ExternalPublish.admitConfirmedSend</c>.</summary>
    public static ExternalPublishVerdict AdmitConfirmedSend(
        ExternalPublishChannel channel,
        bool requiresConfirm,
        bool preflightOk,
        bool appActive,
        bool accountReady,
        ExternalPublishTicket? ticket,
        long liveDigest,
        ExternalPublishBinding sendBinding)
    {
        if (!requiresConfirm)
        {
            if (channel == ExternalPublishChannel.AgentTool)
                return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyRequiresConfirmation);
            return !appActive
                ? new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyAppInactive)
                : new ExternalPublishVerdict(ExternalPublishVerdictKind.AllowSend, sendBinding);
        }

        if (channel != ExternalPublishChannel.TrustedPublishUi)
            return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyRequiresConfirmation);
        if (!appActive)
            return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyAppInactive);
        if (!accountReady)
            return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyAccountNotReady);
        if (ActionChecksDraftDigest(sendBinding.Action) && !preflightOk)
            return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyPreflightFailed);
        if (ticket == null)
            return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyNoConfirmation);

        switch (ticket.State)
        {
            case ExternalPublishTicketState.UnknownOutcome:
                return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyOutcomeUnknownMustQuery);
            case ExternalPublishTicketState.Invalidated:
                return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyConfirmationInvalidated);
            case ExternalPublishTicketState.Consumed:
            case ExternalPublishTicketState.Settled:
                return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyConfirmationConsumed);
            case ExternalPublishTicketState.Pending:
                return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyNotConfirmed);
            case ExternalPublishTicketState.Confirmed:
                if (!ticket.NoticeChecked)
                    return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyNoticeUnchecked);
                if (ActionChecksDraftDigest(ticket.Binding.Action) && ticket.Binding.Digest != liveDigest)
                    return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyDraftChangedReconfirm);
                if (!ticket.Binding.Matches(sendBinding))
                    return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyBindingMismatch);
                if (ticket.Binding.Action == ExternalPublishAction.PublishOnly && ticket.PublishCount >= 1)
                    return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyAlreadySubmitted);
                if (ticket.Binding.Action != ExternalPublishAction.PublishOnly && ticket.SubmitCount >= 1)
                    return new ExternalPublishVerdict(ExternalPublishVerdictKind.DenyAlreadySubmitted);
                return new ExternalPublishVerdict(ExternalPublishVerdictKind.AllowSend, sendBinding);
            default:
                throw new ArgumentOutOfRangeException(nameof(ticket));
        }
    }

    private static string ActionShort(ExternalPublishAction action) => action switch
    {
        ExternalPublishAction.SubmitAndPublish => "sub",
        ExternalPublishAction.PublishOnly => "pub",
        ExternalPublishAction.ChangeGroups => "grp",
        ExternalPublishAction.Withdraw => "wdr",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private static string DropStageWire(ExternalPublishDropStage stage) => stage switch
    {
        ExternalPublishDropStage.Submit => "submit",
        ExternalPublishDropStage.Publish => "publish",
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    private static string RemoteFoundWire(ExternalPublishRemoteFound found) => found switch
    {
        ExternalPublishRemoteFound.AlreadyLive => "already_live",
        ExternalPublishRemoteFound.InReview => "in_review",
        ExternalPublishRemoteFound.ReadyUnpublished => "ready_unpublished",
        ExternalPublishRemoteFound.NotFound => "not_found",
        _ => throw new ArgumentOutOfRangeException(nameof(found))
    };

    public static string TicketStateWire(ExternalPublishTicketState state) => state switch
    {
        ExternalPublishTicketState.Pending => "pending",
        ExternalPublishTicketState.Confirmed => "confirmed",
        ExternalPublishTicketState.Consumed => "consumed",
        ExternalPublishTicketState.Invalidated => "invalidated",
        ExternalPublishTicketState.UnknownOutcome => "unknown_outcome",
        ExternalPublishTicketState.Settled => "settled",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    /// <summary>Mapping: <c>Formal.ExternalPublish.step</c>.</summary>
    public static (ExternalPublishMachineState State, ExternalPublishStepOutcome Outcome) Step(
        ExternalPublishMachineState s,
        ExternalPublishEvent ev)
    {
        switch (ev)
        {
            case ExternalPublishEvent.OpenDialog open:
                if (s.Ticket is { State: ExternalPublishTicketState.UnknownOutcome })
                    return (s, new ExternalPublishStepOutcome("rejected:deny_outcome_unknown_must_query"));
                var fresh = new ExternalPublishTicket(
                    open.TicketId, open.Binding, NoticeChecked: false,
                    ExternalPublishTicketState.Pending, 0, 0, false, false);
                return (s with { Ticket = fresh }, new ExternalPublishStepOutcome($"opened:{open.TicketId}"));

            case ExternalPublishEvent.DraftEdited edit:
            {
                var s1 = s with { CurrentDigest = edit.NewDigest };
                if (s.Ticket is { State: ExternalPublishTicketState.Pending } t &&
                    ActionChecksDraftDigest(t.Binding.Action) &&
                    edit.NewDigest != t.Binding.Digest)
                {
                    return (s1 with { Ticket = t with { State = ExternalPublishTicketState.Invalidated } },
                        new ExternalPublishStepOutcome("invalidated"));
                }
                return (s1, new ExternalPublishStepOutcome("ignored"));
            }

            case ExternalPublishEvent.ConfirmDialog confirm:
                if (s.Ticket == null)
                    return (s, new ExternalPublishStepOutcome("rejected:deny_no_confirmation"));
                switch (s.Ticket.State)
                {
                    case ExternalPublishTicketState.UnknownOutcome:
                        return (s, new ExternalPublishStepOutcome("rejected:deny_outcome_unknown_must_query"));
                    case ExternalPublishTicketState.Invalidated:
                        return (s, new ExternalPublishStepOutcome("rejected:deny_confirmation_invalidated"));
                    case ExternalPublishTicketState.Consumed:
                    case ExternalPublishTicketState.Settled:
                    case ExternalPublishTicketState.Confirmed:
                        return (s, new ExternalPublishStepOutcome("rejected:deny_confirmation_consumed"));
                    case ExternalPublishTicketState.Pending:
                        if (!confirm.NoticeChecked)
                            return (s, new ExternalPublishStepOutcome("rejected:deny_notice_unchecked"));
                        if (ActionChecksDraftDigest(s.Ticket.Binding.Action) &&
                            (confirm.LiveDigest != s.Ticket.Binding.Digest || s.CurrentDigest != s.Ticket.Binding.Digest))
                        {
                            return (s with { Ticket = s.Ticket with { State = ExternalPublishTicketState.Invalidated } },
                                new ExternalPublishStepOutcome("rejected:deny_draft_changed_reconfirm"));
                        }
                        return (s with { Ticket = s.Ticket with { NoticeChecked = true, State = ExternalPublishTicketState.Confirmed } },
                            new ExternalPublishStepOutcome("confirmed"));
                    default:
                        throw new ArgumentOutOfRangeException(nameof(s));
                }

            case ExternalPublishEvent.CancelDialog:
                if (s.Ticket is { State: ExternalPublishTicketState.Pending or ExternalPublishTicketState.Confirmed } tCancel)
                    return (s with { Ticket = tCancel with { State = ExternalPublishTicketState.Invalidated } },
                        new ExternalPublishStepOutcome("invalidated"));
                return (s, new ExternalPublishStepOutcome("ignored"));

            case ExternalPublishEvent.ExecuteStep1 ex1:
            {
                var verdict = AdmitConfirmedSend(
                    ex1.Channel, requiresConfirm: true, ex1.PreflightOk, ex1.AppActive, ex1.AccountReady,
                    s.Ticket, ex1.LiveDigest, ex1.SendBinding);
                if (verdict.Kind == ExternalPublishVerdictKind.AllowSend && verdict.Allowed is { } b && s.Ticket is { } t)
                {
                    var nextT = t.Binding.Action == ExternalPublishAction.PublishOnly
                        ? t with { State = ExternalPublishTicketState.Consumed, PublishCount = t.PublishCount + 1 }
                        : t with { State = ExternalPublishTicketState.Consumed, SubmitCount = t.SubmitCount + 1 };
                    return (s with { Ticket = nextT },
                        new ExternalPublishStepOutcome($"sent1:{ActionShort(b.Action)}:{b.Digest}:{b.Groups.Length}"));
                }
                if (s.Ticket is { State: ExternalPublishTicketState.Pending or ExternalPublishTicketState.Confirmed } tFail &&
                    verdict.Kind == ExternalPublishVerdictKind.DenyDraftChangedReconfirm)
                {
                    return (s with { Ticket = tFail with { State = ExternalPublishTicketState.Invalidated } },
                        new ExternalPublishStepOutcome("rejected:" + verdict.WireName()));
                }
                return (s, new ExternalPublishStepOutcome("rejected:" + verdict.WireName()));
            }

            case ExternalPublishEvent.Step1Succeeded:
                if (s.Ticket is { State: ExternalPublishTicketState.Consumed } t1)
                {
                    if (!t1.SubmitSucceeded && t1.Binding.Action == ExternalPublishAction.SubmitAndPublish)
                        return (s with { Ticket = t1 with { SubmitSucceeded = true } },
                            new ExternalPublishStepOutcome("step1_done"));
                    if (t1.Binding.Action != ExternalPublishAction.SubmitAndPublish)
                        return (s with { Ticket = t1 with { State = ExternalPublishTicketState.Settled } },
                            new ExternalPublishStepOutcome("completed"));
                }
                return (s, new ExternalPublishStepOutcome("ignored"));

            case ExternalPublishEvent.ExecuteStep2Publish ex2:
                if (s.Ticket == null)
                    return (s, new ExternalPublishStepOutcome("rejected:deny_no_confirmation"));
                if (s.Ticket.State == ExternalPublishTicketState.UnknownOutcome)
                    return (s, new ExternalPublishStepOutcome("rejected:deny_outcome_unknown_must_query"));
                if (s.Ticket.State != ExternalPublishTicketState.Consumed ||
                    !s.Ticket.SubmitSucceeded ||
                    s.Ticket.Binding.Action != ExternalPublishAction.SubmitAndPublish)
                    return (s, new ExternalPublishStepOutcome("rejected:deny_not_confirmed"));
                if (s.Ticket.PublishCount >= 1)
                    return (s, new ExternalPublishStepOutcome("rejected:deny_already_submitted"));
                if (!s.Ticket.Binding.Matches(ex2.SendBinding))
                    return (s, new ExternalPublishStepOutcome("rejected:deny_binding_mismatch"));
                return (s with { Ticket = s.Ticket with { PublishCount = s.Ticket.PublishCount + 1 } },
                    new ExternalPublishStepOutcome($"sent2:{ex2.SendBinding.Digest}:{ex2.SendBinding.Groups.Length}"));

            case ExternalPublishEvent.Step2Succeeded:
                if (s.Ticket is { State: ExternalPublishTicketState.Consumed, PublishCount: 1 } t2)
                    return (s with { Ticket = t2 with { State = ExternalPublishTicketState.Settled } },
                        new ExternalPublishStepOutcome("completed"));
                return (s, new ExternalPublishStepOutcome("ignored"));

            case ExternalPublishEvent.NetworkDropped drop:
                if (s.Ticket is { State: ExternalPublishTicketState.Consumed } tDrop)
                    return (s with { Ticket = tDrop with { State = ExternalPublishTicketState.UnknownOutcome, Reconciled = false } },
                        new ExternalPublishStepOutcome("unknown:" + DropStageWire(drop.Stage)));
                return (s, new ExternalPublishStepOutcome("ignored"));

            case ExternalPublishEvent.AutoRetryAttempt:
                if (s.Ticket == null)
                    return (s, new ExternalPublishStepOutcome("rejected:deny_no_confirmation"));
                return s.Ticket.State == ExternalPublishTicketState.UnknownOutcome
                    ? (s, new ExternalPublishStepOutcome("rejected:deny_outcome_unknown_must_query"))
                    : (s, new ExternalPublishStepOutcome("rejected:deny_confirmation_consumed"));

            case ExternalPublishEvent.QueryRemote query:
                if (s.Ticket is { State: ExternalPublishTicketState.UnknownOutcome } tQuery)
                    return (s with { Ticket = tQuery with { State = ExternalPublishTicketState.Settled, Reconciled = true } },
                        new ExternalPublishStepOutcome("reconciled:" + RemoteFoundWire(query.Found)));
                return (s, new ExternalPublishStepOutcome("ignored"));

            default:
                throw new ArgumentOutOfRangeException(nameof(ev));
        }
    }

    /// <summary>Mapping: <c>Formal.ExternalPublish.run</c>.</summary>
    public static (ExternalPublishMachineState State, IReadOnlyList<ExternalPublishStepOutcome> Outcomes) Run(
        ExternalPublishMachineState initial,
        IEnumerable<ExternalPublishEvent> events)
    {
        var state = initial;
        var outcomes = new List<ExternalPublishStepOutcome>();
        foreach (var ev in events)
        {
            var (next, outcome) = Step(state, ev);
            state = next;
            outcomes.Add(outcome);
        }
        return (state, outcomes);
    }

    /// <summary>Mapping: <c>Formal.ExternalPublish.publishedMatchesCurrent</c>.</summary>
    public static bool PublishedMatchesCurrent(long publishedDigest, long currentDigest) =>
        publishedDigest == currentDigest;

    public static bool PublishedMatchesCurrent(string? publishedDigest, string? currentDigest) =>
        !string.IsNullOrEmpty(publishedDigest) &&
        string.Equals(publishedDigest, currentDigest, StringComparison.Ordinal);
}
