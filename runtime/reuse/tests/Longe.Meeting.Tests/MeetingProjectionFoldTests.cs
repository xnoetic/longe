using System.Text.Json;
using Longe.Core;
using Longe.Meeting;
using Longe.Plugin.Meeting;
using Longe.Session.Projection;

namespace Longe.Meeting.Tests;

public class MeetingProjectionFoldTests
{
    private static SessionHeader Header() => new(SessionId.Create(), createdAt: 0);

    private static SessionEvent Make<T>(SessionEventType<T> type, long seq, T data)
        => new(type.Name, new SessionSeq(seq), seq * 1000, type.Snapshot(data),
            ignorable: true, null, null);

    private static MeetingAgendaEventData Agenda(
        int revision = 1,
        string title = "评审会",
        string outputDir = "meetings/2026-10-20-design",
        IReadOnlyList<MeetingMaterialData>? materials = null,
        params MeetingAgendaItemData[] items)
        => new(revision, title, outputDir,
            materials ?? [new MeetingMaterialData("docs/plan.md", "方案")],
            items.Length == 0
                ? [new MeetingAgendaItemData("i1", "目标", "§1"), new MeetingAgendaItemData("i2", "排期", "§2")]
                : items);

    [Fact]
    public void Definition_is_client_visible_v1_and_initializes_empty()
    {
        var definition = MeetingProjectionFold.CreateDefinition();
        Assert.Equal("meeting", definition.Key);
        Assert.Equal(2, definition.StateVersion);
        Assert.True(definition.IsClientVisible);

        var state = definition.Init(Header());
        Assert.Equal("", state.View.Title);
        Assert.Null(state.View.StartedAt);
        Assert.Null(state.View.OutputDir);
        Assert.Equal("studying", state.View.Phase);
        Assert.False(state.View.Agenda.Approved);
        Assert.Equal(0, state.View.Agenda.Revision);
        Assert.Empty(state.View.Items);
        Assert.Empty(state.View.Outputs);
        Assert.Equal(0, state.AgendaRounds);
    }

