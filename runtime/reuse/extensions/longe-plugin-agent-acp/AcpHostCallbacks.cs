using System.Text;
using System.Text.Json.Nodes;
using Cordis;
using Longe.Core;
using Longe.ExternalAgents;
using Longe.Fs;
using Longe.Sandbox;
using Longe.Shell;

namespace LongePlugins.AgentAcp;

/// <summary>一个 ACP peer 的受限宿主回调；真实 Session/Owner 准入、cwd authority、资源计数与生命周期共同闭合。</summary>
internal sealed class AcpHostCallbacks : IAsyncDisposable
{
    private const int ByteCap = 256 * 1024;
    private readonly Context? _host;
    private readonly ExternalAgentSessionSpec _spec;
    private readonly IExternalAgentApprovalBridge _approval;
    private readonly string _provider;
    private readonly bool _confinedCwdMatches;
    private readonly CancellationTokenSource _lifetime;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, Terminal> _terminals = new();
    private AgentTeardownRegistration? _teardown;
    private volatile bool _closed;
    private readonly object _stopGate = new();
    private Task? _stopTask;
    private int _lifetimeDisposed;
    private string? _sessionId;
    private sealed class Terminal(IShellExecution process, int limit)
    {
        public IShellExecution Process { get; } = process;
        public int Limit { get; } = limit;
        public string Text = "";
        public bool Truncated;
    }

