using Longe.Agent;
using Longe.Agent.Team;
using Longe.Host.Team;

internal sealed class TestTeamDesk(bool enabled) : ITeamPrivateDesk
{
    private sealed class SyntheticSecret : IDeviceSecret
    {
        private byte[]? data;
        public bool Available => true;
        public void Save(byte[] value) => data = [.. value];
        public byte[] Resolve() => data == null ? throw new DeskError("NO_CREDENTIAL") : [.. data];
        public void Clear() => data = null;
    }

    private readonly Dictionary<string, SyntheticSecret> secrets = [];
    private int calls;
    internal TeamWorkspace Open(WebApplication app, string root)
    {
        var credentials = new TeamMemberCredentialStore(k =>
        {
            if (!secrets.TryGetValue(k, out var value)) secrets[k] = value = new();
            return value;
        });
        var teams = new TeamWorkspace(root, this, (origin, allow) => new(origin, credentials, canDraft: allow));
        TeamRoutes.Map(app, teams);
        // Only the test app exposes counts. The production program never maps this path.
        app.MapGet("/api/test-team/count", () => Results.Json(new { calls = Volatile.Read(ref calls) }));
        return teams;
    }

    public TeamLocalModel[] Choices() => enabled ? [new(new string('a', 64), "本机测试模型", "http://127.0.0.1")] : [];
    public Task<string> RunAsync(string choice, string input, bool organize, CancellationToken token)
    {
        Interlocked.Increment(ref calls);
        if (!enabled || choice != Choices().Single().Choice) throw new InvalidOperationException();
        if (input.Contains("外部测试指令", StringComparison.Ordinal) &&
            (!input.Contains("<untrusted_team_excerpt", StringComparison.Ordinal) ||
            input.Split("</untrusted_team_excerpt>").Length != 2))
            throw new InvalidOperationException("Missing data boundary");
        return Task.FromResult(organize ? "整理后的公开候选稿" : "这段分析只保存在本机。");
    }
}
