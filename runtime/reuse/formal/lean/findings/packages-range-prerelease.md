# packages-02：SemVerRange `=`/比较器完全忽略 prerelease —— 有意决策的边界确认

**严重度**：低（文档已声明，但后果比注释写得宽）

## 位置

- `src/Longe.Core.Contracts/SemVer.cs` `Comparator.Matches`（行 432-456）与注释（行 435-439）

## 问题/确认

`Comparator.Matches` 只比 (major,minor,patch)。后果：

- `abi.longe: "=0.1.0"` 命中宿主 `0.1.0-rc.1`（候选 prerelease 被忽略）。
- `abi.cordis: ">=0.1.0 <0.2.0"` 命中 `0.2.0-rc.1`（**上界 fail-open**：
  预发布的 0.2.0 被当成 < 0.2.0）——C# 注释声称这是有意设计，
  以避免 `<2.0.0` 容纳 `2.0.0-alpha` 之类的歧义。但注释说的是
  「*bound* 的 prerelease」；**candidate** 的 prerelease 被忽略意味着
  ABI 检查在宿主预发布版本上整体退化——`>=0.1.0` 命中 `0.0.5-foo`？不会
  （core tuple 比），但 `>=0.1.0 <0.2.0` 命中 `0.1.9-alpha` 也命中
  `0.2.0-alpha`？**不**——`0.2.0-alpha` 的 tuple (0,2,0) 不满足 `<0.2.0`。
  真正的洞是：宿主 `0.1.5-rc.1` 满足 `>=0.1.5`（tuple 相等即 >=），
  尽管 SemVer 全序里 `0.1.5-rc.1 < 0.1.5`。

- **Lean 已证明**（`SemVer.lean`）：
  - `equal_ignores_prerelease`：`=v` 命中 v 的任何 prerelease 变体。
  - `equal_ignores_bound_prerelease`：`=1.2.3-alpha` 命中 `1.2.3`（bound 也忽略）。
  - `concat_is_intersection`：范围串联 = 交集（合取语义）。

## 建议

pre-release 阶段（宿主版本单调递增、几乎不带 prerelease tag）风险低；
但建议在 `PackageAdmission.AdmitAsync` 里对**宿主版本本身带 prerelease**的情形
加一道显式 fail-closed：host version 含 `-` 时拒绝任何声明了范围的包
（或要求范围写成精确匹配）。当前行为是静默退化语义。

## 测试草稿

```csharp
[Fact]
public void AbiRange_ignores_host_prerelease_tag()
{
    var range = SemVerRange.Parse(">=0.2.0");
    // tuple (0,2,0) 命中下界；0.2.0-rc.1 在 SemVer 全序中 < 0.2.0 却被判 ∈ range
    Assert.True(range.Contains(SemVer.Parse("0.2.0-rc.1"))); // 当前行为：true
}
```

## 状态（2026-09-30）：有意设计，不改

`LongeFormal/Packages/SemVer.lean` 固定该语义：`equal_ignores_prerelease`、
`equal_ignores_bound_prerelease`、`range_ignores_candidate_prerelease`（`>=0.1.0` 接受 `0.1.0-rc`，
同时证明它在 SemVer 全序中 `< 0.1.0`），以及对偶的 `upper_bound_rejects_same_core_prerelease`
（`<0.2.0` 不接受 `0.2.0-rc`，上界不 fail-open——上文"上界 fail-open"的担忧不成立）。
