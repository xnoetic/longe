using Longe.Core;

namespace Longe.PluginPackages;

public static partial class PackageAdmission
{
    /// <summary>
    /// 宿主契约版本必须落在清单声明的 <c>abi</c> 范围内；准入用当前宿主的 <see cref="HostContractVersions"/> 调用，
    /// 回归用给定宿主版本复现旧宿主的判定。
    /// </summary>
    internal static void RequireAbi(PluginPackageManifest manifest, SemVer cordisHost, SemVer longeHost)
    {
        var peers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!manifest.Abi.Cordis.Contains(cordisHost))
        {
            peers["abi.cordis"] = manifest.Abi.Cordis.ToString();
        }

        if (!manifest.Abi.Longe.Contains(longeHost))
        {
            peers["abi.longe"] = manifest.Abi.Longe.ToString();
        }

        if (peers.Count > 0)
        {
            var peer = peers.First();
            var contract = peer.Key.EndsWith("cordis", StringComparison.Ordinal) ? "Cordis" : "Longe";
            var host = contract == "Cordis" ? cordisHost : longeHost;
            throw new PackageAdmissionException(
                PackageAdmissionCodes.AbiOutOfRange,
                $"host {contract} contract '{host}' is not within the declared {peer.Key} range '{peer.Value}'",
                manifest.PackageId)
            {
                PackageVersion = manifest.Version.ToString(),
                UnsatisfiedPeers = peers,
            };
        }
    }
}
