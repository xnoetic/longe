namespace Longe.Agent.Core;

// R-22, #306, #311. Command execution and the host context name the same interpreter.
internal static class CommandPlatform
{
    internal static string? Shell(string platform) => platform switch
    {
        "macOS" or "Linux" => "/bin/bash",
        _ => null
    };
}
