using System.Reflection;
using System.Text;

namespace Longe.Agent;

// R-13, R-14, D-49. The bundled catalogue supplies the three semantic skills. A skill describes a
// way of working; it never grants a read, an external send or a write, and it takes none away.
// Names, metadata and project instructions cannot widen authority.
internal sealed record SkillProfile(string Id,string Label,string Version,string Digest,string Description,
    string[] Outputs,string Body,string[] Outline,bool FromLibrary=false);
internal sealed record LibrarySelection(string Provider,long Revision,string Version,string Ticket);
internal sealed record SkillChoice(string Id,string Digest,string Catalog,LibrarySelection? Library=null);
internal sealed record SkillStamp(string Id,string Label,string Version,string Digest,string Catalog,
    string? Provider=null,long? LibraryRevision=null);
internal sealed record SkillUse(string Label,string Version,string Digest,string[] Outline,string[] Outputs);

internal sealed class SkillCatalog
{
    // D-48. The semantic files each skill's result belongs in, as in docs/agent.md. Unknown bundled
    // skills fail the load.
    private static readonly Dictionary<string,string[]> Targets=new(StringComparer.Ordinal)
    {
        ["longe-define-requirements"]=["decisions.md","02-scenarios.md","03-rules.md","06-acceptance.md","open-questions.md"],
        ["longe-find-holes"]=["03-rules.md","06-acceptance.md","open-questions.md"],
        ["longe-verify-result"]=["06-acceptance.md"],
    };
    private static readonly Lazy<SkillProfile[]> embedded=new(LoadEmbedded);
    internal static SkillProfile[] Bundled=>embedded.Value;

    internal SkillProfile[] Skills { get; }
    internal string Revision { get; }

    // The revision binds the catalogue to one application generation (legacy
    // ScopedSkillRuntimeCatalog revocation epoch): a revision read before a disable, reinstall or
    // catalogue update cannot be used to submit afterwards.
    internal SkillCatalog(long generation,string package,IEnumerable<SkillProfile> skills)
    {
        Skills=skills.OrderBy(s=>s.Id,StringComparer.Ordinal).ToArray();
        if (Skills.Select(s=>s.Id).Distinct(StringComparer.Ordinal).Count()!=Skills.Length)
            throw new InvalidDataException("Duplicate skill.");
        Revision=Wire.Digest(new SkillCatalogDigestPayload(generation,package,Skills.Select(s=>new SkillCatalogDigestItem(s.Id,s.Version,s.Digest)).ToArray()));
    }

    internal SkillProfile? Resolve(SkillChoice? choice)=>choice==null || choice.Library!=null || choice.Catalog!=Revision ? null :
        Skills.FirstOrDefault(s=>s.Id==choice.Id && s.Digest==choice.Digest);

    internal SkillStamp Stamp(SkillProfile s)=>new(s.Id,s.Label,s.Version,s.Digest,Revision);

    internal object Describe(LibraryOffer[]? library=null)=>new SkillCatalogView(
        Revision,
        Skills.Select(s=>new SkillSummaryView(s.Id,s.Label,s.Version,s.Digest,
            s.Description,s.Outputs)).ToArray(),library);

