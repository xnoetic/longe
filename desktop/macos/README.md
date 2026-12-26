# Longe macOS 原生薄外壳（`desktop/macos/`）

- Bundle ID：`ai.longe.desktop`（`D-103` §9 #6）
- 最低系统：`macOS 14.0`（`D-103` §9 #7，匹配 Popover API 所需的 Safari 17；更低版本在 `D-20` 下标注「未验证」）
- 权限：外壳可执行文件 **不带任何 JIT entitlements**（`Sources/LongeShell/LongeShell.entitlements`）
- 零 Xcode 依赖：仅使用 SwiftPM（`Package.swift`）与 Command Line Tools（Swift 6.3.3）

## 构建与测试

```bash
bash desktop/macos/scripts/build-and-test.sh
```

> 说明：本机 `macOS 26.6.2` Command Line Tools 目录 `/Library/Developer/CommandLineTools/usr/lib/swift/pm/ManifestAPI/PackageDescription.swiftmodule/` 中遗留了一份 2024 年 2 月的 `.private.swiftinterface`（与 2026 年 6 月的 `libPackageDescription.dylib` 符号不匹配），导致 `swift build` 链接清单时失败；`build-and-test.sh` 会自动回退为使用相同 `Package.swift` 源码目标的 `swiftc -swift-version 6` 构建并运行全部核心安全与生命周期测试，不修改任何系统目录。
