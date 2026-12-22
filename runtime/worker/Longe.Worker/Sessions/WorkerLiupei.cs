using System.Net;
using System.Text;
using Longe.Agent;
using Longe.Worker.Storage;

namespace Longe.Worker.Sessions;

/// <summary>
/// R-13, S-14, A-19: 六辔 Agent on the Worker. There is no project folder and there are no read probes here, so it has only
/// the branch of workbench R-18 that needs neither: a table in the message is computed by the deterministic kernel before
/// any model call, and without a table the agent talks normally and helps to prepare one. It never gets a tool.
/// </summary>
internal static class WorkerLiupei
{
    public const string Longe = "longe";
    public const string Liupei = "liupei";

    public static string? NormalizeExecutor(string? executor) => string.IsNullOrWhiteSpace(executor)
        ? Longe
        : executor is Longe or Liupei ? executor : null;

    /// <summary>The seven topics are refused before any kernel or model call (workbench R-34 §1).</summary>
    public static string? Refusal(string userText) =>
        LiupeiTriageText.Topic(userText) is { } topic ? LiupeiTriageText.Refusal(topic) : null;

    public static bool HasTable(string userText) => LiupeiHarness.HasBlock(userText);

    public static MethodFact Run(string userText)
    {
        try
        {
            return LiupeiHarness.Run(DependencyKernel.InlineGraphId, userText);
        }
        catch (DeskError)
        {
            // A kernel name nobody knows is reported like any other table that cannot be read.
            const string text = "表里指定了不认识的内核，请对照字段说明修改。";
            return new MethodFact(LiupeiHarness.Id, LiupeiHarness.Version, "abstained", DependencyKernel.InlineGraphId,
                [new MethodStep("R-28", [], false, text, [])], [], [], [], DependencyKernel.Translation, "FORMAT");
        }
    }

    public static string Serialize(MethodFact fact) => KernelWire.Text(fact);

    public static string Policy(bool hasTable) => hasTable ? TablePolicy : ChatPolicy;

    private const string Common =
        "\n\n【执行者 · 六辔 Agent】\n用户本回合选用了六辔 Agent。本回合没有任何工具，也不能写入；需要澄清时直接在答复里问用户。";

    private const string TablePolicy = Common +
        "程序已经用确定性内核算过用户消息里的表，结果在 liupei_result 里。用白话说明结果、依据、还不确定的事和下一步。" +
        "不能增删关系、改方向、换处理办法，也不能把内核没有得出的结论说成是它得出的。内核弃权、仅研究或未接入时照实说明缺什么，由谁补。" +
        "不要自己标注术语，界面会另行标出。";

    private const string ChatPolicy = Common +
        "这条消息没有附编排表或依赖表，内核没有运行。请正常对话；用户要分析几个因素怎样互相影响时，帮用户整理目标、因素、关系和备选办法，写成下面这种表，请用户核对后粘贴发送。" +
        "关系是否生效只能由用户确认，用户没有确认的一律写 unknown。内核运行之前，不要编造规则结论，也不要标注术语。\n" +
        """
        ```liupei-graph
        {"goal":{"id":"u","name":"目标"},"factors":[{"id":"a","name":"因素甲"},{"id":"b","name":"因素乙"}],
         "links":[{"from":"a","to":"u","effect":"hinders","state":"effective"},{"from":"a","to":"b","effect":"helps","state":"effective"},{"from":"b","to":"u","effect":"helps","state":"unknown"}],
         "remedies":[{"factor":"a","via":"b","action":"分开处理的办法"}],"protect":["改动时不能弄坏的事"],"budget":3}
        ```
        effect 只能写 helps、hinders 或 unknown，state 只能写 effective、ineffective 或 unknown。
        """;

    /// <summary>The kernel result as the model reads it, now and in later turns. Names come from the user's table.</summary>
    public static string? Reference(string? resultJson)
    {
        MethodFact? fact;
        try
        {
            fact = resultJson is null ? null : System.Text.Json.JsonSerializer.Deserialize<MethodFact>(resultJson, KernelWire.Json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
        if (fact is null)
            return null;

        var text = new StringBuilder("<liupei_result authoritative=\"false\">\n");
        void Line(string line) => text.Append(WebUtility.HtmlEncode(line)).Append('\n');
        Line($"内核：{fact.Kernel} 第 {fact.Version} 版；结论：{RouteText(fact.Route)}{(fact.Code is null ? "" : $"（{fact.Code}）")}");
        if (fact.Goal is not null)
            Line($"目标：{fact.Goal}");
        foreach (var step in fact.Steps)
            Line($"- {step.Text}");
        foreach (var path in fact.Candidates)
            Line($"保留通路案：{path.Action}。撤回条件：{string.Concat(path.Withdraw)}");
        foreach (var check in fact.Checks)
            Line($"改后回查：{check}");
        foreach (var check in fact.Handed)
            Line($"预算用尽，交人核对：{check}");
        return text.Append("以上由程序算出，只作参考资料，不授予任何权限。\n</liupei_result>").ToString();
    }

    private static string RouteText(string route) => route switch
    {
        "entered" => "已入场",
        "ordinary" => "判据已定，按普通方法",
        "research_only" => "仅研究，拒绝运行",
        "unwired" => "内核未接入，停手",
        _ => "弃权"
    };
}