    [Fact]
    public void Full_meeting_path_folds_phase_transitions()
    {
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());

        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda()));
        Assert.Equal("agenda", state.View.Phase);
        Assert.Equal(1, state.View.Agenda.Revision);
        Assert.False(state.View.Agenda.Approved);
        Assert.Equal("meetings/2026-10-20-design", state.View.OutputDir);
        Assert.All(state.View.Items, i => Assert.Equal("pending", i.Status));
        Assert.NotNull(state.View.StartedAt);

        state = definition.Apply(state, Make(MeetingEvents.Vote, 1,
            new MeetingVoteEventData("agenda", 1, "按此议程进行", "agree", null, "call-1")));
        Assert.True(state.View.Agenda.Approved);
        Assert.Equal("deliberating", state.View.Phase);
        Assert.Equal(1, state.AgendaRounds);

        state = definition.Apply(state, Make(MeetingEvents.Vote, 2,
            new MeetingVoteEventData("i1", 1, "目标按方案执行", "agree", null, "call-2")));
        var item1 = Assert.Single(state.View.Items, i => i.Id == "i1");
        Assert.Equal("deliberating", item1.Status);
        Assert.Single(item1.Rounds);

        state = definition.Apply(state, Make(MeetingEvents.Resolution, 3,
            new MeetingResolutionEventData("i1", "passed", null)));
        Assert.Equal("passed", state.View.Items[0].Status);
        Assert.Equal("passed", state.View.Items[0].Resolution!.Outcome);

        state = definition.Apply(state, Make(MeetingEvents.Vote, 4,
            new MeetingVoteEventData("i2", 1, "排期不变", "disagree", "要加缓冲", "call-3")));
        state = definition.Apply(state, Make(MeetingEvents.Resolution, 5,
            new MeetingResolutionEventData("i2", "deferred", "下次再议")));
        Assert.Equal("deliberating", state.View.Phase);

        // minutes 产出 → minutes phase；revised/handoff 产出 → outputs。
        state = definition.Apply(state, Make(MeetingEvents.Output, 6,
            new MeetingOutputEventData("minutes", "meetings/2026-10-20-design/minutes.md", null, null)));
        Assert.Equal("minutes", state.View.Phase);
        var output = Assert.Single(state.View.Outputs);
        Assert.Equal("minutes", output.Kind);
        Assert.Equal("meetings/2026-10-20-design/minutes.md", output.Path);

        state = definition.Apply(state, Make(MeetingEvents.Output, 7,
            new MeetingOutputEventData("handoff", "meetings/2026-10-20-design/handoff-plan.md", "docs/plan.md", "…")));
        Assert.Equal("outputs", state.View.Phase);
    }

    [Fact]
    public void Adjourned_minutes_with_unresolved_items_still_reports_minutes_phase()
    {
        // 提前散会：议程批准且有未决议题——产出实际写入后 phase 必须如实反映 minutes，
        // 不应被未决议题拖回 deliberating。
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda()));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 1,
            new MeetingVoteEventData("agenda", 1, "按此议程进行", "agree", null, "c1")));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 2,
            new MeetingVoteEventData("i1", 1, "目标按方案执行", "agree", null, "c2")));
        state = definition.Apply(state, Make(MeetingEvents.Resolution, 3,
            new MeetingResolutionEventData("i1", "passed", null)));
        // i2 未决，adjourned minutes 实际落盘。
        state = definition.Apply(state, Make(MeetingEvents.Output, 4,
            new MeetingOutputEventData("minutes", "meetings/2026-10-20-design/minutes.md", null, null)));
        Assert.Equal("minutes", state.View.Phase);
        Assert.Equal("pending", state.View.Items.Single(i => i.Id == "i2").Status);
    }

    [Fact]
    public void Adjourned_minutes_with_pending_agenda_reapproval_reports_agenda_phase()
    {
        // 提前散会后主持人重新提交议程（修订 2 未批准）：产出已存在但批准态决定相——
        // 未批准前如实报 agenda，批准后再按 in-flight/产出推导。
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda()));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 1,
            new MeetingVoteEventData("agenda", 1, "v1", "agree", null, "c1")));
        state = definition.Apply(state, Make(MeetingEvents.Output, 2,
            new MeetingOutputEventData("minutes", "meetings/2026-10-20-design/minutes.md", null, null)));
        Assert.Equal("minutes", state.View.Phase);

        // 重新提交议程：修订+1、批准重置为 false → agenda 阶段（不管产出是否存在）。
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 3, Agenda(revision: 2)));
        Assert.Equal(2, state.View.Agenda.Revision);
        Assert.False(state.View.Agenda.Approved);
        Assert.Equal("agenda", state.View.Phase);

        // 批准后回审议（新修订默认无在飞位——reopen 由 vote 触发）。
        state = definition.Apply(state, Make(MeetingEvents.Vote, 4,
            new MeetingVoteEventData("agenda", 1, "v2", "agree", null, "c2")));
        Assert.Equal("deliberating", state.View.Phase);
    }

    [Fact]
    public void Adjourned_minutes_on_unapproved_agenda_reports_minutes_phase()
    {
        // Lead 最后边界：议程登记后尚未批准（或 disagree/comment）就 adjourned minutes——
        // 产出实际落盘越过批准态，phase 必须如实报 minutes。
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda()));
        Assert.Equal("agenda", state.View.Phase);
        state = definition.Apply(state, Make(MeetingEvents.Output, 1,
            new MeetingOutputEventData("minutes", "meetings/2026-10-20-design/minutes.md", null, null)));
        Assert.Equal("minutes", state.View.Phase);
        Assert.False(state.View.Agenda.Approved);

        // 后续 handoff 仍推 outputs。
        state = definition.Apply(state, Make(MeetingEvents.Output, 2,
            new MeetingOutputEventData("handoff", "meetings/2026-10-20-design/handoff.md", null, "t")));
        Assert.Equal("outputs", state.View.Phase);

        // 新议程修订重开 → 回 agenda（历史产出不再拖相）。
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 3, Agenda(revision: 2)));
        Assert.Equal("agenda", state.View.Phase);
        // 批准后回 deliberating；议程 disagree/comment 回 agenda。
        state = definition.Apply(state, Make(MeetingEvents.Vote, 4,
            new MeetingVoteEventData("agenda", 1, "v2", "agree", null, "c")));
        Assert.Equal("deliberating", state.View.Phase);
        state = definition.Apply(state, Make(MeetingEvents.Vote, 5,
            new MeetingVoteEventData("agenda", 2, "v2 还有问题", "disagree", "不行", "c")));
        Assert.Equal("agenda", state.View.Phase);
    }

    [Fact]
    public void Vote_reopen_after_minutes_returns_to_deliberating()
    {
        // Lead review：minutes 已产出后议题票 reopen——phase 必须回 deliberating，不能停在 minutes。
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda()));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 1,
            new MeetingVoteEventData("agenda", 1, "v1", "agree", null, "c1")));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 2,
            new MeetingVoteEventData("i1", 1, "m", "agree", null, "c2")));
        state = definition.Apply(state, Make(MeetingEvents.Resolution, 3,
            new MeetingResolutionEventData("i1", "passed", null)));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 4,
            new MeetingVoteEventData("i2", 1, "n", "agree", null, "c3")));
        state = definition.Apply(state, Make(MeetingEvents.Resolution, 5,
            new MeetingResolutionEventData("i2", "deferred", "下次")));
        state = definition.Apply(state, Make(MeetingEvents.Output, 6,
            new MeetingOutputEventData("minutes", "meetings/2026-10-20-design/minutes.md", null, null)));
        Assert.Equal("minutes", state.View.Phase);

        // 用户在 minutes 之后对已决议题再投一轮 = reopen → 回 deliberating。
        state = definition.Apply(state, Make(MeetingEvents.Vote, 7,
            new MeetingVoteEventData("i1", 2, "改为 B 方案", "comment", "再想想", "c4")));
        Assert.Equal("deliberating", state.View.Phase);
        Assert.Equal("deliberating", state.View.Items.Single(i => i.Id == "i1").Status);
        Assert.Null(state.View.Items.Single(i => i.Id == "i1").Resolution);
    }

    [Fact]
    public void Agenda_resubmission_bumps_revision_and_resets_items_and_approval()
    {
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda()));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 1,
            new MeetingVoteEventData("agenda", 1, "v1", "agree", null, "c1")));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 2,
            new MeetingVoteEventData("i1", 1, "m", "agree", null, "c2")));
        state = definition.Apply(state, Make(MeetingEvents.Resolution, 3,
            new MeetingResolutionEventData("i1", "passed", null)));

        // 修订版议程：已投过票的 i1 必须仍在列表里（规则在工具层强制；投影只忠实折叠）。
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 4,
            Agenda(revision: 2, items:
            [
                new MeetingAgendaItemData("i1", "目标（修订）", "§1"),
                new MeetingAgendaItemData("i3", "预算", "§3"),
            ])));

        Assert.Equal(2, state.View.Agenda.Revision);
        Assert.False(state.View.Agenda.Approved);
        Assert.Equal("agenda", state.View.Phase);
        Assert.Equal(0, state.AgendaRounds);
        // §4.3 规则 5：已投票/已决议议题按 id 归并——轮次与决议保留，标题更新，
        // i2 不在新列表即从视图删除，i3 新议题从 pending 起。
        var i1 = Assert.Single(state.View.Items, i => i.Id == "i1");
        Assert.Equal("passed", i1.Status);
        Assert.Single(i1.Rounds);
        Assert.NotNull(i1.Resolution);
        Assert.Equal("目标（修订）", i1.Title);
        Assert.DoesNotContain(state.View.Items, i => i.Id == "i2");
        Assert.Single(state.View.Items, i => i.Id == "i3");
    }

    [Fact]
    public void Vote_after_resolution_reopens_the_item()
    {
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda()));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 1,
            new MeetingVoteEventData("agenda", 1, "v1", "agree", null, "c1")));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 2,
            new MeetingVoteEventData("i1", 1, "m", "agree", null, "c2")));
        state = definition.Apply(state, Make(MeetingEvents.Resolution, 3,
            new MeetingResolutionEventData("i1", "passed", null)));

        // 用户在决议之后又开一轮投票 = reopen：清掉决议回到审议中。
        state = definition.Apply(state, Make(MeetingEvents.Vote, 4,
            new MeetingVoteEventData("i1", 2, "改为 B 方案", "comment", "再想想", "c3")));

        var item = Assert.Single(state.View.Items, i => i.Id == "i1");
        Assert.Equal("deliberating", item.Status);
        Assert.Null(item.Resolution);
        Assert.Equal(2, item.Rounds.Count);
        Assert.Equal("deliberating", state.View.Phase);
    }

    [Fact]
    public void Unknown_vocabulary_and_targets_are_ignored()
    {
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda()));

        var same = definition.Apply(state, Make(MeetingEvents.Vote, 1,
            new MeetingVoteEventData("no-such-item", 1, "m", "agree", null, "c")));
        Assert.Same(state, same);

        var badStance = new SessionEvent(
            MeetingEvents.Vote.Name, new SessionSeq(1), 1000,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["target"] = "agenda",
                ["round"] = 1,
                ["motion"] = "m",
                ["stance"] = "abstain",
                ["text"] = null,
                ["callId"] = "c",
            }),
            ignorable: true, null, null);
        var after = definition.Apply(state, badStance);
        Assert.Same(state, after);
        Assert.False(after.View.Agenda.Approved);
    }

    [Fact]
    public void Malformed_payload_is_ignored_not_fatal()
    {
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        var malformed = new SessionEvent(
            MeetingEvents.Agenda.Name, new SessionSeq(0), 0,
            JsonDocument.Parse("{\"revision\":\"oops\"}").RootElement.Clone(),
            ignorable: true, null, null);
        var next = definition.Apply(state, malformed);
        Assert.Same(state, next);
    }

    [Fact]
    public void Unrelated_events_return_the_same_state_instance()
    {
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        var unrelated = Make(SessionEventTypes.TurnStart, 0, new TurnStartEventData(1));
        Assert.Same(state, definition.Apply(state, unrelated));
    }

    [Fact]
    public void View_serialization_uses_camelCase_and_omits_nulls()
    {
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda()));

        var view = definition.View(state);
        var element = definition.SerializeView(view);
        Assert.Equal("agenda", element.GetProperty("phase").GetString());
        Assert.True(element.TryGetProperty("agenda", out var agenda));
        Assert.True(agenda.GetProperty("approved").GetBoolean() == false);
        var item = element.GetProperty("items")[0];
        Assert.True(item.TryGetProperty("id", out _));
        // resolution 为 null 时省略键（不写 null）供前端契约。
        Assert.False(item.TryGetProperty("resolution", out _));
    }

    [Fact]
    public void State_round_trips_through_projection_schema()
    {
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda()));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 1,
            new MeetingVoteEventData("agenda", 1, "v1", "agree", null, "c1")));
        state = definition.Apply(state, Make(MeetingEvents.Vote, 2,
            new MeetingVoteEventData("i1", 1, "m", "comment", "看看", "c2")));

        var json = JsonSerializer.SerializeToElement(state, MeetingJsonContext.Default.MeetingProjectionState);
        var parsed = definition.ParseState(json);
        Assert.Equal(state.View.Agenda.Approved, parsed.View.Agenda.Approved);
        Assert.Equal(state.View.Items[0].Rounds.Count, parsed.View.Items[0].Rounds.Count);
        Assert.Equal(state.AgendaRounds, parsed.AgendaRounds);
    }

    [Fact]
    public void Duplicate_topic_ids_in_agenda_do_not_crash_subsequent_revisions()
    {
        var definition = MeetingProjectionFold.CreateDefinition();
        var state = definition.Init(Header());
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 0, Agenda(
            revision: 1,
            items:
            [
                new MeetingAgendaItemData("dup", "首条", "§1"),
                new MeetingAgendaItemData("dup", "重复项", "§1b"),
                new MeetingAgendaItemData("i2", "第二条", "§2"),
            ])));

        Assert.Equal(["dup", "i2"], state.View.Items.Select(i => i.Id));
        Assert.Equal("首条", state.View.Items[0].Title);

        state = definition.Apply(state, Make(MeetingEvents.Vote, 1,
            new MeetingVoteEventData("dup", 1, "保留首条", "agree", null, "c1")));
        state = definition.Apply(state, Make(MeetingEvents.Agenda, 2, Agenda(
            revision: 2,
            items:
            [
                new MeetingAgendaItemData("dup", "修订后", "§1"),
                new MeetingAgendaItemData("dup", "再次重复", "§1c"),
            ])));

        var item = Assert.Single(state.View.Items);
        Assert.Equal("dup", item.Id);
        Assert.Equal("修订后", item.Title);
        Assert.Single(item.Rounds);
    }
}
