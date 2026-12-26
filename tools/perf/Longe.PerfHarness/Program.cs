using System.Text.Json;

namespace Longe.PerfHarness;

// #236 (M12 01 PR-0): CLI entrypoint for deterministic synthetic fixture generation and benchmarking.
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  Longe.PerfHarness generate --out <dir> [--sessions 2048] [--events-per-session 12] [--memories 2048] [--apps 6] [--wirings 12] [--seed 42] [--repo-root <path>]");
            Console.WriteLine("  Longe.PerfHarness bench --fixture <dir> --out <json> [--iterations 15] [--warmup 3]");
            return 0;
        }

        var options = ParseArgs(args.Skip(1).ToArray());
        var jsonOpts = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        switch (args[0])
        {
            case "generate":
            {
                var outDir = Require(options, "out");
                var repoRoot = options.GetValueOrDefault("repo-root") ?? Directory.GetCurrentDirectory();
                var fixtureOpts = new FixtureOptions(
                    OutputDir: outDir,
                    Sessions: GetInt(options, "sessions", 2048),
                    EventsPerSession: GetInt(options, "events-per-session", 12),
                    Memories: GetInt(options, "memories", 2048),
                    Apps: GetInt(options, "apps", 6),
                    Wirings: GetInt(options, "wirings", 12),
                    Seed: GetInt(options, "seed", 42),
                    RepoRoot: repoRoot);
                var manifest = await FixtureGenerator.GenerateAsync(fixtureOpts).ConfigureAwait(false);
                Console.WriteLine(JsonSerializer.Serialize(manifest, jsonOpts));
                return 0;
            }
            case "bench":
            {
                var fixtureDir = Require(options, "fixture");
                var outJson = Require(options, "out");
                if (File.Exists(outJson) || Directory.Exists(outJson) || new FileInfo(outJson).LinkTarget is not null)
                    throw new IOException("The benchmark report must be a new file.");
                var report = await BenchmarkRunner.RunAsync(
                    fixtureDir,
                    iterations: GetInt(options, "iterations", 15),
                    warmup: GetInt(options, "warmup", 3)).ConfigureAwait(false);
                var parent = Path.GetDirectoryName(Path.GetFullPath(outJson));
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                await using var output = new FileStream(outJson, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await JsonSerializer.SerializeAsync(output, report, jsonOpts).ConfigureAwait(false);
                Console.WriteLine($"Wrote PR-0 benchmark report to {outJson}");
                return 0;
            }
            default:
                Console.Error.WriteLine($"Unknown subcommand: {args[0]}");
                return 2;
        }
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Unexpected argument: {args[i]}");
            var key = args[i][2..];
            if (i + 1 >= args.Length)
                throw new ArgumentException($"Missing value for --{key}");
            map[key] = args[++i];
        }
        return map;
    }

    private static string Require(Dictionary<string, string> map, string key) =>
        map.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : throw new ArgumentException($"Required option --{key} is missing");

    private static int GetInt(Dictionary<string, string> map, string key, int fallback) =>
        map.TryGetValue(key, out var raw) ? int.Parse(raw, System.Globalization.CultureInfo.InvariantCulture) : fallback;
}
