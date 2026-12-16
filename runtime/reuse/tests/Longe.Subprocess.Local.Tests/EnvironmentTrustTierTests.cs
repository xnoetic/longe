using Longe.Http;
using Longe.Subprocess;

namespace Longe.Subprocess.Local.Tests;

public class EnvironmentTrustTierTests
{
    [Fact]
    public void Environment_scrub_applies_the_requested_child_trust_tier()
    {
        var policy = HttpEgressPolicy.Capture(
            HttpClient.DefaultProxy,
            environment: new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = "http://user:password@proxy.invalid:8080",
                ["https_proxy"] = "http://proxy.invalid:8080",
            });

        var model = EnvironmentScrub.ChildEnv(
            extra: null,
            HttpChildTrustTier.ModelAuthoredWorker,
            policy.ChildEnvironment);
        var trusted = EnvironmentScrub.ChildEnv(
            extra: null,
            HttpChildTrustTier.TrustedHost,
            policy.ChildEnvironment);

        Assert.DoesNotContain(model, pair =>
            string.Equals(pair.Key, "HTTP_PROXY", StringComparison.OrdinalIgnoreCase)
            && pair.Value.Contains("user:password", StringComparison.Ordinal));
        Assert.Contains(trusted, pair =>
            string.Equals(pair.Key, "HTTP_PROXY", StringComparison.OrdinalIgnoreCase)
            && pair.Value == "http://user:password@proxy.invalid:8080");
    }

    [Fact]
    public async Task Local_runtime_applies_spawn_spec_trust_to_the_real_child()
    {
        var policy = HttpEgressPolicy.Capture(
            HttpClient.DefaultProxy,
            environment: new Dictionary<string, string>
            {
                ["HTTP_PROXY"] = "http://user:password@proxy.invalid:8080",
                ["https_proxy"] = "http://proxy.invalid:8080",
            });
        await using var runtime = new LocalSubprocessRuntime(policy.ChildEnvironment);
        var argv = OperatingSystem.IsWindows()
            ? new[] { "cmd.exe", "/d", "/c", "set" }
            : new[] { "/usr/bin/env" };
        var handle = runtime.Spawn(new SubprocessSpawnSpec(
            argv,
            Path.GetTempPath(),
            SubprocessStdio.Collect(64 * 1024),
            1000,
            environmentTrust: HttpChildTrustTier.ModelAuthoredWorker));

        await handle.Done;
        var text = handle.CollectedStdout!.ReadFrom(0).Text;

        Assert.DoesNotContain("user:password", text, StringComparison.Ordinal);
        Assert.Contains("proxy.invalid:8080", text, StringComparison.Ordinal);
    }
}
