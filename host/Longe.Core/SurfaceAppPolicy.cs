namespace Longe.Core;

// R-105, D-138. Mirrors formal/Formal/SurfaceApp.lean verbatim.
public static class SurfaceAppPolicy
{
    public const int PromptThreshold = 3;

    public static bool ShouldPrompt(bool interactive, int opens, bool dismissed, bool installed) =>
        interactive && opens >= PromptThreshold && !dismissed && !installed;

    public static bool CanPack(bool trustedUi, bool validSurface, bool interactive, bool writable, bool packAvailable) =>
        trustedUi && validSurface && interactive && writable && packAvailable;

    public static bool CanInstall(bool trustedUi, bool validSurface, bool interactive, bool writable, bool packAvailable, bool confirmed) =>
        CanPack(trustedUi, validSurface, interactive, writable, packAvailable) && confirmed;
}
