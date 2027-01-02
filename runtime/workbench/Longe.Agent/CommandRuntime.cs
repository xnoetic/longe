using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Longe.Agent.Core;
using Longe.LocalStorage;

namespace Longe.Agent;

public sealed record CommandEnvironmentView(string? Shell, string[] Inherited, string[] Added, string? Problem);

// R-22, #306. Capture only the values used to construct a command. Never copy the ambient
// process environment into the tool, the journal, or the read-only settings response.
public static class CommandRuntime
{
    private static readonly Lazy<CommandEnvironment> Snapshot = new(() =>
    {
        var host = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var key in CommandEnvironment.InheritedNames.Append("PATH"))
            if (System.Environment.GetEnvironmentVariable(key) is { } value) host[key] = value;
        var platform = OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : "Windows";
        return CommandEnvironment.Capture(platform, host,
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), CommandSandbox.TemporaryDirectory);
    });

    internal static CommandEnvironment Environment => Snapshot.Value;
    public static void Initialize() => _ = Environment;

    public static CommandEnvironmentView Describe() => new(Environment.Shell,
        Environment.SearchPath.Where(p => p.Inherited).Select(p => p.Path).ToArray(),
        Environment.SearchPath.Where(p => !p.Inherited).Select(p => p.Path).ToArray(),
        Unavailable(AccessMode.Ask));

    internal static string? Unavailable(AccessMode mode)
    {
        if (Environment.Shell is not { } shell) return "此系统暂不支持运行命令。";
        if (!File.Exists(shell)) return $"找不到 {shell}，无法运行命令。";
        if (!File.Exists(CommandSandbox.Helper)) return "命令管理程序不可用，无法运行命令。";
        return mode != AccessMode.Full && !CommandSandbox.Available ? "无法限制写入范围，默认权限和允许编辑已停用命令。" : null;
    }

    internal static string Guide(AccessMode mode) => Unavailable(mode) ??
        (mode == AccessMode.Full ? "命令不限制写入范围。" :
            "命令仅可写项目和系统临时目录，不限制网络。写入可能被阻止时，可用相同参数加 escalationReason 说明原因，申请仅放宽一次。") +
        "每条命令用新的 bash，子目录用 workdir。后台命令只存活到本轮结束，用 job_output 查看，job_kill 停止。";

    internal static string Label(CommandScope scope) => scope switch
    {
        CommandScope.Workspace => "仅项目和系统临时目录",
        CommandScope.Once => "仅这一次不限制写入",
        CommandScope.Full => "完全访问，不限制写入",
        _ => "未放行"
    };

    internal static string StartError(Exception error) => error switch
    {
        CommandDirectoryChangedException => "工作目录在核对后发生了变化，未执行。",
        CommandSandboxUnavailableException => "无法限制写入范围，命令未启动。",
        ToolRefusal => error.Message,
        _ => "命令启动失败，请检查 bash 和命令管理程序。"
    };
}

internal sealed partial class ProjectTools
{
    // One instance per turn. A failed call authorizes *asking* exactly once. Its raw output
    // cannot grant access. The decision is bound separately to this invocation and reason.
    private readonly HashSet<string> restrictedFailures = new(StringComparer.Ordinal);

    private CommandSpec ResolveCommand(RunArgs args, AccessMode current)
    {
        if (Profile != ToolProfile.Normal || current == AccessMode.Plan) throw new ToolRefusal("当前模式不能运行命令。");
        if (CommandRuntime.Unavailable(current) is { } why) throw new ToolRefusal(why);
        if (!CommandSpec.ValidWorkdir(args.Workdir)) throw new ToolRefusal("工作目录必须是相对路径。");
        var path = Resolve(args.Workdir ?? ".", current);
        var entry = LocalPathProbe.Inspect(path);
        if (entry.Kind != LocalPathEntryKind.Directory) throw new ToolRefusal("工作目录不存在或不是目录。");
        var project = Real(Root);
        return CommandSpec.Resolve(CommandRuntime.Environment, new(project, LocalPathProbe.Inspect(project).Identity),
            args.Command, args.TimeoutSeconds, args.Workdir, new(path, entry.Identity), current == AccessMode.Full,
            args.RunInBackground) ?? throw new ToolRefusal("工作目录或运行参数无效。");
    }

    internal ProjectAction PrepareCommand(RunArgs args, string subject, AccessMode current)
    {
        var spec = ResolveCommand(args, current);
        if (args.EscalationReason != null)
        {
            lock (gate)
                if (current == AccessMode.Full || !restrictedFailures.Remove(Wire.Digest(spec)))
                    throw new ToolRefusal("只能为本轮写入可能被挡住的同一条命令申请一次放宽。没有执行。");
        }
        return new(Run,subject,Command:args.Command,Seconds:args.TimeoutSeconds,Execution:spec,EscalationReason:args.EscalationReason,
            MatchedFailure:args.EscalationReason!=null);
    }