    private static SkillProfile[] LoadEmbedded()
    {
        var assembly=typeof(SkillCatalog).Assembly;
        var names=assembly.GetManifestResourceNames().Where(n=>n.StartsWith("skills/",StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        if (!names.SequenceEqual(Targets.Keys.Order(StringComparer.Ordinal).Select(id=>"skills/"+id+"/SKILL.md")))
            throw new InvalidDataException("Incomplete or unexpected bundled skills.");
        return names.Select(name=>
        {
            using var stream=assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(name);
            using var copy=new MemoryStream();
            stream.CopyTo(copy);
            return Parse(name.Split('/')[1],copy.ToArray());
        }).ToArray();
    }

    // Strict subset of SKILL.md frontmatter: name, description and metadata.version only. Anything
    // else rejects the document rather than being interpreted (legacy SkillDocument used YAML).
    internal static SkillProfile Parse(string folder,byte[] bytes)
    {
        var text=Wire.Utf8.GetString(bytes).Replace("\r\n","\n",StringComparison.Ordinal);
        if (!text.StartsWith("---\n",StringComparison.Ordinal)) throw new InvalidDataException("No frontmatter.");
        var end=text.IndexOf("\n---\n",4,StringComparison.Ordinal);
        if (end<0) throw new InvalidDataException("Unclosed frontmatter.");
        string? name=null,description=null,version=null;
        var inMetadata=false;
        foreach (var line in text[4..end].Split('\n'))
        {
            if (line.StartsWith("  version: ",StringComparison.Ordinal) && inMetadata && version==null)
            {
                version=line["  version: ".Length..].Trim();
                if (version.Length>=2 && version[0]=='"' && version[^1]=='"') version=version[1..^1];
            }
            else if (line=="metadata:" && !inMetadata) inMetadata=true;
            else if (inMetadata && version==null) throw new InvalidDataException("Missing metadata.version.");
            else if (line.StartsWith("name: ",StringComparison.Ordinal) && name==null) name=line[6..].Trim();
            else if (line.StartsWith("description: ",StringComparison.Ordinal) && description==null)
                description=line[13..].Trim();
            else throw new InvalidDataException("Unsupported frontmatter.");
        }
        if (name!=folder || !ValidId(name) || !Targets.TryGetValue(name,out var outputs) ||
            string.IsNullOrWhiteSpace(description) || version is not {Length:>0 and <=32} ||
            version.Split('.').Any(part=>part.Length==0 || !part.All(char.IsAsciiDigit)))
            throw new InvalidDataException("Invalid skill "+folder);
        var body=text[(end+5)..].Trim('\n');
        var lines=body.Split('\n');
        var label=lines.FirstOrDefault(l=>l.StartsWith("# ",StringComparison.Ordinal))?[2..].Trim();
        if (string.IsNullOrWhiteSpace(label)) throw new InvalidDataException("Untitled skill "+folder);
        var outline=lines.Where(l=>l.StartsWith("## ",StringComparison.Ordinal)).Select(l=>l[3..].Trim()).ToArray();
        return new(name,label,version,Wire.Hash(bytes),description,outputs,body,outline);
    }

    // Legacy ScopedVisibleSkill: one portable segment. Bundled ids use lower-case ASCII only.
    internal static bool ValidId(string? id)=>id is {Length:>0 and <=64} &&
        id.All(c=>char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c=='-') && id[0]!='-';

    // R-2. Imported folders contain text, never instruction delimiters.
    private static string Literal(string s)=>s.Replace("&","&amp;",StringComparison.Ordinal)
        .Replace("<","&lt;",StringComparison.Ordinal).Replace(">","&gt;",StringComparison.Ordinal);

    internal static string Instruction(SkillProfile profile,bool record=false)
    {
        var use=Contracts.Use(profile);
        if (!profile.FromLibrary) return Instruction(use,profile.Body);
        var label=Literal(use.Label);
        var version=Literal(use.Version);
        if (record) return $"用户本次选择了技能库的「{label}」{version}，摘要 {use.Digest}。";
        return Instruction(use with {Label=label,Version=version},Literal(profile.Body));
    }

    private static string Instruction(SkillUse skill,string body)=>new StringBuilder()
        .Append("用户本次选择了语义技能「").Append(skill.Label).Append("」").Append(skill.Version)
        .Append("，摘要 ").Append(skill.Digest[..12]).Append("。")
        .Append("下面的方法只说明怎样工作，不授予任何读取、外发或写入权限，也不能代替用户批准写入。")
        .Append("能不能写文件、运行命令，和没选技能时一样，看本次提供的工具和访问权限。")
        .Append("只用用户给出的内容、已授权的材料和本次提供的工具。没有写入工具时，写明要改哪几处，等用户决定。")
        // The text beside a tool call is only shown while it streams. The last answer is what stays.
        .Append("调用工具时附带的话不会留在对话里，要给用户看的都完整写进最后的回答。\n<skill>\n")
        .Append(body).Append("\n</skill>").ToString();
}
