namespace Longe.Novel.Production.Local;

/// <summary>
/// 作者排除项与候选概念文本的确定性冲突判定（替代“包含子串就算违反”的误判）。
/// </summary>
/// <remarks>
/// <para>
/// 仅“词出现”不等于违反排除：现实题材候选的世界规则里常写“现实沿海小城，没有超能力”，
/// 而作者排除的正是“超能力”。旧实现做子串匹配，把明确的否定约束判成冲突，导致正常开书被
/// 卡在方向关卡。
/// </para>
/// <para>
/// 本判定按句子/分句切开，只在**出现排除词的那个分句**里看修饰语：
/// 明确否定表达视为“不冲突”，包括（1）否定标记直接修饰排除词（没有/禁止/不使用/不出现/不写/避免/杜绝…）；
/// （2）光杆「不」**紧贴**排除词（“不穿越”）；（3）否定标记后接“普通并列项 + 列表连接符”链
/// （“不写梦境、超能力”“没有魔法与超能力”）；（4）排除词后跟并列单元：
/// 否定单元（“无超自然、无穿越、无巧合性奇迹”），或列表连接符接的普通并列项
/// （“不出现超能力、梦境预言、神秘顾客或癌症奇迹”）。
/// 正向提及一律按冲突/需作者决策处理，包括双重否定与情态前缀（“不是没有超能力”“不得不穿越”
/// “没有禁止穿越”“取消禁止穿越”“无法避免穿越”）、正反问（“要不要穿越”“写不写穿越”“穿不穿越”）
/// 与“别的”= 其他的（“还有别的穿越”）。
/// 这是保守的规则匹配，不声称能证明自然语言语义，也不调用任何模型。
/// </para>
/// </remarks>
public static class NovelExclusionMatcher
{
    /// <summary>排他结论。</summary>
    public enum Verdict
    {
        /// <summary>候选文本里根本没提到该排除项。</summary>
        NotMentioned,

        /// <summary>只以明确否定形式出现（例如“没有超能力”），不算违反。</summary>
        NegatedOnly,

        /// <summary>正向提及，或否定与正向/双重否定并存：必须交给作者决策。</summary>
        Violated,
    }

    /// <summary>可以出现在排除词之前的强否定标记（越靠后越具体，按长度优先匹配）。</summary>
    /// <remarks>
    /// 真实模型写排除项时常用的“不X”动词否定（不出现/不写/不涉及/不依赖/不用/不靠）与强否定
    /// （避免/杜绝/拒绝/绝无/毫无）都在表内。「不」本身不在这里：光杆「不」只在**紧贴**排除词时
    /// 才算否定，见 <see cref="IsNegatedBefore"/>。
    /// </remarks>
    private static readonly string[] NegationsBefore =
    [
        "不使用", "不采用", "不採用", "不允许", "不允許", "不包含", "不包括",
        "不能有", "不会出现", "不會出現", "不得出现", "不得擁有", "不得拥有",
        "没有", "沒有", "禁止", "不含", "不得", "不要", "不可有",
        "排除", "去掉", "不设", "不設", "勿", "别", "別", "无", "無",
        "不出现", "不出現", "不写", "不寫", "不涉及", "不依赖", "不依賴", "不用", "不靠",
        "避免", "杜绝", "杜絕", "拒绝", "拒絕", "绝无", "絕無", "毫无", "毫無",

        // Lead 落地复核 C3：真实输出里最常见的前置否定写法（“世界上不存在超能力”
        // “不会有超能力”“不可能有超能力”“禁用/勿用/严禁超能力”）。
        "不存在", "不会有", "不會有", "不可能有", "禁用", "勿用", "严禁", "嚴禁",
    ];

