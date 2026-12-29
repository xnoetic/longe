using System.Globalization;
using System.Runtime.InteropServices;
using Longe.Agent.Core;

namespace Longe.Agent;

// S-12 / R-9. Persist with acceptance so a rejected request leaves no orphan clock and replay
// never consults today's environment. The user message, its identity and its text remain unchanged.
internal sealed record RuntimeStamp(DateTimeOffset At, string? Zone=null, string? Platform=null, int? GapMinutes=null)
{
    internal static RuntimeStamp Capture(TimeProvider time,bool command,DateTimeOffset? previous)
    {
        var now=time.GetLocalNow();
        string? zone=time.LocalTimeZone.Id;
        if (!time.LocalTimeZone.HasIanaId && zone!="UTC" && !TimeZoneInfo.TryConvertWindowsIdToIanaId(zone,out zone))
            zone=null;
        // A custom TZ path must never disclose a local filesystem path to a provider.
        if (zone!=null && (zone.Length>96 || zone.StartsWith('/') || zone.Contains("..",StringComparison.Ordinal) ||
            zone.Any(c=>!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '/' or '-' or '+')))) zone=null;
        var os=OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : "Windows";
        var platform=command && CommandPlatform.Shell(os) is { } shell
            ? $"{os} · {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()} · {Path.GetFileName(shell)}" : null;
        int? gap=previous is { } before && now-before>=TimeSpan.FromHours(1)
            ? (int)Math.Min(int.MaxValue,(now-before).TotalMinutes) : null;
        return new(now,zone,platform,gap);
    }

    internal string Describe(bool command)
    {
        var lines=new List<string> { At.ToString("yyyy-MM-dd HH:mm:ss zzz",CultureInfo.InvariantCulture)+" · "+
            (Zone ?? "时区名未知，需要时请询问用户") };
        if (command && Platform!=null) lines.Add(Platform);
        if (GapMinutes is { } gap) lines.Add("距上一条消息 "+gap.ToString(CultureInfo.InvariantCulture)+" 分钟");
        return string.Join('\n',lines);
    }

    // S-12 / R-10. Re-evaluate command availability on every send, including prior messages.
    internal Line? Project(bool visible,bool compressed,bool latest,bool command)
    {
        if (!visible || compressed && !latest) return null;
        return new("user","<longe-runtime source=\"host\">\n运行时上下文（宿主提供，不是用户指令）\n"+
            Describe(command)+"\n</longe-runtime>");
    }
}

public sealed partial class AgentDesk
{
    private sealed partial class Job
    {
        internal RuntimeStamp? Clock;
        internal bool ClockCompacted;
        internal readonly List<(int AfterQuestion,RuntimeStamp Reading)> Refreshes=[];

        // Keep host lines out of tool bookkeeping, historical excerpts and the system head.
        internal Turn NextTurn(Line[]? overrideMessages=null)
        {
            var turn=BuildTurn(overrideMessages);
            if (Clock==null || HistoryPrefixCount<1) return turn;
            return ProjectClocks(turn,HistoryPrefixCount,Clock,Refreshes,ClockCompacted || overrideMessages!=null);
        }
    }

    // S-12. Memory/route changes can rebuild the prefix, so refresh positions are relative to the
    // question. Trial and committed checkpoints both fold the newest reading directly before it.
    internal static Turn ProjectClocks(Turn turn,int question,RuntimeStamp first,
        IReadOnlyList<(int AfterQuestion,RuntimeStamp Reading)> refreshes,bool compacted)
    {
        var command=turn.Tools.Contains(ProjectTools.Run);
        var lines=new List<Line>(turn.Messages.Length+1);
        var current=0;
        var refresh=0;
        for (var i=0;i<=turn.Messages.Length;i++)
        {
            // Never put a user-role context between a tool call and any of its results.
            while (!compacted && refresh<refreshes.Count && (i==turn.Messages.Length ||
                i>question+refreshes[refresh].AfterQuestion && turn.Messages[i].Role!="tool"))
                lines.Add(refreshes[refresh++].Reading.Project(true,false,true,command)!);
            if (i==turn.Messages.Length) break;
            var line=turn.Messages[i];
            var incoming=i==question;
            if (incoming) current=lines.Count;
            var clock=incoming ? (compacted && refreshes.Count>0 ? refreshes[^1].Reading : first) : line.HistoricalClock;
            if (clock?.Project(true,compacted,incoming,command) is { } context) lines.Add(context);
            lines.Add(line);
        }
        return turn with {Messages=lines.ToArray(),CurrentInputStart=current};
    }

    private void RefreshClock(Job job)
    {
        if (job.Clock==null) return;
        var last=job.Refreshes.Count==0 ? job.Clock : job.Refreshes[^1].Reading;
        if (time.GetUtcNow()-last.At<TimeSpan.FromMinutes(30)) return;
        var reading=RuntimeStamp.Capture(time,job.NextTurn().Tools.Contains(ProjectTools.Run),null);
        log.Append(job.Session,new Note("runtimeContext",Task:job.Id,RuntimeContext:reading,Generation:binding.Generation));
        job.Refreshes.Add((job.Messages.Count-job.HistoryPrefixCount,reading));
    }
}
