# packages-03：首字符为数字的合法 packageId 永远无法通过 assembly 准入

**严重度**：低（可用性缺陷，非安全缺陷）

## 位置

- `src/Longe.PluginPackages/PackageAdmission.cs`
  - `IsValidPackageId`（行 496-527）：段字符集 `[a-z0-9-]`，**段首允许数字**。
  - `IsValidPluginName`（行 529-549）：`^[a-z][a-z0-9_.-]{0,127}$`，**首字符必须 [a-z]**。
  - catalog 前缀校验（行 287-298）：`name.StartsWith(packageId + ".")` 且 `IsValidPluginName(name)`。

## 问题

catalog name = `packageId + "." + suffix`，其首字符 = packageId 首字符。
packageId `9lives.tools`（合法：两段、字符集合规）生成的所有 catalog name
以 `9` 开头，`IsValidPluginName` 全部拒绝 → `InvalidPluginName`。
assembly 包要求 catalog ≥1（行 285-290），故这类 packageId **必然准入失败**；
bundle 包（catalog 可空）不受影响。

`9lives.tools` 是合法 NuGet id（NuGet 允许数字开头），`nuget:` spec 路径会
解析并下载成功，到 admission 才以 `INVALID_PLUGIN_NAME` 失败——错误信息
指认 catalog name 而非 packageId，对包作者有误导性。

Lean 证明：`Admission.lean` 的 `digit_pkgid_catalog_impossible`
（`9` 开头的 pid ⇒ 任何拼接的 plugin name 都被 `isValidPluginName` 拒绝）。

## 建议修复

在 `Validate` 早期对 assembly 包加一条：`packageId[0]` 必须是 `[a-z]`，
失败用 `InvalidPackageId` 报「packageId must start with a letter」。
或放宽 `IsValidPluginName` 首字符到 `[a-z0-9]`（需评估对 catalog name
消费者的影响）。

## 测试草稿

```csharp
[Fact]
public void PackageId_starting_with_digit_fails_assembly_admission()
{
    var json = "{ \"packageId\": \"9lives.tools\", \"version\": \"1.0.0\","
        + " \"kind\": \"assembly\", \"entry\": \"x.dll\","
        + " \"abi\": { \"cordis\": \">=0.1.0\", \"longe\": \">=0.1.0\" },"
        + " \"catalog\": [ { \"name\": \"9lives.tools.x\" } ] }";
    var ex = Assert.Throws<PackageAdmissionException>(
        () => PackageAdmission.ParseManifest(Encoding.UTF8.GetBytes(json)));
    // 当前：INVALID_PLUGIN_NAME（catalog name 9 开头被拒）——信息误导
    Assert.Equal(PackageAdmissionCodes.InvalidPluginName, ex.Code);
}
```

## 状态（2026-09-30）：已在工作区修复（未提交），Lean 已按修复后行为证明

修复：`PackageAdmission.Validate`（行 305-317）在 catalog 非空且 packageId 首字符非 `[a-z]` 时以
`INVALID_PACKAGE_ID` 早失败。

`LongeFormal/Packages/Admission.lean`（字符串以 `List Char` 建模，内核 `decide`）：
- 旧行为反例保留：`old_digit_pkgid_misleading_code`（`9lives.tools` → `INVALID_PLUGIN_NAME`）。
- 修复后：`new_digit_pkgid_names_packageId`、`new_digit_pkgid_always_invalid_id`（一般形式）、
  `new_digit_pkgid_bundle_ok`（无 catalog 的 bundle 不受影响）。
- `validate_fix_conservative`：修复**只改错误码、不改变接受集**（`validateNew = none ↔ validateOld = none`）。
- 注：原稿里的 `digit_pkgid_no_assembly_catalog` 只是把前提原样取出，已删除；
  `digit_pkgid_catalog_impossible` 现为一般证明。