    /// <summary>
    /// 双重否定/情态前缀：直接出现在否定标记之前时，这次否定被抵掉，语义回到“正向”。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 前 11 个是 origin/main 已有的前缀（“不是没有超能力”“不能没有超能力”）。其余是本轮复核真实
    /// 输出补上的写法：情态/能愿（不得不/不可/不必/没法/无法/难以/难免/没能/未能/不再/不敢/不好/
    /// 不由得/不一定/未必/何尝/未尝）、存在否定（没有/没有人/没人/无人/无一/莫）、
    /// 免于否定（无须/无需/毋须/不需/不需要/不用）与“取消/解除/撤销”。
    /// 命中的否定标记（含光杆「不」）紧前若以这些之一**结尾**，就不豁免：“不得不穿越”“没法不穿越”
    /// “没有禁止穿越”“取消禁止穿越”“无法避免穿越”“没能避免穿越”“不用避免穿越”。
    /// </para>
    /// <para>
    /// 判定一律用“紧前文本是否以它结尾”（<see cref="HasDoubleNegationPrefix"/>），不看窗口里
    /// 任意位置——否则“不必写穿越之外还有穿越”这种句子会被误抵。
    /// </para>
    /// </remarks>
    private static readonly string[] DoubleNegationPrefixes =
    [
        // origin/main 已有的 11 个。
        "不是", "并非", "並非", "绝非", "絕非", "不会", "不會", "不能", "不可能", "绝不", "絕不",

        // 情态/能愿前缀（“不得不穿越”“没法不穿越”“无法避免穿越”“没能避免穿越”“难以避免穿越”）。
        "不得", "不可", "不可以", "不必", "没法", "沒法", "无法", "無法",
        "难以", "難以", "难免", "難免", "没能", "沒能", "未能", "不再",
        "不敢", "不好", "不由得", "不一定", "未必", "何尝", "何嘗", "未尝", "未嘗",

        // 存在否定前缀（“没有人不穿越”“无人不穿越”“没有禁止穿越”）。
        "没有", "沒有", "没有人", "沒有人", "没人", "沒人", "无人", "無人", "无一", "無一", "莫",

        // 免于否定（“不用避免穿越”）与“取消/解除/撤销”（“取消禁止穿越”）。
        "无须", "無須", "无需", "無需", "毋须", "毋需", "不需", "不需要", "不用",
        "取消", "解除", "撤销", "撤銷",

        // 部分量化（Lead 落地复核 C2）：“有人没有超能力”只否定了一部分人，暗示其余人有。
        // 已知副作用（保守方向）：“所有人没有超能力”以「有人」结尾，同样被挡；
        // “所有人都没有超能力”里否定标记「没有」的紧前是「都」，不以任何量化前缀结尾，不受影响。
        "有人", "有些人", "有的人", "一些人", "某些人", "部分人",
        "少数人", "少數人", "多数人", "多數人", "大多数人", "大多數人",
        "大部分人", "很多人", "许多人", "許多人", "不少人",
        "普通人", "常人", "凡人", "一般人",
    ];

    /// <summary>
    /// 否定标记与排除词之间允许出现的连接词（“没有出现超能力”“禁止使用超能力”）。
    /// 出现其它实词说明否定作用在别的成分上（“虽然禁止暴力但要写超能力”），不按否定处理。
    /// </summary>
    private static readonly string[] AllowedConnectors =
    [
        "", "出现", "出現", "使用", "含有", "包含", "设定", "設定", "设置", "設置", "存在",
        "任何", "任何形式的", "这类", "這類", "此类", "此類", "的", "等", "与", "與", "和", "或", "及",
    ];

    /// <summary>可以出现在排除词之后的否定表达（例如“超能力被禁止”）。</summary>
    private static readonly string[] NegationsAfter =
    [
        "是不存在的", "不存在", "不会出现", "不會出現", "不出现", "不出現", "被禁止", "是被禁止的",
        "是被排除的", "被排除", "不允许", "不允許", "是禁止的",
    ];

    /// <summary>单个分句里看修饰语的最大字符窗口（超过即视为说明文字，不参与判定）。</summary>
    private const int Window = 16;

    /// <summary>
    /// 否定表达式之后允许的“紧接段”（收尾）：只有这些才算**完整**的约束表达。
    /// 出现其它内容（“不存在限制”“被禁止但主角偷偷使用”“是不可能的”）说明语义被改写，
    /// 一律交给作者决策，不能仅凭前缀否定就放行。
    /// </summary>
    private static readonly string[] AllowedTails =
    [
        "", "的", "了", "等", "而已", "的世界", "的世界里", "的设定", "的规则",
        "的题材", "的元素", "的内容", "的情节", "的背景下", "之类",
    ];

    /// <summary>
    /// 紧接段上的附加收尾词：`AllowedTails` 之外还允许“等/之类/等等 + 合格普通项”，
    /// 因为真实输出会写“无超能力、穿越等元素”（长符在前）。
    /// </summary>
    private static readonly string[] TailClosers = ["之类", "等等", "等"];

