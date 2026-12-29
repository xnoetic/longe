using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Longe.Agent;
using Longe.Agent.Core;
using Longe.Agent.Core.Ports;

namespace Longe.Worker.Sessions;

/// <summary>One relation of the analysis: what it says, whether it counts, and the passage it rests on.</summary>
internal sealed record LiupeiBasis(string Text, string Status, string? Quote = null, string? Source = null);

/// <summary>What the session keeps. <c>Basis</c> is empty when the user wrote the table.</summary>
internal sealed record LiupeiResult(MethodFact Fact, LiupeiBasis[] Basis);

/// <summary>
/// D-94, R-13 §4: the user only says what is going on. The model lists factors and relations with a passage for each; the
/// program checks that the passage was really read this turn or said by the user, asks a zero-history round whether the
/// passage supports the relation, and only then lets it count. One instance per turn.
/// </summary>
internal sealed class WorkerLiupeiAnalysis(Func<string, string, Task<string>> coldRead)
{
    public const string ToolName = "analyze_relations";
    public const string UserSource = "你说的";
    public const int MaxRuns = 3;
    public const int MaxColdReads = 12;
    private const string GoalId = "goal";
    private const int PassageMargin = 200;

    public static readonly ToolDescriptor Descriptor = new(
        Name: ToolName,
        Description: "分析几个因素怎样互相影响、先动哪里。你列出因素和关系，每条关系附一段逐字摘录；程序核对摘录后用确定性内核推算。不要让用户来填。",
        IsWriteOrSideEffect: false,
        DefaultSensitivity: SensitivityLevel.Public,
        WriteContract: null,
        IsExternalPersonalMcp: false,
        ParametersSchemaJson: """
        {"type":"object","additionalProperties":false,"required":["goal","factors","links"],"properties":{
          "goal":{"type":"string","description":"用户想达成的事，白话一句。关系里用 goal 指代它"},
          "factors":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["id","name"],"properties":{
            "id":{"type":"string","description":"字母或数字编号，只在本次调用里用"},"name":{"type":"string","description":"白话名称"}}}},
          "links":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["from","to","effect"],"properties":{
            "from":{"type":"string"},"to":{"type":"string"},"effect":{"type":"string","enum":["helps","hinders","unknown"]},
            "quote":{"type":"string","description":"能支持这条关系的一段原文，逐字取自本回合工具返回的内容或用户自己说的话。没有就不写"}}}},
          "remedies":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["factor","via","action"],"properties":{
            "factor":{"type":"string","description":"既妨碍目标又有帮助的因素"},"via":{"type":"string","description":"它帮到的那个因素"},"action":{"type":"string","description":"只去掉妨碍、保留帮助的办法"}}}},
          "protect":{"type":"array","items":{"type":"string"},"description":"改动时不能弄坏的事"}}}
        """);

    private sealed record Link(string From, string To, string Effect, string? Quote = null);
    private sealed record Arguments(string Goal, GraphNode[] Factors, Link[] Links, GraphRemedy[]? Remedies = null, string[]? Protect = null);

    private readonly List<(string Source, string Text)> evidence = [];
    private readonly Dictionary<(string Passage, string Claim), LiupeiRelation> judged = [];
    private int runs;

