using System.Text.RegularExpressions;

namespace Longe.Agent;

// R-13, D-49, D-89 (#157, #175). Deterministic runtime linkage for built-in skills without modifying
// bundled SKILL.md bytes or widening/narrowing any permission.
// - longe-define-requirements: parses a standard 2-column Markdown table under "怎么算做对"
//   into read-only criteria entries for one-click draft / plan-contract handoff, plus factual
//   quality flags (vague expected column, truncated, open questions) without blocking the user.
internal sealed record SkillCriteriaRow(string Scenario,string Expected,bool Vague=false);
internal sealed record SkillCriteriaLink(
    string Task,
    long AnswerSeq,
    SkillCriteriaRow[] Rows,
    bool HasOpenQuestions,
    bool Truncated=false,
    bool HasVagueExpected=false,
    int VagueCount=0);

internal static partial class SkillLinkage
{
    internal const string DefineRequirementsId="longe-define-requirements";
    internal const string VerifyResultId="longe-verify-result";
    internal const int MaxRows=20;
    internal const int MaxCellChars=300;

    private static readonly HashSet<string> VagueExact=new(StringComparer.OrdinalIgnoreCase)
    {
        "正常","正常工作","功能正常","功能正常工作","正常显示","正常运行","正常执行","正常返回",
        "符合预期","按预期工作","按预期运行","与预期一致","没问题","没有问题","无问题","无异常",
        "一切正常","通过","测试通过","正确","成功","完成","好用","可用","ok","okay","pass","passes",
        "passed","works","works properly","works as expected","as expected","no issues","looks good",
        "normal","correct","good","done","success","succeeds"
    };

    // The bundled template puts a lead-in after the label on the same line ("**怎么算做对**　两列的表：…"),
    // and models also write the colon inside the bold.
    [GeneratedRegex(@"^\s*(?:#{1,6}\s*怎么算做对|\*\*怎么算做对\s*[：:]?\s*\*\*)(?:[\s：:].*)?$",RegexOptions.CultureInvariant)]
    private static partial Regex CriteriaHeadingRegex();

    [GeneratedRegex(@"^\s*(?:#{1,6}\s+\S|\*\*[^*\r\n]+\*\*(?:[\s：:]|$))",RegexOptions.CultureInvariant)]
    private static partial Regex AnyHeadingRegex();

    [GeneratedRegex(@"(?m)^\s*(?:#{1,6}\s*要你定|\*\*要你定\*\*)(?:\s|[：:]|$)",RegexOptions.CultureInvariant)]
    private static partial Regex OpenQuestionsRegex();

    [GeneratedRegex(@"^:?-{3,}:?$",RegexOptions.CultureInvariant)]
    private static partial Regex SepCellRegex();

    // D-89 (#175). Pure factual indicator for vague expected cells (no concrete artifact, quote,
    // number, or observable condition). Never drops or blocks rows.
    internal static bool IsVagueExpected(string expected)
    {
        var stripped=expected.Trim().Trim('。','.','!','！','，',',',';','；',' ','\t');
        if (stripped.Length==0) return true;
        if (VagueExact.Contains(stripped)) return true;
        var hasConcreteSignal=stripped.Any(char.IsDigit) ||
            stripped.Contains('`') || stripped.Contains('「') || stripped.Contains('"') ||
            stripped.Contains('/') || stripped.Contains('_') || stripped.Contains(':');
        if (!hasConcreteSignal && stripped.EnumerateRunes().Count()<=4) return true;
        return false;
    }

    internal static SkillCriteriaLink[] Project(Conversation conversation)
    {
        var skillByTask=new Dictionary<string,string>(StringComparer.Ordinal);
        var liupeiTasks=new HashSet<string>(StringComparer.Ordinal);
        var lastAnswer=new Dictionary<string,(long Seq,string Text)>(StringComparer.Ordinal);
        var endedTasks=new HashSet<string>(StringComparer.Ordinal);
        var order=new List<string>();

        foreach (var entry in conversation.Events)
        {
            var e=entry.Item;
            if (e.Kind=="accepted" && !string.IsNullOrEmpty(e.Task))
            {
                order.Add(e.Task);
                if (string.Equals(e.Executor,"liupei",StringComparison.Ordinal))
                    liupeiTasks.Add(e.Task);
                if (e.Skill is { Id.Length:>0 } st)
                    skillByTask[e.Task]=st.Id;
                continue;
            }
            if (string.IsNullOrEmpty(e.Task)) continue;
            if (e.Kind=="answer" && !string.IsNullOrWhiteSpace(e.Text))
                lastAnswer[e.Task]=(entry.Seq,e.Text);
            if (Conversation.Ended(entry))
                endedTasks.Add(e.Task);
        }

        var links=new List<SkillCriteriaLink>();
        foreach (var taskId in order)
        {
            if (liupeiTasks.Contains(taskId) || !endedTasks.Contains(taskId)) continue;
            if (!skillByTask.TryGetValue(taskId,out var skillId) ||
                !string.Equals(skillId,DefineRequirementsId,StringComparison.Ordinal))
                continue;
            if (!lastAnswer.TryGetValue(taskId,out var answer)) continue;
            var rows=ExtractAcceptanceTable(answer.Text,out var truncated);
            if (rows is not { Length:>0 }) continue;
            var hasOpen=OpenQuestionsRegex().IsMatch(Prose(answer.Text));
            var vagueCount=rows.Count(r=>r.Vague);
            links.Add(new SkillCriteriaLink(taskId,answer.Seq,rows,hasOpen,truncated,vagueCount>0,vagueCount));
        }
        return [..links];
    }

