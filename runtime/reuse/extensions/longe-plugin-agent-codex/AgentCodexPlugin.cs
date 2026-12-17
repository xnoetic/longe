using Cordis;
using Longe.ExternalAgents;
using Longe.Subprocess;

namespace LongePlugins.AgentCodex;

/// <summary>
/// agent-codex 插件（#586 前半）：注册 codex app-server 常驻线程 provider
/// 与 <c>codex exec</c> 一次性兜底 provider 到 <see cref="IExternalAgents"/>。
/// </summary>
public sealed class AgentCodexPlugin : Plugin
{
    private readonly AgentCodexOptions _options;

    /// <summary>以配置构造。</summary>
    public AgentCodexPlugin(AgentCodexOptions? options = null)
    {
        _options = options ?? new AgentCodexOptions();
    }

    /// <inheritdoc />
    public override IReadOnlyList<Type> Inject { get; } =
        [typeof(IExternalAgents), typeof(IExternalAgentApprovalBridge), typeof(ISubprocessRuntime)];

    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var agents = context.Require<IExternalAgents>();
        var approvals = context.Require<IExternalAgentApprovalBridge>();
        var subprocess = context.Require<ISubprocessRuntime>();
        var environment = ExternalAgentEnvironment.Build(
            _options.ExtraEnvironment, _options.ExtraEnvironmentAllowlist);

        var runtime = new CodexRuntime(
            "codex", subprocess, approvals, _options, environment);
        var registration = agents.Register(runtime);
        context.Effect(registration.Dispose);

        if (_options.ExecArgv.Count > 0
            && _options.ExecArgv.Any(argument => argument.Contains("{prompt}", StringComparison.Ordinal)))
        {
            var oneshot = new CodexCliOneShotRuntime(
                "codex-exec", _options.ExecArgv, subprocess, _options, environment);
            var oneshotRegistration = agents.Register(oneshot);
            context.Effect(oneshotRegistration.Dispose);
        }
    }
}