    /// <summary>
    /// 列表连接符：把并列项接起来（“无 A、无 B”“不出现 A、B 或 C”“没有魔法与超能力”）。
    /// 长符在前（“以及”先于“及”、“或者”先于“或”），扫描时按长度优先匹配。
    /// </summary>
    private static readonly string[] ListConnectors = ["以及", "或者", "、", "或", "和", "与", "與", "及"];

    /// <summary>普通并列项的长度上限（字）：超长就是整句说明文字，不是并列的名词项。</summary>
    private const int MaxPlainItemLength = 12;

    /// <summary>
    /// 普通并列项里不允许出现的从句/肯定标记。出现这些就说明这一项改写了语义
    /// （“不出现超能力、主角会飞”“没有魔法、超能力却无处不在”），必须交作者决策。
    /// </summary>
    private static readonly string[] PlainItemForbidden =
    [
        "但", "却", "卻", "而", "然而", "可是", "只是", "不过", "不過", "仍", "还是", "還是",
        "会", "會", "能", "可以", "有", "是", "要", "让", "讓", "使",
        "拥有", "擁有", "获得", "獲得", "变成", "變成", "成为", "成為", "偷偷",
        // “之外/以外/除外/除了/例外”把排除范围改掉了（“禁止超能力与穿越以外的设定”）。
        "之外", "以外", "除外", "除了", "例外",
    ];

    /// <summary>普通并列项内部不允许出现的分句/列举标点：夹了标点就是两个项，不是一个项。</summary>
    private static readonly char[] PlainItemSeparators = ['，', ',', '、', '；', ';', '：', ':'];

    /// <summary>
    /// 判禁止词之前先从普通项里去掉的名词：它们本身含“能/会/有/是/要”等禁止词字符，
    /// 但作为名词不是肯定标记（否则“超能力”“黑社会”永远不可能是合格普通项，
    /// “不出现超能力、穿越”“不写超能力、黑社会或穿越”会被误判成违反）。
    /// 去掉之后仍然含禁止词（“主角能获得能力”⇒“主角能获得”）照样不合格。
    /// </summary>
    private static readonly string[] ExemptNouns =
    [
        "超能力", "能力", "超能", "异能", "異能", "智能", "技能", "潜能", "潛能",
        "本能", "能量", "社会", "社會", "要素", "天使",
    ];

    /// <summary>
    /// 以光杆「不」开头的尾巴单元里，这些固定词不是否定（“不是没有系统”“不断穿越”）。
    /// 长符在前。
    /// </summary>
    private static readonly string[] BareNegationUnitBlockers =
    [
        "不可能", "不过", "不過", "不但", "不仅", "不僅", "不只", "不光", "不止",
        "不断", "不斷", "不停", "不再", "不是", "不能", "不会", "不會",
    ];