    public AcpHostCallbacks(Context? host, ExternalAgentSessionSpec spec, IExternalAgentApprovalBridge approval, string provider)
    {
        _host = host; _spec = spec; _approval = approval; _provider = provider;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(host?.Scope.Cancellation ?? default,
            spec.OwnerScope?.Owner?.RetirementCancellation ?? default);
        try
        {
            if (Requester() is { } owner)
            {
                var cwd = host!.Get<IWorkingDirectoryService>()?.Get(owner.Session);
                _confinedCwdMatches = cwd is not null && Path.IsPathFullyQualified(cwd)
                    && Path.IsPathFullyQualified(spec.WorkingDirectory)
                    && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)),
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(spec.WorkingDirectory)),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                _teardown = host!.Require<IAgentRegistry>().RegisterTeardown(owner, detach: StopAsync, drain: DrainAsync);
            }
        }
        catch { _lifetime.Dispose(); throw; }
    }

    // callback 自有生命周期只取消 peer/provider 的等待，不取消仍活跃的 requester。
    internal CancellationToken Cancellation => _lifetime.Token;

    // requester 身份独立于外部进程的私有 cwd；Fs/Terminal 仍须通过下方 confinement。
    private IAgent? Requester()
    {
        if (_host is null || _spec.OwnerSession is not { } session || _spec.OwnerScope is not { } scope
            || !ReferenceEquals(scope.Session, session) || scope.Owner is not { IsActive: true } token) return null;
        var owner = _host.Get<IAgentRegistry>()?.Get(session.Id);
        if (owner is null || !ReferenceEquals(owner.Session, session) || !ReferenceEquals(owner.Owner, token)
            || owner is not IAgentPipelineScopeAccessor pipeline || !ReferenceEquals(pipeline.PipelineScope, scope)) return null;
        return owner;
    }

    private IAgent? Owner()
    {
        var owner = Requester();
        if (owner is null) return null;
        if (!_confinedCwdMatches) return null;
        return owner;
    }

    private SandboxPolicy? Policy => _spec.OwnerSession is { } owner
        ? _host?.Get<ISandboxPolicyState>()?.EffectivePolicy(owner) ?? _host?.Get<IShellExecutor>()?.SandboxMode : null;

    public bool FsAvailable
    {
        get
        {
            if (Owner() is null || _host?.Get<IFileSystem>() is null || Policy is not { } policy || policy == SandboxPolicy.DangerFullAccess) return false;
            try { _host.Get<ISandboxEnforcement>()?.EnsureEnforced(_spec.OwnerSession!, policy); return _host.Has<ISandboxEnforcement>(); }
            catch (Exception) { return false; }
        }
    }
    public bool FsWriteAvailable => FsAvailable && Policy == SandboxPolicy.WorkspaceWrite;
    public bool TerminalAvailable => FsAvailable && _host?.Get<IShellExecutor>()?.SandboxMode is SandboxPolicy.ReadOnly or SandboxPolicy.WorkspaceWrite;
    public void BindSession(string sessionId) => _sessionId = sessionId;
    public void EnsurePeerSession(JsonObject parameters)
    {
        if (_closed || _lifetime.IsCancellationRequested || (_host is not null && Requester() is null)
            || parameters["sessionId"]?.GetValue<string>() != _sessionId)
            throw Denied("request is not owned by the exact ACP peer session");
    }

    public async ValueTask<JsonNode?> RequestAsync(string method, JsonObject parameters)
    {
        if (_closed || _lifetime.IsCancellationRequested || Owner() is not { } owner || parameters["sessionId"]?.GetValue<string>() != _sessionId)
            throw Denied("request is not owned by the exact live ACP session");
        using var operation = owner.Owner.EnterOperation();
        using var ambient = AmbientSession.Bind(owner.Session);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        var token = budget.Token;
        await using var pipeline = await owner.AcquirePipelineAsync(token).ConfigureAwait(false);
        if (!ReferenceEquals(pipeline.Scope, _spec.OwnerScope)) throw Denied("pipeline generation has changed");
        if (method.StartsWith("fs/", StringComparison.Ordinal)) return await FileAsync(method, parameters, token).ConfigureAwait(false);
        if (!TerminalAvailable) throw Denied("confined terminal service unavailable");
        if (method == "terminal/create") return await CreateAsync(parameters, token).ConfigureAwait(false);
        var id = parameters["terminalId"]?.GetValue<string>() ?? throw Denied("terminal id required");
        Terminal terminal;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { terminal = _terminals.GetValueOrDefault(id) ?? throw Denied("unknown or released terminal"); }
        finally { _gate.Release(); }
        switch (method)
        {
            case "terminal/wait_for_exit":
                await terminal.Process.Done.WaitAsync(token).ConfigureAwait(false);
                await terminal.Process.ResultAsync().ConfigureAwait(false);
                return Exit(terminal.Process);
            case "terminal/kill":
                terminal.Process.Kill();
                await terminal.Process.Done.WaitAsync(token).ConfigureAwait(false);
                return new JsonObject();
            case "terminal/release":
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!_terminals.ContainsKey(id)) throw Denied("terminal already released");
                    terminal.Process.Kill();
                    await terminal.Process.Done.WaitAsync(token).ConfigureAwait(false);
                    _terminals.Remove(id);
                }
                finally { _gate.Release(); }
                return new JsonObject();
            case "terminal/output":
                lock (terminal)
                {
                    var chunk = terminal.Process.ReadOutput();
                    terminal.Text += chunk.Delta; terminal.Truncated |= chunk.Lossy;
                    var bytes = Encoding.UTF8.GetBytes(terminal.Text);
                    if (bytes.Length > terminal.Limit)
                    {
                        var start = bytes.Length - terminal.Limit;
                        while (start < bytes.Length && (bytes[start] & 0xc0) == 0x80) start++;
                        terminal.Text = Encoding.UTF8.GetString(bytes.AsSpan(start)); terminal.Truncated = true;
                    }
                    return new JsonObject
                    {
                        ["output"] = terminal.Text,
                        ["truncated"] = terminal.Truncated,
                        ["exitStatus"] = terminal.Process.Done.IsCompleted ? Exit(terminal.Process) : null
                    };
                }
            default: throw Denied("unsupported terminal method");
        }
    }

    private async ValueTask<JsonNode?> CreateAsync(JsonObject parameters, CancellationToken token)
    {
        var command = parameters["command"]?.GetValue<string>() ?? throw Denied("command required");
        if (command.Length is 0 or > 4096) throw Denied("command too large");
        var args = parameters["args"] as JsonArray;
        if (args?.Count > 64) throw Denied("too many arguments");
        var argv = new[] { command }.Concat(args?.Select(arg => arg?.GetValue<string>() ?? throw Denied("invalid argument")) ?? []);
        var text = string.Join(" ", argv.Select(Quote));
        if (text.Length > 32 * 1024) throw Denied("command too large");
        var cwd = parameters["cwd"]?.GetValue<string>() ?? _spec.WorkingDirectory;
        var fs = _host!.Require<IFileSystem>();
        if (!Path.IsPathFullyQualified(cwd)) throw Denied("cwd must be absolute");
        await fs.ResolveWithinAsync(cwd, _spec.WorkingDirectory, token).ConfigureAwait(false);
        var limit = parameters["outputByteLimit"]?.GetValue<int>() ?? ByteCap;
        if (limit <= 0 || limit > ByteCap) throw Denied("output limit out of range");
        if (parameters["env"] is JsonArray { Count: > 0 }) throw Denied("ACP environment overrides are not admitted");
        if (!await _approval.RequestPermissionAsync(_spec, _provider, "terminal/create", text, 2, token).ConfigureAwait(false)) throw Denied("terminal approval denied");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!TerminalAvailable || Owner() is null || _closed || _terminals.Count >= 8) throw Denied("terminal handle limit reached");
            var shell = _host.Require<IShellExecutor>();
            var resolved = shell.Resolve(new ShellExecRequest(text) { Workdir = cwd, TimeoutMs = 120000, StdoutMaxBytes = limit, SandboxPolicy = Policy });
            var process = await shell.Execute(resolved, _lifetime.Token).ConfigureAwait(false);
            var id = "acp-terminal-" + Guid.NewGuid().ToString("N");
            _terminals.Add(id, new Terminal(process, limit));
            return new JsonObject { ["terminalId"] = id };
        }
        finally { _gate.Release(); }
    }

    private async ValueTask<JsonNode?> FileAsync(string method, JsonObject parameters, CancellationToken token)
    {
        if (!FsAvailable) throw Denied("confined filesystem unavailable");
        var path = parameters["path"]?.GetValue<string>() ?? throw Denied("path required");
        if (!Path.IsPathFullyQualified(path)) throw Denied("path must be absolute");
        var fs = _host!.Require<IFileSystem>();
        if (method == "fs/read_text_file")
        {
            var bytes = await fs.ReadBytesWithinAsync(path, _spec.WorkingDirectory, ByteCap, token).ConfigureAwait(false);
            var text = new UTF8Encoding(false, true).GetString(bytes);
            if (parameters["line"] is not null || parameters["limit"] is not null)
            {
                var line = parameters["line"]?.GetValue<int>() ?? 1;
                var limit = parameters["limit"]?.GetValue<int>() ?? 4096;
                if (line <= 0 || limit is <= 0 or > 4096) throw Denied("line range out of bounds");
                text = string.Join("\n", text.Split('\n').Skip(line - 1).Take(limit));
            }
            return new JsonObject { ["content"] = text };
        }
        if (method != "fs/write_text_file") throw Denied("unsupported filesystem method");
        if (!FsWriteAvailable) throw Denied("filesystem policy does not permit writes");
        var content = parameters["content"]?.GetValue<string>() ?? throw Denied("content required");
        if (Encoding.UTF8.GetByteCount(content) > ByteCap) throw Denied("content too large");
        if (!await _approval.RequestPermissionAsync(_spec, _provider, method, path, 2, token).ConfigureAwait(false)) throw Denied("write approval denied");
        if (Owner() is null || !FsWriteAvailable) throw Denied("filesystem owner or policy changed during approval");
        var target = await fs.ResolveWithinAsync(path, _spec.WorkingDirectory, token).ConfigureAwait(false);
        var info = await fs.StatAsync(target, token).ConfigureAwait(false);
        await fs.WriteTextAsync(target, content, info is null ? FsWriteIntent.CreateIfAbsent : FsWriteIntent.ReplaceIfVersion(info.Version), token).ConfigureAwait(false);
        return new JsonObject();
    }
    private static string Quote(string value) => OperatingSystem.IsWindows() ? "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'" : "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    private static JsonObject Exit(IShellProcess process) => new() { ["exitCode"] = process.ExitCode, ["signal"] = process.Signal };
    private static ExternalAgentsException Denied(string detail) => new(ExternalAgentErrorCodes.ProtocolError, detail);
    private ValueTask StopAsync()
    {
        lock (_stopGate) return new(_stopTask ??= _lifetime.CancelAsync());
    }
    private async ValueTask DrainAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _closed = true;
            List<Exception> failures = [];
            foreach (var terminal in _terminals.Values)
            {
                try { terminal.Process.Kill(); }
                catch (Exception failure) { failures.Add(failure); }
            }
            try { await Task.WhenAll(_terminals.Values.Select(terminal => terminal.Process.Done)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception failure) { failures.Add(failure); }
            if (failures.Count > 0) throw new AggregateException("ACP terminal cleanup failed", failures);
            _terminals.Clear();
        }
        finally { _gate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        await DrainAsync().ConfigureAwait(false);
        if (_teardown is not null) await _teardown.DisposeAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _lifetimeDisposed, 1) == 0) _lifetime.Dispose();
    }
}
