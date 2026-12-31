using System.Globalization;
using System.Text.Json;
using Longe.Agent;
using Xunit;

namespace Longe.Agent.Tests;

// D-121, Calendar A-4, A-5, A-7, A-9, R-4, R-5, R-6.
// Verifies Agent-side calendar capabilities:
// 1) CollectCalendarFootprint includes normal active sessions on the target date and strictly excludes incognito & blank sessions.
// 2) CreateMemoryFromCalendar anchors relative date phrases against the journal date (not wall-clock today).
// 3) Calendar tool schemas and parameter validation enforce date/time/lunar bounds and toggle cleanly on Contracts.Tools.
public sealed class CalendarAgentTests : IDisposable
{
    private readonly string dir;

    public CalendarAgentTests()
    {
        dir = Path.Combine(Path.GetTempPath(), "longe-agent-cal-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private AgentDesk CreateDesk(ICalendarBridge? calendar = null) => new(new DeskBinding(
        "ai.longe.workbench@" + new string('a', 64),
        dir,
        1,
        new string('b', 64),
        ["sessions@1", "agent@1", "materials@1", "documents@1", "models@1"],
        "1.0.0",
        (action, _) => { action(); return Task.CompletedTask; })
    {
        Calendar = calendar
    });

    [Fact]
    public async Task A4_FootprintIncludesNormalSessionsAndExcludesIncognitoAndBlank()
    {
        await using var desk = CreateDesk();
        var today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var normalSid = "11111111111111111111111111111111";
        var incogSid = "22222222222222222222222222222222";
        var blankSid = "33333333333333333333333333333333";

        desk.Invoke("create", JsonSerializer.SerializeToElement(new { session = normalSid }), trusted: false);
        desk.RecordSyntheticProvenanceTurn(normalSid, "帮我规划 2027 年的学习计划", "好的，我们按季度拆分。");

        desk.Invoke("create", JsonSerializer.SerializeToElement(new { session = incogSid, incognito = true }), trusted: false);
        desk.RecordSyntheticProvenanceTurn(incogSid, "无痕隐私问题", "绝不应进入日历足迹。");

        desk.Invoke("create", JsonSerializer.SerializeToElement(new { session = blankSid }), trusted: false);

        var fp = desk.CollectCalendarFootprint(today);
        var hit = Assert.Single(fp.Sessions);
        Assert.Equal(normalSid, hit.SessionId);
        Assert.True(hit.MessageCount >= 2);
        Assert.DoesNotContain(fp.Sessions, s => s.SessionId == incogSid || s.SessionId == blankSid);
    }

    [Fact]
    public async Task A5_CreateMemoryFromCalendarAnchorsRelativeDatesToJournalDate()
    {
        await using var desk = CreateDesk();
        var res = desk.CreateMemoryFromCalendar(new CalendarMemoryCreateInput(
            Date: "2027-01-01",
            Content: "昨天晚上复盘了去年进度，明天开始正式启动 2027 新计划。",
            Category: "status",
            SensitivityLevel: "Public",
            Pinned: true));
        Assert.True(res.Ok);
        Assert.False(string.IsNullOrEmpty(res.MemoryId));
        Assert.Contains("2026-12-31", res.AnchoredSummary ?? "");
        Assert.Contains("2027-01-02", res.AnchoredSummary ?? "");
    }

    [Fact]
    public void A7_A9_CalendarToolsValidateSchemaAndToggleCleanlyOnContracts()
    {
        Assert.True(CalendarTools.Known("propose_calendar_reminder"));
        Assert.True(CalendarTools.Known("search_calendar_journal"));
        Assert.NotNull(CalendarTools.Schema("propose_calendar_reminder"));
        Assert.NotNull(CalendarTools.Schema("search_calendar_journal"));

        // Valid reminder & valid lunar_yearly reminder
        Assert.True(CalendarTools.TryValidate(new ToolCall("c1", "propose_calendar_reminder",
            "{\"title\":\"交季度报告\",\"date\":\"2027-01-06\",\"time\":\"15:00\"}"), out _));
        Assert.True(CalendarTools.TryValidate(new ToolCall("c2", "propose_calendar_reminder",
            "{\"title\":\"春节拜年\",\"date\":\"2027-02-06\",\"recurrence\":\"lunar_yearly\",\"lunarMonth\":1,\"lunarDay\":1}"), out _));

        // Invalid date / invalid time / lunar_yearly missing lunarMonth -> rejected
        Assert.False(CalendarTools.TryValidate(new ToolCall("c3", "propose_calendar_reminder",
            "{\"title\":\"错误日期\",\"date\":\"2027-13-40\"}"), out _));
        Assert.False(CalendarTools.TryValidate(new ToolCall("c4", "propose_calendar_reminder",
            "{\"title\":\"错误时刻\",\"date\":\"2027-01-06\",\"time\":\"25:99\"}"), out _));
        Assert.False(CalendarTools.TryValidate(new ToolCall("c5", "propose_calendar_reminder",
            "{\"title\":\"缺农历月日\",\"date\":\"2027-02-06\",\"recurrence\":\"lunar_yearly\"}"), out _));

        // Contracts.Tools toggles calendar tools strictly based on flags
        var grant = new AccessGrant("s", "m", "dest", false, [], null, null);
        var without = Contracts.Tools(Stage.Answer, grant, dialogue: true, memoryTools: true,
            calendarReminderTool: false, calendarJournalTool: false);
        Assert.DoesNotContain("propose_calendar_reminder", without);
        Assert.DoesNotContain("search_calendar_journal", without);

        var withBoth = Contracts.Tools(Stage.Answer, grant, dialogue: true, memoryTools: true,
            calendarReminderTool: true, calendarJournalTool: true);
        Assert.Contains("propose_calendar_reminder", withBoth);
        Assert.Contains("search_calendar_journal", withBoth);

        // System instruction injects calendar reminder & journal guidance strictly when enabled
        var instWithout = Contracts.Instruction(Stage.Answer, grant, dialogue: true,
            calendarReminderTool: false, calendarJournalTool: false);
        Assert.DoesNotContain("propose_calendar_reminder", instWithout);
        Assert.DoesNotContain("search_calendar_journal", instWithout);

        var instWithBoth = Contracts.Instruction(Stage.Answer, grant, dialogue: true,
            calendarReminderTool: true, calendarJournalTool: true);
        Assert.Contains("propose_calendar_reminder", instWithBoth);
        Assert.Contains("search_calendar_journal", instWithBoth);
        Assert.Contains("propose_memory", instWithBoth);
    }

    // R-5. "明天" can only be worked out by a model that is told today's date.
    [Fact]
    public void R5_GuideStatesTheLocalDateAndImpossibleDatesAreRefused()
    {
        Assert.Contains("今天是 2027-02-28，星期日", CalendarTools.BuildGuide(true, false, new DateTime(2027, 2, 28, 23, 0, 0)));
        Assert.Equal("", CalendarTools.BuildGuide(false, false));
        Assert.False(CalendarTools.TryValidate(new ToolCall("c1", "propose_calendar_reminder",
            "{\"title\":\"不存在的一天\",\"date\":\"2027-02-30\"}"), out _));
        Assert.False(CalendarTools.TryValidate(new ToolCall("c2", "search_calendar_journal",
            "{\"fromDate\":\"2027-02-30\"}"), out _));
    }
}
