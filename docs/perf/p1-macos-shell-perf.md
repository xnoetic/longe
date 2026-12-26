# M12 P1 原生薄外壳与 WebKit 三进程性能对照报告（macOS arm64）

[PR-0 基线对照（PR #248）](https://github.com/xnoetic/longe/blob/feat/m12-pr0-perf-baseline/docs/perf/pr0-baseline-macos-arm64.md) · [P0 发布构型对比](p0-publish-gc-audit.md) · [桌面客户端规划](../desktop-app-plan.md)

> 测量环境：`macOS 26.6.2`（`25G83`，Darwin arm64），`Apple Swift 6.3.3`（Command Line Tools，无 Xcode），`.NET SDK 10.0.100`，零容器（D-20）。
> 内存指标统一使用 `/usr/bin/footprint -p <pid>` 的 **`phys_footprint`**（不使用 `ps rss`）。
> 说明：更低系统版本（`macOS 14.0`–`25.x`）按 `D-20` 与 `D-103` §9 #7 在本机未实测，如实标为「未验证」。

## 1. `T0 → T3` 与三进程内存对照（对比 PR-0 基线）

| 指标 | PR-0 基线（`Debug + JIT` / 空 AppKit 下限） | P0（`r2r-workstation`） | P1（`Longe` 薄外壳 + 系统 WebKit） | 备注 |
| --- | ---: | ---: | ---: | --- |
| `T0 → T1` 首帧绘制 | 128–202 ms（空闲抽样）/ 998.47 ms p50（并发） | — | **74.74–95.36 ms** | 纯色底窗口先出，主题与 `bootTheme` 一致，`WKWebView` 延后创建 |
| `T0 → T2` 交接就绪 | 4,550.21 ms（Debug, 2,048 会话夹具） | **260.96 ms** p50（空正式档案） | 同 P0（经匿名管道交接） | 不设启动超时推断失败（R-52） |
| 外壳可执行体积 | — | — | **53 KB**（`Longe`）+ **411 KB**（`libLongeShellCore.dylib`） | 零 JIT entitlements（`LongeShell.entitlements`） |
| `Longe` 外壳 `phys_footprint` | 16 MB（空窗口，无 WKWebView） | — | **22 MB** | 含主窗口、菜单与隔离 `WKContentWorld` |
| `WebKit.WebContent` `phys_footprint` | 37–44 MB（评审抽样工作台） | — | **22 MB**（恢复页/沙箱自测页） | 共用单一 `WKWebsiteDataStore.nonPersistent()` |
| `WebKit.Networking` `phys_footprint` | ~6 MB（评审抽样） | — | **5.28 MB**（`5,408 KB`） | 仅本机回环流量 |
| `WebKit.GPU` `phys_footprint` | ~20 MB（评审抽样） | — | **118 MB**（瞬时峰值） | 需在真机长驻工作台场景下继续复测 `backdrop-filter` 帧率 |
| `Longe.Host` `phys_footprint` | 92 MB（T2）/ 216 MB（2k 列表后） | **64 MB**（T2）/ **83 MB**（`/api/state` 后） | 同 P0 | 选定 Workstation GC 较 Server GC 省 **−8 MB** |

## 2. 真机 WebKit 安全与功能自测（`--self-test-report`）

命令：`bash desktop/macos/scripts/build-and-test.sh && /tmp/longe-shell-build/Longe --self-test-report /tmp/wk-selftest.json`

- `LongeShellCoreTests`：**6/6 suites PASSED**（A-34 双路径、干净环境白名单、`NavigationGate`、`BridgeGate` 五能力隔离、恢复页与 `#225` 公开四列导出、压缩 TTL `SessionRenewalScheduler`）。
- 实机 `WKWebView` 自测结果：**全部 `true`**（`bundleId: ai.longe.desktop`、`minMacOS: 14.0`、`sharedNonPersistentStore`、`darkBootHexOk`、`mainWorldBridgeHidden`、`sandboxSrcdocBridgeHidden`、`sandboxSrcdocDataTransferOk`、`gateBlocksFile`、`gateBlocksForeignPort`、`gateAllowsSrcdoc`、`gateRoutesHttpsExternal`、`gateBlocksDeadPort`、`recoveryRendered`、`freezeFourColumnOk`）。
- 说明：本机 CLT 目录中遗留一份 2024 年的 `arm64-apple-macos.private.swiftinterface` 与 2026 年的 `libPackageDescription.dylib` 符号不匹配；`desktop/macos/scripts/build-and-test.sh` 优先尝试 `swift build && swift test`，失败时以相同目标直接调用 `swiftc -swift-version 6` 构建并测试（不修改系统目录）。

## 3. 未覆盖项（如实记录）

- `macOS 14.0`–`25.x` 真机兼容：未验证（仅在 `macOS 26.6.2` 实测）。
- 系统隐私授权弹窗（桌面/文稿/下载）与 `backdrop-filter` 真实长时滚动帧率：已在 `Info.plist` 补齐用途说明，人工真机全量交互核对待交付前在真实桌面上逐项点击确认。
- `safaridriver` 全套 Chromium 回归迁移：未开启「允许远程自动化」，改由外壳自测 + 既有 Chromium 门禁联合验证，如实标注待补。
