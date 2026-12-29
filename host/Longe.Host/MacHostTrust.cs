using System.Reflection;
using System.Runtime.InteropServices;
using Longe.Core;

namespace Longe.Host;

/// <summary>R-64. Check the running helper before opening a production profile. A distribution
/// build keeps its Team ID even if copied away from the app. No environment or startup override.</summary>
internal static class MacHostTrust
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Core = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    internal static GuardVerdict Check()
    {
        var team = typeof(MacHostTrust).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(item => item.Key == "Longe.DistributionTeam")?.Value;
        return Check(team, Environment.ProcessPath, AppContext.BaseDirectory, SignedBy);
    }

    internal static GuardVerdict Check(string? team, string? executable, string location, Func<string,bool> verify)
    {
        var packaged = executable?.Contains(".app/Contents/Helpers/", StringComparison.Ordinal) == true ||
            location.Contains(".app/Contents/Resources/", StringComparison.Ordinal);
        // The unpackaged CLI is how the pipe and performance harnesses use synthetic profiles.
        // Packaged builds without an embedded distribution identity always fail closed.
        if (!packaged && team is null) return GuardVerdict.Allow;
        var valid = team is { Length:10 } && team.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)) &&
            executable?.EndsWith(".app/Contents/Helpers/longe-host", StringComparison.Ordinal) == true &&
            verify(team);
        return ProductionGuards.CheckHostSigningTrust(isProduction:true,isDevelopmentCertificate:!valid);
    }

    // Apple TN3127. Check the running process itself, including its Developer ID Application
    // chain, stable identifier and team. No reliance on certificate display strings or paths.
    internal static bool SignedBy(string team)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        nint code = 0, expression = 0, requirement = 0;
        try
        {
            if (SecCodeCopySelf(0,out code) != 0 || code == 0) return false;
            var rule = "anchor apple generic and identifier \"ai.longe.desktop.host\" and " +
                "certificate 1[field.1.2.840.113635.100.6.2.6] exists and " +
                "certificate leaf[field.1.2.840.113635.100.6.1.13] exists and " +
                $"certificate leaf[subject.OU] = \"{team}\"";
            expression = CFStringCreateWithCString(0,rule,0x08000100);
            return expression != 0 && SecRequirementCreateWithString(expression,0,out requirement) == 0 &&
                requirement != 0 && SecCodeCheckValidity(code,0,requirement) == 0;
        }
        finally
        {
            if (requirement != 0) CFRelease(requirement);
            if (expression != 0) CFRelease(expression);
            if (code != 0) CFRelease(code);
        }
    }

    [DllImport(Security)] private static extern int SecCodeCopySelf(uint flags, out nint code);
    [DllImport(Security)] private static extern int SecRequirementCreateWithString(nint text, uint flags, out nint requirement);
    [DllImport(Security)] private static extern int SecCodeCheckValidity(nint code, uint flags, nint requirement);
    [DllImport(Core)] private static extern nint CFStringCreateWithCString(nint allocator,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value, uint encoding);
    [DllImport(Core)] private static extern void CFRelease(nint reference);
}