    internal void MarkRestrictedFailure(CommandSpec spec)
    {
        lock (gate) restrictedFailures.Add(Wire.Digest(spec));
    }

    private bool CommandStillMatches(ProjectAction action, AccessMode current)
    {
        if (action.Execution is not { } original || action.Command == null) return false;
        // A mode change cannot grant a pending D-115 exception.
        if (current == AccessMode.Full && action.EscalationReason != null && !action.ContinueInBackground) return false;
        try
        {
            var resolved = ResolveCommand(new(action.Command, action.Seconds, original.Workdir, original.Background), current);
            return resolved.Project == original.Project && resolved.Directory == original.Directory &&
                resolved.Shell == original.Shell && resolved.Environment == original.Environment &&
                original.Arguments.SequenceEqual(resolved.Arguments);
        }
        catch (Exception e) when (e is ToolRefusal or IOException or UnauthorizedAccessException) { return false; }
    }

    // R-46 item 4 (#418). The yardstick runs restricted, with pipefail, its own time limit (up to four hours)
    // and its own folder. Stop, plan mode, revocation and disabling all cancel the token.
    internal Task<ToolOutcome> MeasureCommandAsync(string command, int seconds, string? workdir, CancellationToken token) =>
        RunGateCommandAsync(command, seconds, workdir, allowFullScope: false, token);

    // R-46, R-48. Runs a gate command (yardstick, freshness re-check, or released irreversible command).
    // Yardsticks stay workspace-sandboxed; released irreversible commands follow Full scope when in Full mode.
    internal async Task<ToolOutcome> RunGateCommandAsync(string command, int seconds, string? workdir, bool allowFullScope, CancellationToken token)
    {
        try
        {
            Check();
            var mode = allowFullScope && Mode == AccessMode.Full ? AccessMode.Full : AccessMode.Ask;
            var scope = mode == AccessMode.Full ? CommandScope.Full : CommandScope.Workspace;
            var spec = ResolveCommand(new("set -o pipefail\n" + command, 600, workdir is null or "." ? null : workdir), mode)
                with { Seconds = Math.Clamp(seconds, 1, LiupeiGateText.MaxSeconds) };
            token.ThrowIfCancellationRequested();
            if (storage?.AllowsChange == false) throw new ToolRefusal("本机存储已暂停保护，未运行命令。");
            var run = CommandRun.Start(spec, scope, token);
            try { return await run.Result.WaitAsync(TimeSpan.FromSeconds(spec.Seconds), token).ConfigureAwait(false); }
            catch (TimeoutException) { return await run.StopAsync(timedOut:true).ConfigureAwait(false); }
            finally { await run.StopAsync().ConfigureAwait(false); }
        }
        catch (Exception e) when (e is ToolRefusal or Win32Exception or IOException or UnauthorizedAccessException)
        {
            var message = CommandRuntime.StartError(e);
            return new("失败：" + message, message, Failed:true);
        }
    }

    // R-46 item 5. The exact command an approval of the yardstick is bound to: text, folder and its identity.
    internal string? MeasureBinding(string command, string? workdir)
    {
        try
        {
            var spec = ResolveCommand(new(command, 600, workdir is null or "." ? null : workdir), AccessMode.Ask);
            return Wire.Digest(new CommandBindingPayload(command, spec.Directory.Path, spec.Directory.Identity));
        }
        catch (Exception e) when (e is ToolRefusal or IOException or UnauthorizedAccessException) { return null; }
    }

    // R-22. The independent verification path uses the same resolver and launcher. It is
    // owner-triggered, always restricted, never promoted, and cannot grant a later exception.
    internal async Task<ToolOutcome> VerifyCommandAsync(string command, CancellationToken token)
    {
        try
        {
            Check();
            var spec = ResolveCommand(new(command), AccessMode.Ask);
            token.ThrowIfCancellationRequested();
            if (storage?.AllowsChange == false) throw new ToolRefusal("本机存储已暂停保护，未运行命令。");
            var run = CommandRun.Start(spec, CommandScope.Workspace, token);
            try { return await run.Result.WaitAsync(TimeSpan.FromSeconds(spec.Seconds), token).ConfigureAwait(false); }
            catch (TimeoutException) { return await run.StopAsync(timedOut:true).ConfigureAwait(false); }
            finally { await run.StopAsync().ConfigureAwait(false); }
        }
        catch (Exception e) when (e is ToolRefusal or Win32Exception or IOException or UnauthorizedAccessException)
        {
            var message = CommandRuntime.StartError(e);
            return new("失败：" + message, message, Failed:true);
        }
    }
}

