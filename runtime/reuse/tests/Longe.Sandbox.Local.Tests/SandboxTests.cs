using Cordis;
using Longe.Core;
using Longe.Core.Session;
using Longe.Fs;
using Longe.Fs.Local;
using Longe.Http;
using Longe.Subprocess;
using Longe.Subprocess.Local;

namespace Longe.Sandbox.Local.Tests;

public class SandboxTests : IDisposable
{
    private static readonly HttpChildEnvironmentPolicy DefaultChildEnvironment =
        HttpEgressPolicy.CaptureDefault().ChildEnvironment;

    private readonly string _root = Directory.CreateTempSubdirectory("longe-sandbox-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Escalation_only_widens_and_every_mode_is_recorded()
    {
        var records = new List<SandboxStateSnapshot>();
        var state = new SandboxState(
            SandboxPolicy.ReadOnly, SandboxEnforcement.Complete, _root, records.Add);
        Assert.Single(records); // 初始 mode 立即记录
        Assert.Equal(SandboxPolicy.ReadOnly, records[0].Policy);
        Assert.Equal(state.WorkspaceRoot, records[0].WorkspaceRoot);
        Assert.Equal(SandboxState.CanonicalizeRoot(_root), state.WorkspaceRoot);

        // 同模式重复升级是 no-op（dsh approveEscalation #4326）：不抛、不写新快照。
        await state.EscalateAsync(SandboxPolicy.ReadOnly);
        Assert.Single(records);
        Assert.Equal(SandboxPolicy.ReadOnly, state.Policy);

        await state.EscalateAsync(SandboxPolicy.WorkspaceWrite);
        await state.EscalateAsync(SandboxPolicy.DangerFullAccess);
        Assert.Equal(3, records.Count);
        Assert.Equal(SandboxPolicy.DangerFullAccess, records[2].Policy);
        Assert.Equal(SandboxPolicy.DangerFullAccess, state.Policy);

        // 收窄仍然 fail closed。
        var narrow = await Assert.ThrowsAsync<SandboxException>(
            () => state.EscalateAsync(SandboxPolicy.ReadOnly).AsTask());
        Assert.Equal(SandboxErrorCodes.NarrowDenied, narrow.Code);
        var narrowAgain = await Assert.ThrowsAsync<SandboxException>(
            () => state.EscalateAsync(SandboxPolicy.WorkspaceWrite).AsTask());
        Assert.Equal(SandboxErrorCodes.NarrowDenied, narrowAgain.Code);

        var bad = Assert.Throws<SandboxException>(
            () => new SandboxState(SandboxPolicy.ReadOnly, SandboxEnforcement.Complete, "relative/../path"));
        Assert.Equal(SandboxErrorCodes.BadWorkspace, bad.Code);
    }

    [Fact]
    public void Escalation_args_validation_skips_same_mode_and_treats_blank_justification_as_absent()
    {
        // 重复当前有效模式：空 justification 也不校验。
        SandboxEscalation.ValidateEscalationArgs(
            "workspace-write", "", SandboxPolicy.WorkspaceWrite);
        // 未给 sandbox_permissions：空白 justification 视为未给。
        SandboxEscalation.ValidateEscalationArgs(null, "  ");
        SandboxEscalation.ValidateEscalationArgs(null, "  ", SandboxPolicy.WorkspaceWrite);

        // 变宽 + 空 justification 仍拒绝。
        Assert.Throws<SandboxEscalationException>(
            () => SandboxEscalation.ValidateEscalationArgs(
                "danger-full-access", "", SandboxPolicy.WorkspaceWrite));
        Assert.Throws<SandboxEscalationException>(
            () => SandboxEscalation.ValidateEscalationArgs("danger-full-access", null));
        // 无 permissions 的非空白 justification 仍要求成对。
        Assert.Throws<SandboxEscalationException>(
            () => SandboxEscalation.ValidateEscalationArgs(null, "need it"));

        // 变宽 + 非空 justification 通过（审批后行）。
        SandboxEscalation.ValidateEscalationArgs(
            "danger-full-access", "need wider access", SandboxPolicy.WorkspaceWrite);
        // 词表外/无 effective mode 的裸值按未配对规则校验。
        SandboxEscalation.ValidateEscalationArgs(
            "workspace-write", "retry once", SandboxPolicy.ReadOnly);
    }

    // dsh 锚点 sandboxPermissions 拒绝文案：拒绝异常以
    // "it stays denied, so stop and explain instead of working around it" 结尾。
    [Fact]
    public async Task Rejected_escalation_exception_tells_the_model_to_stop_and_explain()
    {
        var context = new Context();
        var session = new InMemorySession(context);
        var agent = new RejectionAgent(session);
        var scope = new AgentPipelineScope(session: session);

        var exception = await Assert.ThrowsAsync<SandboxEscalationException>(
            () => SandboxEscalation.ApproveEscalationAsync(
                "danger-full-access",
                "need it",
                SandboxPolicy.ReadOnly,
                "file operation",
                new RejectingApprovalService(),
                agent,
                scope,
                "call-1",
                "write",
                CancellationToken.None).AsTask());

        Assert.EndsWith(
            "it stays denied, so stop and explain instead of working around it",
            exception.Message);
    }

    [Fact]
    public async Task Escalation_keeps_the_audit_reason_and_adds_localized_display_reason()
    {
        var context = new Context();
        var session = new InMemorySession(context);
        var agent = new RejectionAgent(session);
        var scope = new AgentPipelineScope(session: session);
        var approval = new CapturingApprovalService();

        var mode = await SandboxEscalation.ApproveEscalationAsync(
            "danger-full-access",
            "need it",
            SandboxPolicy.ReadOnly,
            "file operation",
            approval,
            agent,
            scope,
            "call-1",
            "write",
            CancellationToken.None);

        Assert.Equal(SandboxPolicy.DangerFullAccess, mode);
        var request = Assert.Single(approval.Requests);
        Assert.Equal("escalate sandbox to danger-full-access: need it", request.Reason);
        Assert.NotNull(request.DisplayReason);
        Assert.Equal(
            "Allow this operation with danger-full-access permissions: need it",
            request.DisplayReason["en"]);
        Assert.Equal("允许本次操作使用 danger-full-access 权限：need it", request.DisplayReason["zh"]);
    }

    private sealed class CapturingApprovalService : IApprovalService
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public ApprovalPolicy DefaultPolicy => ApprovalPolicy.Ask;

        public ApprovalPolicy EffectivePolicy(ISession session) => ApprovalPolicy.Ask;

        public ValueTask SetPolicyAsync(ISession session, ApprovalPolicy policy)
            => throw new NotSupportedException();

        public IDisposable RegisterAnswerer(ApprovalAnswerer answerer)
            => throw new NotSupportedException();

        public IDisposable RegisterListener(AgentPipelineScope? scope, ApprovalListener listener, bool prepend = false)
            => throw new NotSupportedException();

        public ValueTask<ApprovalOutcome> RequestAsync(ApprovalRequest request)
        {
            Requests.Add(request);
            return ValueTask.FromResult(ApprovalOutcome.AllowedOnce);
        }
    }

