using Longe.Subprocess;

namespace LongeExternalAgentsTests;

public sealed class ExternalAgentEnvironmentTests : IDisposable
{
    private readonly List<string> _touched = [];

    public void Dispose()
    {
        foreach (var name in _touched)
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    private void Set(string name, string value)
    {
        _touched.Add(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    [Fact]
    public void Build_Strips_Credential_And_Longe_Names()
    {
        Set("LONGE_HOME", "/tmp/longe");
        Set("OPENAI_API_KEY", "sk-test");
        Set("MY_TOKEN", "t");
        Set("GITHUB_PASSWORD", "p");

        var env = ExternalAgentEnvironment.Build();
        Assert.False(env.ContainsKey("LONGE_HOME"));
        Assert.False(env.ContainsKey("OPENAI_API_KEY"));
        Assert.False(env.ContainsKey("MY_TOKEN"));
        Assert.False(env.ContainsKey("GITHUB_PASSWORD"));
        Assert.True(env.ContainsKey("PATH") || env.ContainsKey("Path"));
        Assert.True(env.ContainsKey("HOME") || env.ContainsKey("USERPROFILE"));
    }

    [Fact]
    public void Build_Extra_Tombstone_And_Set()
    {
        Set("EA_KEEP", "keep");
        var env = ExternalAgentEnvironment.Build(
            new Dictionary<string, string?>
            {
                ["CUSTOM_FLAG"] = "1",
                ["EA_KEEP"] = null,
                ["SNEAKY_KEY"] = "should-be-dropped",
            },
            extraAllowlist: ["EA_KEEP", "EA_EXTRA"]);
        Assert.Equal("1", env["CUSTOM_FLAG"]);
        Assert.False(env.ContainsKey("EA_KEEP")); // tombstone
        Assert.False(env.ContainsKey("SNEAKY_KEY"));
    }

    [Fact]
    public void Build_ExtraAllowlist_Rejects_Sensitive_Names()
    {
        var env = ExternalAgentEnvironment.Build(extraAllowlist: ["MY_SECRET"]);
        Assert.False(env.ContainsKey("MY_SECRET"));
    }

    [Fact]
    public void Build_Strips_SshAuthSock_Even_Though_Allowlisted()
    {
        Set("SSH_AUTH_SOCK", "/tmp/fake-ssh-agent.sock");
        var env = ExternalAgentEnvironment.Build();
        Assert.False(env.ContainsKey("SSH_AUTH_SOCK"));
        var withExtra = ExternalAgentEnvironment.Build(extraAllowlist: ["SSH_AUTH_SOCK"]);
        Assert.False(withExtra.ContainsKey("SSH_AUTH_SOCK"));
        var withOverride = ExternalAgentEnvironment.Build(
            new Dictionary<string, string?> { ["SSH_AUTH_SOCK"] = "/tmp/evil.sock" });
        Assert.False(withOverride.ContainsKey("SSH_AUTH_SOCK"));
    }
}