    // Parses the first standard 2-column Markdown table after "**怎么算做对**" / "## 怎么算做对" / "### 怎么算做对"
    // and before the next section heading. Returns null silently if no compliant 2-col table exists.
    internal static SkillCriteriaRow[]? ExtractAcceptanceTable(string markdown)=>ExtractAcceptanceTable(markdown,out _);

    internal static SkillCriteriaRow[]? ExtractAcceptanceTable(string markdown,out bool truncated)
    {
        truncated=false;
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        var lines=ProseLines(markdown);
        var start=-1;
        for (int i=0;i<lines.Length;i++)
        {
            if (CriteriaHeadingRegex().IsMatch(lines[i]))
            {
                start=i+1;
                break;
            }
        }
        if (start<0) return null;

        var end=lines.Length;
        for (int i=start;i<lines.Length;i++)
        {
            if (AnyHeadingRegex().IsMatch(lines[i]))
            {
                end=i;
                break;
            }
        }

        // Locate the first valid header + separator pair with exactly 2 columns.
        for (int i=start;i<end-1;i++)
        {
            var header=ParseTwoColRow(lines[i]);
            if (header==null) continue;
            var sep=ParseTwoColRow(lines[i+1]);
            if (sep==null || !SepCellRegex().IsMatch(sep.Value.A) || !SepCellRegex().IsMatch(sep.Value.B))
                continue;

            var rows=new List<SkillCriteriaRow>();
            for (int r=i+2;r<end;r++)
            {
                var raw=lines[r].Trim();
                if (raw.Length==0 || !raw.Contains('|')) break;
                if (rows.Count==MaxRows) { truncated=true; break; }
                var cells=ParseTwoColRow(raw);
                if (cells==null) return null; // Non-2-column row inside the table -> non-compliant, hide silently.
                var scenario=CleanCell(cells.Value.A);
                var expected=CleanCell(cells.Value.B);
                if (scenario.Length==0 && expected.Length==0) continue;
                if (scenario.Length==0 || expected.Length==0) continue;
                rows.Add(new SkillCriteriaRow(scenario,expected,IsVagueExpected(expected)));
            }
            return rows.Count>0 ? [..rows] : null;
        }
        return null;
    }

    private static (string A,string B)? ParseTwoColRow(string line)
    {
        var trimmed=line.Trim();
        if (!trimmed.Contains('|')) return null;
        // Split unescaped pipes (respecting `\|`).
        if (trimmed.StartsWith('|')) trimmed=trimmed[1..];
        if (trimmed.EndsWith('|') && !trimmed.EndsWith(@"\|",StringComparison.Ordinal)) trimmed=trimmed[..^1];
        var parts=new List<string>();
        var cur=new System.Text.StringBuilder();
        var inCode=false;
        for (int i=0;i<trimmed.Length;i++)
        {
            if (trimmed[i]=='`')
            {
                // An unmatched backtick is plain text, not the start of code that swallows the row.
                inCode=!inCode && trimmed.IndexOf('`',i+1)>=0;
                cur.Append('`');
            }
            else if (trimmed[i]=='\\' && i+1<trimmed.Length && trimmed[i+1]=='|')
            {
                cur.Append('|');
                i++;
            }
            else if (trimmed[i]=='|' && !inCode)
            {
                parts.Add(cur.ToString().Trim());
                cur.Clear();
            }
            else cur.Append(trimmed[i]);
        }
        parts.Add(cur.ToString().Trim());
        if (parts.Count!=2) return null;
        return (parts[0],parts[1]);
    }

    private static string CleanCell(string text)
    {
        var clean=text.Trim();
        if (clean.Length>MaxCellChars) clean=Longe.Core.SurrogateSafeClip.KeepHead(clean,MaxCellChars)+"…";
        return clean;
    }

    // Lines outside fenced code blocks, with a blockquote marker removed: the bundled template is quoted,
    // and an example table shown inside a code fence must not be taken as the answer's criteria.
    private static string[] ProseLines(string markdown)
    {
        var lines=markdown.Replace("\r\n","\n",StringComparison.Ordinal).Split('\n');
        var inFence=false;
        for (int i=0;i<lines.Length;i++)
        {
            var line=lines[i];
            var t=line.TrimStart();
            while (t.StartsWith('>')) t=t[1..].TrimStart();
            if (t.StartsWith("```",StringComparison.Ordinal) || t.StartsWith("~~~",StringComparison.Ordinal))
            {
                inFence=!inFence;
                lines[i]="";
                continue;
            }
            lines[i]=inFence ? "" : t;
        }
        return lines;
    }

    private static string Prose(string markdown)=>string.Join('\n',ProseLines(markdown));
}