// S-9, D-115. The one supervised process and collector survive an approved transition
// to the background. Observing a deadline never starts a second copy of the command.
internal sealed class CommandRun
{
    private readonly CancellationTokenSource stop;
    private readonly CommandProcess process;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly ProjectTools.Tail output = new();
    private volatile bool timeout;
    internal CommandSpec Spec { get; }
    internal CommandScope Scope { get; }
    internal Task<ToolOutcome> Result { get; }
    internal bool PossibleDenial { get; private set; }
    internal string DenialNotice => PossibleDenial ? " · 写入可能被范围挡住" : "";
    internal bool Unknown { get; private set; }
    internal bool Stopped { get; private set; }
    internal int Cursor => output.Length;
    internal long DroppedBytes => output.DroppedBeyondCapBytes;
    internal (string Text, int Cursor, bool More) ReadFrom(int cursor) => output.ReadFrom(cursor);

    private CommandRun(CommandProcess process, CommandSpec spec, CommandScope scope, CancellationToken token)
    {
        this.process = process;
        Spec = spec;
        Scope = scope;
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Result = ObserveAsync();
    }

    internal static CommandRun Start(CommandSpec spec, CommandScope scope, CancellationToken token)
    {
        if (scope is not (CommandScope.Workspace or CommandScope.Once or CommandScope.Full)) throw new ToolRefusal("命令未获批准。");
        var info = new ProcessStartInfo(spec.Shell)
        {
            WorkingDirectory=spec.Directory.Path, UseShellExecute=false,
            RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true,
            StandardOutputEncoding=Encoding.UTF8, StandardErrorEncoding=Encoding.UTF8
        };
        foreach (var arg in spec.Arguments) info.ArgumentList.Add(arg);
        info.Environment.Clear();
        foreach (var (key,value) in spec.Environment.Inherited) info.Environment[key]=value;
        foreach (var (key,value) in spec.Environment.Managed) info.Environment[key]=value;
        token.ThrowIfCancellationRequested();
        var restricted = scope == CommandScope.Workspace ? spec.Project : null;
        var process = new CommandProcess(info, spec.Directory.Identity, restricted?.Path, restricted?.Identity);
        try { process.Start(); }
        catch
        {
            process.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
        return new(process, spec, scope, token);
    }

    internal bool Pause() => !Result.IsCompleted && process.TryPause();
    internal bool Resume() => !Result.IsCompleted && process.Resume();
    internal void BoundLifetime()
    {
        try { stop.CancelAfter(TimeSpan.FromMinutes(30)); }
        catch (ObjectDisposedException) { /* already reaped */ }
    }
    internal Task<ToolOutcome> StopAsync(bool timedOut=false)
    {
        if (!Result.IsCompleted)
        {
            timeout |= timedOut;
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { /* raced a completed process */ }
        }
        return Result;
    }

    private async Task<ToolOutcome> ObserveAsync()
    {
        var pump = output.Pump(process.StandardOutput);
        var exit = -1;
        try
        {
            try { exit = await process.WaitForExitAsync(stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { Stopped = true; }
            // A process which deliberately created another session may still hold the pipe.
            await Task.WhenAny(pump, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        }
        catch (IOException) { Unknown = true; }
        finally
        {
            try { await process.DisposeAsync().ConfigureAwait(false); }
            catch (IOException) { Unknown = true; }
            stop.Dispose();
        }
        var text = output.Text();
        PossibleDenial = Scope == CommandScope.Workspace && !Stopped && !Unknown && CommandSandbox.MayBeWriteDenied(exit,text);
        var state = Unknown ? "命令结果未知，请核对" : Stopped ? (timeout ? $"超过 {Spec.Seconds} 秒，已结束" : "命令已停止") :
            "退出码 " + exit.ToString(CultureInfo.InvariantCulture);
        var brief = state + DenialNotice +
            $" · {watch.Elapsed.TotalSeconds.ToString("0.#",CultureInfo.InvariantCulture)} 秒";
        var notice = PossibleDenial ? "\n仅允许写入项目和系统临时目录。必要时可带相同参数和 escalationReason 申请一次放宽。" : "";
        return new(brief + notice + "\n" + (text.Length == 0 ? "（没有输出）" : text), brief, text,
            Unknown || Stopped || exit != 0, FullCapture:output.InlineTruncated ? output.FullText() : null,
            Truncated:output.InlineTruncated, DroppedBeyondCapBytes:output.DroppedBeyondCapBytes,
            InlineOmittedBytes:output.InlineOmittedBytes,
            ExitCode:Unknown || Stopped ? null : exit);
    }
}
