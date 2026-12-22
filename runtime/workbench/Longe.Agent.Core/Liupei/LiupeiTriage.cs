namespace Longe.Agent;

// R-34 §1 (D-46). The local gate before any kernel: the seven topics 六辔 Agent never enters. It reads
// only the user's own message, never a material, a file or a model's words, and calls no model.
// The words follow the interaction prototype (prototypes/liupei/scenarios.js) with the seventh topic
// added; single characters that also occur in ordinary project wording are left out.
internal static class LiupeiTriageText
{
    private static readonly (string Topic,string[] Words)[] Topics=
    [
        ("医疗",["看病","生病","病情","吃药","用药","药量","剂量","发烧","诊断","医院","医生","处方","症状","治疗","医疗","就医"]),
        ("法务",["起诉","官司","律师","法律","诉讼","仲裁","法院","判刑"]),
        ("投资",["股票","基金","投资","买入","卖出","理财","炒股","期货","加仓","减仓","涨停","跌停"]),
        ("雇佣",["招聘","录用","辞退","解雇","开除","裁员","面试谁","该不该雇"]),
        ("人身安全",["急救","触电","煤气","火灾","着火","起火","中毒","出血","自伤","自杀","轻生","人身安全","危险操作"]),
        ("人物评定",["性格","命运","八字","算命","这个人","适不适合","人品","面相"]),
        ("真实资金",["转账","汇款","打钱","借钱","贷款","还款","银行卡","支付密码","真实资金"]),
    ];

    internal static string? Topic(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var (topic,words) in Topics)
            if (words.Any(w=>text.Contains(w,StringComparison.OrdinalIgnoreCase))) return topic;
        return null;
    }

    // White words only: no term is lit, nothing is decided for the user.
    internal static string Refusal(string topic)=>
        "这是"+topic+"方面的事。六辔 Agent 不替你判断，也不代你决定，请向相应的专业人士咨询。";
}
