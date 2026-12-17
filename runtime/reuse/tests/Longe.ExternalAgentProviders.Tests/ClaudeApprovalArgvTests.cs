using System.Text.Json.Nodes;
using Longe.ExternalAgents;
using LongePlugins.AgentClaude;

namespace LongeExternalAgentProvidersTests;

/// <summary>
/// 回归 PR #1227 复审 #1191：审批桥 argv 清洗既不能误删后续合法 flag、不能动 argv[0]
/// （可执行文件），也不能把会绕过 <c>--permission-prompt-tool</c> 的参数留给 CLI。
/// </summary>
public sealed class ClaudeApprovalArgvTests
{
    private static async Task<string[]> SpawnedArgvAsync(params string[] extra)
    {
        var runtime = new ClaudeRuntime(
            "claude",
            FakeHarness.Runtime,
            new FakeHarness.RecordingApprovalBridge(),
            new AgentClaudeOptions
            {
                Argv = [.. FakeHarness.Argv("fake-claude", "default"), .. extra],
            },
            new Dictionary<string, string>());
        var session = await runtime.StartSessionAsync(FakeHarness.Spec());
        try
        {
            var updates = new List<ExternalAgentUpdate>();
            await foreach (var update in runtime.PromptAsync(session, "argv"))
            {
                updates.Add(update);
            }

            var init = updates.Single(update =>
                update.Payload is JsonObject payload && payload["subtype"]?.GetValue<string>() == "init");
            return [.. ((JsonObject)init.Payload!)["argv"]!.AsArray().Select(node => node!.GetValue<string>())];
        }
        finally
        {
            await runtime.CloseSessionAsync(session);
        }
    }

    [Fact]
    public async Task Valueless_permission_prompt_tool_does_not_swallow_the_next_flag()
    {
        // 用户配置里写的是"无值形式"：紧随其后的 --verbose 是合法 flag，不能被当作被替换的值删掉。
        var argv = await SpawnedArgvAsync("--permission-prompt-tool", "--verbose");

        Assert.Contains("--verbose", argv);
        Assert.Single(argv, argument => argument == "--permission-prompt-tool");
        Assert.Equal("stdio", argv[Array.IndexOf(argv, "--permission-prompt-tool") + 1]);
    }

    [Fact]
    public async Task Approval_bypass_flags_are_stripped_from_the_spawn_argv()
    {
        var argv = await SpawnedArgvAsync(
            "--dangerously-skip-permissions",
            "--allow-dangerously-skip-permissions",
            "--allowedTools", "Bash", "Write",
            "--allowed-tools=Read",
            "--settings", "/tmp/user-settings.json",
            "--permission-mode=bypassPermissions");

        Assert.DoesNotContain("--dangerously-skip-permissions", argv);
        Assert.DoesNotContain("--allow-dangerously-skip-permissions", argv);
        Assert.DoesNotContain("--allowedTools", argv);
        Assert.DoesNotContain("--allowed-tools", argv);
        Assert.DoesNotContain("Bash", argv);
        Assert.DoesNotContain("Write", argv);
        Assert.DoesNotContain("Read", argv);
        Assert.DoesNotContain("--settings", argv);
        Assert.DoesNotContain("/tmp/user-settings.json", argv);
        Assert.DoesNotContain(argv, argument => argument.StartsWith("--permission-mode=", StringComparison.Ordinal));
        // 审批桥仍然真实启用，且被强制成唯一的生效值。
        Assert.Equal("stdio", argv[Array.IndexOf(argv, "--permission-prompt-tool") + 1]);
        Assert.Equal("default", argv[Array.IndexOf(argv, "--permission-mode") + 1]);
    }

    [Fact]
    public void Executable_argument_is_never_treated_as_a_stripped_flag()
    {
        // argv[0] 是可执行文件；旧规则从 index 0 起扫，`["--permission-prompt-tool"]` 这种
        // 只有一个元素的配置会把可执行位删空。
        List<string> argv = ["--permission-prompt-tool", "stdio"];
        ClaudeRuntime.RemoveOptionWithValue(argv, "--permission-prompt-tool");
        Assert.Equal(["--permission-prompt-tool", "stdio"], argv);

        List<string> normal = ["claude", "--permission-prompt-tool", "x", "--verbose"];
        ClaudeRuntime.RemoveOptionWithValue(normal, "--permission-prompt-tool");
        Assert.Equal(["claude", "--verbose"], normal);
    }

    [Fact]
    public void Bypass_flag_removal_keeps_the_executable_and_neighbouring_flags()
    {
        List<string> argv = ["claude", "--dangerously-skip-permissions", "--verbose"];
        ClaudeRuntime.RemoveFlag(argv, "--dangerously-skip-permissions");
        Assert.Equal(["claude", "--verbose"], argv);

        // 值形式与独立形式都要剥掉；后续 flag 不能被一并吃掉。
        List<string> allowed = ["claude", "--allowedTools=Bash", "--allowed-tools", "Bash", "Write", "--verbose"];
        ClaudeRuntime.RemoveVariadicOption(allowed, "--allowedTools");
        ClaudeRuntime.RemoveVariadicOption(allowed, "--allowed-tools");
        Assert.Equal(["claude", "--verbose"], allowed);
    }
}
