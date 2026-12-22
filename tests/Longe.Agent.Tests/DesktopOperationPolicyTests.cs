using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Longe.Agent.Core.Ports;
using Longe.Agent.Ports;

namespace Longe.Agent.Tests;

// D-88, R-1. Every operation AgentDesk.Invoke dispatches must map through DesktopOperationPolicy.TryMap and be
// allowed by the default-deny whitelist; otherwise Invoke throws DENIED before dispatch. The dispatched set is read
// from the source of AgentDesk.Invoke's (trusted,operation) switch and ProjectBrowser.Browses, so adding an operation
// there without a policy mapping fails this test.
public sealed partial class DesktopOperationPolicyTests
{
    [GeneratedRegex("""\((true|false),\s*"([A-Za-z]+)"(?:\s+or\s+"([A-Za-z]+)")*\)""")]
    private static partial Regex Arm();

    [GeneratedRegex("\"([A-Za-z]+)\"")]
    private static partial Regex Quoted();

    private static string WorkbenchSource(string file, [CallerFilePath] string here = "") =>
        File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "runtime", "workbench", "Longe.Agent", file)));

    private static IEnumerable<(bool Trusted, string Operation)> Arms(string block)
    {
        foreach (Match m in Arm().Matches(block))
        {
            var trusted = m.Groups[1].Value == "true";
            foreach (Match q in Quoted().Matches(m.Value))
                yield return (trusted, q.Groups[1].Value);
        }
    }

    private static string Between(string source, string start, string end)
    {
        var a = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(a >= 0, $"marker not found: {start}");
        var b = source.IndexOf(end, a, StringComparison.Ordinal);
        Assert.True(b > a, $"marker not found: {end}");
        return source[a..b];
    }

    internal static IReadOnlyList<(bool Trusted, string Operation)> DispatchedOperations()
    {
        var desk = WorkbenchSource("AgentDesk.cs");
        var invokeSwitch = Between(desk, "object result=(trusted,operation) switch", "_=>throw new DeskError(\"DENIED\")");
        var browser = WorkbenchSource("ProjectBrowser.cs");
        var browses = Between(browser, "private static bool Browses(", ";");
        return [..Arms(invokeSwitch).Concat(Arms(browses)).Distinct()];
    }

    [Fact]
    public void EveryDispatchedDeskOperation_MapsAndIsAllowed_R1()
    {
        var operations = DispatchedOperations();

        // Guards the source parsing itself: these arms exist today on both trust origins and via Browses.
        Assert.True(operations.Count >= 50, $"parsed only {operations.Count} operations");
        Assert.Contains((false, "submit"), operations);
        Assert.Contains((false, "void"), operations);
        Assert.Contains((false, "files"), operations);
        Assert.Contains((true, "preview"), operations);
        Assert.Contains((true, "decide"), operations);

        var unmapped = new List<string>();
        foreach (var (trusted, operation) in operations)
        {
            if (!DesktopOperationPolicy.TryMap(operation, trusted, out var actor, out var kind) ||
                !DefaultOperationWhitelistAuthorizer.Instance.IsAllowed(actor, kind))
                unmapped.Add($"({trusted},{operation})");
        }

        Assert.True(unmapped.Count == 0, "未映射或未放行的桌面操作：" + string.Join("、", unmapped));
    }

    [Fact]
    public void OperationsFromTheOtherTrustOrigin_AreNotMapped_R1()
    {
        // A page (untrusted) must never reach a Host-only control, and the Host surface does not get page operations.
        Assert.False(DesktopOperationPolicy.TryMap("decide", trusted: false, out _, out _));
        Assert.False(DesktopOperationPolicy.TryMap("credential", trusted: false, out _, out _));
        Assert.False(DesktopOperationPolicy.TryMap("submit", trusted: true, out _, out _));
        Assert.False(DesktopOperationPolicy.TryMap("unknown-op", trusted: false, out _, out _));
    }
}
