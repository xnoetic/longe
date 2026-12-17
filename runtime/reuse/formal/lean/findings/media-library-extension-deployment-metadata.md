# M59：media-library extension 分发元数据与共享契约缺项

- 关联：M59 / #1032 验收；失败候选 6ba4a23419d8f62f3913589f9ed9e6a2d98dffee。
- 状态：数据修复已实现；四项定向元数据测试及 Lean 验证见交付原件，Release 输出/Default ALC 实机验收由 Linux 原五项测试补齐。

## 原始反例

Linux 完整 Bundles 原件 401 项中 396 通过、5 失败。web manifest 的 catalog name 等于
packageId，没有 PackageAdmission.Validate 必需的 packageId + '.' 前缀，准入报
INVALID_PLUGIN_NAME。两个 extension 未声明 icon，均无复制 icon；store csproj 还未复制
manifest。两个生产宿主的共享项目闭包缺 Longe.MediaLibrary，Release 输出实际缺该 DLL。
四项低成本元数据测试在修复前本机独立复现 0/4；未用跳过或改断言消除失败。
独立审查另发现 AffectedExtensionNames 固定集合未包含这两个新包，原 Release/ALC 例
虽检查共享 DLL，却未实际构建/加载两个 extension。因此不能把此前的该例通过当成
这两个新包的 Release/ALC 验证。

## 数据修复与真实源码边界

- extensions/longe-plugin-media-library-web/longe-plugin.json：catalog name 使用包内 routes 后缀。
- 两 extension 的 longe-plugin.json 声明 icon.svg，csproj 按相邻插件 PreserveNewest 复制
  manifest/icon；两份 icon 为无外部引用、无脚本的有效 SVG。
- src/Longe.Bundles.Core/Longe.Bundles.Core.csproj：在现有 MediaAssets/MediaGen 引用旁
  增加 MediaLibrary，让 CLI/WebHost 的 composition 闭包提供契约。共享引用仍然是
  Private=false / ExcludeAssets=runtime，未扩大 extension copy-local。
- src/Longe.PluginPackages/PackageAdmission.cs::Validate：真实 catalog 前缀准入规则未改。
- tests/Longe.Bundles.Tests/ExtensionDeploymentTests.cs::AffectedExtensionNames 仅补入
  media-library 与 media-library-web，不新增测试或修改断言；既有 Release/ALC 例今后
  实际构建/检查/加载两包，原重型例须在这份最终集合下重新执行，前轮原件保留。
- tests/Longe.Bundles.Tests/ExtensionDeploymentTests.cs 的三个 metadata/closure 测试方法
  是 csproj/JSON/SVG 实际数据的 evidence 边界；XML 文件不登记虚假 C# 成员。

## Lean 反例与回归

扩展既有 Packages/Admission.lean。旧 catalog 在不变准入规则下计算为 invalidPluginName；
旧打包数据的 libraryDeploymentOk 为 false。新 catalog 与完整数据分别有接受定理；
只改名称、只补资源但遗漏共享契约均被拒。一般定理证明接受必然同时具备 manifest/icon
复制、有效图标声明、隔离标志与宿主契约成员，未将失败变成弱前提或 True 结论。

模型只证明给定证据投影的元数据合同，不自动证明 SVG 解析器、MSBuild 求值、输出产物
或 Default ALC 身份。这些仍由生产校验器和 Release 实机测试负责；
Release_outputs_are_clean_and_plugin_contract_identities_are_default_alc_shared 仅作为
out-of-scope-with-assumption 的 evidence 成员登记，零 Lean claim。

## 79d 后续：共享引用的组合卫生分类

79d07f8e0965652a5753be240ad9c36c1eb48f9b 的 Linux 完整验收发现
CompositionHygieneTests.Bundle_rows_and_project_references_are_bidirectionally_consistent
报 `references without rows: Longe.MediaLibrary`。macOS 同一旧规则定向测试也失败。
新增宿主共享契约引用是必要修复，但此前漏同步现有 ReferenceWhitelist。
本程序集提供 ILibraryStore、领域记录及 LibraryScope.Validate/Matches 值校验，
不拥有内建插件 row；实际 provider/web consumer 位于树外 media-library 包。
因此精确登记这个名称并注明原因，保留全部双向过滤与断言，不删宿主引用，
不新增伪 row，也不把含值校验的程序集称为“只有接口/记录”。

compositionReferencesOk 对真实测试的两个方向及三个白名单作数据投影。
library_host_reference_without_classification_rejected 复现旧分类失败；
library_host_reference_classified_accepted 验证精确登记；两条一般定理证明
其它名称的悬空引用仍拒绝、缺工程引用的 row 仍拒绝。此模型证明测试分类政策，
不将其挂到未改动的 PackageAdmission.Validate 上，也不声称证明 MSBuild/ALC。
开发红绿原件见 longe-artifacts/m59/development/media-library-hygiene-fix；
正式交付仍需新候选同 SHA 的完整三平台验收。
