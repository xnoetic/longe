namespace Longe.Core;

/// <summary>IO boundary for S-1/S-2. Only receives admitted, locally signed development packages.</summary>
public interface IStartupProbe
{
    Task<bool> StartAsync(VerifiedPackage candidate, Draft copy);
}