    /// <summary>
    /// 判定 <paramref name="text"/> 是否违反 <paramref name="excludedTerm"/>。
    /// </summary>
    /// <param name="text">候选概念的相关文本（世界规则、承诺、冲突等，可含多个句子）。</param>
    /// <param name="excludedTerm">作者明确排除的表述。</param>
    public static Verdict Evaluate(string? text, string excludedTerm)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(excludedTerm))
        {
            return Verdict.NotMentioned;
        }

        var sawMention = false;
        var sawNegated = false;
        foreach (var clause in SplitClauses(text))
        {
            var index = 0;
            while (true)
            {
                var position = clause.IndexOf(excludedTerm, index, StringComparison.OrdinalIgnoreCase);
                if (position < 0)
                {
                    break;
                }

                sawMention = true;
                var before = Before(clause, position);
                var after = After(clause, position + excludedTerm.Length);
                var beforeNegated = IsNegatedBefore(before, excludedTerm, out var doubleNegated);
                var afterMarker = NegationsAfter.FirstOrDefault(marker =>
                    after.StartsWith(marker, StringComparison.Ordinal));
                // 后置否定只吃掉自己的标记，剩下的必须只是收尾（“超能力被禁止”）。
                var remainder = afterMarker is null ? after : after[afterMarker.Length..];
                // 只有“完整、明确”的否定才放行：前后都要收得住（见 AllowedTails）。
                // “超能力不存在限制”“超能力被禁止但主角偷偷使用”“没有超能力是不可能的”
                // 这类改写语义/附加条件的句子一律按正向处理，交作者决策。
                var negated = !doubleNegated && IsCleanTail(remainder)
                    && (beforeNegated || afterMarker is not null);
                if (!negated)
                {
                    return Verdict.Violated;
                }

                sawNegated = true;
                index = position + excludedTerm.Length;
            }
        }

        if (!sawMention)
        {
            return Verdict.NotMentioned;
        }

        return sawNegated ? Verdict.NegatedOnly : Verdict.Violated;
    }

    /// <summary>兼容旧调用的布尔形式：是否构成需要作者决策的冲突。</summary>
    /// <param name="text">候选文本。</param>
    /// <param name="excludedTerm">排除项。</param>
    public static bool Violates(string? text, string excludedTerm)
        => Evaluate(text, excludedTerm) == Verdict.Violated;

    /// <summary>
    /// 排除词之前是否有“作用到它”的否定表达。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 三种“作用到”的形状：（一）否定标记与排除词之间只隔连接词（“没有出现超能力”）或什么都不隔；
    /// （二）光杆「不」紧贴排除词（“不穿越”）——中间隔任何字都不算（“不断穿越”“不只是穿越”
    /// “不能穿越”都不算否定）；（三）标记与排除词之间是“普通并列项 + 列表连接符”链
    /// （“不写梦境、超能力”“没有魔法与超能力”），链里每一项都必须合格（见 <see cref="IsPlainItem"/>）。
    /// </para>
    /// <para>
    /// 命中后回看紧前的文本，三种情况不按否定处理：
    /// （E1）以 <see cref="DoubleNegationPrefixes"/> 之一结尾 —— 双重否定/情态前缀把否定抵掉
    /// （“不是不穿越”“不得不穿越”“没法不穿越”“没有禁止穿越”“取消禁止穿越”“无法避免穿越”）；
    /// （E2）正反问 —— 标记以 不/没/沒 开头且紧前一字等于标记第二个字
    /// （“要不要穿越”“有没有穿越”“写不写穿越”“出不出现超能力”），光杆「不」则比较排除词首字
    /// （“穿不穿越”）；
    /// （E3）标记是“别/別”且空隙以「的」开头 —— 这是“其他的”（“还有别的穿越”），不是否定。
    /// </para>
    /// <para>
    /// 其中两类是**挡住**而不是“跳过”：离排除词最近的那个附着标记如果是正反问或「别的」，
    /// 它预设了排除项存在，所以 `doubleNegated` 也置真——前置否定（“没有别的超能力”）与
    /// 后置否定（“有没有超能力被禁止”“还有别的超能力被禁止”）都救不回来（C1）。
    /// </para>
    /// </remarks>
    /// <param name="before">排除词之前的同分句文本。</param>
    /// <param name="excludedTerm">排除项本身（正反问判定要用它的首字）。</param>
    /// <param name="doubleNegated">是否为双重否定/情态前缀/部分量化前缀，或正反问与「别的」的挡住（语义回到正向）。</param>
    private static bool IsNegatedBefore(string before, string excludedTerm, out bool doubleNegated)
    {
        doubleNegated = false;

        // 光杆「不」只认紧贴：否则“不断穿越”“不只是穿越”“不能穿越”都会被误当否定。
        if (before.EndsWith('不'))
        {
            var prefix = before[..^1];
            if (HasDoubleNegationPrefix(prefix))
            {
                // E1：“不得不穿越”“没法不穿越”“没有人不穿越”。
                doubleNegated = true;
                return true;
            }

            // E2：“穿不穿越”是正反问，不是否定——而且它和双重否定同样“挡住”：
            // 「穿不穿越」预设了“穿”这个选项，后置否定（“穿不穿越被禁止”）也救不回来。
            if (prefix.Length > 0 && excludedTerm.Length > 0 && prefix[^1] == excludedTerm[0])
            {
                doubleNegated = true;
                return true;
            }

            return true;
        }

        var windowStart = Math.Max(0, before.Length - Window);
        var best = -1;
        var blockedAt = -1;
        foreach (var marker in NegationsBefore)
        {
            var index = before.LastIndexOf(marker, StringComparison.Ordinal);
            while (index >= windowStart)
            {
                var middle = before[(index + marker.Length)..];
                if (AttachesToTerm(middle)
                    && (IsOtherBie(marker, middle) || IsQuestionEcho(before[..index], marker)))
                {
                    // 正反问（E2）与「别的」（E3）预设排除项存在，只记“挡住”的位置，
                    // 不当成一次否定：离排除词最近的附着若是它们，前置、后置否定都不能放行。
                    blockedAt = Math.Max(blockedAt, index);
                    index = index <= windowStart ? -1 : before.LastIndexOf(marker, index - 1, StringComparison.Ordinal);
                    continue;
                }

                if (AttachesToTerm(middle))
                {
                    if (index > best)
                    {
                        best = index;
                    }

                    break;
                }

                index = index <= windowStart ? -1 : before.LastIndexOf(marker, index - 1, StringComparison.Ordinal);
            }
        }

        if (blockedAt > best)
        {
            doubleNegated = true;
            return true;
        }

        if (best < 0)
        {
            return false;
        }

        doubleNegated = HasDoubleNegationPrefix(before[..best]);
        return true;
    }

    /// <summary>标记之前是否紧接一个双重否定/情态前缀（“不是/并非/不能/不会/没有/取消/无法…”）。</summary>
    private static bool HasDoubleNegationPrefix(string prefix)
        => DoubleNegationPrefixes.Any(candidate => prefix.EndsWith(candidate, StringComparison.Ordinal));

    /// <summary>
    /// 正反问（E2）：标记以 不/没/沒 开头，且紧前一个字正好是标记的第二个字
    /// （“要不要”“有没有”“写不写”“出不出现”“用不用”）。
    /// 这种重复是提问、预设了排除项存在，因此不是否定，而且**挡住**整次出现
    /// （“有没有超能力被禁止”仍是正向提及，见 <see cref="IsNegatedBefore"/>）。
    /// </summary>
    private static bool IsQuestionEcho(string prefix, string marker)
        => marker.Length >= 2
            && marker[0] is '不' or '没' or '沒'
            && prefix.Length > 0
            && prefix[^1] == marker[1];

    /// <summary>
    /// “别的/別的”（E3）是“其他的”，不是否定：“还有别的穿越”说的是别的元素里有穿越。
    /// 与正反问同理，它预设排除项存在，所以也**挡住**整次出现（“还有别的超能力被禁止”）。
    /// </summary>
    private static bool IsOtherBie(string marker, string middle)
        => marker is "别" or "別" && middle.StartsWith('的');

    /// <summary>
    /// 否定标记与排除词之间的空隙是否仍让否定作用到排除词上：只隔连接词、什么都不隔，
    /// 或是一段「普通并列项 + 列表连接符」链（“不写梦境、超能力”“没有魔法与超能力”）。
    /// </summary>
    private static bool AttachesToTerm(string middle)
        => middle.Length == 0
            || AllowedConnectors.Contains(middle, StringComparer.Ordinal)
            || IsPlainItemChain(middle);

    /// <summary>
    /// 把 <paramref name="chain"/> 从右往左解成零个或多个「普通并列项 + 列表连接符」。
    /// 至少要有一个组（空串由调用方先处理），因此“梦境、”“魔法与”命中，而“暴力但要写”不命中。
    /// 只认 <see cref="ListConnectors"/>：逗号类不接前置链（“没有魔法，科技与超能力”里
    /// 「没有」管不到「超能力」），单元也必须是合格的普通并列项（否定单元不重复算）。
    /// </summary>
    private static bool IsPlainItemChain(string chain)
    {
        if (chain.Length == 0)
        {
            return true;
        }

        foreach (var connector in ListConnectors)
        {
            if (chain.Length <= connector.Length ||
                !chain.EndsWith(connector, StringComparison.Ordinal))
            {
                continue;
            }

            var beforeConnector = chain[..^connector.Length];
            var maxLength = Math.Min(beforeConnector.Length, MaxPlainItemLength);
            for (var length = maxLength; length >= 1; length--)
            {
                var item = beforeConnector[(beforeConnector.Length - length)..];
                if (IsPlainItem(item) && IsPlainItemChain(beforeConnector[..^length]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 排除词之后的尾巴是否构成**完整**的否定表达。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 尾巴 = 紧接排除词的那一段（<see cref="IsCleanImmediate"/>，含空）+ 零个或多个并列单元，
    /// 单元之间用连接符切开，规则按连接符分两类：
    /// </para>
    /// <list type="bullet">
    /// <item>逗号类（<c>，</c>／<c>,</c>）：只接“否定单元”（“无穿越，无系统”）；</item>
    /// <item>列表类（<c>、</c>／<c>或</c>／<c>和</c>／<c>与</c>／<c>與</c>／<c>及</c>／<c>以及</c>／<c>或者</c>）：
    /// 还接普通并列项（“不出现超能力、梦境预言、神秘顾客或癌症奇迹”），
    /// 普通项须不超过 <see cref="MaxPlainItemLength"/> 字且不含 <see cref="PlainItemForbidden"/> 里的
    /// 从句/肯定标记，最后一项可以带一个 <see cref="AllowedTails"/> 收尾（“梦境等”）。</item>
    /// </list>
    /// <para>
    /// “否定单元”不是“以否定标记开头”就算：标记/光杆「不」之后必须只剩可选连接词 + 合格普通项
    /// （见 <see cref="IsNegationUnit"/>），所以“无巧合性奇迹”“无系统”“不作梦”是否为否定单元，
    /// 而“无奈主角却能回到过去”“无处不在的是人心”“不是没有系统”都不是。
    /// </para>
    /// <para>
    /// 零个单元时与 NV-009 的收紧规则完全一致。刻意保留的保守边界：普通项里出现“会/是/有/但/却/偷偷…”
    /// 一律不完整（“不出现超能力、主角会飞”“没有魔法、超能力却无处不在”）；“无穿越、有穿越的设定”里
    /// 第二次出现的排除词不会被尾巴吞掉，由外层循环对那一次出现单独判定。
    /// </para>
    /// </remarks>
    private static bool IsCleanTail(string after)
    {
        // 句末标点先剥掉；连接符**不能**在这里剥掉——它就是并列单元的边界。
        var tail = after.TrimStart(' ', '\t', '。', '.', '：', ':');
        tail = tail.TrimEnd(' ', '\t', '，', ',', '、', '；', ';', '。', '.');
        var units = SplitTailUnits(tail);
        if (!IsCleanImmediate(units[0].Text))
        {
            return false;
        }

        for (var index = 1; index < units.Count; index++)
        {
            var (separator, unit) = units[index];
            if (!IsTailUnitOk(separator, unit))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 紧接排除词的那一段是否是允许的收尾：<see cref="AllowedTails"/> 里的收尾，或者
    /// “等/之类/等等 + 合格普通项”（“无超能力、穿越等元素”“…等元素”）。
    /// </summary>
    private static bool IsCleanImmediate(string immediate)
        => AllowedTails.Contains(immediate, StringComparer.Ordinal)
            || TailClosers.Any(closer =>
                immediate.Length > closer.Length
                && immediate.StartsWith(closer, StringComparison.Ordinal)
                && IsPlainItem(immediate[closer.Length..]));

    /// <summary>
    /// 按连接符把尾巴切成“紧接段 + 后续单元”，并记下每个单元前面的连接符（首个单元记空串）。
    /// 列表连接符按长度优先匹配（“以及”先于“及”）；<c>，</c>／<c>,</c> 是逗号类。
    /// </summary>
    private static List<(string Separator, string Text)> SplitTailUnits(string tail)
    {
        var units = new List<(string Separator, string Text)>();
        var separator = string.Empty;
        var current = new System.Text.StringBuilder();
        var index = 0;
        while (index < tail.Length)
        {
            string? connector;
            if (tail[index] is '，' or ',')
            {
                connector = tail[index].ToString();
            }
            else
            {
                connector = ListConnectors.FirstOrDefault(candidate =>
                    index + candidate.Length <= tail.Length &&
                    string.CompareOrdinal(tail, index, candidate, 0, candidate.Length) == 0);
            }

            if (connector is null)
            {
                current.Append(tail[index]);
                index++;
                continue;
            }

            units.Add((separator, current.ToString()));
            current.Clear();
            separator = connector;
            index += connector.Length;
        }

        units.Add((separator, current.ToString()));
        return units;
    }

    /// <summary>尾巴里的一个单元是否合格：逗号类只接否定单元，列表类还接普通并列项。</summary>
    private static bool IsTailUnitOk(string separator, string unit)
        => IsNegationUnit(unit)
            || (separator is not ("，" or ",") && IsPlainItem(unit));

    /// <summary>
    /// 尾巴里的一个单元是否是“否定单元”：否定标记或光杆「不」，后面只跟可选连接词 + 合格普通项。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 只“以否定标记开头”不够：那样“无处不在的是人心”（以「无」开头）、“无奈主角却能回到过去”
    /// 都会被当成否定单元，把“无穿越，无处不在的是人心”这种改写了语义的句子误放行。
    /// 这里要求标记之后剩下的部分能读成“可选连接词 + 合格普通项”（“无巧合性奇迹”“无系统”
    /// “不出现超能力”“不作梦”），否则不算否定单元。
    /// </para>
    /// <para>
    /// “不过/不過/不但/不仅/不僅/不只/不光/不止/不断/不斷/不停/不再/不是/不能/不会/不會/不可能”
    /// 是固定词，不是否定（见 <see cref="BareNegationUnitBlockers"/>）。
    /// </para>
    /// </remarks>
    private static bool IsNegationUnit(string unit)
    {
        foreach (var marker in NegationsBefore)
        {
            if (unit.StartsWith(marker, StringComparison.Ordinal)
                && IsNegationUnitShape(unit[marker.Length..]))
            {
                return true;
            }
        }

        return unit.StartsWith('不')
            && !BareNegationUnitBlockers.Any(blocker => unit.StartsWith(blocker, StringComparison.Ordinal))
            && IsNegationUnitShape(unit[1..]);
    }

    /// <summary>否定标记/光杆「不」之后的剩余部分：空串，或“可选连接词 + 合格普通项”。</summary>
    private static bool IsNegationUnitShape(string rest)
    {
        if (rest.Length == 0)
        {
            return true;
        }

        foreach (var connector in AllowedConnectors)
        {
            if (connector.Length == 0 || connector.Length >= rest.Length ||
                !rest.StartsWith(connector, StringComparison.Ordinal))
            {
                continue;
            }

            if (IsPlainItem(rest[connector.Length..]))
            {
                return true;
            }
        }

        return IsPlainItem(rest);
    }

    /// <summary>
    /// 普通并列项是否合格：不超过 <see cref="MaxPlainItemLength"/> 字、内部不含分句标点
    /// （<see cref="PlainItemSeparators"/>）、去掉名词（<see cref="ExemptNouns"/>）后不含
    /// <see cref="PlainItemForbidden"/> 里的从句/肯定标记；最后一项允许带一个
    /// <see cref="AllowedTails"/> 收尾（“梦境等”“梦境之类”）。
    /// </summary>
    private static bool IsPlainItem(string item)
    {
        if (IsPlainItemCore(item))
        {
            return true;
        }

        foreach (var tail in AllowedTails)
        {
            if (tail.Length == 0 || item.Length <= tail.Length ||
                !item.EndsWith(tail, StringComparison.Ordinal))
            {
                continue;
            }

            if (IsPlainItemCore(item[..^tail.Length]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPlainItemCore(string item)
    {
        if (item.Length is 0 or > MaxPlainItemLength
            || item.AsSpan().IndexOfAny(PlainItemSeparators) >= 0)
        {
            return false;
        }

        var stripped = RemoveExemptNouns(item);
        // 去掉名词后为空的项（“超能力”“要素”“黑社会”⇒“黑”）没有禁止词，算合格普通项：
        // 名词本身不是肯定标记，判禁止词之前先剥掉（“主角能获得能力”⇒“主角能获得”照样不合格）。
        return !PlainItemForbidden.Any(word => stripped.Contains(word, StringComparison.Ordinal));
    }

    /// <summary>把 <see cref="ExemptNouns"/> 里的名词从普通项里去掉，再判禁止词。</summary>
    private static string RemoveExemptNouns(string item)
    {
        foreach (var noun in ExemptNouns)
        {
            if (item.Contains(noun, StringComparison.Ordinal))
            {
                item = item.Replace(noun, string.Empty, StringComparison.Ordinal);
            }
        }

        return item;
    }

    private static string Before(string clause, int position)
        => position == 0 ? string.Empty : clause[..position];

    private static string After(string clause, int position)
        => position >= clause.Length ? string.Empty : clause[position..];

    /// <summary>按句末/分句标点与换行切分，保持原文顺序（不做改写）。</summary>
    private static IEnumerable<string> SplitClauses(string text)
    {
        var current = new System.Text.StringBuilder();
        foreach (var character in text)
        {
            if (character is '。' or '！' or '？' or '；' or ';' or '!' or '?' or '\n' or '\r')
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                continue;
            }

            current.Append(character);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }
}
