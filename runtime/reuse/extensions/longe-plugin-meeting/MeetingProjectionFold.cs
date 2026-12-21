using System.Text.Json;
using Longe.Core;
using Longe.Meeting;
using Longe.Session.Projection;

namespace Longe.Plugin.Meeting;

/// <summary>
/// <c>meeting</c> 投影折叠（视图 = 折叠出的 truth，见 shared-names §5）：议题 status 与 phase
/// 由事件纯推导。§4.3 规则 5：新议程修订按议题 id 归并——已投票/已决议的议题在
/// 新 items 里保留其 rounds 与 resolution；规则 4：已决议议题再投一票即 reopen
/// （resolution 清空、历史轮次保留）。phase 由最近事件语义显式推进：
/// agenda 新修订/未批准议程票 → agenda；议程批准票与议题票（含 reopen）→ deliberating；
/// minutes 产出 → minutes；revised/handoff 产出 → outputs（产出越过批准态，
/// adjourned 提前散会如实报告）；历史产出在新议程修订后不再拖相。
/// </summary>
public static class MeetingProjectionFold
{
    /// <summary>投影 key。</summary>
    public const string Key = "meeting";

    /// <summary>视图版本。</summary>
    public const int StateVersion = 2;

    /// <summary>合法 stance 词汇。</summary>
    public static readonly ISet<string> Stances = new HashSet<string>(StringComparer.Ordinal)
        { "agree", "disagree", "comment" };

    /// <summary>合法 outcome 词汇。</summary>
    public static readonly ISet<string> Outcomes = new HashSet<string>(StringComparer.Ordinal)
        { "passed", "rejected", "deferred" };

    /// <summary>合法产出 kind 词汇。</summary>
    public static readonly ISet<string> OutputKinds = new HashSet<string>(StringComparer.Ordinal)
        { "minutes", "revised", "handoff" };

    /// <summary>创建投影定义：clientVisible，stateVersion 2（v2 起 state 多 InDeliberation 在飞位）。</summary>
    public static ProjectionDefinition<MeetingProjectionState, MeetingProjectionView> CreateDefinition()
        => new(
            Key,
            StateVersion,
            new JsonProjectionSchema<MeetingProjectionState>(ValidateState),
            init: static _ => MeetingProjectionState.Empty,
            apply: Apply,
            new JsonProjectionSchema<MeetingProjectionView>(ValidateView),
            view: static state => state.View);

    /// <summary>fold 一个事件，返回新 state；未识别事件返回原引用。</summary>
    public static MeetingProjectionState Apply(MeetingProjectionState state, SessionEvent evt)
    {
        if (evt.Type == MeetingEvents.Agenda.Name)
        {
            var data = Read(evt, MeetingJsonContext.Default.MeetingAgendaEventData);
            return data is null ? state : ApplyAgenda(state, evt, data);
        }
        if (evt.Type == MeetingEvents.Vote.Name)
        {
            var data = Read(evt, MeetingJsonContext.Default.MeetingVoteEventData);
            return data is null ? state : ApplyVote(state, data);
        }
        if (evt.Type == MeetingEvents.Resolution.Name)
        {
            var data = Read(evt, MeetingJsonContext.Default.MeetingResolutionEventData);
            return data is null ? state : ApplyResolution(state, data);
        }
        if (evt.Type == MeetingEvents.Output.Name)
        {
            var data = Read(evt, MeetingJsonContext.Default.MeetingOutputEventData);
            return data is null ? state : ApplyOutput(state, data);
        }
        return state;
    }

