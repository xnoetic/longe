using Longe.Core;
using Xunit;

namespace Longe.Host.Tests;

// D-51. Version parsing, ordering and range containment the Host keeps from the legacy admission
// (Version3 and VersionRange in Longe.Core/Admission.cs). The cases come from the reuse packages batch
// (Longe.PluginPackages.Tests and the Lean models Packages/SemVer and Packages/Admission), moved here before
// #111 removed it. The legacy caret and tilde ranges are written in the Host's `>=lower <upper` form; the
// forms themselves are refused (R-14, range vectors contract-12 and contract-13). Prerelease tags are not
// part of the Host's versions, so the legacy cases about them are not taken.
public sealed class VersionRuleTests
{
    // R-14. ParseManifest_ValidProducesStronglyTypedModel and the manifests of ManifestDependencyTests.
    [Theory]
    [InlineData("1.2.0",1,2,0)]
    [InlineData("1.0.0",1,0,0)]
    public void R14_VersionsHaveThreeNumericSegments(string text, int major, int minor, int patch) =>
        Assert.Equal(new Version3(major,minor,patch),Version3.Parse(text));

    // R-14. ParseManifest_InvalidSemVerRejected.
    [Fact]
    public void R14_TwoSegmentsAreNotAVersion() => Assert.Null(Version3.Parse("1.2"));

    // R-14. Packages/SemVer cmpCore_lt_of_major, cmpCore_lt_of_minor, cmpCore_lt_of_patch, cmpCore_refl:
    // segments compare in order, each as a number.
    [Theory]
    [InlineData("1.9.9","2.0.0",-1)]
    [InlineData("1.9.0","1.10.0",-1)]
    [InlineData("1.2.3","1.2.4",-1)]
    [InlineData("1.2.3","1.2.3",0)]
    public void R14_SegmentsCompareInOrderAsNumbers(string a, string b, int sign)
    {
        var (x,y) = (Assert.NotNull(Version3.Parse(a)),Assert.NotNull(Version3.Parse(b)));
        Assert.Equal(sign,Math.Sign(x.CompareTo(y)));
        Assert.Equal(-sign,Math.Sign(y.CompareTo(x)));
    }

    // R-14, R-16. The lower bound is in the range, the upper bound is not. Packages/SemVer caret_example
    // (^1.2.3), caret_contains_anchor, tilde_example (~1.2.3), caret_zero_example (^0.2.3, ^0.0.3), and the
    // bound theorems without their prerelease tags; the ABI ranges of ParseManifest_ValidProducesStronglyTypedModel
    // (^0.1.0 holds 0.1.0) and AdmitAsync_AbiOutOfRangeFailsClosed (^0.2.0 does not).
    [Theory]
    [InlineData(">=1.2.3 <2.0.0","1.9.9",true)]
    [InlineData(">=1.2.3 <2.0.0","2.0.0",false)]
    [InlineData(">=1.2.3 <2.0.0","1.2.2",false)]
    [InlineData(">=1.2.3 <2.0.0","1.2.3",true)]
    [InlineData(">=1.2.3 <1.3.0","1.2.9",true)]
    [InlineData(">=1.2.3 <1.3.0","1.3.0",false)]
    [InlineData(">=1.2.3 <1.3.0","1.2.2",false)]
    [InlineData(">=0.2.3 <0.3.0","0.2.9",true)]
    [InlineData(">=0.2.3 <0.3.0","0.3.0",false)]
    [InlineData(">=0.0.3 <0.0.4","0.0.3",true)]
    [InlineData(">=0.0.3 <0.0.4","0.0.4",false)]
    [InlineData(">=0.1.0 <0.2.0","0.1.0",true)]
    [InlineData(">=0.1.0 <0.2.0","0.1.9",true)]
    [InlineData(">=0.1.0 <0.2.0","0.2.0",false)]
    [InlineData(">=0.2.0 <0.3.0","0.1.0",false)]
    public void R14_R16_RangesHoldTheLowerBoundButNotTheUpper(string range, string version, bool holds)
    {
        // Within one major version the contract and the dependency forms parse alike.
        var contract = Assert.NotNull(VersionRange.ParseContract(range));
        Assert.Equal(contract,VersionRange.ParseDependency(range));
        Assert.Equal(holds,contract.Contains(Assert.NotNull(Version3.Parse(version))));
    }

    // R-14, R-16. Requires_rejects_invalid_version_range.
    [Fact]
    public void R14_R16_TextThatIsNoRangeDoesNotParse()
    {
        Assert.Null(VersionRange.ParseContract("not-a-range"));
        Assert.Null(VersionRange.ParseDependency("not-a-range"));
    }
}
