namespace Longe.Skill.Library;

/// <summary>一个已知的全局技能安装入口。</summary>
/// <param name="Provider">安装工具名称。</param>
/// <param name="Location">安装入口的绝对路径，可能是链接。</param>
public sealed record SkillDiscoveryLocation(string Provider, string Location);

/// <summary>R-13。单份文档的估算和固定标签，不含原文或模型建议。</summary>
public sealed record SkillReviewFacts(int EstimatedTokens, int RepeatedTokens, IReadOnlyList<string> Signals);

/// <summary>只读发现的技能；Location 已解析安装入口链接，导入时仍须重新验证完整内容。</summary>
/// <param name="Name">来源目录名，作为导入名称建议。</param>
/// <param name="Title">文档标题。</param>
/// <param name="Description">有界描述。</param>
/// <param name="Location">实际来源目录。</param>
/// <param name="Installations">指向同一来源的已知安装入口。</param>
/// <param name="Identity">与中央库一致的来源身份，包括宿主路径的大小写语义。</param>
/// <param name="Declared">文档自己声明的 <c>name</c>；没有时是 null。</param>
/// <param name="DocumentDigest">R-11。发现时同一份原始 SKILL.md 的 SHA-256，供按标识读取时重新核对。</param>
/// <param name="FolderIdentity">R-9。发现时捕获的目录身份摘要，同一路径换过文件夹时旧操作失效。</param>
/// <param name="Review">R-13。仅为本机技能审查计算。</param>
public sealed record DiscoveredSkill(string Name, string Title, string Description, string Location, IReadOnlyList<SkillDiscoveryLocation> Installations, string Identity,
    string? Declared = null, string? DocumentDigest = null, string? FolderIdentity = null, SkillReviewFacts? Review = null);

/// <summary>不能读取的安装入口或已触发的扫描边界；不影响其余可读取来源。</summary>
/// <param name="Location">相关目录。</param>
/// <param name="Message">可展示的原因。</param>
/// <param name="Kind">原因的种类；界面按它写说明，不解析 <paramref name="Message"/>。</param>
public sealed record SkillDiscoveryIssue(string Location, string Message, SkillDiscoveryTrouble Kind = SkillDiscoveryTrouble.Unreadable);

/// <summary>安装入口没有列出来的原因种类。</summary>
public enum SkillDiscoveryTrouble
{
    /// <summary>打不开，或读到一半变了。</summary>
    Unreadable,
    /// <summary>有 SKILL.md，但内容或开头的声明读不懂。</summary>
    Malformed,
    /// <summary>目录太深，没有往下找。</summary>
    Deep,
    /// <summary>到了扫描上限，后面的没有找。</summary>
    Limit,
}

/// <summary>全局安装的只读观察，不表示已入库或已启用。</summary>
/// <param name="Skills">按实际来源去重的技能。</param>
/// <param name="Issues">未能完整扫描的原因。</param>
public sealed record SkillDiscoverySnapshot(IReadOnlyList<DiscoveredSkill> Skills, IReadOnlyList<SkillDiscoveryIssue> Issues);

/// <summary>全局技能的只读正文快照；不含 frontmatter，不导入或启用。</summary>
/// <param name="Title">技能显示名称。</param>
/// <param name="Markdown">经过安全读取的 Markdown 正文。</param>
public sealed record SkillDocumentPreview(string Title, string Markdown);
