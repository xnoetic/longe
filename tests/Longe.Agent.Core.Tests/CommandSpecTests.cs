using Longe.Agent.Core;

namespace Longe.Agent.Core.Tests;

// S-41, R-22. Synthetic inputs avoid touching the caller's installed tools or credentials.
public sealed class CommandSpecTests
{
    [Theory]
    [InlineData("macOS", "/项目 a", "子 目录", "/项目 a/子 目录", true)]
    [InlineData("Linux", "/项目 a", null, "/项目 a", true)]
    [InlineData("Windows", "/项目", null, "/项目", false)]
    [InlineData("unknown", "/项目", null, "/项目", false)]
    [InlineData("macOS", "/a", "../ab", "/ab", false)]
    [InlineData("Linux", "/a", "link", "/b", false)]
    [InlineData("Linux", "/a", "/a", "/a", false)]
    [InlineData("macOS", "/a", "~/dir", "/a/dir", false)]
    [InlineData("Linux", "/a", "\n", "/a", false)]
    public void Resolution(string os, string root, string? input, string real, bool allowed)
    {
        var host = new Dictionary<string,string> { ["PATH"] = "/usr/bin:.:tools::/usr/bin/", ["HOME"] = "/h",
            ["LONGE_SENSITIVE"] = "private", ["GH_PAT"] = "private", ["DATABASE_URL"] = "private",
            ["SSH_AUTH_SOCK"] = "private", ["BASH_ENV"] = "private", ["https_proxy"] = "private" };
        var env = CommandEnvironment.Capture(os, host, "/h", "/tmp");
        host["PATH"] = "/changed";
        var spec = CommandSpec.Resolve(env, new(root, "root-id"), "pwd", 120, input, new(real,"dir-id"), false, false);
        Assert.Equal(allowed, spec != null);
        if (spec == null) return;
        Assert.Equal("/bin/bash", spec.Shell);
        Assert.Equal(["--noprofile", "--norc", "-c", "pwd"], spec.Arguments.ToArray());
        Assert.Equal(real, spec.Directory.Path);
        Assert.Equal("/usr/bin:/opt/homebrew/bin:/usr/local/bin:/h/.local/bin:/h/.bun/bin:/h/.cargo/bin:/bin", env.Managed["PATH"]);
        Assert.Equal("/usr/bin", env.SearchPath.Single(f => f.Inherited).Path);
        Assert.Equal("/h", Assert.Single(env.Inherited).Value);
        Assert.DoesNotContain("private", env.Managed.Values);
        Assert.Equal("0", env.Managed["GIT_TERMINAL_PROMPT"]);
    }
}