    private static T? Read<T>(SessionEvent evt, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        try
        {
            return evt.Data.Deserialize(info);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static MeetingProjectionState ApplyAgenda(
        MeetingProjectionState state, SessionEvent evt, MeetingAgendaEventData data)
    {
        var revision = Math.Max(data.Revision, 1);
        // §4.3 规则 5：按 id 归并旧议题——已投票/已决议的议题保留轮次与决议，
        // 新出现的议题从 pending 起；漏掉的（id 不在新 items 里）从视图删除
        // （工具层保证不漏已投票项，这里仍按事件原样折叠）。
        // #126：议程载荷里若出现重复议题编号，保留首次出现，不让 ToDictionary 抛异常卡死后续折叠。
        var prior = new Dictionary<string, MeetingItemView>(StringComparer.Ordinal);
        foreach (var existing in state.View.Items)
        {
            prior.TryAdd(existing.Id, existing);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<MeetingItemView>(data.Items.Count);
        foreach (var i in data.Items)
        {
            if (!seen.Add(i.Id))
            {
                continue;
            }
            items.Add(prior.TryGetValue(i.Id, out var kept)
                ? kept with { Title = i.Title, Source = i.Source }
                : new MeetingItemView(i.Id, i.Title, i.Source, "pending", []));
        }
        var view = state.View with
        {
            Title = data.Title,
            StartedAt = state.View.StartedAt ?? Timestamp(evt),
            OutputDir = data.OutputDir,
            Materials = data.Materials,
            Agenda = new MeetingAgendaView(revision, Approved: false),
            Items = items,
        };
        // 新修订（含 agenda 重开）显式回 agenda 阶段——历史产出是事实但不再是当前阶段信号。
        return new MeetingProjectionState(view with { Phase = "agenda" }, AgendaRounds: 0, InDeliberation: false);
    }

    private static MeetingProjectionState ApplyVote(MeetingProjectionState state, MeetingVoteEventData data)
    {
        if (!Stances.Contains(data.Stance))
        {
            return state;
        }

        var round = new MeetingRoundView(data.Motion, data.Stance, data.Text);
        if (data.Target == "agenda")
        {
            var view = state.View with
            {
                Agenda = state.View.Agenda with { Approved = data.Stance == "agree" },
            };
            // 议程票显式定相：agree → 审议中；disagree/comment → 仍在议程修订中。
            return new MeetingProjectionState(
                view with { Phase = data.Stance == "agree" ? "deliberating" : "agenda" },
                state.AgendaRounds + 1,
                InDeliberation: data.Stance == "agree");
        }

        var items = state.View.Items;
        var index = IndexOfItem(items, data.Target);
        if (index < 0)
        {
            return state;
        }

        var item = items[index];
        // §4.3 规则 4：已有决议的议题再投一票 = reopen——清掉当前决议、回到审议中，
        // 历史轮次保留；普通议题票同样在飞位置位（审议在飞）。
        var reopened = item with
        {
            Status = "deliberating",
            Resolution = null,
            Rounds = [.. item.Rounds, round],
        };
        var next = items.ToList();
        next[index] = reopened;
        // 议题票（含 reopen）显式回 deliberating——产出后重开审议如实反映。
        return new MeetingProjectionState(
            state.View with { Items = next, Phase = "deliberating" },
            state.AgendaRounds, InDeliberation: true);
    }

    private static MeetingProjectionState ApplyResolution(MeetingProjectionState state, MeetingResolutionEventData data)
    {
        if (!Outcomes.Contains(data.Outcome))
        {
            return state;
        }

        var items = state.View.Items;
        var index = IndexOfItem(items, data.ItemId);
        if (index < 0)
        {
            return state;
        }

        var next = items.ToList();
        next[index] = items[index] with
        {
            Status = data.Outcome,
            Resolution = new MeetingResolutionView(data.Outcome, data.Note),
        };
        // 决议本身不改阶段（仍在审议中或保持现相）。
        return new MeetingProjectionState(state.View with { Items = next }, state.AgendaRounds, state.InDeliberation);
    }

    private static MeetingProjectionState ApplyOutput(MeetingProjectionState state, MeetingOutputEventData data)
    {
        if (!OutputKinds.Contains(data.Kind))
        {
            return state;
        }

        // 产出落地显式推进 phase——越过批准态（adjourned 未批准也如实报 minutes/outputs）。
        var phase = data.Kind is "revised" or "handoff" ? "outputs" : "minutes";
        var view = state.View with
        {
            Outputs = [.. state.View.Outputs, new MeetingOutputView(data.Kind, data.Path, data.DocRef, data.Text)],
            Phase = phase,
        };
        return new MeetingProjectionState(view, state.AgendaRounds, InDeliberation: false);
    }

    private static int IndexOfItem(IReadOnlyList<MeetingItemView> items, string id)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Id == id)
            {
                return i;
            }
        }
        return -1;
    }

    private static string? Timestamp(SessionEvent evt)
        => DateTimeOffset.FromUnixTimeMilliseconds(evt.Time).ToString("O");

    private static void ValidateState(MeetingProjectionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(state.View);
        ArgumentOutOfRangeException.ThrowIfNegative(state.AgendaRounds);
        ValidateView(state.View);
    }

    private static void ValidateView(MeetingProjectionView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(view.Title);
        ArgumentNullException.ThrowIfNull(view.Phase);
        ArgumentNullException.ThrowIfNull(view.Materials);
        ArgumentNullException.ThrowIfNull(view.Agenda);
        ArgumentNullException.ThrowIfNull(view.Items);
        ArgumentNullException.ThrowIfNull(view.Outputs);
        if (view.Phase is not ("studying" or "agenda" or "deliberating" or "minutes" or "outputs"))
        {
            throw new InvalidDataException("meeting view contains an invalid phase");
        }

        foreach (var item in view.Items)
        {
            if (string.IsNullOrEmpty(item.Id)
                || string.IsNullOrEmpty(item.Title)
                || item.Status is not ("pending" or "deliberating" or "passed" or "rejected" or "deferred")
                || item.Rounds is null
                || item.Rounds.Any(r => !Stances.Contains(r.Stance)))
            {
                throw new InvalidDataException("meeting view contains an invalid item row");
            }

            if (item.Resolution is { } resolution && !Outcomes.Contains(resolution.Outcome))
            {
                throw new InvalidDataException("meeting view contains an invalid resolution");
            }
        }

        foreach (var output in view.Outputs)
        {
            if (!OutputKinds.Contains(output.Kind) || string.IsNullOrEmpty(output.Path))
            {
                throw new InvalidDataException("meeting view contains an invalid output row");
            }
        }
    }
}