    public void AddEvidence(string source, string text)
    {
        evidence.Add((source, Squeeze(text)));
        // A record is often JSON whose Chinese is escaped; the model quotes the characters, not the escapes.
        try
        {
            if (JsonNode.Parse(text) is { } json)
                evidence.Add((source, Squeeze(json.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))));
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>The result to record, or what is wrong with the call so that the model can correct it.</summary>
    public async Task<(LiupeiResult? Result, string? Error)> RunAsync(string argumentsJson)
    {
        if (runs >= MaxRuns)
            return (null, $"错误：本回合已经分析过 {MaxRuns} 次，请用现有结果答复用户。");

        Arguments args;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            args = doc.RootElement.Deserialize<Arguments>(WorkerLiupei.StrictJson) ?? throw new DeskError("BAD_INPUT");
        }
        catch (Exception ex) when (ex is JsonException or DeskError)
        {
            return (null, "错误：参数格式不对，请对照字段说明重写。");
        }
        if (args.Goal is null || args.Links is null || args.Factors is null || args.Links.Any(l => l is null) || args.Factors.Any(f => f is null))
            return (null, "错误：因素和关系里不能有空项。");

        // The shape is checked before any cold read or run quota is spent.
        DependencyTable Table(IEnumerable<string> states) => new(
            new GraphNode(GoalId, args.Goal), args.Factors,
            args.Links.Zip(states, (l, state) => new GraphLink(l.From, l.To, l.Effect, state)).ToArray(), 16, args.Remedies, args.Protect);
        try
        {
            DependencyKernel.Parse(JsonSerializer.Serialize(Table(args.Links.Select(_ => "unknown")), WorkerLiupei.StrictJson));
        }
        catch (DeskError)
        {
            return (null, "错误：编号要唯一，只用字母、数字、下划线或连字符；关系两端必须是列出的因素或 goal；名称和办法不超过 80 字。请改好再调用。");
        }
        if (args.Links.All(l => l.To != GoalId))
            return (null, "错误：至少要有一条关系指向 goal。");

        runs++;
        var names = args.Factors.Append(new GraphNode(GoalId, args.Goal)).ToDictionary(n => n.Id, n => n.Name, StringComparer.Ordinal);
        string Name(string id) => names.GetValueOrDefault(id, id);

        var basis = new List<LiupeiBasis>();
        foreach (var link in args.Links)
        {
            var claim = $"「{Name(link.From)}」{(link.Effect == "hinders" ? "妨碍" : link.Effect == "helps" ? "帮助" : "怎样影响")}「{Name(link.To)}」";
            basis.Add(await JudgeAsync(link, claim).ConfigureAwait(false));
        }

        var table = Table(basis.Select(b => b.Status == "confirmed" ? "effective" : "unknown"));
        var fact = DependencyKernel.Run(DependencyKernel.InlineGraphId, $"```liupei-graph\n{JsonSerializer.Serialize(table, WorkerLiupei.StrictJson)}\n```");
        return (new LiupeiResult(Plain(fact), [.. basis]), null);
    }

    private async Task<LiupeiBasis> JudgeAsync(Link link, string claim)
    {
        if (link.Effect == "unknown" || string.IsNullOrWhiteSpace(link.Quote))
            return new(claim, "unquoted");
        var quote = Squeeze(link.Quote);
        if (quote.Length is < 4 or > 400 || Locate(quote) is not { } found)
            return new(claim, "unmatched");

        // The surrounding text goes along, so a quote cannot be cut out of a sentence that says the opposite.
        if (!judged.TryGetValue((found.Passage, claim), out var relation))
        {
            if (judged.Count >= MaxColdReads)
                return new(claim, "limit", quote, found.Source);
            var answer = LiupeiColdRead.Answer(await coldRead(LiupeiColdRead.Policy, LiupeiColdRead.Shown(found.Passage, claim)).ConfigureAwait(false));
            relation = LiupeiReins.Promote(LiupeiRelation.Hypothesis, new(LiupeiPromotionKind.ColdRead, Answer: answer)) ?? LiupeiRelation.Hypothesis;
            judged[(found.Passage, claim)] = relation;
        }
        return new(claim, relation switch
        {
            LiupeiRelation.FactColdRead => "confirmed",
            LiupeiRelation.Refuted => "refuted",
            _ => "unclear"
        }, quote, found.Source);
    }

    private (string Source, string Passage)? Locate(string quote)
    {
        // Search newest evidence first so freshly fetched enterprise records take precedence over earlier user questions.
        for (var i = evidence.Count - 1; i >= 0; i--)
        {
            var (source, text) = evidence[i];
            var at = text.IndexOf(quote, StringComparison.Ordinal);
            if (at < 0)
                continue;
            var from = Math.Max(0, at - PassageMargin);
            return (source, text[from..Math.Min(text.Length, at + quote.Length + PassageMargin)]);
        }
        return null;
    }

    private static string Squeeze(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    /// <summary>The kernel speaks of the user's table; here there is none, so it speaks of the relations listed beside it.</summary>
    private static MethodFact Plain(MethodFact fact)
    {
        static string Say(string text) => text
            .Replace("（表中第 ", "（第 ", StringComparison.Ordinal)
            .Replace("表里没有分开处理", "还没有分开处理", StringComparison.Ordinal)
            .Replace("请在依赖表里补上分开处理的办法", "先想出分开处理的办法", StringComparison.Ordinal);
        return fact with
        {
            Steps = [.. fact.Steps.Select(s => s with { Text = Say(s.Text) })],
            Checks = [.. fact.Checks.Select(Say)],
            Handed = [.. fact.Handed.Select(Say)]
        };
    }
}
