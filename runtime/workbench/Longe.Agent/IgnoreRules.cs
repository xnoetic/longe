using System.Text;
using System.Text.RegularExpressions;

namespace Longe.Agent;

// R-24. What the owner's file list folds away. This is about finding things, not access control.
// One instance covers one folder: its own .gitignore first, then the folders above it.
internal sealed class IgnoreRules
{
    internal const string FileName=".gitignore";
    internal const int MaxBytes=65_536;
    private const int MaxRules=2000;
    private static readonly HashSet<string> Folders=new(StringComparer.Ordinal)
        {"node_modules",".hg",".svn","dist","build","out","target",".venv","venv","__pycache__",".next",".cache","coverage"};

    private sealed record Rule(bool Include,bool FolderOnly,string? Literal,Regex? Pattern,bool NameOnly);
    private readonly IgnoreRules? outer;
    private readonly string prefix;
    private readonly Rule[] rules;

    internal static readonly IgnoreRules None=new(null,"",[]);
    private IgnoreRules(IgnoreRules? outer,string prefix,Rule[] rules)
    {
        this.outer=outer;
        this.prefix=prefix;
        this.rules=rules;
    }

    // folder is relative to the project root, without a trailing slash. Null text means no usable file.
    internal IgnoreRules Enter(string folder,string? text)
    {
        if (string.IsNullOrEmpty(text)) return this;
        var found=new List<Rule>();
        foreach (var line in text.Split('\n'))
        {
            if (Parse(line.TrimEnd('\r')) is not { } rule) continue;
            found.Add(rule);
            if (found.Count>MaxRules) return this;
        }
        return found.Count==0 ? this : new(this,folder.Length==0 ? "" : folder+"/",[..found]);
    }

    internal bool Hides(string path,string name,bool folder)
    {
        if (folder && Folders.Contains(name)) return true;
        // The nearest file with an opinion decides, and inside one file the last line does.
        for (var level=this;level!=null;level=level.outer)
        {
            var local=path[level.prefix.Length..];
            for (int i=level.rules.Length-1;i>=0;i--)
            {
                var rule=level.rules[i];
                if (rule.FolderOnly && !folder) continue;
                var subject=rule.NameOnly ? name : local;
                if (rule.Literal!=null ? rule.Literal==subject : rule.Pattern!.IsMatch(subject)) return !rule.Include;
            }
        }
        return false;
    }

    private static Rule? Parse(string line)
    {
        // Trailing spaces do not count unless a backslash keeps them.
        while (line.EndsWith(' ') && !line.EndsWith("\\ ",StringComparison.Ordinal)) line=line[..^1];
        if (line.Length==0 || line[0]=='#') return null;
        var include=line[0]=='!';
        if (include) line=line[1..];
        var folder=line.EndsWith('/');
        line=line.TrimEnd('/');
        if (line.Length==0) return null;
        var nameOnly=!line.Contains('/');
        line=line.TrimStart('/');
        if (line.AsSpan().IndexOfAny('*','?','[')<0 && !line.Contains('\\'))
            return new(include,folder,line,null,nameOnly);
        return Glob(line) is { } glob ? new(include,folder,null,glob,nameOnly) : null;
    }

    private static Regex? Glob(string text)
    {
        var body=new StringBuilder("^");
        for (int i=0;i<text.Length;i++)
        {
            var c=text[i];
            if (c=='*')
            {
                int end=i;
                while (end<text.Length && text[end]=='*') end++;
                var whole=end-i>=2 && (i==0 || text[i-1]=='/') && (end==text.Length || text[end]=='/');
                if (!whole) body.Append("[^/]*");
                else if (end==text.Length) body.Append(".+");
                else { body.Append("(?:[^/]+/)*");end++; }
                i=end-1;
            }
            else if (c=='?') body.Append("[^/]");
            else if (c=='[')
            {
                int at=i+1;
                var not=at<text.Length && text[at] is '!' or '^';
                if (not) at++;
                int close=at<text.Length ? text.IndexOf(']',at+1) : -1;
                if (close<0) return null;
                var inner=text[at..close].Replace("\\","\\\\",StringComparison.Ordinal)
                    .Replace("[","\\[",StringComparison.Ordinal).Replace("]","\\]",StringComparison.Ordinal);
                if (inner.StartsWith('^')) inner="\\"+inner;
                body.Append(not ? "[^/" : "[").Append(inner).Append(']');
                i=close;
            }
            else
            {
                if (c=='\\')
                {
                    if (++i==text.Length) return null;
                    c=text[i];
                }
                body.Append(Regex.Escape(c.ToString()));
            }
        }
        // Linear-time matching. A project's own file must not be able to stall the list.
        try
        {
            return new(body.Append("\\z").ToString(),
                RegexOptions.NonBacktracking|RegexOptions.CultureInvariant|RegexOptions.Singleline);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return null; }
    }
}
