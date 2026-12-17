using Longe.ExternalAgents;
using Longe.Subprocess;
using Longe.Subprocess.Local;
using LongePlugins.AgentAcp;

namespace LongeExternalAgentProvidersTests;

/// <summary>夹具公共底座：真实 subprocess runtime + fakes DLL 路径。</summary>
internal static class FakeHarness
{
    private static LocalSubprocessRuntime? _runtime;
    private static readonly object Gate = new();

    /// <summary>共享真实 subprocess runtime（测试进程级单例，进程退出随 kernel 回收子进程）。</summary>
    public static ISubprocessRuntime Runtime
    {
        get
        {
            lock (Gate)
            {
                return _runtime ??= new LocalSubprocessRuntime();
            }
        }
    }

    /// <summary>fakes 自包含 DLL（dotnet 直跑）。跟随测试自身的构建配置定位输出。</summary>
    public static string FakeDll =>
        Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "Longe.ExternalAgentProviders.Fakes",
            "bin", Longe.TestSupport.TestBuildConfiguration.Name, "net10.0", "Longe.ExternalAgentProviders.Fakes.dll");

    /// <summary>定位 dotnet 可执行。</summary>
    public static string DotNet =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".dotnet", "dotnet");

    /// <summary>以 fakes DLL 构造一个 agent argv。</summary>
    public static IReadOnlyList<string> Argv(string mode, string? scenario = null)
    {
        var argv = new List<string> { DotNet, Path.GetFullPath(FakeDll), mode };
        if (scenario is not null)
        {
            argv.Add("--scenario");
            argv.Add(scenario);
        }

        return argv;
    }

    /// <summary>构建一个 AcpClientRuntime 指向夹具。</summary>
    public static AcpClientRuntime AcpRuntime(string scenario = "default")
        => new(
            "fake-acp",
            "fake-acp",
            Argv("fake-acp", scenario),
            Runtime,
            new RecordingApprovalBridge(),
            new AgentAcpOptions(),
            EnvironmentScrub.ScrubbedParentEnv().ToDictionary(kv => kv.Key, kv => kv.Value));

    /// <summary>记录型审批桥：回答固定可配。</summary>
    internal sealed class RecordingApprovalBridge : IExternalAgentApprovalBridge
    {
        public List<(string Kind, string? Detail, int Options)> Requests { get; } = [];
        public bool Grant { get; set; } = true;

        public ValueTask<bool> RequestPermissionAsync(
            ExternalAgentSessionSpec spec,
            string providerId,
            string kind,
            string? detail,
            int optionCount,
            CancellationToken cancellation = default)
        {
            Requests.Add((kind, detail, optionCount));
            return ValueTask.FromResult(Grant);
        }
    }

    /// <summary>最小 spec。</summary>
    public static ExternalAgentSessionSpec Spec(string? cwd = null) => new()
    {
        WorkingDirectory = cwd ?? Directory.GetCurrentDirectory(),
    };
}
