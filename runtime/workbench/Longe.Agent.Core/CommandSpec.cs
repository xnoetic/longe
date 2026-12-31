using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Agent.Core;

// R-22, D-115. Pure decisions. Availability is proved by the platform adapter, a matching
// restricted failure by this turn's registry and approval by the trusted decision boundary.
[JsonConverter(typeof(CommandScopeJson))]
internal enum CommandScope { Denied, Review, Workspace, Once, Full }
internal sealed class CommandScopeJson() : JsonStringEnumConverter<CommandScope>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

internal static class CommandPolicy
{
    internal static CommandScope Decide(string mode, bool available, bool request, bool matched, bool approved) => mode switch
    {
        "full" => request ? CommandScope.Denied : CommandScope.Full,
        "ask" or "acceptEdits" when available && (!request || matched) =>
            !approved ? CommandScope.Review : request ? CommandScope.Once : CommandScope.Workspace,
        _ => CommandScope.Denied
    };

    internal static bool Background(bool owned, bool active, bool writable, bool room, bool explicitStart, bool continued) =>
        owned && active && writable && room && (explicitStart || continued);
}

internal sealed record SearchFolder(string Path, bool Inherited);
internal sealed record CommandEnvironment(string Platform, ImmutableArray<SearchFolder> SearchPath,
    ImmutableSortedDictionary<string,string> Inherited, ImmutableSortedDictionary<string,string> Managed)
{
    // #125. A positive list avoids inheriting login credentials, credential-bearing proxies,
    // shell start hooks, dynamic loader controls, agent sockets and all application state.
    internal static readonly string[] InheritedNames = ["HOME", "USER", "LOGNAME", "LANG", "LC_ALL", "LC_CTYPE"];
    internal string? Shell => CommandPlatform.Shell(Platform);

    internal static CommandEnvironment Capture(string platform, IReadOnlyDictionary<string,string> host,
        string home, string temporaryDirectory)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var folders = ImmutableArray.CreateBuilder<SearchFolder>();
        void Add(string path, bool inherited)
        {
            if (!path.StartsWith('/') || path.Contains(':') || path.Any(char.IsControl)) return;
            path = path.TrimEnd('/');
            if (path.Length > 0 && seen.Add(path)) folders.Add(new(path, inherited));
        }
        foreach (var path in (host.GetValueOrDefault("PATH") ?? "").Split(':')) Add(path, true);
        Add("/opt/homebrew/bin", false);
        Add("/usr/local/bin", false);
        if (home.StartsWith('/'))
            foreach (var path in new[] { ".local/bin", ".bun/bin", ".cargo/bin" }) Add(home.TrimEnd('/') + "/" + path, false);
        Add("/usr/bin", false);
        Add("/bin", false);
        var inherited = ImmutableSortedDictionary.CreateBuilder<string,string>(StringComparer.Ordinal);
        foreach (var k in InheritedNames)
            if (host.TryGetValue(k, out var v) && v.Length != 0 && !v.Contains('\0')) inherited[k] = v;
        var managed = new Dictionary<string,string>
        {
            ["PATH"] = string.Join(':', folders.Select(f => f.Path)), ["TMPDIR"] = temporaryDirectory,
            ["NO_COLOR"] = "1", ["TERM"] = "dumb", ["PAGER"] = "cat", ["GIT_PAGER"] = "cat", ["GIT_TERMINAL_PROMPT"] = "0"
        };
        return new(platform, folders.ToImmutable(), inherited.ToImmutable(), managed.ToImmutableSortedDictionary(StringComparer.Ordinal));
    }
}

// Identity is captured *after* resolving links. No string-only normalization of '..' across links.
internal sealed record CommandDirectory(string Path, string Identity);
internal sealed record CommandSpec(string Shell, ImmutableArray<string> Arguments, string Workdir,
    CommandDirectory Directory, CommandDirectory Project, CommandEnvironment Environment, int Seconds, bool Background)
{
    internal static CommandSpec? Resolve(CommandEnvironment environment, CommandDirectory project,
        string command, int seconds, string? workdir, CommandDirectory resolved, bool allowOutside, bool background)
    {
        if (environment.Shell is not string shell || !ValidWorkdir(workdir) || seconds is < 1 or > 600 ||
            string.IsNullOrWhiteSpace(command) || command.Length > 16000 || command.Contains('\0') ||
            project.Identity.Length == 0 || resolved.Identity.Length == 0 ||
            !project.Path.StartsWith('/') || !resolved.Path.StartsWith('/')) return null;
        if (!allowOutside && resolved.Path != project.Path &&
            !resolved.Path.StartsWith(project.Path.TrimEnd('/') + "/", StringComparison.Ordinal)) return null;
        return new(shell, ["--noprofile", "--norc", "-c", command], workdir ?? ".", resolved, project,
            environment, seconds, background);
    }

    internal static bool ValidWorkdir(string? value) => value == null ||
        (!string.IsNullOrWhiteSpace(value) && value.Length <= 4096 && !value.StartsWith('/') && value != "~" &&
            !value.StartsWith("~/", StringComparison.Ordinal) && !value.Any(char.IsControl));
}