    private sealed class RejectingApprovalService : IApprovalService
    {
        public ApprovalPolicy DefaultPolicy => ApprovalPolicy.Ask;

        public ApprovalPolicy EffectivePolicy(ISession session) => ApprovalPolicy.Ask;

        public ValueTask SetPolicyAsync(ISession session, ApprovalPolicy policy)
            => throw new NotSupportedException();

        public IDisposable RegisterAnswerer(ApprovalAnswerer answerer)
            => throw new NotSupportedException();

        public IDisposable RegisterListener(AgentPipelineScope? scope, ApprovalListener listener, bool prepend = false)
            => throw new NotSupportedException();

        public ValueTask<ApprovalOutcome> RequestAsync(ApprovalRequest request)
            => ValueTask.FromResult(ApprovalOutcome.Rejected);
    }

    private sealed class RejectionAgent(ISession session) : Longe.TestSupport.FakeAgentBase
    {
        public override ISession Session => session;
    }

    [Fact]
    public async Task Sandbox_plugin_rejects_a_relative_workspace_root_at_load()
    {
        // dsh sandbox-policy：workspaceRoot 必须绝对，相对路径在加载时即失败。
        await using var context = new Context();
        var handle = context.Plugin(new SandboxStatePlugin(
            SandboxPolicy.ReadOnly, SandboxEnforcement.Complete, "relative/../path"));
        var failure = await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);
        var inner = Assert.IsType<SandboxException>(failure.InnerException);
        Assert.Equal(SandboxErrorCodes.BadWorkspace, inner.Code);
    }

    [MacOSOnlyFact]
    public async Task Prepared_launch_reports_the_backend_evidence()
    {
        await using var runtime = new SandboxedSubprocessRuntime(
            new SandboxState(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.Complete, _root),
            DefaultChildEnvironment);
        var sandbox = Assert.IsAssignableFrom<ISandboxProcessRuntime>(runtime);

        using var confined = await sandbox.PrepareLaunch(["/bin/sh", "-c", "true"], _root);
        Assert.Equal("/usr/bin/sandbox-exec", confined.Argv[0]);
        Assert.Equal(SandboxEnforcement.Complete, confined.Enforcement);
        Assert.Equal(["operation not permitted"], confined.DenialSignatures);
        var rule = Assert.Single(confined.RunnerFailureRules);
        Assert.Equal(["sandbox-exec: "], rule.FatalSignatures);

        // DangerFullAccess 透传：诚实地报告无圈定，不带拒绝方言。
        var state = new SandboxState(SandboxPolicy.ReadOnly, SandboxEnforcement.Complete, _root);
        await state.EscalateAsync(SandboxPolicy.DangerFullAccess);
        await using var open = new SandboxedSubprocessRuntime(state, DefaultChildEnvironment);
        using var passthrough = await Assert.IsAssignableFrom<ISandboxProcessRuntime>(open)
            .PrepareLaunch(["/bin/sh"], _root);
        Assert.Equal(["/bin/sh"], passthrough.Argv);
        Assert.Equal(SandboxEnforcement.None, passthrough.Enforcement);
        Assert.Empty(passthrough.DenialSignatures);
        Assert.Empty(passthrough.RunnerFailureRules);
    }

    [Fact]
    public async Task Cancellation_during_confine_never_publishes_a_launch()
    {
        // 第二次 policy 读取（confine 内的快照）触发取消：发布前检查必须在
        // admission 取得之后、launch 交还之前终止调用——已取消的调用不分配进程。
        var cts = new CancellationTokenSource();
        await using var runtime = new SandboxedSubprocessRuntime(
            new CancellingState(cts), DefaultChildEnvironment);
        var sandbox = Assert.IsAssignableFrom<ISandboxProcessRuntime>(runtime);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sandbox.PrepareLaunch(["/bin/sh"], _root, cancellation: cts.Token).AsTask());
    }

    [Fact]
    public async Task Spawn_honours_a_precancelled_spec_before_allocating()
    {
        await using var runtime = new SandboxedSubprocessRuntime(
            new SandboxState(SandboxPolicy.DangerFullAccess, SandboxEnforcement.None, _root),
            DefaultChildEnvironment);
        Assert.ThrowsAny<OperationCanceledException>(() => runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sh"], _root, SubprocessStdio.Collect(4096), graceMs: 100,
            cancellation: new CancellationToken(canceled: true))));
    }

    [Fact]
    public async Task Workspace_root_canonicalizes_like_the_filesystem_target_key()
    {
        // 写门比较 root 与 target key：二者必须出自同一 realpath 身份，链接链也要解析到底。
        if (OperatingSystem.IsWindows()) return;
        var real = Directory.CreateDirectory(Path.Combine(_root, "real")).FullName;
        var first = Path.Combine(_root, "first-hop");
        var second = Path.Combine(_root, "second-hop");
        Directory.CreateSymbolicLink(first, real);
        Directory.CreateSymbolicLink(second, first);

        var key = (await new LocalFileSystem(_root).ResolveAsync(second)).TargetKey;

        Assert.Equal(key, SandboxState.CanonicalizeRoot(second));
        Assert.Equal(key, SandboxState.CanonicalizeRoot(real));
        Assert.Null(File.ResolveLinkTarget(key, returnFinalTarget: false));
    }

    [Fact]
    public void Profiles_confine_writes_by_policy()
    {
        var canonical = SandboxState.CanonicalizeRoot(_root);
        var readOnly = SeatbeltProfile.Build(SandboxPolicy.ReadOnly, canonical);
        Assert.Contains("(deny default)", readOnly);
        Assert.DoesNotContain(canonical, readOnly); // read-only 不写 workspace

        var workspace = SeatbeltProfile.Build(SandboxPolicy.WorkspaceWrite, canonical);
        var escaped = canonical.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        Assert.Contains($"(subpath \"{escaped}\")", workspace);

        Assert.Throws<SandboxException>(
            () => SeatbeltProfile.Build(SandboxPolicy.DangerFullAccess, _root));
    }

    [Fact]
    public async Task Confined_spawn_wraps_argv_and_escalation_unwraps()
    {
        if (!SessionSandboxState.NativeAvailable)
        {
            // 无同机原生隔离后端的平台（Windows 或无 Landlock ABI ≥ 3 的 Linux）：构造即 fail-closed。
            var failure = Assert.Throws<SandboxException>(() => new SandboxedSubprocessRuntime(
                new SandboxState(SandboxPolicy.ReadOnly, SandboxEnforcement.None, _root),
                DefaultChildEnvironment));
            Assert.Equal(SandboxErrorCodes.Unavailable, failure.Code);
            return;
        }

        var outsideRoot = SandboxFixtureDirectory.Create("longe-sandbox-outside-");
        try
        {
            await using var runtime = new SandboxedSubprocessRuntime(
                new SandboxState(SandboxPolicy.WorkspaceWrite, SandboxEnforcement.Complete, _root),
                DefaultChildEnvironment);

            // workspace-write：workspace 内可写，workspace 与临时区之外的写入被原生沙箱拒绝。
            var inside = await Run(runtime, "/bin/sh", "-c", $"echo ok > '{_root}/allowed.txt' && cat '{_root}/allowed.txt'");
            Assert.Equal(0, inside.ExitCode);

            var outsideProbe = Path.Combine(outsideRoot, "longe-sandbox-probe.txt");
            var outside = await Run(runtime, "/bin/sh", "-c", $"echo no > '{outsideProbe}'");
            Assert.NotEqual(0, outside.ExitCode);
            Assert.False(File.Exists(outsideProbe));

            // read-only：连 workspace 也不可写。
            await using var readOnlyRuntime = new SandboxedSubprocessRuntime(
                new SandboxState(SandboxPolicy.ReadOnly, SandboxEnforcement.Complete, _root),
                DefaultChildEnvironment);
            var denied = await Run(readOnlyRuntime, "/bin/sh", "-c", $"echo no > '{_root}/denied.txt'");
            Assert.NotEqual(0, denied.ExitCode);
            Assert.False(File.Exists(Path.Combine(_root, "denied.txt")));

            // escalation：显式 widen 后不再包装。
            var state = new SandboxState(SandboxPolicy.ReadOnly, SandboxEnforcement.Complete, _root);
            await using var escalating = new SandboxedSubprocessRuntime(
                state,
                DefaultChildEnvironment);
            await state.EscalateAsync(SandboxPolicy.DangerFullAccess);
            var free = await Run(escalating, "/bin/sh", "-c", $"echo yes > '{outsideRoot}/after.txt' && cat '{outsideRoot}/after.txt'");
            Assert.Equal(0, free.ExitCode);
        }
        finally
        {
            Directory.Delete(outsideRoot, recursive: true);
        }
    }

    private static async Task<SubprocessOutcome> Run(
        ISubprocessRuntime runtime, params string[] argv)
    {
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            argv,
            Path.GetTempPath(),
            SubprocessStdio.Collect(64 * 1024),
            graceMs: 500));
        return await handle.Done.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Sandboxed_runtime_forwards_the_envelope_and_support()
    {
        await using var inner = new LocalSubprocessRuntime();
        await using var runtime = new SandboxedSubprocessRuntime(
            new SandboxState(SandboxPolicy.DangerFullAccess, SandboxEnforcement.Complete, _root),
            DefaultChildEnvironment);

        // 支持集原样转发；envelope 经同一 helper/Job 路径落地（DangerFullAccess
        // 不包 seatbelt，不影响 POSIX rlimit 语义）。
        Assert.Equal(
            inner.EnvelopeSupport.FileDescriptors,
            runtime.EnvelopeSupport.FileDescriptors);
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            ["/bin/sh", "-c", "ulimit -c"],
            Path.GetTempPath(),
            SubprocessStdio.Collect(64 * 1024),
            graceMs: 500,
            envelope: new ProcessResourceEnvelope(maxCoreFileBytes: 0)));
        var outcome = await handle.Done.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal("0", handle.CollectedStdout!.ReadFrom(0).Text.Trim());

        // 支持集逐字段与内层一致——Linux 本地全支持，此处无可拒绝项。
        Assert.Equal(inner.EnvelopeSupport.CpuTime, runtime.EnvelopeSupport.CpuTime);
        Assert.Equal(inner.EnvelopeSupport.AddressSpace, runtime.EnvelopeSupport.AddressSpace);
        Assert.Equal(inner.EnvelopeSupport.Processes, runtime.EnvelopeSupport.Processes);
        Assert.Equal(inner.EnvelopeSupport.CoreFileSize, runtime.EnvelopeSupport.CoreFileSize);

        // 本地 world 声明不了的 ceiling 同样被拒，不得穿透到 inner（macOS=AS；
        // Windows=nofile，已在上方早退；Linux 全支持，无可拒绝字段）。
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var ex = Assert.Throws<SubprocessSpawnException>(() => runtime.Spawn(
            new SubprocessSpawnSpec(
                ["/bin/echo", "x"],
                Path.GetTempPath(),
                SubprocessStdio.Collect(1024),
                graceMs: 500,
                envelope: new ProcessResourceEnvelope(maxAddressSpaceBytes: 1L << 20))));
        Assert.Contains("sandboxed-local", ex.Message);
    }

    [MacOSOnlyFact]
    public async Task Sandbox_plugin_uses_the_exact_injected_child_environment_policy()
    {
        const string capturedSentinel = "sandbox-captured-policy";
        const string ambientSentinel = "sandbox-ambient-policy";
        var previousProxy = Environment.GetEnvironmentVariable("HTTP_PROXY");
        Environment.SetEnvironmentVariable("HTTP_PROXY", $"http://{ambientSentinel}:8080");
        try
        {
            var policy = HttpEgressPolicy.Capture(
                HttpClient.DefaultProxy,
                environment: new Dictionary<string, string>
                {
                    ["HTTP_PROXY"] = $"http://{capturedSentinel}:8080",
                });
            await using var context = new Context();
            await context.Provide<IHttpEgressClientFactory>(
                new HttpEgressClientFactory(policy)).Completion;
            await context.Provide<ISandboxState>(new SandboxState(
                SandboxPolicy.DangerFullAccess,
                SandboxEnforcement.Complete,
                _root)).Completion;
            await context.Plugin(new Longe.Core.Session.InMemorySessionPlugin()).Completion;
            await context.Plugin(new SandboxPolicyPlugin()).Completion;
            var plugin = context.Plugin(new SandboxedSubprocessPlugin());
            await plugin.AwaitSettledAsync();
            var runtime = context.Require<ISubprocessRuntime>();
            var session = context.Require<Longe.Core.ISessionFactory>().Create(Longe.Core.SessionId.Create());
            using var ambient = Longe.Core.AmbientSession.Bind(session);
            var handle = runtime.Spawn(new SubprocessSpawnSpec(
                ["/bin/sh", "-c", "printf '%s' \"${HTTP_PROXY-<missing>}\""],
                _root,
                SubprocessStdio.Collect(64 * 1024),
                graceMs: 500,
                environmentTrust: HttpChildTrustTier.TrustedHost));

            await handle.Done.WaitAsync(TimeSpan.FromSeconds(15));
            var output = handle.CollectedStdout!.ReadFrom(0).Text;

            Assert.Contains(capturedSentinel, output, StringComparison.Ordinal);
            Assert.DoesNotContain(ambientSentinel, output, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", previousProxy);
        }
    }

    [Fact]
    public async Task Split_world_composition_fails_at_load()
    {
        await using var context = new Context();
        context.Plugin(new LocalFileSystemPlugin(_root));
        context.Plugin(new LocalSubprocessPlugin());
        // 同一 world：guard 通过。
        context.Plugin(new ExecutionWorldGuardPlugin());

        await using var split = new Context();
        split.Plugin(new LocalFileSystemPlugin(_root));
        split.Plugin(new UnboundSubprocessPlugin());
        var handle = split.Plugin(new ExecutionWorldGuardPlugin());
        await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);
    }

    [Fact]
    public async Task Late_mounting_world_provider_is_caught_by_startup_preflight()
    {
        // guard apply 时只有 local provider；remote-bound provider 在 guard 之后挂载——
        // RunWhenReady 的全量枚举必须在 startup drain 里拒绝（服务前的 preflight），
        // 而不是等某个 consumer 撞线。
        await using var context = new Context();
        context.Plugin(new LocalFileSystemPlugin(_root));
        context.Plugin(new LocalSubprocessPlugin());
        var guard = context.Plugin(new ExecutionWorldGuardPlugin());
        await guard.Completion;
        context.Plugin(new LateRemoteProviderPlugin());

        var ex = await Assert.ThrowsAsync<SandboxException>(() => context.StartAsync().AsTask());
        Assert.Equal(SandboxErrorCodes.SplitWorld, ex.Code);
        Assert.Contains("remote:fake", ex.Message);
    }

    [Fact]
    public async Task Process_authority_without_world_binding_fails_the_guard()
    {
        // 不实现 IWorldBound 的 ISubprocessRuntime 无法参与 world 比对——
        // fail closed，而不是按"假设本地"放行。
        await using var context = new Context();
        context.Plugin(new TrulyUnboundSubprocessPlugin());
        var handle = context.Plugin(new ExecutionWorldGuardPlugin());
        var ex = await Assert.ThrowsAsync<PluginApplyException>(() => handle.Completion);
        var inner = Assert.IsType<SandboxException>(ex.InnerException);
        Assert.Equal(SandboxErrorCodes.SplitWorld, inner.Code);
        Assert.Contains("unbound", inner.Message);
    }

    [Fact]
    public async Task Remote_world_disables_capability_consumers_and_report_records_them()
    {
        // 远程执行 world：进程 authority 声明零能力。需要 Pty / LivePipes 的
        // consumer 在挂载时禁用并写入 world-report；remote runtime 的 Spawn
        // 计数为零——拒绝发生在任何远端副作用之前。
        var remote = new FakeRemoteRuntime();
        await using var context = new Context();
        context.Plugin(new FixedWorldSubprocessPlugin(remote));
        context.Plugin(new WorldReportPlugin());
        var ptyConsumer = context.Plugin(new PtyConsumerPlugin());
        var pipeConsumer = context.Plugin(new PipeConsumerPlugin());
        context.Plugin(new ExecutionWorldGuardPlugin());

        var ptyFailure = await Assert.ThrowsAsync<PluginApplyException>(() => ptyConsumer.Completion);
        Assert.IsType<WorldUnavailableException>(ptyFailure.InnerException);
        var pipeFailure = await Assert.ThrowsAsync<PluginApplyException>(() => pipeConsumer.Completion);
        Assert.IsType<WorldUnavailableException>(pipeFailure.InnerException);

        // 单一 world（都是 remote:fake）成立——禁用 consumer 不拖垮组合。
        await context.StartAsync();
        var snapshot = context.Require<IExecutionWorldReport>().Snapshot();
        Assert.Equal(["remote:fake"], snapshot.WorldIds);
        Assert.Equal(WorldCapabilities.None, snapshot.Capabilities);
        Assert.Equal(2, snapshot.DisabledConsumers.Count);
        Assert.Contains(snapshot.DisabledConsumers,
            c => c.Consumer == "pty-consumer" && c.Missing == WorldCapabilities.Pty);
        Assert.Contains(snapshot.DisabledConsumers,
            c => c.Consumer == "pipe-consumer" && c.Missing == WorldCapabilities.LivePipes);
        Assert.Contains(snapshot.InactiveFibers,
            f => f.Bucket == "Failed" && f.PluginType == typeof(PtyConsumerPlugin).FullName);
        Assert.Equal(0, remote.SpawnCount);
    }

    [Fact]
    public async Task World_report_on_local_world_lists_full_capabilities()
    {
        await using var context = new Context();
        context.Plugin(new LocalFileSystemPlugin(_root));
        context.Plugin(new LocalSubprocessPlugin());
        context.Plugin(new WorldReportPlugin());
        context.Plugin(new ExecutionWorldGuardPlugin());
        await context.StartAsync();

        var snapshot = context.Require<IExecutionWorldReport>().Snapshot();
        Assert.Equal(["local"], snapshot.WorldIds);
        Assert.Equal(
            WorldCapabilities.Pty | WorldCapabilities.LivePipes,
            snapshot.Capabilities);
        Assert.Empty(snapshot.DisabledConsumers);
        Assert.Contains(snapshot.Providers,
            p => p.ServiceKey == nameof(ISubprocessRuntime) && p.WorldId == "local");
        Assert.Contains(snapshot.Providers,
            p => p.ServiceKey == nameof(IFileSystem) && p.WorldId == "local");
    }

    private sealed class UnboundSubprocessPlugin : Plugin
    {
        protected override void Apply(Context context)
            => context.Provide<ISubprocessRuntime>(new FakeRemoteRuntime());
    }

    private sealed class TrulyUnboundSubprocessPlugin : Plugin
    {
        protected override void Apply(Context context)
            => context.Provide<ISubprocessRuntime>(new TrulyUnboundRuntime());
    }

    private sealed class FixedWorldSubprocessPlugin(FakeRemoteRuntime runtime) : Plugin
    {
        protected override void Apply(Context context)
            => context.Provide<ISubprocessRuntime>(runtime);
    }

    /// <summary>guard 之后挂载的 remote-bound provider：靠 RunWhenReady 兜底捕捉。</summary>
    private sealed class LateRemoteProviderPlugin : Plugin
    {
        protected override void Apply(Context context)
            => context.Provide(new LateBoundMarker());
    }

    private sealed class LateBoundMarker : IWorldBound
    {
        public string WorldId => "remote:fake";
    }

    /// <summary>需要 Pty 的 consumer stub——走与 terminal-local 相同的能力闸。</summary>
    private sealed class PtyConsumerPlugin : Plugin
    {
        public override IReadOnlyList<Type> Inject { get; } = [typeof(ISubprocessRuntime)];

        protected override void Apply(Context context)
            => WorldCapabilityGate.Require(
                context, context.Require<ISubprocessRuntime>(), "pty-consumer", WorldCapabilities.Pty);
    }

    /// <summary>需要 LivePipes 的 consumer stub——走与 stdio-lsp 相同的能力闸。</summary>
    private sealed class PipeConsumerPlugin : Plugin
    {
        public override IReadOnlyList<Type> Inject { get; } = [typeof(ISubprocessRuntime)];

        protected override void Apply(Context context)
            => WorldCapabilityGate.Require(
                context, context.Require<ISubprocessRuntime>(), "pipe-consumer", WorldCapabilities.LivePipes);
    }

    private sealed class FakeRemoteRuntime : ISubprocessRuntime, IWorldBound, IWorldCapabilities
    {
        public string WorldId => "remote:fake";
        public WorldCapabilities Capabilities => WorldCapabilities.None;
        public int SpawnCount { get; private set; }

        public ValueTask<string> ResolveExecutableAsync(
            string command,
            IReadOnlyDictionary<string, string?>? environment = null,
            CancellationToken cancellation = default)
            => ValueTask.FromResult(command);

        public ISubprocessHandle Spawn(SubprocessSpawnSpec spec)
        {
            SpawnCount++;
            throw new NotSupportedException();
        }
    }

    /// <summary>在 confine 内的第二次 policy 读取时取消给定 token——模拟 confine 进行中被取消。</summary>
    private sealed class CancellingState(CancellationTokenSource cts) : ISandboxState
    {
        private int _reads;

        public SandboxPolicy Policy
        {
            get
            {
                // 构造期快照不取消；confine 内的第二次读取才触发。
                if (Interlocked.Increment(ref _reads) > 1)
                {
                    cts.Cancel();
                }

                return SandboxPolicy.DangerFullAccess;
            }
        }

        public SandboxEnforcement Enforcement => SandboxEnforcement.None;

        public string WorkspaceRoot => "/";

        public ValueTask EscalateAsync(SandboxPolicy wider, CancellationToken cancellation = default)
            => ValueTask.CompletedTask;
    }

    /// <summary>完全未声明 world 的进程 authority：guard 必须按 unbound 拒绝。</summary>
    private sealed class TrulyUnboundRuntime : ISubprocessRuntime
    {
        public ValueTask<string> ResolveExecutableAsync(
            string command,
            IReadOnlyDictionary<string, string?>? environment = null,
            CancellationToken cancellation = default)
            => ValueTask.FromResult(command);

        public ISubprocessHandle Spawn(SubprocessSpawnSpec spec)
            => throw new NotSupportedException();
    }

    private sealed class MacOSOnlyFactAttribute : FactAttribute
    {
        public MacOSOnlyFactAttribute()
        {
            if (!OperatingSystem.IsMacOS())
            {
                Skip = "macOS Seatbelt only: sandbox-exec backend test.";
            }
        }
    }
}
