using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Longe.Skill;

/// <summary>Skill 文档的声明元数据与正文，供本地和 managed provider 共用。</summary>
public sealed class SkillDocument
{
    private SkillDocument(string body, Dictionary<string, string> metadata)
    {
        Body = body;
        _metadata = metadata;
    }
    private readonly Dictionary<string, string> _metadata;

    /// <summary>去除 frontmatter 的正文。</summary>
    public string Body { get; }

    /// <summary>
    /// frontmatter 是否同时声明了非空的 <c>name</c> 与 <c>description</c>（对齐 dsh <c>parseSkillFile</c> 的前置条件）。
    /// project 根用这条门槛把"无声明文件"挡在 catalog 之外：没有声明时 <see cref="Summarize"/> 会把正文首行当作
    /// description 送进模型每轮可见的 catalog，而仓库可以提交任意链接指向被 gitignore 的 <c>.env</c>。
    /// </summary>
    public bool HasRequiredDeclaration =>
        _metadata.TryGetValue("name", out var name) && !string.IsNullOrWhiteSpace(name)
        && _metadata.TryGetValue("description", out var description) && !string.IsNullOrWhiteSpace(description);

    /// <summary>文档自己声明的 <c>name</c>，去掉首尾空白；没有或为空时是 null。</summary>
    public string? Name => Declared("name");

    /// <summary>文档自己声明的 <c>description</c>，去掉首尾空白；没有或为空时是 null。</summary>
    public string? Description => Declared("description");

    /// <summary>文档自己声明的版本：<c>version</c>，没有时取 <c>metadata.version</c>；都没有或为空时是 null。</summary>
    public string? Version => Declared("version") ?? Declared(MetadataVersion);

    private const string MetadataVersion = "metadata\0version";

    private string? Declared(string key)
        => _metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    /// <summary>解析文档声明；不执行模板、脚本或 hooks。</summary>
    /// <param name="text">完整 SKILL.md 文本。</param>
    /// <returns>解析后的文档。</returns>
    public static SkillDocument Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('\uFEFF');
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal)) return new(normalized, metadata);
        var end = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (end < 0) throw new InvalidDataException("Skill frontmatter has no closing delimiter.");
        var after = end + 4;
        if (after < normalized.Length && normalized[after] != '\n')
            throw new InvalidDataException("Skill frontmatter has an invalid closing delimiter.");
        var yaml = new YamlStream();
        try
        {
            yaml.Load(new StringReader(normalized[4..end]));
            if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode mapping)
                throw new InvalidDataException("Skill frontmatter must be one mapping.");
            foreach (var (key, value) in mapping.Children)
            {
                if (key is not YamlScalarNode { Value: { } name })
                    throw new InvalidDataException("Skill frontmatter keys must be scalar names.");
                // 同一键（不区分大小写）重复声明是内容无效，不是编程错误：转成 InvalidDataException，
                // 让发现层按"跳过该技能"处理，而不是让 Dictionary 的 ArgumentException 漏成整轮失败。
                if (value is YamlScalarNode { Value: { } scalar })
                {
                    if (!metadata.TryAdd(name, scalar))
                        throw new InvalidDataException($"Skill frontmatter declares '{name}' more than once.");
                }
                else if (value is YamlMappingNode nested && name.Equals("metadata", StringComparison.OrdinalIgnoreCase))
                {
                    if (nested.Children.TryGetValue(new YamlScalarNode("version"), out var version) && version is YamlScalarNode { Value: { } written })
                        metadata[MetadataVersion] = written;
                }
                else if (name.ToLowerInvariant() is "invocation" or "disable-model-invocation" or "user-invocable" or "rank" or "title" or "name" or "description")
                    throw new InvalidDataException($"Skill '{name}' must be a scalar value.");
            }
        }
        catch (Exception exception) when (exception is YamlException or InvalidOperationException)
        {
            // YamlDotNet 对某些畸形输入（例如未闭合的 flow sequence）从 scanner 抛 InvalidOperationException
            // 而不是 YamlException；两者都只是内容无效，统一转成 InvalidDataException，不让它冒充编程错误。
            throw new InvalidDataException("Skill frontmatter is malformed.", exception);
        }
        return new(normalized[after..].TrimStart('\n'), metadata);
    }

    /// <summary>为指定 alias 和 provider 构造纯摘要。</summary>
    /// <param name="id">运行时 alias。</param>
    /// <param name="provider">提供者标识。</param>
    /// <returns>可公开进入 catalog 的摘要。</returns>
    public SkillSummary Summarize(string id, string provider)
    {
        var policy = _metadata.GetValueOrDefault("invocation") switch
        {
            null or "both" => SkillInvocationPolicy.Both,
            "model" => SkillInvocationPolicy.ModelOnly,
            "user" => SkillInvocationPolicy.UserOnly,
            "disabled" => SkillInvocationPolicy.Disabled,
            _ => throw new InvalidDataException("Unknown Skill invocation policy.")
        };
        var model = policy is SkillInvocationPolicy.Both or SkillInvocationPolicy.ModelOnly;
        var user = policy is SkillInvocationPolicy.Both or SkillInvocationPolicy.UserOnly;
        model &= !Boolean("disable-model-invocation", false);
        user &= Boolean("user-invocable", true);
        policy = (model, user) switch
        {
            (true, true) => SkillInvocationPolicy.Both,
            (true, false) => SkillInvocationPolicy.ModelOnly,
            (false, true) => SkillInvocationPolicy.UserOnly,
            _ => SkillInvocationPolicy.Disabled
        };
        var firstLine = Body.Split('\n', 2)[0].Trim();
        return new(id, _metadata.GetValueOrDefault("title") ?? _metadata.GetValueOrDefault("name") ?? id,
            _metadata.GetValueOrDefault("description") ?? (firstLine.Length == 0 ? "(no description)" : firstLine),
            int.TryParse(_metadata.GetValueOrDefault("rank"), out var rank) ? rank : 100, provider, policy);
    }

    private bool Boolean(string name, bool fallback)
        => !_metadata.TryGetValue(name, out var text) ? fallback
            : bool.TryParse(text, out var value) ? value
            : throw new InvalidDataException($"Skill '{name}' must be a boolean.");
}
