using System.Text;
using Longe.Novel.Production;

namespace Longe.Novel.Production.Local;

/// <summary>
/// 创作契约的**文档正文**渲染（人类可读，不是 memo/指纹用的规范 JSON）。
/// </summary>
/// <remarks>
/// <para>
/// 契约文档（<c>creative-contract</c>）的块内容是作者与经典入口直接阅读的正文，也是
/// 上下文编译器作为“作者硬约束/意图”装入 ContextPack 的来源。它必须是可读中文：
/// 不能把 <see cref="System.Text.Json.JsonSerializer"/> 的默认编码（会把 CJK 写成
/// <c>\uXXXX</c>）塞进正文——那既不可读，也会原样进入上下文。
/// </para>
/// <para>
/// 因此这里只负责“把结构化契约渲染成 Markdown”：每条条款保留**原句**（<see cref="CreativeContractClause.Text"/>
/// 逐字不变），并显式标注条款 id、种类、来源，以及该句是作者原话还是 AI 推断。
/// 规范 JSON（<c>NovelEnvelopeJson.Serialize</c>）仍然只用于 memo、幂等指纹与记录载荷，
/// 不被文档正文复用，避免改变任何既有指纹。
/// </para>
/// <para>
/// 版本行写“契约版本：N（开书选向生成；文档修订号另计）”，**不写**“契约修订：rN”（#1124）：
/// <see cref="CreativeContract.Revision"/> 只在选向时生成一次，而契约文档的修订号会随作者写入
/// （风格校准块等）不断前进；旧写法让审校提示里的 <c>revision=2</c> 与正文“契约修订：r1”
/// 并排出现，真实试写第 3 章复核为此报了一条待确认。
/// </para>
/// </remarks>
public static class NovelContractDocument
{
    /// <summary>把版本化创作契约渲染为文档正文（Markdown，纯文本中文）。</summary>
    /// <param name="contract">契约。</param>
    public static string Render(CreativeContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        var builder = new StringBuilder();
        builder.Append("# 创作契约\n\n");
        builder.Append("- 契约 id：").Append(contract.ContractId).Append('\n');
        builder.Append("- 作品：").Append(contract.BookId).Append('\n');
        builder.Append("- 契约版本：").Append(contract.Revision)
            .Append("（开书选向生成；文档修订号另计）\n");
        builder.Append("- 条款数量：").Append(contract.Clauses.Count).Append("\n\n");

        foreach (var kind in Order)
        {
            var clauses = contract.Clauses.Where(clause => clause.Kind == kind).ToArray();
            if (clauses.Length == 0)
            {
                continue;
            }

            builder.Append("## ").Append(Title(kind)).Append("\n\n");
            foreach (var clause in clauses)
            {
                // 原句逐字保留；来源与“作者原话/AI 推断”另起一行，避免改写作者措辞。
                builder.Append("- ").Append(clause.Text).Append('\n');
                builder.Append("  - 条款：").Append(clause.ClauseId)
                    .Append("；种类：").Append(Code(kind))
                    .Append("；来源：").Append(clause.UserVerbatim ? "作者原话" : "AI 推断")
                    .Append(clause.Origin is { Length: > 0 } origin ? $"（{origin}）" : string.Empty)
                    .Append('\n');
            }

            builder.Append('\n');
        }

        return builder.ToString().TrimEnd() + "\n";
    }

    private static readonly ContractClauseKind[] Order =
    [
        ContractClauseKind.HardConstraint,
        ContractClauseKind.SoftPreference,
        ContractClauseKind.FreeFill,
        ContractClauseKind.DirectionGate,
        ContractClauseKind.PendingDecision,
        ContractClauseKind.AcceptStyleSample,
        ContractClauseKind.RejectStyleSample,
    ];

    private static string Title(ContractClauseKind kind) => kind switch
    {
        ContractClauseKind.HardConstraint => "硬约束（违反即冲突）",
        ContractClauseKind.SoftPreference => "软偏好",
        ContractClauseKind.FreeFill => "可自由补充范围",
        ContractClauseKind.DirectionGate => "方向关卡（需作者拍板）",
        ContractClauseKind.PendingDecision => "待决项",
        ContractClauseKind.AcceptStyleSample => "接受的风格样例",
        ContractClauseKind.RejectStyleSample => "拒绝的风格样例",
        _ => kind.ToString(),
    };

    private static string Code(ContractClauseKind kind) => kind switch
    {
        ContractClauseKind.HardConstraint => "hardConstraint",
        ContractClauseKind.SoftPreference => "softPreference",
        ContractClauseKind.FreeFill => "freeFill",
        ContractClauseKind.DirectionGate => "directionGate",
        ContractClauseKind.PendingDecision => "pendingDecision",
        ContractClauseKind.AcceptStyleSample => "acceptStyleSample",
        ContractClauseKind.RejectStyleSample => "rejectStyleSample",
        _ => kind.ToString(),
    };
}
