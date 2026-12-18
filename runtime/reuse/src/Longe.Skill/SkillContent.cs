using Longe.LocalStorage;

namespace Longe.Skill;

/// <summary>完整不可变 Skill 内容；正文与资源来自同一版本，资源读取不接触主机路径。</summary>
public sealed class SkillContent
{
    /// <summary>创建内容快照。</summary>
    /// <param name="snapshot">包含 SKILL.md 的完整内容树。</param>
    public SkillContent(LocalContentSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Snapshot = snapshot;
        Body = SkillDocument.Parse(snapshot.ReadText("SKILL.md")).Body;
    }

    /// <summary>完整内容树，所有读取均返回副本。</summary>
    public LocalContentSnapshot Snapshot { get; }

    /// <summary>去除 frontmatter 的正文。</summary>
    public string Body { get; }

    /// <summary>完整内容树的版本摘要。</summary>
    public string Revision => Snapshot.Digest;
}
