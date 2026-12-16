using System.Text;
using System.Text.Json;
using Longe.Core;
using Longe.Evolution;

namespace Longe.PluginPackages.Tests;

public sealed class ManifestAdmissionTests : IDisposable
{
    private readonly string _root;

    public ManifestAdmissionTests()
    {
        _root = OwnerOnlyTempDirectory.Create("longe-pkg-");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // best-effort cleanup
        }
    }

    private const string ValidManifest = """
        {
          "packageId": "dev.example.notify",
          "version": "1.2.0",
          "kind": "assembly",
          "entry": "lib/net10.0/Example.Plugin.dll",
          "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
          "catalog": [
            { "name": "dev.example.notify.notify", "type": "NotifyPlugin", "configType": "NotifyOptions", "description": "notify" }
          ]
        }
        """;

    private static byte[] Utf8(string json) => Encoding.UTF8.GetBytes(json);

    [Theory]
    [InlineData(null, true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void Catalog_mount_mode_is_explicit_and_defaults_to_legacy_behavior(string? value, bool expected)
    {
        var json = value is null ? ValidManifest : ValidManifest.Replace(
            "\"type\": \"NotifyPlugin\"", $"\"autoMount\": {value}, \"type\": \"NotifyPlugin\"");
        Assert.Equal(expected, Assert.Single(PackageAdmission.ParseManifest(Utf8(json)).Catalog).AutoMount);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"false\"")]
    [InlineData("0")]
    public void Catalog_mount_mode_rejects_non_boolean_values(string value)
    {
        var json = ValidManifest.Replace("\"type\": \"NotifyPlugin\"",
            $"\"autoMount\": {value}, \"type\": \"NotifyPlugin\"");
        var error = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, error.Code);
    }

    // ------------------------------------------------------------------
    // ParseManifest: happy path 出完整强类型模型
    // ------------------------------------------------------------------

    [Fact]
    public void ParseManifest_ValidProducesStronglyTypedModel()
    {
        var manifest = PackageAdmission.ParseManifest(Utf8(ValidManifest));

        Assert.Equal("dev.example.notify", manifest.PackageId);
        Assert.Equal(new SemVer(1, 2, 0, null, null), manifest.Version);
        Assert.Equal("assembly", manifest.Kind);
        Assert.Equal("lib/net10.0/Example.Plugin.dll", manifest.Entry);
        Assert.True(manifest.Abi.Cordis.Contains(new SemVer(0, 1, 0, null, null)));
        Assert.True(manifest.Abi.Longe.Contains(new SemVer(0, 1, 0, null, null)));
        var entry = Assert.Single(manifest.Catalog);
        Assert.Equal("dev.example.notify.notify", entry.Name);
        Assert.Equal("NotifyPlugin", entry.Type);
        Assert.Equal("NotifyOptions", entry.ConfigType);
        Assert.Empty(manifest.Replaces);
        Assert.Null(manifest.Digest);
        Assert.Null(manifest.DisplayName);
        Assert.Null(manifest.Description);
        Assert.Null(manifest.Category);
    }

    [Fact]
    public void ParseManifest_MarketMetadataFieldsAcceptedAndStrictnessMaintained()
    {
        var json = """
            {
              "packageId": "dev.example.notify",
              "version": "1.2.0",
              "kind": "assembly",
              "entry": "lib/net10.0/Example.Plugin.dll",
              "displayName": "Example Notify Plugin",
              "description": "Desktop notification provider",
              "category": "工具",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [
                { "name": "dev.example.notify.notify", "type": "NotifyPlugin", "configType": "NotifyOptions", "description": "notify" }
              ]
            }
            """;
        var manifest = PackageAdmission.ParseManifest(Utf8(json));
        Assert.Equal("Example Notify Plugin", manifest.DisplayName);
        Assert.Equal("Desktop notification provider", manifest.Description);
        Assert.Equal("工具", manifest.Category);

        // Unknown field is still rejected (strictness maintained)
        var badJson = json.TrimEnd().TrimEnd('}') + ", \"unknownProperty\": \"foo\" }";
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(badJson)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, ex.Code);
    }

    // ------------------------------------------------------------------
    // ParseManifest: 能力声明形状（#1100：规范 http 源 token 带 "://" 与 IPv6 方括号）
    // ------------------------------------------------------------------

    private static string ManifestWithCapabilities(params string[] capabilities)
        => ValidManifest.TrimEnd().TrimEnd('}')
           + ", \"capabilities\": ["
           + string.Join(", ", capabilities.Select(c => JsonSerializer.Serialize(c)))
           + "] }";

    [Theory]
    [InlineData("http:https://open.feishu.cn:443")]
    [InlineData("http:http://127.0.0.1:17000")]
    [InlineData("http:https://[::1]:8443")]
    public void ParseManifest_CanonicalHttpOriginCapabilityAccepted(string capability)
    {
        var manifest = PackageAdmission.ParseManifest(Utf8(ManifestWithCapabilities("tools", capability)));

        Assert.Equal(["tools", capability], manifest.Capabilities);
        Assert.True(CapabilityVocabulary.IsWellFormed(capability));
    }

    [Fact]
    public void ParseManifest_IdnHttpOriginCapabilityAcceptedInPunycodeForm()
    {
        var capability = CapabilityVocabulary.HttpCapabilityFor(new Uri("https://飞书.example/"))!;
        Assert.StartsWith("http:https://xn--", capability, StringComparison.Ordinal);

        var manifest = PackageAdmission.ParseManifest(Utf8(ManifestWithCapabilities(capability)));

        Assert.Equal([capability], manifest.Capabilities);
    }

    [Theory]
    [InlineData("http:https://Open.Feishu.cn", "http:https://open.feishu.cn:443")]
    [InlineData("http:https://open.feishu.cn:443/", "http:https://open.feishu.cn:443")]
    [InlineData("http:http://127.0.0.1:17000/api", "http:http://127.0.0.1:17000")]
    public void ParseManifest_NonCanonicalHttpOriginCapabilityRejectedWithSuggestion(
        string capability, string suggestion)
    {
        var error = Assert.Throws<PackageAdmissionException>(
            () => PackageAdmission.ParseManifest(Utf8(ManifestWithCapabilities(capability))));

        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, error.Code);
        Assert.Contains($"use '{suggestion}'", error.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tools")]
    [InlineData("credential:feishu-app")]
    // 旧写法形状仍合法：由能力扫描器告警并忽略，运行时永远匹配不上源 token。
    [InlineData("http:api.example.com")]
    public void ParseManifest_GenericCapabilityShapesStillAccepted(string capability)
    {
        var manifest = PackageAdmission.ParseManifest(Utf8(ManifestWithCapabilities(capability)));

        Assert.Equal([capability], manifest.Capabilities);
    }

    [Theory]
    [InlineData("")]
    [InlineData("tools!")]
    [InlineData("credential: key")]
    // 通用字符集之外的字符只经规范 http 源 token 放行，其他前缀一律不放宽。
    [InlineData("fs:/etc")]
    [InlineData("http:https://open.feishu.cn:443 ")]
    public void ParseManifest_MalformedCapabilityRejected(string capability)
    {
        var error = Assert.Throws<PackageAdmissionException>(
            () => PackageAdmission.ParseManifest(Utf8(ManifestWithCapabilities(capability))));

        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, error.Code);
    }

    // ------------------------------------------------------------------
    // ParseManifest: 各类 fail closed
    // ------------------------------------------------------------------

    [Fact]
    public void ParseManifest_BundleDeclarationParsesAndValidates()
    {
        var json = """
            {
              "packageId": "dev.example.team",
              "version": "1.0.0",
              "kind": "assembly",
              "entry": "lib/net10.0/Team.Plugin.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [
                { "name": "dev.example.team.team", "type": "TeamPlugin" }
              ],
              "bundle": {
                "name": "@longe/experimental-agent-team-profile",
                "description": "Agent Teams optional profile",
                "patches": [ "profile/agent-team.patch.yml", "profile/agent-team-tools.patch.yml" ],
                "optional": true
              }
            }
            """;
        var manifest = PackageAdmission.ParseManifest(Utf8(json));
        var bundle = Assert.IsType<PluginBundleDeclaration>(manifest.Bundle);
        Assert.Equal("@longe/experimental-agent-team-profile", bundle.Name);
        Assert.True(bundle.Optional);
        Assert.Equal(2, bundle.Patches.Count);
        Assert.Equal("dev.example.team", manifest.PackageId); // BundleName 与 PackageId 分离
    }

    [Fact]
    public void ParseManifest_BundleEmptyPatchesRejected()
    {
        var json = ValidManifest.Replace(
            "\"catalog\": [",
            "\"bundle\": { \"name\": \"@scope/pkg\", \"patches\": [] }, \"catalog\": [");
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, ex.Code);
    }

    [Fact]
    public void ParseManifest_BundlePatchBadPathRejected()
    {
        var json = ValidManifest.Replace(
            "\"catalog\": [",
            "\"bundle\": { \"name\": \"@scope/pkg\", \"patches\": [ \"../escape.patch.yml\" ] }, \"catalog\": [");
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, ex.Code);
    }

    [Fact]
    public void ParseManifest_NoBundleDeclarationLeavesBundleNull()
    {
        var manifest = PackageAdmission.ParseManifest(Utf8(ValidManifest));
        Assert.Null(manifest.Bundle); // 无 bundle 声明的普通依赖不被误当激活层
    }

    [Fact]
    public void ParseManifest_BundleKindParsesPureCompositionPackage()
    {
        var json = """
            {
              "packageId": "dev.example.teampkg",
              "version": "1.0.0",
              "kind": "bundle",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "bundle": {
                "name": "@longe/experimental-agent-team-profile",
                "patches": [ "profile/agent-team.patch.yml" ],
                "optional": true
              }
            }
            """;
        var manifest = PackageAdmission.ParseManifest(Utf8(json));
        Assert.Equal("bundle", manifest.Kind);
        Assert.Equal(string.Empty, manifest.Entry); // 纯组合包无 DLL entry
        Assert.Empty(manifest.Catalog);             // 无插件注册项
        var bundle = Assert.IsType<PluginBundleDeclaration>(manifest.Bundle);
        Assert.True(bundle.Optional);
        Assert.Single(bundle.Patches);
    }

    [Fact]
    public void ParseManifest_BundleKindRequiresBundleDeclaration()
    {
        var json = """
            {
              "packageId": "dev.example.teampkg",
              "version": "1.0.0",
              "kind": "bundle",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" }
            }
            """;
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, ex.Code);
    }

    [Fact]
    public void ParseManifest_AssemblyStillRequiresCatalog()
    {
        var json = """
            {
              "packageId": "dev.example.notify",
              "version": "1.2.0",
              "kind": "assembly",
              "entry": "lib/net10.0/Example.Plugin.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": []
            }
            """;
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, ex.Code);
    }

    [Fact]
    public void ParseManifest_UnknownFieldRejected()
    {
        var json = """
            { "packageId": "dev.example.notify", "version": "1.0.0", "kind": "assembly",
              "entry": "a.dll", "abi": {"cordis":"^0.1.0","longe":"^0.1.0"},
              "catalog": [{"name":"dev.example.notify.x"}], "surprise": true }
            """;
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, ex.Code);
    }

    [Theory]
    [InlineData("packageId")]
    [InlineData("version")]
    [InlineData("kind")]
    [InlineData("entry")]
    [InlineData("abi")]
    [InlineData("catalog")]
    public void ParseManifest_MissingRequiredFieldRejected(string missing)
    {
        var fields = new Dictionary<string, string>
        {
            ["packageId"] = "\"packageId\": \"dev.example.notify\"",
            ["version"] = "\"version\": \"1.0.0\"",
            ["kind"] = "\"kind\": \"assembly\"",
            ["entry"] = "\"entry\": \"a.dll\"",
            ["abi"] = "\"abi\": {\"cordis\":\"^0.1.0\",\"longe\":\"^0.1.0\"}",
            ["catalog"] = "\"catalog\": [{\"name\":\"dev.example.notify.x\"}]",
        };
        fields.Remove(missing);
        var json = "{" + string.Join(",", fields.Values) + "}";

        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, ex.Code);
    }

    [Fact]
    public void ParseManifest_InvalidSemVerRejected()
    {
        var json = ValidManifest.Replace("\"1.2.0\"", "\"1.2\"");
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.InvalidVersion, ex.Code);
    }

    [Theory]
    [InlineData("single")]              // 单段
    [InlineData("Dev.Example.Notify")]  // 大写
    [InlineData("-dev.example")]        // 前导 -
    public void ParseManifest_InvalidPackageIdRejected(string badId)
    {
        var json = ValidManifest
            .Replace("dev.example.notify.notify", badId + ".notify")
            .Replace("\"dev.example.notify\"", "\"" + badId + "\"");
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.InvalidPackageId, ex.Code);
    }

    [Fact]
    public void ParseManifest_NameMissingPrefixRejected()
    {
        var json = ValidManifest.Replace("dev.example.notify.notify", "other.notify");
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.InvalidPluginName, ex.Code);
    }

    [Fact]
    public void ParseManifest_NameInvalidCharsetRejected()
    {
        // 前缀正确但含非法大写字符。
        var json = ValidManifest.Replace("dev.example.notify.notify", "dev.example.notify.Notify");
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.InvalidPluginName, ex.Code);
    }

    [Fact]
    public void ParseManifest_UnsupportedKindRejected()
    {
        var json = ValidManifest.Replace("\"assembly\"", "\"wasm\"");
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.KindUnsupported, ex.Code);
    }

    [Fact]
    public void ParseManifest_EntryWithParentTraversalRejected()
    {
        var json = ValidManifest.Replace("lib/net10.0/Example.Plugin.dll", "../escape.dll");
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, ex.Code);
    }

    [Fact]
    public void ParseManifest_InvalidDigestFormatRejected()
    {
        var json = ValidManifest.TrimEnd().TrimEnd('}') + ", \"digest\": \"sha256:zz\" }";
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.DigestMismatch, ex.Code);
    }

    // ------------------------------------------------------------------
    // AdmitAsync: 完整准入
    // ------------------------------------------------------------------

    private string WritePackage(string manifestJson, string entryRelPath = "lib/net10.0/Example.Plugin.dll")
    {
        var pkgDir = Path.Combine(_root, "pkg-" + Guid.NewGuid().ToString("N"));
        OwnerOnlyTestDirectory.Ensure(pkgDir);
        File.WriteAllBytes(Path.Combine(pkgDir, "longe-plugin.json"), Utf8(manifestJson));

        var entryFull = Path.Combine(pkgDir, entryRelPath.Replace('/', Path.DirectorySeparatorChar));
        OwnerOnlyTestDirectory.Ensure(Path.GetDirectoryName(entryFull)!);
        File.WriteAllBytes(entryFull, [0x4d, 0x5a, 0x00, 0x01]); // 假 DLL 字节
        return pkgDir;
    }

    [Fact]
    public async Task AdmitAsync_ValidPackageReturnsModelAndDigest()
    {
        var pkgDir = WritePackage(ValidManifest);
        var admitted = await PackageAdmission.AdmitAsync(pkgDir);

        Assert.Equal("dev.example.notify", admitted.Manifest.PackageId);
        Assert.StartsWith("sha256:", admitted.Digest);
        Assert.Matches("^sha256:[0-9a-f]{64}$", admitted.Digest);
        Assert.Contains("lib/net10.0/Example.Plugin.dll", admitted.Content.Paths);
    }

    [Fact]
    public async Task AdmitAsync_DeclaredDigestMatchesComputed()
    {
        // 先算出真实 digest，再回写到清单声明后重新准入。
        var pkgDir = WritePackage(ValidManifest);
        var first = await PackageAdmission.AdmitAsync(pkgDir);

        var withDigest = ValidManifest.TrimEnd().TrimEnd('}') + ", \"digest\": \"" + first.Digest + "\" }";
        File.WriteAllBytes(Path.Combine(pkgDir, "longe-plugin.json"), Utf8(withDigest));
        var second = await PackageAdmission.AdmitAsync(pkgDir);
        Assert.Equal(first.Digest, second.Digest);
    }

    [Fact]
    public async Task AdmitAsync_DeclaredDigestMismatchFailsClosed()
    {
        var bogus = "sha256:" + new string('a', 64);
        var withBogus = ValidManifest.TrimEnd().TrimEnd('}') + ", \"digest\": \"" + bogus + "\" }";
        var pkgDir = WritePackage(withBogus);

        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.DigestMismatch, ex.Code);
        Assert.Equal("dev.example.notify", ex.PackageId);
    }

    [Fact]
    public async Task AdmitAsync_MissingEntryFailsClosed()
    {
        // 清单声明 entry 与实际写入路径不一致。
        var pkgDir = WritePackage(ValidManifest, entryRelPath: "lib/net10.0/Other.dll");
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.EntryMissing, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_AssemblyBundleMissingPatchFailsClosed()
    {
        var json = ValidManifest.TrimEnd().TrimEnd('}')
            + ", \"bundle\": { \"name\": \"assembly-bundle\", \"patches\": [\"missing.yaml\"] } }";
        var pkgDir = WritePackage(json);

        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() =>
            PackageAdmission.AdmitAsync(pkgDir).AsTask());

        Assert.Equal(PackageAdmissionCodes.EntryMissing, ex.Code);
        Assert.Contains("bundle patch 'missing.yaml'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdmitAsync_AbiOutOfRangeFailsClosed()
    {
        // 宿主 Cordis=0.1.0，声明 ^0.2.0 ⇒ 越界。
        var json = ValidManifest.Replace("\"cordis\": \"^0.1.0\"", "\"cordis\": \"^0.2.0\"");
        var pkgDir = WritePackage(json);
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.AbiOutOfRange, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_NameShadowsBuiltinFailsClosed()
    {
        var pkgDir = WritePackage(ValidManifest);
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() =>
            PackageAdmission.AdmitAsync(pkgDir, builtinNameExists: name => name == "dev.example.notify.notify").AsTask());
        Assert.Equal(PackageAdmissionCodes.NameShadowsBuiltin, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_ReplacesTargetMissingFailsClosed()
    {
        var json = ValidManifest.TrimEnd().TrimEnd('}')
            + ", \"replaces\": [{ \"name\": \"compaction\", \"with\": \"dev.example.notify.notify\" }] }";
        var pkgDir = WritePackage(json);
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() =>
            PackageAdmission.AdmitAsync(pkgDir, builtinNameExists: _ => false).AsTask());
        Assert.Equal(PackageAdmissionCodes.ReplacesInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_ReplacesTargetPresentSucceeds()
    {
        var json = ValidManifest.TrimEnd().TrimEnd('}')
            + ", \"replaces\": [{ \"name\": \"compaction\", \"with\": \"dev.example.notify.notify\" }] }";
        var pkgDir = WritePackage(json);
        var admitted = await PackageAdmission.AdmitAsync(pkgDir, builtinNameExists: name => name == "compaction");
        var replacement = Assert.Single(admitted.Manifest.Replaces);
        Assert.Equal(new PluginReplacement("compaction", "dev.example.notify.notify"), replacement);
    }

    [Fact]
    public async Task AdmitAsync_rejects_replacement_catalog_entry_with_auto_mount_disabled()
    {
        var json = ValidManifest
            .Replace("\"type\": \"NotifyPlugin\"", "\"autoMount\": false, \"type\": \"NotifyPlugin\"")
            .TrimEnd().TrimEnd('}')
            + ", \"replaces\": [{ \"name\": \"compaction\", \"with\": \"dev.example.notify.notify\" }] }";
        var pkgDir = WritePackage(json);

        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() =>
            PackageAdmission.AdmitAsync(pkgDir, builtinNameExists: name => name == "compaction").AsTask());

        Assert.Equal(PackageAdmissionCodes.ReplacesInvalid, ex.Code);
        Assert.Contains("autoMount: false", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseManifest_string_replace_defaults_with_to_the_package_prefixed_name()
    {
        var json = ValidManifest.TrimEnd().TrimEnd('}') + ", \"replaces\": [\"notify\"] }";
        var manifest = PackageAdmission.ParseManifest(Encoding.UTF8.GetBytes(json));
        Assert.Equal(new PluginReplacement("notify", "dev.example.notify.notify"), Assert.Single(manifest.Replaces));
    }

    [Fact]
    public async Task AdmitAsync_replacement_with_must_be_a_catalog_name_of_the_package()
    {
        var json = ValidManifest.TrimEnd().TrimEnd('}')
            + ", \"replaces\": [{ \"name\": \"compaction\", \"with\": \"dev.example.notify.missing\" }] }";
        var pkgDir = WritePackage(json);
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() =>
            PackageAdmission.AdmitAsync(pkgDir, builtinNameExists: name => name == "compaction").AsTask());
        Assert.Equal(PackageAdmissionCodes.ReplacesInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_replacing_a_protected_name_fails_closed()
    {
        var json = ValidManifest.TrimEnd().TrimEnd('}')
            + ", \"replaces\": [{ \"name\": \"plugin-packages\", \"with\": \"dev.example.notify.notify\" }] }";
        var pkgDir = WritePackage(json);
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() =>
            PackageAdmission.AdmitAsync(pkgDir, builtinNameExists: _ => true).AsTask());
        Assert.Equal(PackageAdmissionCodes.ReplacesInvalid, ex.Code);
        Assert.Contains("protected", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseManifest_rejects_unknown_fields_in_a_replacement_object()
    {
        var json = ValidManifest.TrimEnd().TrimEnd('}')
            + ", \"replaces\": [{ \"name\": \"compaction\", \"with\": \"dev.example.notify.notify\", \"extra\": 1 }] }";
        var ex = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(PackageAdmissionCodes.ReplacesInvalid, ex.Code);
    }

    // ------------------------------------------------------------------
    // icon（#352）：形状约束在 ParseManifest/Validate，文件级约束在 AdmitAsync；
    // meta 读者独立回报 meta.error——坏图标不吞文字。
    // ------------------------------------------------------------------

    private static string ManifestWithIcon(string icon)
        => ValidManifest.TrimEnd().TrimEnd('}') + ", \"icon\": \"" + icon + "\" }";

    [Fact]
    public void ParseManifest_IconParsesAsOptionalField()
    {
        var manifest = PackageAdmission.ParseManifest(Utf8(ManifestWithIcon("assets/icon.png")));
        Assert.Equal("assets/icon.png", manifest.Icon);
    }

    [Theory]
    [InlineData("/abs/icon.png")]          // POSIX 绝对路径
    [InlineData("file:///abs/icon.png")]   // URI scheme
    [InlineData("icon.txt")]               // 扩展名不在白名单
    public void ParseManifest_IconBadFormRejected(string icon)
    {
        var ex = Assert.Throws<PackageAdmissionException>(
            () => PackageAdmission.ParseManifest(Utf8(ManifestWithIcon(icon))));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, ex.Code);
    }

    [Theory]
    [InlineData("assets/icon.PNG")]
    [InlineData("icon.Svg")]
    [InlineData("icon.JPEG")]
    [InlineData("icon.WebP")]
    public void ParseManifest_IconExtensionIsCaseInsensitive(string icon)
    {
        // 上游按 extname(icon).toLowerCase() 查白名单。
        var manifest = PackageAdmission.ParseManifest(Utf8(ManifestWithIcon(icon)));
        Assert.Equal(icon, manifest.Icon);
    }

    [Fact]
    public void ParseManifest_IconEmptyRejected()
    {
        var ex = Assert.Throws<PackageAdmissionException>(
            () => PackageAdmission.ParseManifest(Utf8(ManifestWithIcon("  "))));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_IconParentTraversalFailsClosed()
    {
        var pkgDir = WritePackage(ManifestWithIcon("../escape.png"));
        File.WriteAllBytes(Path.Combine(_root, "escape.png"), [0x89, 0x50]);
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(
            () => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_IconSymlinkEscapeFailsClosed()
    {
        if (OperatingSystem.IsWindows()) return; // 符号链接测试按 POSIX 语义走。
        var outside = Path.Combine(_root, "outside.png");
        File.WriteAllBytes(outside, [0x89, 0x50]);
        var pkgDir = WritePackage(ManifestWithIcon("icon.png"));
        File.CreateSymbolicLink(Path.Combine(pkgDir, "icon.png"), outside);
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(
            () => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_IconOver256KiBFailsClosed()
    {
        var pkgDir = WritePackage(ManifestWithIcon("icon.png"));
        File.WriteAllBytes(Path.Combine(pkgDir, "icon.png"), new byte[300 * 1024]);
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(
            () => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_ValidIconAdmitsAndMetaEmitsDataUrl()
    {
        var pkgDir = WritePackage(ManifestWithIcon("assets/icon.png"));
        var iconBytes = new byte[] { 0x89, 0x50, 0x4e, 0x47 };
        OwnerOnlyTestDirectory.Ensure(Path.Combine(pkgDir, "assets"));
        File.WriteAllBytes(Path.Combine(pkgDir, "assets", "icon.png"), iconBytes);

        var admitted = await PackageAdmission.AdmitAsync(pkgDir);
        Assert.Equal("assets/icon.png", admitted.Manifest.Icon);

        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        Assert.Equal(
            "data:image/png;base64," + Convert.ToBase64String(iconBytes),
            meta!.Icon);
    }

    [Fact]
    public async Task AdmitAsync_UppercaseIconExtensionAdmitsAndMetaEmitsDataUrl()
    {
        // 形状校验与读图的媒体类型查表两处都要大小写不敏感。
        var pkgDir = WritePackage(ManifestWithIcon("assets/icon.PNG"));
        var iconBytes = new byte[] { 0x89, 0x50, 0x4e, 0x47 };
        OwnerOnlyTestDirectory.Ensure(Path.Combine(pkgDir, "assets"));
        File.WriteAllBytes(Path.Combine(pkgDir, "assets", "icon.PNG"), iconBytes);

        var admitted = await PackageAdmission.AdmitAsync(pkgDir);
        Assert.Equal("assets/icon.PNG", admitted.Manifest.Icon);

        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        Assert.Null(meta!.Error);
        Assert.Equal(
            "data:image/png;base64," + Convert.ToBase64String(iconBytes),
            meta.Icon);
    }

    [Fact]
    public async Task AdmitAsync_ValidSvgIcon_AdmitsAndProducesDataUrl()
    {
        var pkgDir = WritePackage(ManifestWithIcon("icon.svg"));
        var svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="12" cy="12" r="10"/></svg>""";
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "icon.svg"), svg);

        var admitted = await PackageAdmission.AdmitAsync(pkgDir);
        Assert.Equal("icon.svg", admitted.Manifest.Icon);

        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        Assert.Null(meta!.Error);
        Assert.Equal("data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg)), meta.Icon);
    }

    [Theory]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><script>alert(1)</script></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" onload="alert(1)"><circle cx="12" cy="12" r="10"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><a href="javascript:alert(1)"><rect width="10" height="10"/></a></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><foreignObject width="100" height="100"><body xmlns="http://www.w3.org/1999/xhtml">evil</body></foreignObject></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><rect width="10" height="10">""")]
    [InlineData("""<div>not an svg</div>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><image href="x.png"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><use href="https://example.com/icon.svg#symbol"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><use href="other.svg#x"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><style>@import url("https://example.com/style.css");</style></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><rect width="10" height="10" style="fill:url(http://example.com/grad)"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><animate attributeName="href" values="a;b"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><a href="#id"><rect width="10" height="10"/></a></svg>""")]
    public async Task AdmitAsync_DangerousOrMalformedSvgIcon_ThrowsContentInvalid(string maliciousSvg)
    {
        var pkgDir = WritePackage(ManifestWithIcon("icon.svg"));
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "icon.svg"), maliciousSvg);

        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_ValidSvgWithUrlFragmentAndUse_AdmitsAndProducesDataUrl()
    {
        var pkgDir = WritePackage(ManifestWithIcon("icon.svg"));
        var svg = """
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24">
              <defs>
                <linearGradient id="grad">
                  <stop offset="0%" stop-color="#fff"/>
                  <stop offset="100%" stop-color="#000"/>
                </linearGradient>
                <circle id="c" cx="12" cy="12" r="5" fill="url(#grad)"/>
              </defs>
              <use href="#c"/>
            </svg>
            """;
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "icon.svg"), svg);

        var admitted = await PackageAdmission.AdmitAsync(pkgDir);
        Assert.Equal("icon.svg", admitted.Manifest.Icon);

        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        Assert.Null(meta!.Error);
        Assert.NotNull(meta.Icon);
    }

    [Fact]
    public async Task AdmitAsync_SvgProcessingInstruction_ThrowsContentInvalid()
    {
        var pkgDir = WritePackage(ManifestWithIcon("icon.svg"));
        var svg = """<?xml-stylesheet type="text/css" href="https://example.com/x.css"?><svg xmlns="http://www.w3.org/2000/svg"><circle cx="12" cy="12" r="5"/></svg>""";
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "icon.svg"), svg);

        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_SvgUnclosedUrlReference_ThrowsContentInvalid()
    {
        var pkgDir = WritePackage(ManifestWithIcon("icon.svg"));
        var svg = """<svg xmlns="http://www.w3.org/2000/svg"><rect fill="url(https://example.com/x" width="10" height="10"/></svg>""";
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "icon.svg"), svg);

        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_SvgCssEscapeInAttribute_ThrowsContentInvalid()
    {
        var pkgDir = WritePackage(ManifestWithIcon("icon.svg"));
        var svg = """<svg xmlns="http://www.w3.org/2000/svg"><rect style="fill:\75rl(https://example.com/x)" width="10" height="10"/></svg>""";
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "icon.svg"), svg);

        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_SvgDisallowedCssResourceFunction_ThrowsContentInvalid()
    {
        var pkgDir = WritePackage(ManifestWithIcon("icon.svg"));
        var svg = """<svg xmlns="http://www.w3.org/2000/svg"><rect style="background-image:image-set('https://example.com/a.png' 1x)" width="10" height="10"/></svg>""";
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "icon.svg"), svg);

        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(() => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
    }

    [Fact]
    public async Task AdmitAsync_ValidSvgWithXmlDeclaration_AdmitsAndProducesDataUrl()
    {
        var pkgDir = WritePackage(ManifestWithIcon("icon.svg"));
        var svg = """
            <?xml version="1.0" encoding="utf-8"?>
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24">
              <circle cx="12" cy="12" r="5" fill="none" stroke="currentColor"/>
            </svg>
            """;
        await File.WriteAllTextAsync(Path.Combine(pkgDir, "icon.svg"), svg);

        var admitted = await PackageAdmission.AdmitAsync(pkgDir);
        Assert.Equal("icon.svg", admitted.Manifest.Icon);

        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        Assert.Null(meta!.Error);
        Assert.NotNull(meta.Icon);
    }

    [Fact]
    public async Task AdmitAsync_MissingIconFailsClosed()
    {
        // 严格 realpath 的 FileNotFoundException 必须包成准入异常：PluginCli/PluginInstaller/
        // PluginManager 只 catch PackageAdmissionException。
        var pkgDir = WritePackage(ManifestWithIcon("missing-icon.png"));
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(
            () => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
        var inner = Assert.IsType<FileNotFoundException>(ex.InnerException);
        Assert.Contains(inner.Message, ex.Detail);
        Assert.Contains(Path.Combine(Path.GetFileName(pkgDir), "missing-icon.png"), ex.Detail);
    }

    [Theory]
    [InlineData("lib/net10.0/Example.Plugin.dll/icon.png", typeof(IOException))] // 父段是文件
    [InlineData("icon\\u0000.png", typeof(ArgumentException))]                  // 路径含 NUL
    public async Task AdmitAsync_UnresolvableIconFailsClosed(string icon, Type innerType)
    {
        var pkgDir = WritePackage(ManifestWithIcon(icon));
        var ex = await Assert.ThrowsAsync<PackageAdmissionException>(
            () => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
        Assert.IsAssignableFrom(innerType, ex.InnerException);
    }

    [Fact]
    public async Task AdmitAsync_IconWithoutSearchPermissionFailsClosed()
    {
        if (OperatingSystem.IsWindows()) return; // POSIX 目录搜索权限语义。
        var locked = Path.Combine(_root, "locked");
        OwnerOnlyTestDirectory.Ensure(locked);
        File.WriteAllBytes(Path.Combine(locked, "icon.png"), [0x89, 0x50]);
        var pkgDir = WritePackage(ManifestWithIcon("../locked/icon.png"));
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            var ex = await Assert.ThrowsAsync<PackageAdmissionException>(
                () => PackageAdmission.AdmitAsync(pkgDir).AsTask());
            Assert.Equal(PackageAdmissionCodes.ContentInvalid, ex.Code);
            Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // ------------------------------------------------------------------
    // PluginMeta（#352）：locale 字典、回退链与错误面。
    // ------------------------------------------------------------------

    private string WriteMetaPackage(string manifestJson, params (string Locale, string Json)[] dictionaries)
    {
        var pkgDir = WritePackage(manifestJson);
        foreach (var (locale, json) in dictionaries)
        {
            var dir = Path.Combine(pkgDir, "locale");
            OwnerOnlyTestDirectory.Ensure(dir);
            File.WriteAllText(Path.Combine(dir, locale + ".json"), json);
        }

        return pkgDir;
    }

    [Fact]
    public void ReadPackageMeta_MissingEnAnchorFallsBackToPackageName()
    {
        // locale/zh.json 存在但锚文件 en.json 缺席 → 零字典（上游同一语义）；
        // catalog 条目未声明 description → 回退链落到包名。
        var pkgDir = WriteMetaPackage(
            ValidManifest.Replace(", \"description\": \"notify\"", ""),
            ("zh", """{"meta":{"title":"提醒"}}"""));
        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        Assert.Equal("dev.example.notify", meta!.Title!.GetValue<string>());
        Assert.Null(meta.Description);
    }

    [Fact]
    public void ReadPackageMeta_CatalogDescriptionBeatsPackageName()
    {
        var pkgDir = WritePackage(ValidManifest);
        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        // 该 specifier 的 catalog 条目声明了 description:"notify" → title 回退取它而非包名。
        Assert.Equal("notify", meta!.Title!.GetValue<string>());
    }

    [Fact]
    public void ReadPackageMeta_ZhMissingFieldFallsBackToEn()
    {
        var pkgDir = WriteMetaPackage(
            ValidManifest,
            ("en", """{"meta":{"title":"Notify","description":"English description"}}"""),
            ("zh", """{"meta":{"title":"提醒"}}"""));
        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");

        var title = meta!.Title!.AsObject();
        Assert.Equal("Notify", title["en"]!.GetValue<string>());
        Assert.Equal("提醒", title["zh"]!.GetValue<string>());
        // zh 缺 description → 字段在 zh 键缺席，显示侧回退 en。
        var description = meta.Description!.AsObject();
        Assert.Equal("English description", description["en"]!.GetValue<string>());
        Assert.Null(description["zh"]);
    }

    [Fact]
    public void ReadPackageMeta_BadLocaleJsonReportsErrorOnly()
    {
        var pkgDir = WriteMetaPackage(
            ValidManifest,
            ("en", "{"));
        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        Assert.NotNull(meta!.Error);
        Assert.Null(meta.Title);
        Assert.Null(meta.Description);
    }

    [Fact]
    public void ReadPackageMeta_DuplicateLocaleIdReportsError()
    {
        var probeUpper = Path.Combine(_root, "CASE_PROBE.tmp");
        var probeLower = Path.Combine(_root, "case_probe.tmp");
        File.WriteAllText(probeUpper, "probe");
        if (File.Exists(probeLower))
        {
            // 当前文件系统大小写不敏感（如 macOS APFS 默认卷或 Windows NTFS），
            // 无法在同目录建立 ZH.json 与 zh.json 两个物理文件，跳过重复 locale 探测。
            return;
        }

        var pkgDir = WriteMetaPackage(
            ValidManifest,
            ("en", """{"meta":{"title":"Notify"}}"""),
            ("ZH", """{"meta":{"title":"提醒"}}"""),
            ("zh", """{"meta":{"title":"提醒"}}"""));
        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        Assert.Contains("zh", meta!.Error);
    }

    [Fact]
    public void ReadPackageMeta_EmptyTitleReportsError()
    {
        var pkgDir = WriteMetaPackage(
            ValidManifest,
            ("en", """{"meta":{"title":"  "}}"""));
        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        Assert.NotNull(meta!.Error);
    }

    [Fact]
    public void ReadPackageMeta_BadIconKeepsTextAndReportsError()
    {
        var pkgDir = WriteMetaPackage(
            ManifestWithIcon("../escape.png"),
            ("en", """{"meta":{"title":"Notify"}}"""));
        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");

        // 上游语义：icon 失败保留已读出的文字，只带 error。
        Assert.Equal("Notify", meta!.Title!["en"]!.GetValue<string>());
        Assert.Contains("escape.png", meta.Error);
    }

    [Fact]
    public void ReadPackageMeta_MissingIconKeepsTextAndReportsPath()
    {
        // 上游 readPluginMeta：realpath 失败的诊断原文（含路径）进 meta.error，文字照常保留。
        var pkgDir = WriteMetaPackage(
            ManifestWithIcon("missing-icon.png"),
            ("en", """{"meta":{"title":"Notify"}}"""));
        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");

        Assert.Equal("Notify", meta!.Title!["en"]!.GetValue<string>());
        Assert.Null(meta.Icon);
        Assert.Contains(Path.Combine(Path.GetFileName(pkgDir), "missing-icon.png"), meta.Error);
    }

    [Fact]
    public void ReadPackageMeta_NoLocaleStillFallsBackThroughTheChain()
    {
        var pkgDir = WritePackage(ValidManifest.Replace(", \"description\": \"notify\"", ""));
        // 无 locale/icon 时 title 仍沿回退链落包名——上游 meta.title 恒有值。
        var meta = PluginMeta.ReadPackageMeta("dev.example.notify.notify", pkgDir, "dev.example.notify");
        Assert.Equal("dev.example.notify", meta!.Title!.GetValue<string>());
        Assert.Null(meta.Description);
        Assert.Null(meta.Icon);
    }

    // ------------------------------------------------------------------
    // BuiltinMeta（#352）：内建行投 WorkbenchCatalogMetadata 静态表。
    // ------------------------------------------------------------------

    [Fact]
    public void BuiltinMeta_RegisteredMetadataProjectsTitleAndDescription()
    {
        var meta = PluginMeta.BuiltinMeta(
            "session", new Cordis.Loader.PluginCatalogMetadata("会话存储", "一行描述", "会话"));
        Assert.Equal("会话存储", meta!.Title!.GetValue<string>());
        Assert.Equal("一行描述", meta.Description!.GetValue<string>());
    }

    [Fact]
    public void BuiltinMeta_UnregisteredRowReturnsNull()
        => Assert.Null(PluginMeta.BuiltinMeta("unknown-row", metadata: null));

    // K58：多 catalog 包非根行只用 per-catalog 资源，不继承包级 icon/locale
    // ------------------------------------------------------------------

    private const string MultiCatalogManifest = """
        {
          "packageId": "dev.example.multi",
          "version": "1.0.0",
          "kind": "assembly",
          "entry": "lib/net10.0/Example.Plugin.dll",
          "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
          "icon": "pkg-icon.png",
          "catalog": [
            { "name": "dev.example.multi.first", "description": "first row" },
            { "name": "dev.example.multi.second", "description": "second row",
              "icon": "sub/second-icon.png", "locale": "sub/locale" }
          ]
        }
        """;

    private string WriteMultiPackage(string manifestJson = MultiCatalogManifest)
    {
        var pkgDir = WritePackage(manifestJson);
        File.WriteAllBytes(Path.Combine(pkgDir, "pkg-icon.png"), [0x89, 0x50, 0x4e, 0x47, 0x01]);
        var sub = Path.Combine(pkgDir, "sub");
        OwnerOnlyTestDirectory.Ensure(sub);
        File.WriteAllBytes(Path.Combine(sub, "second-icon.png"), [0x89, 0x50, 0x4e, 0x47, 0x02]);
        var locale = Path.Combine(sub, "locale");
        OwnerOnlyTestDirectory.Ensure(locale);
        File.WriteAllText(Path.Combine(locale, "en.json"),
            "{\"meta\": {\"title\": \"Second EN\", \"description\": \"second english\"}}");
        File.WriteAllText(Path.Combine(locale, "zh.json"),
            "{\"meta\": {\"title\": \"第二行\"}}");
        return pkgDir;
    }

    [Fact]
    public void ReadPackageMeta_NonRootCatalogRowDoesNotInheritPackageIcon()
    {
        var pkgDir = WriteMultiPackage();

        var first = PluginMeta.ReadPackageMeta("dev.example.multi.first", pkgDir, "dev.example.multi");
        Assert.Null(first!.Icon);                       // 不继承 pkg-icon.png
        Assert.Equal("first row", first.Title!.GetValue<string>()); // 回退到自身 description

        var second = PluginMeta.ReadPackageMeta("dev.example.multi.second", pkgDir, "dev.example.multi");
        Assert.StartsWith("data:image/png;base64,", second!.Icon);  // 自己的 sub/second-icon.png

        // 包根（packageId）仍读包级图标。
        var root = PluginMeta.ReadPackageMeta("dev.example.multi", pkgDir, "dev.example.multi");
        Assert.StartsWith("data:image/png;base64,", root!.Icon);
    }

    [Fact]
    public void ReadPackageMeta_PerCatalogLocaleSuppliesLocalizedTitle()
    {
        var pkgDir = WriteMultiPackage();

        var second = PluginMeta.ReadPackageMeta("dev.example.multi.second", pkgDir, "dev.example.multi");
        var title = second!.Title!.AsObject();
        Assert.Equal("Second EN", title["en"]!.GetValue<string>());
        Assert.Equal("第二行", title["zh"]!.GetValue<string>());
        var description = second.Description!.AsObject();
        Assert.Equal("second english", description["en"]!.GetValue<string>());
    }

    [Fact]
    public async Task AdmitAsync_CatalogIconUsesPackageLevelRules()
    {
        // 形状违规（scheme）→ MANIFEST_INVALID；逃逸/文件缺失 → CONTENT_INVALID；合法 → 通过。
        var uri = MultiCatalogManifest.Replace(
            "\"icon\": \"sub/second-icon.png\"", "\"icon\": \"file:///x.png\"");
        var manifestError = Assert.Throws<PackageAdmissionException>(
            () => PackageAdmission.ParseManifest(Utf8(uri)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, manifestError.Code);

        var escaped = MultiCatalogManifest.Replace(
            "\"icon\": \"sub/second-icon.png\"", "\"icon\": \"../escape.png\"");
        var escapedDir = WritePackage(escaped);
        var escapedError = await Assert.ThrowsAsync<PackageAdmissionException>(
            () => PackageAdmission.AdmitAsync(escapedDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, escapedError.Code);

        var missing = MultiCatalogManifest.Replace(
            "\"icon\": \"sub/second-icon.png\"", "\"icon\": \"sub/nope.png\"");
        var pkgDir = WritePackage(missing);
        var contentError = await Assert.ThrowsAsync<PackageAdmissionException>(
            () => PackageAdmission.AdmitAsync(pkgDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, contentError.Code);

        var valid = WriteMultiPackage();
        var admitted = await PackageAdmission.AdmitAsync(valid);
        Assert.Equal("sub/second-icon.png", admitted.Manifest.Catalog[1].Icon);
        Assert.Equal("sub/locale", admitted.Manifest.Catalog[1].Locale);
    }

    [Fact]
    public async Task AdmitAsync_CatalogLocaleMustBeAnOwnedDirectory()
    {
        var escaped = MultiCatalogManifest.Replace(
            "\"locale\": \"sub/locale\"", "\"locale\": \"../elsewhere\"");
        var manifestError = Assert.Throws<PackageAdmissionException>(
            () => PackageAdmission.ParseManifest(Utf8(escaped)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, manifestError.Code);

        var missing = MultiCatalogManifest.Replace(
            "\"locale\": \"sub/locale\"", "\"locale\": \"nope\"");
        var missingDir = WritePackage(missing);
        var error = await Assert.ThrowsAsync<PackageAdmissionException>(
            () => PackageAdmission.AdmitAsync(missingDir).AsTask());
        Assert.Equal(PackageAdmissionCodes.ContentInvalid, error.Code);
    }

    [Fact]
    public void ParseManifest_CatalogUnknownFieldStillRejected()
    {
        var json = MultiCatalogManifest.Replace(
            "\"description\": \"first row\"",
            "\"description\": \"first row\", \"bogus\": 1");
        var error = Assert.Throws<PackageAdmissionException>(
            () => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal(PackageAdmissionCodes.ManifestInvalid, error.Code);
    }
}

// ------------------------------------------------------------------
// #579：manifest 依赖声明（requires / enhances）
// ------------------------------------------------------------------
public sealed class ManifestDependencyTests : IDisposable
{
    private readonly string _root;

    public ManifestDependencyTests()
    {
        _root = OwnerOnlyTempDirectory.Create("longe-dep-");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static byte[] Utf8(string json) => Encoding.UTF8.GetBytes(json);

    private const string Base = """
        {
          "packageId": "dev.example.dep",
          "version": "1.0.0",
          "kind": "assembly",
          "entry": "dep.dll",
          "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
          "catalog": [ { "name": "dev.example.dep.x", "type": "X" } ]
        }
        """;

    [Fact]
    public void Manifest_with_requires_and_enhances_round_trips()
    {
        var json = """
            {
              "packageId": "dev.example.channel-tg",
              "version": "1.0.0",
              "kind": "assembly",
              "entry": "tg.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [ { "name": "dev.example.channel-tg.tg", "type": "Tg" } ],
              "requires": [ { "packageId": "dev.example.channels", "versionRange": "^1.0.0" } ],
              "enhances": [ { "packageId": "dev.example.memory", "note": "联系人记忆作用域" } ]
            }
            """;
        var manifest = PackageAdmission.ParseManifest(Utf8(json));
        var requires = Assert.Single(manifest.Requires);
        Assert.Equal("dev.example.channels", requires.PackageId);
        Assert.Equal("^1.0.0", requires.VersionRange);
        var enhances = Assert.Single(manifest.Enhances);
        Assert.Equal("dev.example.memory", enhances.PackageId);
        Assert.Equal("联系人记忆作用域", enhances.Note);
    }

    [Fact]
    public void Manifest_without_dependencies_defaults_to_empty()
    {
        var manifest = PackageAdmission.ParseManifest(Utf8(Base));
        Assert.Empty(manifest.Requires);
        Assert.Empty(manifest.Enhances);
    }

    [Fact]
    public void Requires_rejects_self_dependency()
    {
        var json = """
            {
              "packageId": "dev.example.dep",
              "version": "1.0.0",
              "kind": "assembly",
              "entry": "dep.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [ { "name": "dev.example.dep.x", "type": "X" } ],
              "requires": [ { "packageId": "dev.example.dep" } ]
            }
            """;
        var error = Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
        Assert.Equal("dev.example.dep", error.PackageId);
    }

    [Fact]
    public void Requires_rejects_invalid_package_id()
    {
        var json = """
            {
              "packageId": "dev.example.dep",
              "version": "1.0.0",
              "kind": "assembly",
              "entry": "dep.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [ { "name": "dev.example.dep.x", "type": "X" } ],
              "requires": [ { "packageId": "BAD_ID" } ]
            }
            """;
        Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
    }

    [Fact]
    public void Requires_rejects_invalid_version_range()
    {
        var json = """
            {
              "packageId": "dev.example.dep",
              "version": "1.0.0",
              "kind": "assembly",
              "entry": "dep.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [ { "name": "dev.example.dep.x", "type": "X" } ],
              "requires": [ { "packageId": "dev.example.channels", "versionRange": "not-a-range" } ]
            }
            """;
        Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
    }

    [Fact]
    public void Requires_rejects_null_element()
    {
        var json = """
            {
              "packageId": "dev.example.dep",
              "version": "1.0.0",
              "kind": "assembly",
              "entry": "dep.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [ { "name": "dev.example.dep.x", "type": "X" } ],
              "requires": [ null ]
            }
            """;
        Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
    }

    [Fact]
    public void Requires_rejects_non_object_element()
    {
        var json = """
            {
              "packageId": "dev.example.dep",
              "version": "1.0.0",
              "kind": "assembly",
              "entry": "dep.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [ { "name": "dev.example.dep.x", "type": "X" } ],
              "requires": [ "dev.example.channels" ]
            }
            """;
        Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
    }

    [Fact]
    public void Requires_rejects_duplicate_entry()
    {
        var json = """
            {
              "packageId": "dev.example.dep",
              "version": "1.0.0",
              "kind": "assembly",
              "entry": "dep.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [ { "name": "dev.example.dep.x", "type": "X" } ],
              "requires": [ { "packageId": "dev.example.channels" }, { "packageId": "dev.example.channels" } ]
            }
            """;
        Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
    }

    [Fact]
    public void Enhances_rejects_self_dependency()
    {
        var json = """
            {
              "packageId": "dev.example.dep",
              "version": "1.0.0",
              "kind": "assembly",
              "entry": "dep.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [ { "name": "dev.example.dep.x", "type": "X" } ],
              "enhances": [ { "packageId": "dev.example.dep", "note": "self" } ]
            }
            """;
        Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
    }

    [Fact]
    public void Requires_rejects_unknown_fields()
    {
        var json = """
            {
              "packageId": "dev.example.dep",
              "version": "1.0.0",
              "kind": "assembly",
              "entry": "dep.dll",
              "abi": { "cordis": "^0.1.0", "longe": "^0.1.0" },
              "catalog": [ { "name": "dev.example.dep.x", "type": "X" } ],
              "requires": [ { "packageId": "dev.example.channels", "bogus": 1 } ]
            }
            """;
        Assert.Throws<PackageAdmissionException>(() => PackageAdmission.ParseManifest(Utf8(json)));
    }

    // ------------------------------------------------------------------

}
