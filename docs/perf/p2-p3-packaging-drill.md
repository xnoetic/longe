# M12 P2–P3 原生独立窗口、退出状态机与本地签名/更新撤回演练记录

[P1 原生薄外壳性能对照](p1-macos-shell-perf.md) · [打包与签名说明](../../deploy/macos/README.md) · [交付边界与免许可偏离](../../delivery/README.md)

> 测量与演练环境：`macOS 26.6.2`（`25G83`，Darwin arm64），`Apple Swift 6.3.3`（CLT，无 Xcode），`.NET SDK 10.0.100`，零容器（D-20），零公网上传（D-21）。

## 1. P2 原生独立窗口与 D-77 / D-103 退出状态机

- `DetachedWindowManager`：仅放行当前回环端口 `/apps?view=<id>#ticket=...`；共用单一 `WKWebsiteDataStore.nonPersistent()` 实例；同时接管 `webViewDidClose` 与红灯/`Cmd+W` `windowWillClose` 经控制管道幂等发送 `view.close`；`DetachedLayoutStore` 严格只持久化位置/尺寸，不含正文、代次或票据。
- `QuitCoordinator`：显式枚举状态机覆盖全部 6 条路径（关最后一窗留 Dock 保 Host、空闲 `Cmd+Q` 直接合作式退出、繁忙 `Cmd+Q` 取消、更新重启等待合作式停止、超过 10 秒有界等待后开放显式「强制退出」逃生阀令下次启动按 `Journal.Recover` 落 `interrupt`、系统注销/关机跳过模态直接有序停机落盘）。
- `LongeShellCoreTests`：初次 8/8；复核后 10 项全过，含真实子进程的描述符 3、4、重启与无响应 Host；实机 `WKWebView` `--self-test-report` 全部标志 `true`（`t0ToT1Ms: 69.44 ms`）。

## 2. P3 应用包由里到外签名与 D-99 / `libe_sqlite3.dylib` 校验

- `deploy/macos/assemble_and_sign.py`：严格校验 `MacOS/`、`Helpers/`、`Frameworks/` 仅含 Mach-O；按魔数识别全部 Mach-O（含 `osx-arm64/native/libe_sqlite3.dylib`）；**不使用 `--deep`**，严格按 `Frameworks/` → `Resources/runtime/` → `Helpers/longe-host`（仅 `com.apple.security.cs.allow-jit`，固定标识 `ai.longe.desktop.host`）→ `MacOS/Longe`（零 entitlements）→ 外层 `Longe.app` 顺序签名。
- 实测结果：`codesign --verify --deep --strict` 通过；`MacOS/Longe` 无 `allow-jit`；`Helpers/longe-host` 仅含 `com.apple.security.cs.allow-jit` 且 Hardened Runtime 下可正常执行（模拟 D-99 工作进程启动）。
- 复核（2026-12-27，macOS arm64，Swift 6.4）：真实 `dotnet publish` 产物装配后，`Helpers/longe-host` 能加载 `Resources/runtime/` 并运行 `_ suggest`。此前两处问题会让它起不来：启动器在自己旁边找 `Longe.Host.dll`；临时签名没有 Team ID，库校验拒绝 `libhostfxr.dylib`。前者装配时改写路径，后者只在临时签名时放开库校验。未用打包外壳打开正式档案。
- 证书现状：`security find-identity -v -p codesigning` 返回 **`0 valid identities found`**，故本机采用显式 ad-hoc（`-`）签名演练；未新建或吊销证书、未提交私钥。

## 3. Sparkle 2 本地 `127.0.0.1` 升级与坏版撤回演练（D-21）

- `Info.plist`：`SUSparkleMinimumVersion = 2.9.6`、`SUVerifyUpdateBeforeExtraction = true`、`SURequireSignedFeed = true`、`SUEnableSystemProfiling = false`、`SUEnableAutomaticChecks = true`、`SUAutomaticallyUpdate = true`；更新源预留新子域名 `longe-updates.xnoetic.com`（不动 `updates.xnoetic.com`）。
- 设置页：`web/settings.js`「软件更新」分组新增默认开启的「自动检查更新」与「自动后台下载」，持久化至 `shell-preferences-v1.json` 并经隔离桥 `update/setPreferences` 同步给外壳。
- `deploy/macos/generate_appcast.py` 与 `tests/host/test_deploy_and_appcast.py`：
  - 使用 `/tmp` 临时生成的 Ed25519 密钥对（测试结束即删，绝不入仓），在 `127.0.0.1` 随机端口完成 `0.1.0 → 0.2.0` 清单与归档验签；
  - 模拟 `agent@1` 契约范围收紧后，脚本机械写入 `<sparkle:minimumAutoupdateVersion>2</sparkle:minimumAutoupdateVersion>`（构建号，与 `CFBundleVersion` 比较）阻断退出静默安装；后续兼容版本沿用这个标记；
  - 模拟坏版 `0.2.0` 撤回（`withdraw_build`），复读 `http://127.0.0.1:<port>/appcast.xml` 仅余正常版本 `0.1.0`（build `1`）。

## 4. `outsideScope` / 未验证项（如实记录）

- **Apple Developer ID 正式签名、安全时间戳与 Apple 公证（`notarytool` / `stapler validate` / `spctl` 线上票据）**：本机无有效签名证书（`0 valid identities found`），如实标为未验证。
- **真实 Sparkle.framework 二进制集成与钥匙串免重复弹窗跨版升级**：当前以本机 `127.0.0.1` 清单 + Ed25519 验签 + 撤回演练验证契约与流程，待正式证书与公网更新源按 D-21 授权后完成真机 Sparkle.framework 闭环演练。
- **`macOS 14.0`–`25.x` 兼容与交互式 OS 注销/关机**：仅在 `macOS 26.6.2` 实测，状态机覆盖两处 D-103 退出边界，真实系统注销与旧版 macOS 如实标为未验证。
- **公网上传（R2 / GitHub Releases）**：按 D-21 未执行。
