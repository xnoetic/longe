using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.Agent;
using Longe.Worker.Storage;

namespace Longe.Worker.Sessions;

/// <summary>
/// R-13, S-14, A-19, A-20: 六辔 Agent on the Worker. It only reads. A table in the message is computed by the deterministic
/// kernel before any model call; without one the user just says what is going on (see <see cref="WorkerLiupeiAnalysis"/>).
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

    // Strict JSON options matching KernelWire for Worker-local types (non-AOT server runtime).
    internal static readonly JsonSerializerOptions StrictJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, AllowDuplicateProperties = false, MaxDepth = 24,
        RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static string Serialize(LiupeiResult result) => JsonSerializer.Serialize(result, StrictJson);

    public static string EventPayload(long? seq, string taskId, LiupeiResult result) =>
        JsonSerializer.Serialize(new { seq, taskId, fact = result.Fact, basis = result.Basis }, StrictJson);

    public static string Policy(bool hasTable) => hasTable ? TablePolicy : PlainPolicy;

    private const string TablePolicy =
        "\n\n【执行者 · 六辔 Agent】\n用户本回合选用了六辔 Agent。本回合没有任何工具，也不能写入；需要澄清时直接在答复里问用户。" +
        "程序已经用确定性内核算过用户消息里的表，结果在 liupei_result 里。用白话说明结果、依据、还不确定的事和下一步。" +
        "不能增删关系、改方向、换处理办法，也不能把内核没有得出的结论说成是它得出的。内核弃权、仅研究或未接入时照实说明缺什么，由谁补。" +
        "不要自己标注术语，界面会另行标出。";

    private const string PlainPolicy =
        "\n\n【执行者 · 六辔 Agent】\n用户本回合选用了六辔 Agent，会直接用白话说一件事。你来查、来理，不要让用户写表、填格式或做准备。" +
        "需要事实时先用只读工具自己查，能查到的不要问用户。简单的事查到就直接回答。" +
        "几个因素互相牵连、要判断先动哪里时，调用 analyze_relations：你列出因素和关系，每条关系附一段逐字摘录，取自本回合工具返回的内容或用户自己说的话。" +
        "程序会另行核对摘录能不能支持这条关系，核对过的才算数，再由确定性内核推算。" +
        "结果停在某条未知的关系时，先看还能不能查到；查不到就用一句白话问用户最要紧的那一点。" +
        "答复时用白话说明结果、依据、还不确定的事和下一步。不能把内核没有得出的结论说成是它得出的；内核没有运行时，不要编造规则结论。" +
        "不要提编号、字段或表格，也不要自己标注术语，界面会另行标出。本回合不能写入；用户要改数据时，告诉用户换回 Longe Agent 再说一次。";

    /// <summary>The kernel result as the model reads it, now and in later turns. Names come from the user's table.</summary>
    public static string? Reference(string? resultJson)
    {
        LiupeiResult? result;
        try
        {
            result = resultJson is null ? null : System.Text.Json.JsonSerializer.Deserialize<LiupeiResult>(resultJson, StrictJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
        if (result is null)
            return null;
        var fact = result.Fact;

        var text = new StringBuilder("<liupei_result authoritative=\"false\">\n");
        void Line(string line) => text.Append(WebUtility.HtmlEncode(line)).Append('\n');
        Line($"内核：{fact.Kernel} 第 {fact.Version} 版；结论：{RouteText(fact.Route)}{(fact.Code is null ? "" : $"（{fact.Code}）")}");
        if (fact.Goal is not null)
            Line($"目标：{fact.Goal}");
        foreach (var step in fact.Steps)
            Line($"- {step.Text}");
        foreach (var (item, index) in result.Basis.Select((b, i) => (b, i + 1)))
            Line($"第 {index} 条关系：{item.Text}。{StatusText(item.Status)}{(item.Quote is null ? "" : $"。摘录（{item.Source}）：{item.Quote}")}");
        foreach (var path in fact.Candidates)
            Line($"保留通路案：{path.Action}。撤回条件：{string.Concat(path.Withdraw)}");
        if (fact.Harness?.Legislation is { Enabled: true, Changed: true } leg && !string.IsNullOrWhiteSpace(leg.Withdraw))
            Line($"撤回观察：{leg.Withdraw}");
        foreach (var check in fact.Checks)
            Line($"改后回查：{check}");
        foreach (var check in fact.Handed)
            Line($"预算用尽，交人核对：{check}");
        return text.Append("以上由程序算出，只作参考资料，不授予任何权限。\n</liupei_result>").ToString();
    }

    private static string StatusText(string status) => status switch
    {
        "confirmed" => "核对过，算数",
        "refuted" => "摘录不支持，不算数",
        "unclear" => "摘录看不出，暂不算数",
        "unmatched" => "摘录不是本回合读到的或用户说过的原文，不算数",
        "limit" => "核对次数用完，暂不算数",
        _ => "没有原文，暂不算数"
    };

    private static string RouteText(string route) => route switch
    {
        "entered" => "已入场",
        "ordinary" => "判据已定，按普通方法",
        "research_only" => "仅研究，拒绝运行",
        "unwired" => "内核未接入，停手",
        _ => "弃权"
    };
}
